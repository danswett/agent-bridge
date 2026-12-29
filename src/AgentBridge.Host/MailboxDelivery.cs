using System.Collections.Concurrent;
using System.Collections.Immutable;
using AgentBridge.Host.Delivery;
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
    internal event Action<string>? ReaderChanged { add => readers.Changed += value; remove => readers.Changed -= value; }
    // #8824 Q17: the offer's own sender trust without its incarnation (the exact key a relay envelope verified, a live credential).
    readonly ConcurrentDictionary<Guid, Func<bool>> trust = new();
    internal void Remember(Guid id, Func<bool> current, Func<bool> revoked, Func<bool>? sender = null)
    {
        if (sender is null) { trust.TryRemove(id, out _); } else { trust[id] = sender; }
        authority[id] = (current, revoked);
    }
    // #8824 Q17: an inherited message's revocation, once seen, stays (Inherit rebuilds its authority on every judgement), but only
    // for the incarnation that saw it (#8824 review): a later relaunch is judged anew on its own rebuilt fence.
    // Every incarnation that saw it is kept (Q19): a late probe of an older one never replaces a newer one's.
    readonly ConcurrentDictionary<Guid, ImmutableList<DoorbellTarget?>> inheritedRevoked = new();
    internal void Forget(Guid id) { authority.TryRemove(id, out _); trust.TryRemove(id, out _); inheritedRevoked.TryRemove(id, out _); }
    // #6192: a read consults the retained offer fence, not a reconstruction; `unknown` judges mail with none (a restart's recovery).
    internal bool Readable(Guid id, Func<bool> unknown) => authority.TryGetValue(id, out var a) ? !a.Revoked() && a.Current() : unknown(); // revocation first: it latches
    // #6760: the same, but a reliable message a newer incarnation of its session inherits is judged on that incarnation (Inherited),
    // and held while its authority cannot be rebuilt (#8824 review), never judged on the filing fence.
    // #9890 review: the live incarnation is sampled once, and the filing fence judges only while it is unchanged (Known's rule).
    internal bool Readable(DeliveryQueueItem item, Func<bool> unknown)
    {
        if (journal.MailboxOf(item.Request) is not { } e || e.Accepted.Session != item.Target) { return Readable(item.Request, unknown); }
        var live = Current?.Invoke(e.Accepted.Session);
        if (Inherited(e, live) is { } a) { return !a.Revoked() && a.Current(); }
        if (Inheritable(e, live) || (Inherits(e) && live is null)) { return false; }
        return Inherits(e) ? Same(e, live) && Readable(item.Request, unknown) && Same(e, live) : Readable(item.Request, unknown);
    }
    // #6760 (QL R11b): every offer's and restart's fence pins the incarnation that filed the message, so a resume revoked its unread
    // reliable mail. Inherit is its authority rebuilt on the session's live, newer incarnation (null when there is none); mail with a TTL keeps its own.
    // Its flag: the offer left an incarnation-free trust this run (Remember's sender).
    internal Func<MailboxEntry, bool, (Func<bool> Current, Func<bool> Revoked)?>? Inherit { get; init; }
    // #8824 Q17: recovery pins only the sender's host, so mail filed this run is inherited only while its offer's own sender trust holds too.
    // `live` is sampled before the rebuild and must still be live after it (#8824 review): a relaunch racing it is held, never latched.
    (Func<bool> Current, Func<bool> Revoked)? Inherited(MailboxEntry e, DoorbellTarget? live)
    {
        if (MessageRetention.Ttl(e.Class, e.Accepted.Header.Priority) is not null) { return null; }
        return Inherit?.Invoke(e, trust.TryGetValue(e.Id, out var held)) is not { } r ? null
            : Current is not null && (live is null || Current(e.Accepted.Session) != live) ? Held // #8824 review: not yet advertised, or replaced
            : (() => Same(e, live) && (held is null || held()) && r.Current() && Same(e, live), () => Same(e, live) && Latched(e.Id, live, r.Revoked) && Same(e, live));
    }
    bool Latched(Guid id, DoorbellTarget? live, Func<bool> revoked)
    {
        bool Seen() => inheritedRevoked.TryGetValue(id, out var seen) && seen.Contains(live);
        if (Seen()) { return true; }
        if (!revoked()) { return Seen(); } // another read may have latched it since (RevocationLatch.Probe)
        inheritedRevoked.AddOrUpdate(id, _ => [live], (_, seen) => seen.Contains(live) ? seen : seen.Add(live));
        return true;
    }

    internal readonly record struct Choice(MessageRoute Route, DoorbellTarget Incarnation, string? Code = null); // Code: the shared store's typed refusal (#5865 section 5)

    MailboxHealth Health => journal.Uncertain ? MailboxHealth.SharedRefuses
        : journal.MailboxDamaged || journal.RingsDamaged ? MailboxHealth.MailboxUnavailable : MailboxHealth.Healthy;
    bool Fleet(string session, string setting, AgentKind kind) =>
        setting == MessageDeliverySettings.Fleet && MailboxRouting.Rings(kind) && fleetLaunched(session);

    // Mailbox to file, Refused when the shared store refuses, Typed otherwise. Made once per offer, under the scheduler lock:
    // filed mail is never typed, so the composer bound on its body is skipped. The store check covers both routes, since a granted urgent item filed as Mailbox is typed.
    // A probe (a route lookup, not an offer) asks the store without trimming it (#6335 review).
    internal Choice Choose(DeliveryQueueItem item, bool probe = false)
    {
        var (route, incarnation, setting) = Decide(item);
        var sender = MailboxSenderClass.Name(MailboxSenderClass.Of(item.Sender));
        var code = route == MessageRoute.Refused || setting == MessageDeliverySettings.Off ? null : probe ? store.Fits(item, sender) : store.Shared(item, sender);
        return new(code is null ? route : MessageRoute.Refused, incarnation, code);
    }

    // The route alone, before the shared store's check: a store that refuses refuses the offer, and one that trims files it, either way unsized.
    internal MessageRoute Route(DeliveryQueueItem item) => Decide(item).Route;

    (MessageRoute Route, DoorbellTarget Incarnation, string Setting) Decide(DeliveryQueueItem item)
    {
        var incarnation = new DoorbellTarget(item.Target, item.Process.Id, item.Process.StartedAt?.UtcTicks ?? 0);
        var setting = mode(); var kind = agent(item.Target);
        return (MailboxRouting.Decide(setting, kind, Fleet(item.Target, setting, kind), Health, readers, incarnation, new(0, 1, 1, 1, item.Target)).Route, incarnation, setting);
    }

    // A ring whose keys are unconfirmed fences every typed handoff into that composer until it settles.
    internal bool Ringing(string session) => journal.Rings(session).Any(r => r.Pending);
    internal (string Id, DateTimeOffset Since, string Blocker)? ParkedRing(string session)
    {
        if (ringer.ParkedRing(session) is not { } ring) { parkedBlockers.TryRemove(session, out _); return null; }
        var blocker = journal.Uncertain ? "journal-uncertain" : journal.RingsDamaged ? "journal-damaged" :
            parkedBlockers.TryGetValue(session, out var observed) && observed.Ring == ring.Id ? observed.Reason : "handoff-unconfirmed";
        return (ring.Id, ring.Since, blocker);
    }
    internal DateTimeOffset? WakeAt(string session) => ringer.WakeAt(session, Owed(session) is { } target &&
        readers.Version(target) is { } version && Reconcile(target, version), Countable);
    bool Reconcile(DoorbellTarget target, long version) => !ringer.RecordedFor(target, version);
    internal string[] RingingSessions() => journal.RingingSessions();
    // Whether messageDelivery.mailbox is off, so every offer keeps the typed route; any mode string this host lacks is off.
    internal bool Off => IsOff(mode());
    internal static bool IsOff(string mode) => mode is not (MessageDeliverySettings.All or MessageDeliverySettings.Fleet);

    // #5865: the transcript's latest user message and turn position (null unknown), #6191 that incarnation's only; and the clear-window clock.
    internal Func<DoorbellTarget, (string? Text, long Position)?>? Seen { get; init; }
    internal TimeProvider Time { get; init; } = TimeProvider.System;
    // #6191: the session's current bound incarnation (null: none or unknown); the transcript and screen are that one's.
    internal Func<string, DoorbellTarget?>? Current { get; init; }
    // #10374 (C): who owns a session's input; an inbox-owned one is never named unproven (DoorbellOff).
    internal IInputOwnership? Ownership { get; init; }
    internal ITimer? Sweep { get; set; } // #6191: the store's expiry sweep; the lane stops it before its journal closes
    readonly ConcurrentDictionary<string, (string Ring, DateTimeOffset Since)> clearSince = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, (string Ring, string Reason)> parkedBlockers = new(StringComparer.Ordinal);

    internal Action<string>? Log { get; init; }

    // Owner HOLD (Dec 13 12:50 PT): a covered, healthy, proven incarnation whose agent or system mail is still in the typed lane, because
    // migration could not file it (the store full or below its disk floor), keeps it held, never typed; the next migration tries again.
    // Asked only once Unproven found the reader proven, so the proof is not asked again: a last reader closing in between still holds
    // the mail, and the next pass probes it (#7243 review). A session no probe can name is never probed, so its proof still decides.
    internal DoorbellTarget? Filing(string session)
    {
        if (Current?.Invoke(session) is not { } target || Health != MailboxHealth.Healthy) { return null; }
        var setting = mode(); var kind = agent(session);
        return MailboxRouting.Covers(setting, kind, Fleet(session, setting, kind)) && Doorbell.Format(new(0, 1, 1, 1, session)) is not null
            // Every ringing agent is probed (Unproven, #8536), so a covered unproven incarnation is held for its probe, never typed.
            && (MailboxRouting.Rings(kind) && Doorbell.Probe(session) is not null || readers.Proven(target)) ? target : null;
    }

    // Mailbox-default PR2 (section 5): the live bound incarnation of a session the setting covers, on a healthy mailbox, with no proven reader.
    internal DoorbellTarget? Unproven(string session)
    {
        if (Current?.Invoke(session) is not { } target || Health != MailboxHealth.Healthy || readers.Proven(target)) { return null; }
        var setting = mode(); var kind = agent(session);
        // #8536: Claude Code is probed as Copilot is. Before, an unproven Claude incarnation (its MCP disconnected, so it never read) kept
        // the typed route silently and got every message typed in full; the probe names the CLI read, which needs no MCP.
        return MailboxRouting.Rings(kind) && MailboxRouting.Covers(setting, kind, Fleet(session, setting, kind)) && Doorbell.Probe(session) is not null ? target : null;
    }

    // #8536: why a session the setting covers gets no doorbell, for the sender's receipt: its live incarnation has no proven reader now.
    // A reader's proof is scoped to its open MCP pipes, so this is also a session that read its inbox and then disconnected (#8562 review):
    // the code says unproven, never that it never read. Its mail is typed or held for a probe. Null when it rings, or the setting does not cover it.
    // #10374 (C): null for an inbox-owned session too. Its keeper takes its mail from the inbox, never by a reader, so "unproven" there was
    // false and sent people chasing a deafness that was not there.
    internal string? DoorbellOff(string session)
    {
        if (Off || Current?.Invoke(session) is not { } target || Health != MailboxHealth.Healthy || readers.Proven(target)) { return null; }
        if (Ownership?.Read(session) is { Owned: true, Unreadable: null }) { return null; }
        var setting = mode(); var kind = agent(session);
        return MailboxRouting.Covers(setting, kind, Fleet(session, setting, kind)) && Doorbell.Format(new(0, 1, 1, 1, session)) is not null
            ? Lite.LiteDoorbell.Unproven : null;
    }

    // Whether the session's typed backlog may move to its mailbox now (MayMigrate), as Migrate decides it.
    internal bool Files(string session)
    {
        var setting = mode(); var kind = agent(session);
        return Current?.Invoke(session) is { } target && MailboxRouting.MayMigrate(setting, kind, Fleet(session, setting, kind), Health, readers, target);
    }

    // Landed: the probe was submitted, or its Enter may have landed. Left: its text may sit in the box without its Enter, so it stays
    // owed and is submitted as the composer's own text next. Unfit: a fresh read shows it cannot fit this console. Cleared: a recovery
    // cleared the composer's own probe words from the box. `fresh` false only submits or clears such a leftover probe. Each key also
    // needs it still the session's.
    internal enum ProbeKeys { None, Landed, Left, Unfit, Cleared }

    internal ProbeKeys Probe(DoorbellTarget target, Func<bool> paste, Func<bool> enter, bool fresh = true)
    {
        bool Live() => Current?.Invoke(target.Session) == target;
        if (Doorbell.Probe(target.Session) is not { } text) { return ProbeKeys.Unfit; }
        return ringer.Probe(target.Session, text, () => paste() && Live(), () => enter() && Live(), fresh) switch
        {
            DoorbellKeys.Submitted or DoorbellKeys.Uncertain => ProbeKeys.Landed,
            DoorbellKeys.Interrupted => ProbeKeys.Left,
            DoorbellKeys.Cleared => ProbeKeys.Cleared,
            _ => fresh && ringer.ProbeFits(target.Session, text) == false ? ProbeKeys.Unfit : ProbeKeys.None,
        };
    }

    internal bool AwaitingSighting(string session) => ringer.AwaitingSighting(session);

    // Chief S54: keyless. Only the rung incarnation's transcript is read and only the ring's own words settle it; anything else
    // (another prompt, an unknown read, a new incarnation) is left to Settle at the next pass.
    internal bool Sight(string session)
    {
        if (journal.Rings(session).FirstOrDefault(r => r.Pending) is not { } ring) { return false; }
        var rung = new DoorbellTarget(session, ring.Pid, ring.StartedAt);
        if (Current is not null && Current(session) != rung) { return false; }
        if (Seen?.Invoke(rung) is not { Text: { } text } seen || !ringer.Sighted(rung, text, seen.Position)) { return false; }
        clearSince.TryRemove(session, out _); parkedBlockers.TryRemove(session, out _);
        return true;
    }

    // Called under dispatch admission and the scheduler's settings fence, before typed expiry or reservation.
    // True defers this pass after a TTL batch; the move must wait for another journal millisecond. The store's own
    // refusal decides it, not a fresh clock read, so a clock tick during expiry persistence cannot let typed expiry run.
    internal bool Migrate(string session, DeliveryLaneScheduler lane, Func<Guid, DeliveryQueueItem?> load)
    {
        var setting = mode(); var kind = agent(session);
        if (Current?.Invoke(session) is not { } target ||
            !MailboxRouting.MayMigrate(setting, kind, Fleet(session, setting, kind), Health, readers, target)) { return false; }
        lane.MigrateToMailbox(session, store, id => load(id) is { } item && item.Process.Is(target.Pid, target.StartedAt) && Current(session) == target ? item : null, out var deferred);
        return deferred;
    }

    // Outside the scheduler lock: a pending ring settles on its text in a later turn of its incarnation or retires on positive evidence;
    // unknown keeps it parked. `enter` fences a recovery Enter, which also needs the ring's incarnation still bound.
    internal string Settle(string session, bool ended, bool? idle, bool? empty, Func<bool>? enter = null)
    {
        foreach (var gone in clearSince.Keys.Except(journal.RingingSessions())) { clearSince.TryRemove(gone, out _); }
        if (journal.Rings(session).FirstOrDefault(r => r.Pending) is not { } ring) { parkedBlockers.TryRemove(session, out _); return "clear"; }
        string Parked(string reason) { parkedBlockers[session] = (ring.Id, reason); return "doorbell-parked"; }
        var rung = new DoorbellTarget(session, ring.Pid, ring.StartedAt);
        var current = Current is null ? rung : Current(session);
        // A replacement incarnation is positive evidence the rung one ended: retire it without keys or its evidence.
        if (current is not null && !rung.Same(current))
        { clearSince.TryRemove(session, out _); parkedBlockers.TryRemove(session, out _); return ringer.Check(rung, new(true, idle, empty, null, Time.GetUtcNow())); }
        // #6191: unknown breaks the window. Chief S54: but it holds the ring no longer than the park bound.
        if (current is null && !ended)
        {
            clearSince.TryRemove(session, out _);
            if (ringer.Unbound(rung) is var unbound and not "doorbell-parked") { parkedBlockers.TryRemove(session, out _); return unbound; }
            return Parked("binding-unknown");
        }
        var (target, seen) = (rung, Seen?.Invoke(rung));
        if (seen is { Text: { } text } s && ringer.Sighted(target, text, s.Position))
        { clearSince.TryRemove(session, out _); parkedBlockers.TryRemove(session, out _); return "ring-settled"; }
        var rang = Doorbell.Forms(new(ring.Tag, ring.N, ring.First, ring.Last, session)); // #10113: any line it may have been typed as
        // #6191: a prompt consumed after the ring ends its episode (the box may hold a recall), so recovery ownership is given up for good.
        bool Owned((string? Text, long Position)? s) { if (s?.Position > ring.Position) { ringer.Relinquish(ring.Id); return false; } return true; }
        Owned(seen); bool? unconsumed = seen is { Text: { } said } ? !rang.Contains(said) : null;
        var now = Time.GetUtcNow();
        var clear = !ended && idle == true && empty == true && unconsumed == true;
        var since = clear ? clearSince.AddOrUpdate(session, (ring.Id, now), (_, o) => o.Ring == ring.Id ? o : (ring.Id, now)).Since : now;
        if (!clear) { clearSince.TryRemove(session, out _); }
        var result = ringer.Check(target, new(ended, idle, empty, unconsumed, since), () => (enter?.Invoke() ?? true) && (Current is null || target.Same(Current(session)))
            && (Seen is null || Seen(target) is { Text: { } fresh } again && !rang.Contains(fresh) && Owned(again))); // #6191: and its transcript, read again, shows it not taken
        if (result == "doorbell-parked")
        {
            return Parked(idle is null ? "idle-unknown" : idle != true ? "not-idle" :
                empty is null ? "composer-unknown" : empty != true ? "composer-not-empty" :
                unconsumed is null ? "transcript-unknown" : unconsumed != true ? "sighting-unconfirmed" : "clear-window");
        }
        clearSince.TryRemove(session, out _); parkedBlockers.TryRemove(session, out _);
        return result;
    }

    internal MessageRoute Route(DeliveryQueueItem item, Choice choice, DeliveryClass sender, string priority, Func<bool> current, Func<bool> revoked, out string? code,
        Func<bool>? admissionCurrent = null, Func<bool>? trusted = null)
    {
        code = null;
        if (choice.Route == MessageRoute.Refused) { code = "mailboxUnavailable"; return MessageRoute.Refused; }
        if (choice.Route == MessageRoute.Typed) { return MessageRoute.Typed; }
        Remember(item.Request, current, revoked, trusted); // before filing, so live mail never looks recovered
        try { code = store.Accept(item, MailboxSenderClass.Name(sender), priority, () => !revoked() && (admissionCurrent ?? current)()) switch
            { MailboxAdmission.StoreFull => "storeFull", MailboxAdmission.LowDisk => "lowDisk", MailboxAdmission.AuthorityChanged => "authorityChanged", _ => null }; }
        catch when (!journal.Uncertain && !journal.MailboxOwns(item.Request))
        { Forget(item.Request); throw; }
        if (code is null) { return MessageRoute.Mailbox; }
        Forget(item.Request);
        return MessageRoute.Refused;
    }

    // True only while the unread messages may be announced. Revoked mail takes the typed route's drop unless the reader holds its
    // page, also mid-parts, then the rest is judged again; a failed drop rings nothing this round. A message whose authority is
    // unknown (its payload cannot be loaded) or not current (its own sender's address, account or the remote switch) is held alone
    // too: the reader never shows it, so the rest still rings when one known message is current (#6417). Session-wide fences hold
    // every message: each authority requires the session's status, agent and owner words no question, and keys need no question.
    internal bool Authorized(string session)
    {
        var mail = journal.Mailbox(session);
        // #6192: a committed ("read") page stays replayable, so its fence stays until the entry leaves that state or its payload is trimmed (a failed trim keeps it); the session lock waits out an in-flight replay, as Commit's does.
        lock (store.SessionLock(session)) { foreach (var e in mail.Where(e => e.State is not ("mailboxed" or "read") || store.Trimmed(e.Id))) { Forget(e.Id); } }
        var unread = mail.Where(e => e.State == "mailboxed").Select(e => (e.Id, A: Known(e))).ToArray();
        var revoked = unread.Where(u => u.A?.Revoked() == true && !served(session).Contains(u.Id)).Select(u => new MailboxChange(u.Id, "dropped", "revoked")).ToArray();
        if (revoked.Length == 0) { return Eligible(unread.Select(u => u.A)); }
        try { store.Commit(session, revoked); } catch (Exception x) when (x is InvalidOperationException or IOException) { return false; }
        // Judged once more without another drop: mail filed meanwhile has no judged authority, so it holds.
        var judged = unread.ToDictionary(u => u.Id, u => u.A);
        var rest = journal.Mailbox(session).Where(e => e.State == "mailboxed").Select(e => e.Id).ToArray();
        return rest.All(judged.ContainsKey) && Eligible(rest.Select(id => judged[id]));
    }

    // #6415: on the typed lane's positive end proof, unread mail is dropped as target-ended, so its sender learns targetEnded
    // and reliable words never wait forever for a session that is gone; a served page or a message mid-parts keeps its own.
    internal void End(string session)
    {
        lock (store.SessionLock(session)) { if (Ending(session) is { Length: > 0 } gone) { store.Commit(session, gone); } }
    }
    MailboxChange[] Ending(string session)
    {
        var pages = served(session);
        lock (store.SessionLock(session))
        {
            return journal.Mailbox(session).Where(e => e.State == "mailboxed" && !e.Parts && !pages.Contains(e.Id) && !store.Held(session, e.Id))
                .Select(e => new MailboxChange(e.Id, "dropped", "target-ended")).ToArray();
        }
    }
    internal bool Endable(string session) => Ending(session).Length > 0;
    internal IEnumerable<string> Endable() => journal.Mailbox().Select(e => e.Accepted.Session).Distinct().Where(Endable).ToArray();

    // A revoked message a page still holds keeps the whole ring until it is dropped, as before.
    static bool Eligible(IEnumerable<(Func<bool> Current, Func<bool> Revoked)?> authorities)
    {
        var known = authorities.OfType<(Func<bool> Current, Func<bool> Revoked)>().ToArray();
        return known.All(a => !a.Revoked()) && known.Any(a => a.Current());
    }

    // #9890 review: one sample of the live incarnation decides inherited, held or filing fence. A resume after that choice (during the
    // fence's probe, or a failed rebuild racing discovery) holds the mail rather than letting the filing fence revoke it; the next judgement inherits.
    (Func<bool> Current, Func<bool> Revoked)? Known(MailboxEntry e)
    {
        var live = Current?.Invoke(e.Accepted.Session);
        if (Inherited(e, live) is { } inherited) { return inherited; }
        if (Inheritable(e, live) || (Inherits(e) && live is null)) { return Held; } // Q24 P1: no live incarnation holds, never revokes
        (Func<bool> Current, Func<bool> Revoked)? found = authority.TryGetValue(e.Id, out var a) ? a : recover(e) is { } r ? authority[e.Id] = r : null;
        if (found is not { } f) { return null; }
        return Inherits(e) ? (() => Same(e, live) && f.Current() && Same(e, live), () => Same(e, live) && f.Revoked() && Same(e, live)) : f;
    }
    bool Inherits(MailboxEntry e) => Inherit is not null && Current is not null && MessageRetention.Ttl(e.Class, e.Accepted.Header.Priority) is null;
    bool Same(MailboxEntry e, DoorbellTarget? live) => Current?.Invoke(e.Accepted.Session) == live;
    // #8824 review: reliable mail a newer live incarnation inherits, whose authority could not be rebuilt (its payload briefly unreadable,
    // a sharing lock), is held until it can be, never judged on the replaced incarnation's retained fence and dropped as revoked.
    bool Inheritable(MailboxEntry e, DoorbellTarget? live) => Inherit is not null && MessageRetention.Ttl(e.Class, e.Accepted.Header.Priority) is null && Successor(e, live) is not null;
    // The session's live incarnation when it is not the one that filed the message and did not start before it (Inherit's rule:
    // a PID change is a resume; the same pid is the same process within StartSlack, else possibly a reused one, held, #8927).
    static DoorbellTarget? Successor(MailboxEntry e, DoorbellTarget? now) => e.Accepted.Mailbox is { Pid: { } pid, StartedAt: { } start } && now is not null
        && now.Pid != pid && now.StartedAt >= start ? now : null;
    static readonly (Func<bool> Current, Func<bool> Revoked) Held = (() => false, () => false);
    // #6813: what the reader would show by this message's own authority (Readable's rule); the doorbell counts only these.
    bool Countable(MailboxEntry e) => Known(e) is { } a && !a.Revoked() && a.Current();

    // The incarnation owed a doorbell, from the newest unread record (so it survives a restart): still proven, no ring pending
    // or parked (but `rung` allows the caller's own pending ring, for the fence at paste and Enter).
    // #8824 Q17 P2: mail a newer incarnation inherits is owed to that one, not to the incarnation that filed it; and to
    // neither while its inherited authority cannot be rebuilt (#8824 review: Known holds it meanwhile).
    internal DoorbellTarget? Owed(string session, bool rung = false) =>
        journal.Mailbox(session).LastOrDefault(e => e.State == "mailboxed") is { Accepted.Mailbox: { Pid: { } pid, StartedAt: { } start } } last
            // #8824 review: the successor and its authority from one sample of the live incarnation (Inherited re-verifies it).
            && (Successor(last, Current?.Invoke(session)) is { } now ? Inherited(last, now) is null || Current!(session) != now ? (DoorbellTarget?)null : now : Bound(new DoorbellTarget(session, pid, start))) is { } target
            && readers.Proven(target) && !journal.RingsDamaged && (rung || !journal.Rings(session).Any(r => r.Pending)) ? target : null;
    // #8927 review: a record names the start its host estimated then; a restarted host's live bound incarnation within StartSlack is that
    // same process, so the proof, the ring and its key fences are judged against the live one.
    DoorbellTarget Bound(DoorbellTarget recorded) => Current?.Invoke(recorded.Session) is { } live && recorded.Same(live) ? live : recorded;
    // #10113: the session's filed, unread mail and its oldest acceptance; null when there is none.
    internal (int Count, DateTimeOffset Oldest)? Unread(string session) =>
        journal.Mailbox(session).Where(e => e.State == "mailboxed").Select(e => e.Accepted.Header.At).ToArray() is { Length: > 0 } at ? (at.Length, at.Min()) : null;
    internal IEnumerable<string> Owing() => journal.Mailbox().Select(e => e.Accepted.Session).Distinct().Where(s => Owed(s) is not null).ToArray();
    // #5984: sessions with a due look (a proof window or reminder), so a replaced pump re-arms it.
    internal IEnumerable<string> Waking() =>
        journal.Mailbox().Select(e => e.Accepted.Session).Union(journal.RingingSessions()).Distinct().Where(s => WakeAt(s) is not null).ToArray();

    // At the idle safe point, outside the scheduler lock: the ringer expires due mail (a same-millisecond TTL batch defers),
    // then rechecks `paste` before the ring record and the composer runs it again right before paste; `enter` runs before Enter
    // (#5968). Returns the ringer's closed reason: "rung", "doorbell-parked" (keys unconfirmed), "composer-busy", ...
    // #6191: each key also needs the target still the session's live bound incarnation, not only the records' owed one.
    internal string Ring(DoorbellTarget target, Func<bool> paste, Func<bool> enter)
    {
        bool Live() => Current is null || Current(target.Session) == target;
        var version = readers.Version(target);
        return ringer.Ring(target, position(target.Session), still: () => paste() && Live(), served: () => served(target.Session),
            enter: () => enter() && Live(), reconcile: version is { } v && Reconcile(target, v), readable: Countable);
    }
}
