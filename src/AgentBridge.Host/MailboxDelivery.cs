using System.Collections.Concurrent;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #5865 (docs/design/doorbell-mailbox-delivery.md, sections 1 and 5): the route-once decision in live lane delivery,
// behind messageDelivery.mailbox. A covered, proven Copilot reader's message is filed in its mailbox and one doorbell
// for everything unread is typed at the lane's next idle safe point; every other message keeps the typed route.
// `recover` is a restart's authority for unread mail (null is unknown and holds it, as Restore rebuilds typed records');
// `served` is the reader's in-flight pages, which expiry never drops.
internal sealed class MailboxDelivery(Func<string> mode, Func<string, AgentKind> agent, Func<string, bool> fleetLaunched, ProvenReaderGate readers,
    MailboxStore store, DoorbellRinger ringer, DeliveryJournal journal, Func<string, long> position,
    Func<MailboxEntry, (Func<bool> Current, Func<bool> Revoked)?> recover, Func<string, IReadOnlySet<Guid>> served)
{
    // Each message filed this run keeps its offer's authority.
    readonly ConcurrentDictionary<Guid, (Func<bool> Current, Func<bool> Revoked)> authority = new();

    internal readonly record struct Choice(MessageRoute Route, DoorbellTarget Incarnation, string? Code = null); // Code: the shared store's typed refusal (#5865 section 5)

    // Mailbox to file, Refused when the shared store refuses, Typed otherwise. Made once per offer, under the scheduler lock:
    // filed mail is never typed, so the composer bound on its body is skipped. The store check covers both routes, since a granted urgent item filed as Mailbox is typed.
    // A probe (a route lookup, not an offer) asks the store without trimming it (#6335 review).
    internal Choice Choose(DeliveryQueueItem item, bool probe = false)
    {
        var incarnation = new DoorbellTarget(item.Target, item.Process.Id, item.Process.StartedAt?.UtcTicks ?? 0);
        var health = journal.Uncertain ? MailboxHealth.SharedRefuses
            : journal.MailboxDamaged || journal.RingsDamaged ? MailboxHealth.MailboxUnavailable : MailboxHealth.Healthy;
        var setting = mode();
        var route = MailboxRouting.Decide(setting, agent(item.Target), fleetLaunched(item.Target), health, readers, incarnation, new(0, 1, 1, 1, item.Target)).Route;
        var sender = MailboxSenderClass.Name(MailboxSenderClass.Of(item.Sender));
        var code = route == MessageRoute.Refused || setting == MessageDeliverySettings.Off ? null : probe ? store.Fits(item, sender) : store.Shared(item, sender);
        return new(code is null ? route : MessageRoute.Refused, incarnation, code);
    }

    // A ring whose keys are unconfirmed fences every typed handoff into that composer until it settles.
    internal bool Ringing(string session) => journal.Rings(session).Any(r => r.Pending);
    internal (string Id, DateTimeOffset Since)? ParkedRing(string session) => ringer.ParkedRing(session);
    internal DateTimeOffset? WakeAt(string session) => ringer.WakeAt(session);
    // The pump's next look: the ringer's, or a retired ring's retry while its incarnation or transcript is still unknown.
    // One sample of the ringer's: a second could see a different (or no) wake and return the later of two looks (#6350 review).
    // Ringer work that fell due since the pump's pending check (an owed re-ring, or a closed proof window's parked ring) keeps
    // null, so the pump checks pending again rather than waiting for the retry (#6475 review).
    internal DateTimeOffset? Due(string session)
    {
        var at = ringer.WakeAt(session);
        if (!retired.TryGetValue(session, out var r)) { return at; }
        if (at is null) { return Owed(session) is not null || ringer.ParkedRing(session) is not null ? null : r.At; }
        return r.At < at ? r.At : at;
    }
    internal string[] RingingSessions() => journal.RingingSessions();
    // Whether messageDelivery.mailbox is off, so every offer keeps the typed route; any mode string this host lacks is off.
    internal bool Off => IsOff(mode());
    internal static bool IsOff(string mode) => mode is not (MessageDeliverySettings.All or MessageDeliverySettings.Fleet);

    // #5865: the transcript's latest user message and turn position (null unknown), #6191 that incarnation's only; and the clear-window clock.
    internal Func<DoorbellTarget, (string? Text, long Position)?>? Seen { get; init; }
    internal TimeProvider Time { get; init; } = TimeProvider.System;
    // #6191: the session's current bound incarnation (null: none or unknown); the transcript and screen are that one's.
    internal Func<string, DoorbellTarget?>? Current { get; init; }
    internal ITimer? Sweep { get; set; } // #6191: the store's expiry sweep; the lane stops it before its journal closes
    readonly ConcurrentDictionary<string, (string Ring, DateTimeOffset Since)> clearSince = new(StringComparer.Ordinal);

    // A source change can reveal a retired pointer even when the pump owes no delivery. Only that ring's
    // bound transcript may settle it; the replacement's pending state and all message states are untouched.
    // #6192: a change seen before discovery binds the incarnation or reads its transcript would be the only look, so an
    // unknown keeps a bounded, backed-off retry (Due) until the ring settles, ages out or is known not sighted.
    readonly ConcurrentDictionary<string, (DateTimeOffset At, TimeSpan Delay)> retired = new(StringComparer.Ordinal);
    internal void ObserveRetired(string session)
    {
        var rings = journal.Rings(session).Where(r => r.State == "ring-retired" && r.Reason != "not-typed" &&
            Time.GetUtcNow() - r.Closed!.Value < TimeSpan.FromHours(24)).ToArray();
        if (rings.Length == 0) { retired.TryRemove(session, out _); return; }
        if (Current?.Invoke(session) is not { } target) { Retry(session); return; }
        if (!rings.Any(r => r.Pid == target.Pid && r.StartedAt == target.StartedAt)) { retired.TryRemove(session, out _); return; }
        if (Seen?.Invoke(target) is not { Text: { } text } seen) { Retry(session); return; }
        retired.TryRemove(session, out _);
        if (Current(session) == target && rings.Any(r => r.Pid == target.Pid && r.StartedAt == target.StartedAt &&
                text == Doorbell.Format(new(r.Tag, r.N, r.First, r.Last, session))))
        { ringer.Sighted(target, text, seen.Position); }
    }
    void Retry(string session)
    {
        var delay = retired.TryGetValue(session, out var r) ? TimeSpan.FromTicks(Math.Min(r.Delay.Ticks * 2, TimeSpan.FromMinutes(1).Ticks)) : TimeSpan.FromSeconds(1);
        if (retired.Count < 64 || retired.ContainsKey(session)) { retired[session] = (Time.GetUtcNow() + delay, delay); }
    }
    // Outside the scheduler lock: a pending ring settles on its text in a later turn of its incarnation or retires on positive evidence;
    // unknown keeps it parked. `enter` fences a recovery Enter, which also needs the ring's incarnation still bound.
    internal string Settle(string session, bool ended, bool? idle, bool? empty, Func<bool>? enter = null)
    {
        foreach (var gone in clearSince.Keys.Except(journal.RingingSessions())) { clearSince.TryRemove(gone, out _); }
        if (journal.Rings(session).FirstOrDefault(r => r.Pending) is not { } ring) { return "clear"; }
        var rung = new DoorbellTarget(session, ring.Pid, ring.StartedAt);
        var current = Current is null ? rung : Current(session);
        // A replacement incarnation is positive evidence the rung one ended: retire it without keys or its evidence.
        if (current is not null && current != rung)
        { clearSince.TryRemove(session, out _); return ringer.Check(rung, new(true, idle, empty, null, Time.GetUtcNow())); }
        if (current is null && !ended) { clearSince.TryRemove(session, out _); return "doorbell-parked"; } // #6191: unknown breaks the window
        var (target, seen) = (rung, Seen?.Invoke(rung));
        var rang = Doorbell.Format(new(ring.Tag, ring.N, ring.First, ring.Last, session));
        if (seen is { Text: { } text } s && text == rang && ringer.Sighted(target, text, s.Position)) { clearSince.TryRemove(session, out _); return "ring-settled"; }
        // #6191: a prompt consumed after the ring ends its episode (the box may hold a recall), so recovery ownership is given up for good.
        bool Owned((string? Text, long Position)? s) { if (s?.Position > ring.Position) { ringer.Relinquish(ring.Id); return false; } return true; }
        Owned(seen); bool? unconsumed = seen is { Text: { } said } ? said != rang : null;
        var now = Time.GetUtcNow();
        var clear = !ended && idle == true && empty == true && unconsumed == true;
        var since = clear ? clearSince.AddOrUpdate(session, (ring.Id, now), (_, o) => o.Ring == ring.Id ? o : (ring.Id, now)).Since : now;
        if (!clear) { clearSince.TryRemove(session, out _); }
        var result = ringer.Check(target, new(ended, idle, empty, unconsumed, since), () => (enter?.Invoke() ?? true) && (Current is null || Current(session) == target)
            && (Seen is null || Seen(target) is { Text: { } fresh } again && fresh != rang && Owned(again))); // #6191: and its transcript, read again, shows it not taken
        if (result != "doorbell-parked") { clearSince.TryRemove(session, out _); }
        return result;
    }

    internal MessageRoute Route(DeliveryQueueItem item, Choice choice, DeliveryClass sender, string priority, Func<bool> current, Func<bool> revoked, out string? code)
    {
        code = null;
        if (choice.Route == MessageRoute.Refused) { code = "mailboxUnavailable"; return MessageRoute.Refused; }
        if (choice.Route == MessageRoute.Typed) { return MessageRoute.Typed; }
        authority[item.Request] = (current, revoked); // before filing, so live mail never looks recovered
        code = store.Accept(item, MailboxSenderClass.Name(sender), priority) switch { MailboxAdmission.StoreFull => "storeFull", MailboxAdmission.LowDisk => "lowDisk", _ => null };
        if (code is null) { return MessageRoute.Mailbox; }
        authority.TryRemove(item.Request, out _);
        return MessageRoute.Refused;
    }

    // True only while the unread messages may be announced. Revoked mail takes the typed route's drop unless the reader holds its
    // page, also mid-parts, then the rest is judged again; a failed drop rings nothing this round. A message whose authority is
    // unknown (its payload cannot be loaded) is held alone: the reader never shows it, so the rest still rings (#6417). Any known
    // message whose authority is not current holds the whole ring, since session-wide fences live in that authority.
    internal bool Authorized(string session)
    {
        var mail = journal.Mailbox(session);
        foreach (var e in mail.Where(e => e.State != "mailboxed")) { authority.TryRemove(e.Id, out _); }
        var unread = mail.Where(e => e.State == "mailboxed").Select(e => (e.Id, A: authority.TryGetValue(e.Id, out var a) ? a
            : recover(e) is { } r ? authority[e.Id] = r : default((Func<bool> Current, Func<bool> Revoked)?))).ToArray();
        var revoked = unread.Where(u => u.A?.Revoked() == true && !served(session).Contains(u.Id)).Select(u => new MailboxChange(u.Id, "dropped", "revoked")).ToArray();
        if (revoked.Length == 0) { return Eligible(unread.Select(u => u.A)); }
        try { store.Commit(session, revoked); } catch (Exception x) when (x is InvalidOperationException or IOException) { return false; }
        // Judged once more without another drop: mail filed meanwhile has no judged authority, so it holds.
        var judged = unread.ToDictionary(u => u.Id, u => u.A);
        var rest = journal.Mailbox(session).Where(e => e.State == "mailboxed").Select(e => e.Id).ToArray();
        return rest.All(judged.ContainsKey) && Eligible(rest.Select(id => judged[id]));
    }

    static bool Eligible(IEnumerable<(Func<bool> Current, Func<bool> Revoked)?> authorities)
    {
        var known = authorities.OfType<(Func<bool> Current, Func<bool> Revoked)>().ToArray();
        return known.Length > 0 && known.All(a => a.Current() && !a.Revoked());
    }

    // The incarnation owed a doorbell, from the newest unread record (so it survives a restart): still proven, no ring pending
    // or parked (but `rung` allows the caller's own pending ring, for the fence at paste and Enter).
    internal DoorbellTarget? Owed(string session, bool rung = false) =>
        journal.Mailbox(session).LastOrDefault(e => e.State == "mailboxed")?.Accepted.Mailbox is { Pid: { } pid, StartedAt: { } start } m && new DoorbellTarget(session, pid,
            start) is var target && readers.Proven(target) && !journal.RingsDamaged && (rung || !journal.Rings(session).Any(r => r.Pending)) ? target : null;
    internal IEnumerable<string> Owing() => journal.Mailbox().Select(e => e.Accepted.Session).Distinct().Where(s => Owed(s) is not null).ToArray();
    // #5984: sessions with a due look (a proof window or re-ring backoff), so a replaced pump re-arms it.
    internal IEnumerable<string> Waking()
    {
        // Discovery may predate the pump: persisted retired rings need a first look even with no unread mail or source change.
        foreach (var session in journal.RetiredSessions(Time.GetUtcNow()))
        { if (!retired.ContainsKey(session)) { Retry(session); } }
        return journal.Mailbox().Select(e => e.Accepted.Session).Union(journal.RingingSessions()).Union(retired.Keys).Distinct().Where(s => Due(s) is not null).ToArray();
    }

    // At the idle safe point, outside the scheduler lock: the ringer expires due mail (a same-millisecond TTL batch defers),
    // then rechecks `paste` before the ring record and the composer runs it again right before paste; `enter` runs before Enter
    // (#5968). Returns the ringer's closed reason: "rung", "doorbell-parked" (keys unconfirmed), "composer-busy", ...
    // #6191: each key also needs the target still the session's live bound incarnation, not only the records' owed one.
    internal string Ring(DoorbellTarget target, Func<bool> paste, Func<bool> enter)
    { bool Live() => Current is null || Current(target.Session) == target; return ringer.Ring(target, position(target.Session), still: () => paste() && Live(), served: () => served(target.Session), enter: () => enter() && Live()); }
}
