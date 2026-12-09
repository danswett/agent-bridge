using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using AgentBridge.Host.Delivery;

namespace AgentBridge.Host;

internal sealed record DoorbellPointer(int Tag, int N, long First, long Last, string Session);

// The typed pointer (docs/design/doorbell-mailbox-delivery.md, section 1): ids only, never a sender, body, path or token.
internal static class Doorbell
{
    internal const int MaxLength = 150;
    static readonly Regex Shape = new(@"\A\[ab:inbox r=(0|[1-9][0-9]?) n=([1-9][0-9]{0,2}) seq=m([1-9][0-9]{0,7})-m([1-9][0-9]{0,7}) " +
        @"run: agent-bridge-host inbox read --session-id ([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}) --through m\4\]\z",
        RegexOptions.CultureInvariant);

    // Null refuses and nothing is typed: the text must parse back to exactly this pointer and stay within 150 characters.
    internal static string? Format(DoorbellPointer p)
    {
        var text = string.Create(CultureInfo.InvariantCulture,
            $"[ab:inbox r={p.Tag} n={p.N} seq=m{p.First}-m{p.Last} run: agent-bridge-host inbox read --session-id {p.Session} --through m{p.Last}]");
        return text.Length <= MaxLength && Parse(text) == p ? text : null;
    }

    internal static DoorbellPointer? Parse(string text)
    {
        if (Shape.Match(text) is not { Success: true } m) { return null; }
        long N(int g) => long.Parse(m.Groups[g].ValueSpan, CultureInfo.InvariantCulture);
        return N(3) <= N(4) ? new((int)N(1), (int)N(2), N(3), N(4), m.Groups[5].Value) : null;
    }
}

internal enum DoorbellKeys { Submitted, Interrupted, Uncertain, NotTyped }

// The console side. SubmitOwnPrefix is PR #5527's proof: the same request's recorded typed text, its native write
// evidence and an exact composer prefix. Matching the [ab:inbox shape is never proof, since anyone can type it.
internal interface IDoorbellComposer
{
    bool CanType(string session, string text) => true;
    // #5968: re-reads the console fresh and runs `paste` (the caller's full fence) right before paste. Before Enter it proves a fresh
    // read holds exactly its own complete text in the composer (never an Empty screen), then runs `enter` (cancellation, uncertainty,
    // target identity). NotTyped: no key landed; a refusal after any key is Interrupted or Uncertain. The caller holds the session's
    // claim and the typing slot.
    DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter);
    // #5984: `enter` runs after the fresh own-prefix proof read, right before Enter; false refuses it with no key.
    bool? SubmitOwnPrefix(string session, string text, Func<bool> enter);
}

// The bound incarnation: a ring settles or clears only for the process it was typed into.
internal sealed record DoorbellTarget(string Session, int Pid, long StartedAt);

// Evidence from a safe point under every handoff fence, about the ring's bound incarnation (Ended is the existing
// targetEnded proof). Null is unknown and keeps a ring pending; Since is when idle, positively empty composer and the
// text's absence from the transcript last started holding together.
internal sealed record DoorbellLane(bool? Ended, bool? Idle, bool? ComposerEmpty, bool? Unconsumed, DateTimeOffset Since);

internal sealed class DoorbellRinger(MailboxStore store, DeliveryJournal journal, IDoorbellComposer composer, TimeProvider time,
    Action<string> log, DeliveryGate gate)
{
    // Owner, Dec 5 20:04 PT: an unanswered settled doorbell re-rings after 10, 30 and 60 minutes, then hourly.
    static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)];
    static readonly TimeSpan ClearWindow = TimeSpan.FromSeconds(120), LateSighting = TimeSpan.FromHours(24), SubmitProof = TimeSpan.FromSeconds(10);
    readonly ConcurrentDictionary<string, DateTimeOffset> lastKey = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> unsure = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> submitted = new(StringComparer.Ordinal); // its Enter confirmed landed
    readonly ConcurrentDictionary<string, byte> unowned = new(StringComparer.Ordinal); // #6191: its recovery Enter given up for good
    internal void Relinquish(string ring) => unowned[ring] = 0;

    // "rung", or the closed reason nothing was typed. Served pages expire first, under this lock; a person's `inbox ring` passes them as manual, skipping only the backoff.
    // #5968: the doorbell takes the session claim and the one typing slot that typed replies use, so no reply interleaves with it;
    // either busy rings nothing. `still` is the fence before the ring record and at paste; `enter` runs before Enter.
    internal string Ring(DoorbellTarget target, long position, Func<IReadOnlySet<Guid>>? manual = null, Func<bool>? still = null,
        Func<IReadOnlySet<Guid>>? served = null, Func<bool>? enter = null)
    {
        var claim = Guid.NewGuid();
        if (!gate.TryClaim(target.Session, claim)) { return "composer-busy"; }
        if (!gate.TryTypeNow()) { gate.Release(target.Session, claim); return "composer-busy"; }
        // #5979: doubt that arises after TryTypeNow (this journal, or the shared gate's latch) fences paste and Enter for every
        // caller, and a failed expiry or ring flush here latches the shared gate before it is released. #5984: checked last, after
        // the lane's own fence (which can latch it), immediately before the key.
        bool Sound() => !journal.Uncertain && !gate.Uncertain;
        try { return RingHeld(target, position, manual, () => still?.Invoke() != false && Sound(), served, () => enter?.Invoke() != false && Sound()); }
        finally { if (journal.Uncertain) { gate.MarkJournalUncertain(); } gate.DoneTyping(); gate.Release(target.Session, claim); }
    }

    string RingHeld(DoorbellTarget target, long position, Func<IReadOnlySet<Guid>>? manual, Func<bool>? still, Func<IReadOnlySet<Guid>>? served, Func<bool> enter)
    {
        string id; string? text;
        lock (store.SessionLock(target.Session))
        {
            var rings = journal.Rings(target.Session);
            if (journal.RingsDamaged || rings.Any(r => r.Pending)) { return "doorbell-parked"; }
            if ((manual ?? served) is { } pages) { store.Expire(target.Session, pages, out var deferred); if (deferred) { return "expiry-deferred"; } }
            var unread = journal.Mailbox(target.Session).Where(e => e.State == "mailboxed").ToArray();
            if (unread.Length == 0) { return "nothing-unread"; }
            if (manual is null && Waiting(target.Session, rings, out _)) { return "doorbell-waiting"; }
            if (NextTag(rings) is not { } tag) { log("doorbell refused: reason=doorbell-tags-exhausted"); return "doorbell-tags-exhausted"; }
            var pointer = new DoorbellPointer(tag, Math.Min(unread.Length, 999), unread.Min(e => e.M), unread.Max(e => e.M), target.Session);
            if ((text = Doorbell.Format(pointer)) is null) { log("doorbell refused: reason=format"); return "doorbell-refused"; }
            if (!composer.CanType(target.Session, text)) { return "not-current"; }
            if (still?.Invoke() == false) { return "not-current"; }
            id = journal.Ring(target.Session, new(Guid.NewGuid().ToString("D"), tag, pointer.N, pointer.First, pointer.Last,
                position, target.Pid, target.StartedAt, default)).Id;
            // Keys in flight, kept per ring so an older ring's late finish cannot end them: lane-clear waits for them.
            lastKey[id] = DateTimeOffset.MaxValue;
        }
        var keys = DoorbellKeys.Uncertain;
        try { if ((keys = composer.Type(target.Session, text, still ?? (() => true), enter)) == DoorbellKeys.Submitted) { submitted[id] = 0; return "rung"; } }
        finally { lastKey[id] = time.GetUtcNow(); }
        if (keys == DoorbellKeys.NotTyped) // no key landed: retire (unless a target-ended check did), never park; never sighted, it holds no tag
        { lock (store.SessionLock(target.Session)) { if (journal.Rings(target.Session).FirstOrDefault(r => r.Id == id) is { Pending: true } ring) { journal.CloseRing(target.Session, ring, "ring-retired", "not-typed"); } } return "not-current"; }
        // Parked: never re-typed and no timed key retry; only #5527's proof may press Enter for it, once.
        unsure[id] = 0;
        return "doorbell-parked";
    }

    // #5968: a pending ring whose Enter this process never confirmed (refused, thrown, or recovered after a restart) stays parked
    // and observed until it settles or retires. So does a Submitted ring the CLI never took: the composer's word is not proof,
    // so one still unsighted SubmitProof after its last key parks too. Null while its own keys are in flight or inside that window.
    // Since is when it parked, whenever it is first read: a Submitted ring at its window's close, an unconfirmed one at its last
    // key, and one recovered after a restart (no key in this process) at its record.
    internal (string Id, DateTimeOffset Since)? ParkedRing(string session)
    {
        lock (store.SessionLock(session))
        {
            if (journal.Rings(session).FirstOrDefault(r => r.Pending) is not { } ring || lastKey.GetValueOrDefault(ring.Id) is var key && key == DateTimeOffset.MaxValue) { return null; }
            if (!submitted.ContainsKey(ring.Id)) { return (ring.Id, key > ring.At ? key : ring.At); }
            return time.GetUtcNow() - key >= SubmitProof ? (ring.Id, key + SubmitProof) : null;
        }
    }

    // A consumed user message: it settles at most one ring and changes no message state.
    internal bool Sighted(DoorbellTarget target, string consumed, long position)
    {
        lock (store.SessionLock(target.Session))
        {
            var now = time.GetUtcNow();
            var ring = journal.Rings(target.Session).FirstOrDefault(r =>
                (r.Pending || r.State == "ring-retired" && r.Reason != "not-typed" && now - r.Closed!.Value < LateSighting) && r.Pid == target.Pid &&
                r.StartedAt == target.StartedAt && position > r.Position && Text(target.Session, r) == consumed);
            if (ring is null) { return false; }
            journal.CloseRing(target.Session, ring, "ring-settled");
            return true;
        }
    }

    // Re-checked at every safe point. Only positive evidence retires a pending ring; retirement marks nothing read or settled.
    // `enter` (#6191) is the lane's own fence, held up to a recovery Enter.
    internal string Check(DoorbellTarget target, DoorbellLane lane, Func<bool>? enter = null)
    {
        lock (store.SessionLock(target.Session))
        {
            // A rejected ring line or a failed journal write leaves the pending ring unknown: nothing retires or presses Enter.
            if (journal.RingsDamaged || journal.Uncertain) { return "doorbell-parked"; }
            if (journal.Rings(target.Session).FirstOrDefault(r => r.Pending) is not { } ring) { return "clear"; }
            if (ring.Pid != target.Pid || ring.StartedAt != target.StartedAt) { return "doorbell-parked"; }
            if (lane.Ended == true) { journal.CloseRing(target.Session, ring, "ring-retired", "target-ended"); return "target-ended"; }
            // The 120 s window counts from the later of the ring record and its last key, covering a delayed transcript append.
            var since = new[] { lane.Since, ring.At, lastKey.GetValueOrDefault(ring.Id) }.Max();
            if (lane is { Ended: false, Idle: true, ComposerEmpty: true, Unconsumed: true } && time.GetUtcNow() - since >= ClearWindow)
            { journal.CloseRing(target.Session, ring, "ring-retired", "lane-clear"); return "lane-clear"; }
            // Spent and fenced before the call: a landed Enter is never pressed again; only a refusal (no key) returns it.
            // #5968: under the same session claim and typing slot as any typed reply; busy keeps it parked for a later check.
            if (lane is { Ended: false, Idle: true } && unsure.ContainsKey(ring.Id) && !unowned.ContainsKey(ring.Id))
            {
                var claim = Guid.NewGuid();
                if (!gate.TryClaim(target.Session, claim)) { return "doorbell-parked"; }
                if (!gate.TryTypeNow()) { gate.Release(target.Session, claim); return "doorbell-parked"; }
                try
                {
                    if (unsure.TryRemove(ring.Id, out _))
                    {
                        var (prior, keyed) = (lastKey.GetValueOrDefault(ring.Id), (bool?)null); lastKey[ring.Id] = DateTimeOffset.MaxValue;
                        try { if ((keyed = composer.SubmitOwnPrefix(target.Session, Text(target.Session, ring)!, () => enter?.Invoke() != false && !journal.Uncertain && !gate.Uncertain)) == true) { submitted[ring.Id] = 0; } }
                        // Only a sure refusal (false) returns it; a landed or unknown (null, or a throw) Enter stays spent.
                        finally { if (keyed != false) { lastKey[ring.Id] = time.GetUtcNow(); } else { (lastKey[ring.Id], unsure[ring.Id]) = (prior, 0); } }
                    }
                }
                finally { gate.DoneTyping(); gate.Release(target.Session, claim); }
            }
            return "doorbell-parked";
        }
    }

    static string? Text(string session, DoorbellRing r) => Doorbell.Format(new(r.Tag, r.N, r.First, r.Last, session));

    // A settled, unanswered ring still inside its backoff. Under the session lock.
    bool Waiting(string session, DoorbellRing[] rings, out DateTimeOffset due)
    {
        due = default;
        return rings.LastOrDefault() is { State: "ring-settled" } last && !Answered(session, last) && time.GetUtcNow() < (due = Due(session, rings, last));
    }

    // #5979 F4: when the pump must look again though no event will say so: a Submitted ring's proof window closing (it parks
    // unless sighted), or unread mail's re-ring falling due. Null when no such time is owed.
    internal DateTimeOffset? WakeAt(string session)
    {
        lock (store.SessionLock(session))
        {
            var rings = journal.Rings(session);
            if (rings.FirstOrDefault(r => r.Pending) is { } ring)
            {
                return submitted.ContainsKey(ring.Id) && lastKey.GetValueOrDefault(ring.Id) is var key && key != DateTimeOffset.MaxValue &&
                    key + SubmitProof > time.GetUtcNow() ? key + SubmitProof : null;
            }
            return journal.Mailbox(session).Any(e => e.State == "mailboxed") && Waiting(session, rings, out var due) ? due : null;
        }
    }

    // Answered: a read committed after the ring and nothing unread remains in or before its range.
    bool Answered(string session, DoorbellRing ring)
    {
        var entries = journal.Mailbox(session);
        return entries.Any(e => e.State == "read" && e.Closed >= ring.At) && !entries.Any(e => e.State == "mailboxed" && e.M <= ring.Last);
    }

    // Any committed read restarts the 10, 30, 60, hourly sequence from its own time. A partial read counts as the first
    // notice of the still-unanswered range; after a fully answered one, the next settled ring is the first notice.
    DateTimeOffset Due(string session, DoorbellRing[] rings, DoorbellRing last)
    {
        var entries = journal.Mailbox(session);
        var read = entries.Where(e => e.State == "read").Select(e => e.Closed!.Value).DefaultIfEmpty().Max();
        // Partial as of the read's commit: entries closed later (read, dropped or expired) were still unread then.
        var partial = rings.LastOrDefault(r => r.At <= read) is { } before &&
            entries.Any(e => e.State != "held" && e.M <= before.Last && !(e.Closed <= read));
        var index = rings.Count(r => r.At > read && r.State == "ring-settled") - (partial ? 0 : 1);
        return (last.At > read ? last.Closed!.Value : read) + Backoff[Math.Clamp(index, 0, Backoff.Length - 1)];
    }

    // Next value mod 100 not held by a ring retired unsighted in the last 24 hours, so a late sighting stays unambiguous.
    int? NextTag(DoorbellRing[] rings)
    {
        var now = time.GetUtcNow();
        var held = rings.Where(r => r.State == "ring-retired" && r.Reason != "not-typed" && now - r.Closed!.Value < LateSighting).Select(r => r.Tag).ToHashSet();
        var start = rings.Length == 0 ? 0 : rings[^1].Tag + 1;
        return Enumerable.Range(start, 100).Select(t => t % 100).Cast<int?>().FirstOrDefault(t => !held.Contains(t!.Value));
    }
}
