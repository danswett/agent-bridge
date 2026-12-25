using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record DoorbellPointer(int Tag, int N, long First, long Last, string Session);

// The typed pointer (docs/design/doorbell-mailbox-delivery.md, section 1): ids only, never a sender, body, path or token.
internal static class Doorbell
{
    internal const int MaxLength = 150;
    static readonly Regex Shape = new(@"\A\[ab:inbox r=(0|[1-9][0-9]?) n=([1-9][0-9]{0,2}) seq=m([1-9][0-9]{0,7})-m([1-9][0-9]{0,7}) " +
        @"run: agent-bridge-host inbox read(?: --session-id ([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}|[0-9a-f]{16}))? --through m\4\]\z",
        RegexOptions.CultureInvariant);

    // Null refuses and nothing is typed: the text must parse back to exactly this pointer and stay within 150 characters. The line names the
    // session by its 16-hex short id (inbox read takes it, #7078), so it fits a narrower box: a 125-character line never fit a ~120-column
    // window, and its mail never rang (Dec 13). `full` is the line as rung before, for a ring typed by an earlier host. #6669 slice 2: `compact`
    // names no id (the id-less read finds its session by its own process chain), for a console too narrow even for the short id.
    internal static string? Format(DoorbellPointer p, bool full = false, bool compact = false)
    {
        var id = compact ? "" : " --session-id " + (full ? p.Session : FleetSessionId.Short(p.Session) ?? p.Session);
        var text = string.Create(CultureInfo.InvariantCulture,
            $"[ab:inbox r={p.Tag} n={p.N} seq=m{p.First}-m{p.Last} run: agent-bridge-host inbox read{id} --through m{p.Last}]");
        return text.Length <= MaxLength && Parse(text) is { } back && back with { Session = p.Session } == p
            && (compact ? back.Session.Length == 0 : FleetSessionId.Names(back.Session, p.Session)) ? text : null;
    }

    internal static DoorbellPointer? Parse(string text)
    {
        if (Shape.Match(text) is not { Success: true } m) { return null; }
        long N(int g) => long.Parse(m.Groups[g].ValueSpan, CultureInfo.InvariantCulture);
        return N(3) <= N(4) ? new((int)N(1), (int)N(2), N(3), N(4), m.Groups[5].Value) : null;
    }

    // #6669 slice 2: the compact line is read id-less, which binds the one live session in the reader's chain as the host's own user and
    // level (MailboxReader.Bind). So it rings only a target whose own walk is whole and readable, is that incarnation run as the host's
    // user and level, and holds no other live session's process: a nested session gets the full form or stays unrung.
    internal static bool Alone(DoorbellTarget target, AgentBridge.Local.ProcessAncestry chain, IEnumerable<AgentBridge.Host.Core.SessionProcess> others,
        AgentBridge.Local.PeerProcess? self)
    {
        static bool Same(DateTimeOffset? x, DateTimeOffset? y) => x is { } a && y is { } b && (a - b).Duration() < TimeSpan.FromSeconds(1);
        return self is { User: { } user, Level: { } level } && chain is { Complete: true, Processes: [var own, ..] } && own.Id == target.Pid
            && Same(own.StartedAt, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)) && own.User == user && own.Level == level
            && chain.Processes.All(p => p.StartedAt is not null)
            && !others.Any(o => chain.Processes.Any(p => p.Id == o.Id && (o.StartedAt is null || Same(p.StartedAt, o.StartedAt))));
    }

    // Mailbox-default PR2: the probe asks an unproven session for one read. It names no message, so it never parses as a pointer.
    // It names the session by its short id too, so it fits where the ring does.
    static readonly Regex ProbeShape = new(@"\A\[ab:inbox n=0 run: agent-bridge-host inbox read --session-id [0-9a-f]{16}\]\z",
        RegexOptions.CultureInvariant);
    internal static string? Probe(string session) =>
        FleetSessionId.IsCanonical(session) && $"[ab:inbox n=0 run: agent-bridge-host inbox read --session-id {FleetSessionId.Short(session)}]" is var text
            && ProbeShape.IsMatch(text) ? text : null;
}

// The bound incarnation: a ring settles or clears only for the process it was typed into.
internal sealed record DoorbellTarget(string Session, int Pid, long StartedAt)
{
    // #8927: a recorded incarnation against a later read of the same process (after a host restart), within SessionProcess.StartSlack.
    internal bool Same(DoorbellTarget? other) =>
        other is not null && other.Session == Session && other.Pid == Pid && SessionProcess.SameStart(other.StartedAt, StartedAt);
}

// Evidence from a safe point under every handoff fence, about the ring's bound incarnation (Ended is the existing
// targetEnded proof). Null is unknown and keeps a ring pending; Since is when idle, positively empty composer and the
// text's absence from the transcript last started holding together.
internal sealed record DoorbellLane(bool? Ended, bool? Idle, bool? ComposerEmpty, bool? Unconsumed, DateTimeOffset Since);

// An inbox-owned session (inbox-contract §2, inputOwner = inbox) has no console input: the doorbell rings, probes and presses nothing there,
// and every key fence re-checks, so a session taken over by the inbox mid-ring gets no further key.
internal sealed class DoorbellRinger(MailboxStore store, DeliveryJournal journal, IDoorbellComposer composer, TimeProvider time,
    Action<string> log, DeliveryGate gate, Func<DoorbellTarget, long?>? readerVersion = null, IInputOwnership? ownership = null, Func<DoorbellTarget, bool>? compactable = null)
{
    bool InboxOwns(string session) => ownership?.InboxOwns(session) == true;
    bool Compactable(DoorbellTarget target) => compactable?.Invoke(target) == true;

    // Owner, Dec 5 20:04 PT: an unanswered settled doorbell re-rings after 10, 30 and 60 minutes, then hourly.
    static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)];
    static readonly TimeSpan ClearWindow = TimeSpan.FromSeconds(120), LateSighting = TimeSpan.FromHours(24), SubmitProof = TimeSpan.FromSeconds(10);
    readonly ConcurrentDictionary<string, DateTimeOffset> lastKey = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> unsure = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> submitted = new(StringComparer.Ordinal); // its Enter confirmed landed
    readonly ConcurrentDictionary<string, byte> unowned = new(StringComparer.Ordinal); // #6191: its recovery Enter given up for good
    readonly ConcurrentDictionary<string, int> reentered = new(StringComparer.Ordinal); // re-armed recovery Enters per ring
    readonly ConcurrentDictionary<string, int> cleared = new(StringComparer.Ordinal); // clears of a ring's own words left in the box
    readonly ConcurrentDictionary<string, DateTimeOffset> tried = new(StringComparer.Ordinal); // a recovered ring's last refused re-entry
    readonly ConcurrentDictionary<string, string> narrow = new(StringComparer.Ordinal); // #6412: the last too-wide pointer logged
    readonly ConcurrentDictionary<string, byte> compacted = new(StringComparer.Ordinal); // #6669: rings typed in the compact form
    readonly ConcurrentDictionary<string, (DoorbellTarget Target, long Version)> recorded = new(StringComparer.Ordinal);
    internal bool RecordedFor(DoorbellTarget target, long version) => recorded.TryGetValue(target.Session, out var last) && last == (target, version);
    internal void Relinquish(string ring) => unowned[ring] = 0;

    // "rung", or the closed reason nothing was typed. Manual/reconnect reconciliation skips only a settled hint's delay.
    // #5968: the doorbell takes the session claim and the one typing slot that typed replies use, so no reply interleaves with it;
    // either busy rings nothing. `still` is the fence before the ring record and at paste; `enter` runs before Enter.
    // #6813: `readable` is whether a read would show an unread message under its own authority; held ones are not counted.
    internal string Ring(DoorbellTarget target, long position, Func<IReadOnlySet<Guid>>? manual = null, Func<bool>? still = null,
        Func<IReadOnlySet<Guid>>? served = null, Func<bool>? enter = null, bool reconcile = false, Func<MailboxEntry, bool>? readable = null) =>
        InboxOwns(target.Session) ? "inbox-owned" : Claimed(target.Session, "composer-busy", sound =>
            RingHeld(target, position, manual, () => still?.Invoke() != false && sound(), served, () => enter?.Invoke() != false && sound(), reconcile, readable));

    // Mailbox-default PR2: the probe line under a ring's claim, typing slot and doubt fences, but with no ring record, so it owes no
    // sighting and never parks the lane. A probe left whole in the box with no Enter is submitted first, as a ring's own prefix is;
    // only a `fresh` probe pastes. Chief S54 P0 (Dec 16): a recovery (not fresh) that finds only a start of the probe, or a probe whose
    // Enter was not taken, clears the composer's own probe words (Cleared). #8543 review: an agent has no own-text clear, so its
    // probe whose Enter went is entered once more on an exact read instead. Null: busy, or refused before any key.
    internal DoorbellKeys? Probe(string session, string text, Func<bool> still, Func<bool> enter, bool fresh = true) => InboxOwns(session) ? null : Claimed<DoorbellKeys?>(session, null, sound =>
        composer.SubmitOwnPrefix(session, text, () => enter() && sound()) switch
        {
            true => DoorbellKeys.Submitted,
            null => DoorbellKeys.Uncertain,
            false when !fresh => composer.ClearOwn(session, text, () => enter() && sound()) switch
            {
                true => DoorbellKeys.Cleared,
                null => DoorbellKeys.Uncertain,
                false => composer.ReenterOwn(session, text, () => enter() && sound()) switch { true => DoorbellKeys.Submitted, null => DoorbellKeys.Uncertain, false => null },
            },
            false => composer.CanType(session, text) && still() && sound() ? composer.Type(session, text, () => still() && sound(), () => enter() && sound()) : null,
        });

    internal bool? ProbeFits(string session, string text) => composer.Fits(session, text);

    T Claimed<T>(string session, T busy, Func<Func<bool>, T> keys)
    {
        var claim = Guid.NewGuid();
        if (!gate.TryClaim(session, claim)) { return busy; }
        if (!gate.TryTypeNow()) { gate.Release(session, claim); return busy; }
        // #5979: doubt that arises after TryTypeNow (this journal, or the shared gate's latch) fences paste and Enter for every
        // caller, and a failed expiry or ring flush here latches the shared gate before it is released. #5984: checked last, after
        // the lane's own fence (which can latch it), immediately before the key.
        bool Sound() => !journal.Uncertain && !gate.Uncertain && !InboxOwns(session);
        try { return keys(Sound); }
        finally { if (journal.Uncertain) { gate.MarkJournalUncertain(); } gate.DoneTyping(); gate.Release(session, claim); }
    }

    string RingHeld(DoorbellTarget target, long position, Func<IReadOnlySet<Guid>>? manual, Func<bool>? still, Func<IReadOnlySet<Guid>>? served, Func<bool> enter, bool reconcile,
        Func<MailboxEntry, bool>? readable)
    {
        string id; string? text;
        lock (store.SessionLock(target.Session))
        {
            var rings = journal.Rings(target.Session);
            if (journal.RingsDamaged || rings.Any(r => r.Pending)) { return "doorbell-parked"; }
            if ((manual ?? served) is { } pages) { store.Expire(target.Session, pages, out var deferred); if (deferred) { return "expiry-deferred"; } }
            var unread = journal.Mailbox(target.Session).Where(e => e.State == "mailboxed").ToArray();
            if (unread.Length == 0) { return "nothing-unread"; }
            // #6813: n and the seq range name only what the following read would show; held mail alone rings nothing.
            if ((unread = Readable(unread, readable)).Length == 0) { return "nothing-readable"; }
            if (manual is null && !reconcile && Waiting(target.Session, rings, out _, readable)) { return "doorbell-waiting"; }
            if (NextTag(rings) is not { } tag) { log("doorbell refused: reason=doorbell-tags-exhausted"); return "doorbell-tags-exhausted"; }
            var pointer = new DoorbellPointer(tag, Math.Min(unread.Length, 999), unread.Min(e => e.M), unread.Max(e => e.M), target.Session);
            if ((text = Doorbell.Format(pointer)) is null) { log("doorbell refused: reason=format"); return "doorbell-refused"; }
            var compact = false;
            // #6669 slice 2: too wide for the full form, a lone session (no other bound session's process in its chain) gets the compact one.
            if (!composer.CanType(target.Session, text) && composer.Fits(target.Session, text) == false && Compactable(target)
                && Doorbell.Format(pointer, compact: true) is { } small && composer.Fits(target.Session, small) == true)
            { (text, compact) = (small, true); }
            if (!composer.CanType(target.Session, text))
            {
                // #6412: a pointer wider than the composer's one row is named and logged (once per pointer), not a silent not-current.
                if (compact || composer.Fits(target.Session, text) != false) { return "not-current"; }
                if (!(narrow.TryGetValue(target.Session, out var logged) && logged == text)) { narrow[target.Session] = text; log($"doorbell refused: reason=width length={text.Length}"); }
                // #6669 slice 1: kept, so the sender, inbox show and expiry can say this mail was accepted but never rung.
                journal.Unrung(target.Session, pointer.First, pointer.Last);
                return "doorbell-width";
            }
            if (still?.Invoke() == false) { return "not-current"; }
            id = journal.Ring(target.Session, new(Guid.NewGuid().ToString("D"), tag, pointer.N, pointer.First, pointer.Last,
                position, target.Pid, target.StartedAt, default)).Id;
            if (compact) { compacted[id] = 0; }
            if (readerVersion?.Invoke(target) is { } version) { recorded[target.Session] = (target, version); }
            narrow.TryRemove(target.Session, out _);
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

    // A Submitted ring whose keys are done and whose proof window is still open: the pump reads its transcript on a session change.
    internal bool AwaitingSighting(string session)
    {
        lock (store.SessionLock(session))
        {
            return journal.Rings(session).FirstOrDefault(r => r.Pending) is { } ring && submitted.ContainsKey(ring.Id) &&
                lastKey.TryGetValue(ring.Id, out var key) && key != DateTimeOffset.MaxValue && time.GetUtcNow() - key < SubmitProof;
        }
    }

    // A consumed user message: it settles at most one ring and changes no message state.
    internal bool Sighted(DoorbellTarget target, string consumed, long position)
    {
        lock (store.SessionLock(target.Session))
        {
            var now = time.GetUtcNow();
            var ring = journal.Rings(target.Session).Where(r =>
                (r.Pending || r.State == "ring-retired" && r.Reason != "not-typed" && now - r.Closed!.Value < LateSighting) && r.Pid == target.Pid &&
                SessionProcess.SameStart(r.StartedAt, target.StartedAt) && position > r.Position && Words(target.Session, r).Contains(consumed))
                .OrderByDescending(r => r.Pending).FirstOrDefault(); // a reused tag (NextTag) settles the live ring, not a stale retired one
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
            if (ring.Pid != target.Pid || !SessionProcess.SameStart(ring.StartedAt, target.StartedAt)) { return "doorbell-parked"; }
            if (lane.Ended == true) { journal.CloseRing(target.Session, ring, "ring-retired", "target-ended"); return "target-ended"; }
            // The 120 s window counts from the later of the ring record and its last key, covering a delayed transcript append.
            var since = new[] { lane.Since, ring.At, lastKey.GetValueOrDefault(ring.Id) }.Max();
            if (lane is { Ended: false, Idle: true, ComposerEmpty: true, Unconsumed: true } && time.GetUtcNow() - since >= ClearWindow)
            { journal.CloseRing(target.Session, ring, "ring-retired", "lane-clear"); return "lane-clear"; }
            // Owner P0 (Dec 12, Dec 14): a ring parked at an idle prompt is bounded, so the mailbox wakes its session again. Past
            // ParkBound from its record or last key it retires, recorded as lane-clear so an older host still replays it; the doorbell
            // then rings afresh. A repeated pointer is harmless; a stranded mailbox is not. A box that cannot be read (composer-unknown)
            // retires too: retiring presses no key, and the next ring still needs a positively empty box. Positive unconsumed evidence
            // in an empty box gets one clear window past the bound, so a window restarted just before it may finish, but repeated restarts never hold
            // the ring past bound + 120 s.
            if (lane is { Ended: false, Idle: true } && lane.ComposerEmpty != false && Spent(ring) is { } from &&
                time.GetUtcNow() - from >= ParkBound + (lane is { ComposerEmpty: true, Unconsumed: true } ? ClearWindow : TimeSpan.Zero))
            { journal.CloseRing(target.Session, ring, "ring-retired", "lane-clear"); return "park-timeout"; }
            // Owner P0 (Dec 14, CI idle 44 min behind "doorbell parked"): a ring whose Enter went (typed, or a recovery Enter) but whose
            // words still sit in the box of an idle session never settles, and the park bound skips a box holding words. Past that bound from
            // its last key the composer is asked to enter its own words again (ReenterOwn: they went whole with an Enter and a fresh exact
            // read still shows them), at most MaxReenter attempts per ring, so a person's words, a recall or a partial line get no key.
            // A repeated pointer is harmless.
            // Chief S54 (Dec 15, Eng idle 5 h behind "doorbell parked" across three host updates): a ring recovered after a restart has no
            // key in this process, so nothing in memory proves its words were entered. Its bound counts from its record, and the composer
            // takes the journal's incarnation (checked above) in place of that evidence, still on a fresh exact one-row read of its words.
            var recovered = !lastKey.ContainsKey(ring.Id);
            var reenter = lane is { Ended: false, Idle: true, ComposerEmpty: false } && !unsure.ContainsKey(ring.Id) && !unowned.ContainsKey(ring.Id)
                && (recovered && tried.TryGetValue(ring.Id, out var refused) ? refused : Spent(ring)) is { } spent && time.GetUtcNow() - spent >= ParkBound
                && reentered.GetValueOrDefault(ring.Id) < MaxReenter;
            // Spent and fenced before the call: a landed Enter is not pressed again except as above; only a refusal (no key) returns it.
            // #5968: under the same session claim and typing slot as any typed reply; busy keeps it parked for a later check.
            var pressed = false;
            if (lane is { Ended: false, Idle: true } && (reenter || unsure.ContainsKey(ring.Id)) && !unowned.ContainsKey(ring.Id) && !InboxOwns(target.Session))
            {
                var claim = Guid.NewGuid();
                if (!gate.TryClaim(target.Session, claim)) { return "doorbell-parked"; }
                if (!gate.TryTypeNow()) { gate.Release(target.Session, claim); return "doorbell-parked"; }
                try
                {
                    if (reenter ? reentered.AddOrUpdate(ring.Id, 1, (_, n) => n + 1) > 0 : unsure.TryRemove(ring.Id, out _))
                    {
                        var (prior, keyed) = (lastKey.GetValueOrDefault(ring.Id), (bool?)null); lastKey[ring.Id] = DateTimeOffset.MaxValue;
                        Func<bool> fence = () => enter?.Invoke() != false && !journal.Uncertain && !gate.Uncertain && !InboxOwns(target.Session);
                        var words = Text(target.Session, ring, compact: compacted.ContainsKey(ring.Id))!;
                        try { if ((keyed = reenter ? composer.ReenterOwn(target.Session, words, fence, recovered ? (ring.Pid, ring.StartedAt) : null) : composer.SubmitOwnPrefix(target.Session, words, fence)) == true) { submitted[ring.Id] = 0; } }
                        // Only a sure refusal (false) returns it; a landed or unknown (null, or a throw) Enter stays spent. A refused re-entry
                        // still counts against its bound; a recovered ring stays keyless, its tries spaced by the bound from the refusal.
                        finally
                        {
                            pressed = keyed != false;
                            if (keyed != false) { lastKey[ring.Id] = time.GetUtcNow(); }
                            else if (reenter && recovered) { lastKey.TryRemove(ring.Id, out _); tried[ring.Id] = time.GetUtcNow(); }
                            else if (reenter) { lastKey[ring.Id] = prior; }
                            else { (lastKey[ring.Id], unsure[ring.Id]) = (prior, 0); }
                        }
                    }
                }
                finally { gate.DoneTyping(); gate.Release(target.Session, claim); }
            }
            // Chief S54 P0 (Dec 16, leads idle for hours behind "submit deferred reason=composerNotEmpty idle=true"): a ring cut short in
            // the paste is unsure with no owned words, so the recovery Enter refuses forever; a ring past its re-entries keeps its words too.
            // Either held the box, and so the lane, for good: the bound needs an empty box. Past the bound, with no key this check, its own
            // words (a start of them on one exact row of this incarnation's idle box) are cleared with no Enter, at most MaxClear times;
            // read empty, it retires as lane-clear and the mailbox rings afresh. Other words in the box get no key.
            if (!pressed && lane is { Ended: false, Idle: true, ComposerEmpty: false } && !InboxOwns(target.Session) && Spent(ring) is { } held
                && time.GetUtcNow() - held >= ParkBound && cleared.GetValueOrDefault(ring.Id) < MaxClear)
            {
                var claim = Guid.NewGuid();
                if (!gate.TryClaim(target.Session, claim)) { return "doorbell-parked"; }
                if (!gate.TryTypeNow()) { gate.Release(target.Session, claim); return "doorbell-parked"; }
                bool? wiped = false; var had = lastKey.TryGetValue(ring.Id, out var before);
                try
                {
                    Func<bool> fence = () => enter?.Invoke() != false && !journal.Uncertain && !gate.Uncertain && !InboxOwns(target.Session);
                    foreach (var words in Words(target.Session, ring))
                    {
                        lastKey[ring.Id] = DateTimeOffset.MaxValue;
                        try { wiped = composer.ClearOwn(target.Session, words, fence, (ring.Pid, ring.StartedAt)); }
                        catch (Exception) { wiped = null; }
                        if (wiped != false) { break; }
                    }
                }
                finally
                {
                    // A refusal (no key) leaves its bound as it was; any key spends a try and restarts the bound.
                    if (wiped != false) { cleared.AddOrUpdate(ring.Id, 1, (_, n) => n + 1); lastKey[ring.Id] = time.GetUtcNow(); }
                    else if (had) { lastKey[ring.Id] = before; }
                    else { lastKey.TryRemove(ring.Id, out _); }
                    gate.DoneTyping(); gate.Release(target.Session, claim);
                }
                if (wiped == true) { journal.CloseRing(target.Session, ring, "ring-retired", "lane-clear"); log("doorbell cleared: reason=own-words-left"); return "park-cleared"; }
            }
            return "doorbell-parked";
        }
    }

    static string? Text(string session, DoorbellRing r, bool full = false, bool compact = false) =>
        Doorbell.Format(new(r.Tag, r.N, r.First, r.Last, session), full, compact);

    // Every form a ring may have been typed in: short, full (an earlier host), compact (#6669; settled by its own sighting only).
    static string[] Words(string session, DoorbellRing r) =>
        new[] { Text(session, r), Text(session, r, full: true), Text(session, r, compact: true) }.OfType<string>().ToArray();

    // The bound on a parked ring (Chief S54, Dec 14: it was 3, 10, then 30 minutes, and an idle lead sat 38 minutes behind it). Flat,
    // and longer than lane-clear's 120 s window, so unknown evidence never retires a ring inside it (#5968, #6191); a ring still being
    // worked keeps the session busy.
    internal const int MaxReenter = 2, MaxClear = 2;
    internal static readonly TimeSpan ParkBound = TimeSpan.FromSeconds(150);

    // When a ring's park began: its record or last key, whichever is later; null while its keys are in flight.
    DateTimeOffset? Spent(DoorbellRing ring) =>
        lastKey.GetValueOrDefault(ring.Id) is var last && last == DateTimeOffset.MaxValue ? null : last > ring.At ? last : ring.At;

    // Chief S54: a pending ring whose session has no known binding (binding-unknown) is not held past ParkBound. It retires with no
    // key, as lane-clear, so the mailbox rings the session's next binding afresh.
    internal string Unbound(DoorbellTarget rung)
    {
        lock (store.SessionLock(rung.Session))
        {
            if (journal.RingsDamaged || journal.Uncertain) { return "doorbell-parked"; }
            if (journal.Rings(rung.Session).FirstOrDefault(r => r.Pending) is not { } ring) { return "clear"; }
            if (ring.Pid != rung.Pid || !SessionProcess.SameStart(ring.StartedAt, rung.StartedAt) || Spent(ring) is not { } from || time.GetUtcNow() - from < ParkBound) { return "doorbell-parked"; }
            journal.CloseRing(rung.Session, ring, "ring-retired", "lane-clear");
            return "park-timeout";
        }
    }

    static MailboxEntry[] Readable(MailboxEntry[] unread, Func<MailboxEntry, bool>? readable) =>
        readable is null ? unread : unread.Where(readable).ToArray();

    // #6413: only unchanged unread state waits. Neither fresh mail nor a recovered settled hint inherits an old delay.
    // #6813: held mail is not unread state here, so a held message newer than the ring does not re-ring early.
    bool Waiting(string session, DoorbellRing[] rings, out DateTimeOffset due, Func<MailboxEntry, bool>? readable)
    {
        due = default;
        return rings.LastOrDefault() is { State: "ring-settled" } last && lastKey.ContainsKey(last.Id) &&
            Readable(journal.Mailbox(session).Where(e => e.State == "mailboxed").ToArray(), readable) is { Length: > 0 } unread &&
            unread.All(e => e.M <= last.Last) && !Answered(session, last) && time.GetUtcNow() < (due = Due(session, rings, last));
    }

    // #5979 F4: when the pump must look again though no event will say so: a Submitted ring's proof window closing (it parks
    // unless sighted), a parked ring's bound closing, or unread mail's re-ring falling due. Null when no such time is owed.
    internal DateTimeOffset? WakeAt(string session, bool reconcile = false, Func<MailboxEntry, bool>? readable = null)
    {
        lock (store.SessionLock(session))
        {
            var rings = journal.Rings(session);
            if (rings.FirstOrDefault(r => r.Pending) is { } ring)
            {
                var now = time.GetUtcNow();
                DateTimeOffset? proof = submitted.ContainsKey(ring.Id) && lastKey.GetValueOrDefault(ring.Id) is var key && key != DateTimeOffset.MaxValue &&
                    key + SubmitProof > now ? key + SubmitProof : null;
                // Chief S54: and the park bound's close (then its one clear window past it), so a quiet idle session is looked at in time.
                DateTimeOffset? bound = Spent(ring) is { } from ? new[] { from + ParkBound, from + ParkBound + ClearWindow }.Where(t => t > now).Cast<DateTimeOffset?>().FirstOrDefault() : null;
                return new[] { proof, bound }.Min();
            }
            return !reconcile && Waiting(session, rings, out var due, readable) ? due : null;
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

    // Next value mod 100 not held by a ring retired unsighted in the last 24 hours, so a late sighting stays unambiguous. Chief S54: at
    // the flat park bound an unsighted ring may retire every 150 s, so with all 100 held the tag whose latest such retirement is oldest
    // (hours stale) is reused rather than leaving the mailbox unrung; a sighting then settles the pending ring first.
    int? NextTag(DoorbellRing[] rings)
    {
        var now = time.GetUtcNow();
        var held = rings.Where(r => r.State == "ring-retired" && r.Reason != "not-typed" && now - r.Closed!.Value < LateSighting).Select(r => r.Tag).ToHashSet();
        var start = rings.Length == 0 ? 0 : rings[^1].Tag + 1;
        return Enumerable.Range(start, 100).Select(t => t % 100).Cast<int?>().FirstOrDefault(t => !held.Contains(t!.Value)) ??
            rings.Where(r => r.State == "ring-retired" && r.Reason != "not-typed" && now - r.Closed!.Value < LateSighting)
                .GroupBy(r => r.Tag).OrderBy(g => g.Max(r => r.Closed!.Value)).Select(g => (int?)g.Key).FirstOrDefault();
    }
}
