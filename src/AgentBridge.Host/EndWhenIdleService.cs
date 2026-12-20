using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #5650, the parity slice (docs/design/native-launcher.md 4.6): the host itself ends a session an agent launched with
// --end-when-idle, as fleet tooling's HA -EndWhenIdle watcher did from outside, so no shell has to outlive the launch.
// A session ends at its first quiet idle after observed work, held for Grace with no turn in between: no question, no attention,
// no background agent or shell (an agent whose end notice is still owed counts, #7072) and no deferred delivery.
// eligible: the retained launch record says end-when-idle AND that request's own fleet launch provenance binds the session's current process, so a
// resumed session (another process) never qualifies. veto: fleet end's own placement rules (approved workspace, exclusions, no
// uncommitted or unpushed work). The switch, quiet, the turn evidence, eligible and veto are judged again at dispatch, after StopService has taken its turn and
// before any key or termination; StopService's agent gates (personConfirmation off) then recheck the session and its process.
// Audited under the host's own principal. Not yet here: the expects-reply marker and the reaper effect adapter (#4887).
// idleReviewer: a session whose current process an agent launched with displayRole reviewer (never a resume or a lead) ends the same way, held
// ReviewerGrace instead, so one-off readers stop piling up without --end-when-idle and a reader paired with another keeps its pause.
// A reviewer launched with endWhenIdle stated false is no idle reviewer and is never ended this way (Chief S55, Dec 19).
// Both ends run unless the person states agents.endWhenIdle.enabled false (AgentPolicy.IdleEndOn): no owner press is needed (Chief S53
// ruling, Dec 13, for reviewers; Chief S54, Dec 16, for --end-when-idle, whose opt-in left off kept headless sessions alive unsaid).
// #6783 (Chief S54 ruling, Dec 15): a reviewer whose last turn ended on an agent error (Error attention: a provider decline, a model
// failure) never finishes alone and nobody answers it, so idle with that error it counts as quiet on the reviewer path only, held
// ReviewerGrace whatever else it was launched with. A sign-in wait, a session not responding, and any session that is not a reviewer stay
// unended. It is ended as a quiet reviewer is (StopService's ordinary audited end: its CLI is idle at its prompt, so /exit is typed), not
// by the recovery end, which is for a hung tree.
internal sealed class EndWhenIdleService(ISessionSource source, Func<string, bool> eligible, Func<Session, string?> veto, Func<bool> enabled,
    Func<StopRequest, Func<int, DateTimeOffset, bool>, Task<StopResult>> stop, AgentAuditLog? audit, TimeProvider time, Action<string> log,
    Func<string, bool>? idleReviewer = null, Func<bool>? reviewersOn = null)
{
    public const string Principal = "host:end-when-idle";
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ReviewerGrace = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);
    // #7705 (B9): with no grace running the loop waits for a session change; Bound catches what raises none (the switch, a launch
    // binding its process, a discovery hold clearing). Poll stays the floor between passes, so a change is seen no later than before.
    public static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);

    sealed class Watch
    {
        public bool Worked;
        public long? QuietFrom;
        // Asked once per quiet spell; a refusal (person-required) waits for the session to work again.
        public bool Asked;
        // What the last poll saw of the session's turns: a whole turn between two polls still starts the grace again.
        public (int? Turns, DateTimeOffset Since) Seen;
        // #7512: the hold last logged for this idle session; each is said once until the session works again.
        public string? Said;
    }

    readonly Dictionary<string, Watch> watched = new(StringComparer.OrdinalIgnoreCase);
    // #7512: a held discovery ends nothing (the gates refuse while it lasts); said once per hold, on every pass, sessions or none.
    bool heldSaid;
    // Chief S54 (Dec 16): an end that never runs is said once per off spell, so a session left running is never a silent mystery.
    bool offSaid;

    // #7705: what the last pass left to wake for: the nearest grace still running, or an end it just tried (read again after Poll).
    TimeSpan? due;
    bool tried;
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task RunAsync(CancellationToken ct)
    {
        void Nudge(object? sender, SessionChange change) => Volatile.Read(ref changed).TrySetResult();
        source.Changed += Nudge;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var began = time.GetTimestamp();
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref changed, signal);
                (due, tried) = (null, false);
                try { await PassAsync(); }
                catch (Exception e) when (e is not OperationCanceledException) { log($"end when idle: pass failed: {e.GetType().Name}"); tried = true; }
                var wait = tried ? Poll : due is { } d && d < Bound ? d : Bound;
                if (wait > Poll && !signal.Task.IsCompleted)
                {
                    using var cut = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    await Task.WhenAny(signal.Task, Task.Delay(wait, time, cut.Token));
                    await cut.CancelAsync();
                    if (ct.IsCancellationRequested) { return; }
                }
                // Poll stays the floor between passes: a burst of changes is read once per Poll, never sooner.
                var rest = Poll - time.GetElapsedTime(began);
                if (rest > TimeSpan.Zero)
                {
                    try { await Task.Delay(rest, time, ct); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }
        finally { source.Changed -= Nudge; }
    }

    internal async Task PassAsync()
    {
        if (!enabled() && reviewersOn?.Invoke() != true)
        {
            if (!offSaid) { offSaid = true; log("end when idle: off (agents.endWhenIdle.enabled is false, or the agent settings are unreadable); no session is ended"); }
            watched.Clear(); return;
        }
        offSaid = false;
        if (source.Held is null) { heldSaid = false; }
        else if (!heldSaid) { heldSaid = true; log("end when idle: session discovery is held; no session is ended while it lasts"); }
        var now = time.GetTimestamp();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in source.Snapshot())
        {
            if (GraceOf(session.Id) is not { } grace) { continue; }
            seen.Add(session.Id);
            var turns = (session.Activity.TurnCount, session.StatusSince);
            if (!watched.TryGetValue(session.Id, out var watch))
            {
                watched[session.Id] = watch = new() { Seen = turns };
                log($"end when idle: {Short(session.Id)} watched (grace {grace.TotalSeconds:0} s)");
            }
            var moved = turns != watch.Seen;
            watch.Seen = turns;
            // A turn shorter than a poll is still work: a launched session's first finished turn counts.
            if (session.Status == SessionStatus.Working || (session.Activity.TurnCount ?? 0) > 0) { watch.Worked = true; }
            if (session.Status == SessionStatus.Working || moved) { watch.Said = null; }
            if (watch.Worked && session.Status is SessionStatus.Idle or SessionStatus.Waiting && Hold(session) is { } hold && hold != watch.Said)
            { log($"end when idle: {Short(session.Id)} held ({hold})"); watch.Said = hold; }
            if (moved || !Quiet(session)) { watch.QuietFrom = null; watch.Asked = false; }
            if (!Quiet(session) || !watch.Worked || watch.Asked) { continue; }
            watch.QuietFrom ??= now;
            var left = HeldFor(session, grace) - time.GetElapsedTime(watch.QuietFrom.Value, now);
            if (left > TimeSpan.Zero) { due = due is { } d && d < left ? d : left; continue; }
            watch.Asked = true;
            if (veto(session) is { } kept) { log($"end when idle: {Short(session.Id)} kept ({kept})"); continue; }
            await EndAsync(session.Id, watch, Errored(session));
            tried = true;
        }
        foreach (var gone in watched.Keys.Where(id => !seen.Contains(id)).ToList()) { watched.Remove(gone); }
    }

    TimeSpan? GraceOf(string session) => enabled() && eligible(session) ? Grace
        : (reviewersOn ?? enabled)() && idleReviewer?.Invoke(session) == true ? ReviewerGrace : null;

    bool Quiet(Session s) => s.Status == SessionStatus.Idle && Hold(s) is null;

    // An errored reviewer's attention is no hold (#6783): it is ended after the reviewer grace.
    string? Hold(Session s) => s.Question is not null ? "question" : s.Attention is not null && !(Errored(s) && Reviewer(s.Id)) ? "attention"
        : s.Activity.Background is not null ? "background work" : s.QueueDeferral is not null ? "deferred delivery" : null;

    // The --end-when-idle gate (#5650): the session's latest launched record says end-when-idle and that very fleet launch bound its
    // current process, so a resume (another process) never qualifies. #7512: nothing else would show why such a session is never
    // ended, so a record that binds no live launch of this process is said once per session until it binds (bounded: the memory is
    // dropped past MaxSaid sessions), and a provenance refusal (say, an unfinished launch with no process binding) once per reason per host run.
    // A held discovery is said by the pass itself.
    internal const int MaxSaid = 1024;
    internal static Func<string, bool> Eligible(Func<string, string?> record, Func<Guid, string, bool> launchedBy, Func<bool> held, Action<string> log)
    {
        var said = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var refusals = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        return session =>
        {
            if (held()) { return false; }
            try
            {
                if (record(session) is not { } id) { return false; }
                if (AgentPipeLaunch.LaunchIdOfRecord(id) is { } request && launchedBy(request, session)) { said.TryRemove(session, out _); return true; }
            }
            catch (InvalidOperationException e)
            {
                if (refusals.Count < 16 && refusals.TryAdd(e.Message, 0))
                { log($"end when idle: launch provenance {e.Message}; no session it refuses is ended for --end-when-idle (said once per reason)"); }
                return false;
            }
            if (said.Count >= MaxSaid) { said.Clear(); }
            if (said.TryAdd(session, 0)) { log($"end when idle: {Short(session)} not ended for --end-when-idle: its launch record does not bind its current process"); }
            return false;
        };
    }
    static bool Errored(Session s) => s.Attention?.Kind == AttentionKind.Error;

    bool Reviewer(string session) => (reviewersOn ?? enabled)() && idleReviewer?.Invoke(session) == true;

    // An errored reviewer is held the reviewer's grace even when it was also launched --end-when-idle.
    static TimeSpan HeldFor(Session s, TimeSpan grace) => Errored(s) ? ReviewerGrace : grace;

    async Task EndAsync(string session, Watch watch, bool errored)
    {
        var request = Guid.NewGuid().ToString("D");
        AgentAuditEntry Entry(string outcome, string reason) => new("local", request, Principal, [], Ops.SessionStop, session, outcome, reason);
        var (attempted, early) = (false, false);
        // Written before anything is typed or terminated: an end the audit cannot record does not happen.
        // StopService asks at each effect (before typing, inside the injection fence, before termination). The same turn evidence that
        // earned the grace: a turn that ran while StopService waited for its slot ends nothing. The attempt is recorded once and stays
        // recorded, so its outcome is written even when a later check refuses.
        bool Dispatch(int pid, DateTimeOffset at)
        {
            if (source.GetForStop(session) is not { } current || !Quiet(current)
                || (current.Activity.TurnCount, current.StatusSince) != watch.Seen || GraceOf(session) is not { } grace || veto(current) is not null) { return false; }
            // Which grace applies can change while StopService waits (a launch record ages out): the one it has now must have passed.
            if (watch.QuietFrom is not { } from || time.GetElapsedTime(from) < HeldFor(current, grace)) { early = true; return false; }
            return attempted || (attempted = audit?.Append(Entry("attempted", "")) != false);
        }
        StopResult result;
        try { result = await stop(new StopRequest { Id = session, Request = request }, Dispatch); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log($"end when idle: {Short(session)} not ended: {e.GetType().Name}");
            return;
        }
        var outcome = result.Outcome switch { StopOutcome.Ended => "ended", StopOutcome.Failed => "unconfirmed", _ => "refused" };
        if (attempted) { audit?.Append(Entry(outcome, result.Reason ?? "")); }
        // Busy (another end or typing under way) is tried again at the next quiet spell; any other refusal waits for new work.
        if (result.Outcome == StopOutcome.Busy) { watch.Asked = false; watch.QuietFrom = null; }
        else if (early) { watch.Asked = false; }
        log($"end when idle: {Short(session)} {outcome}{(errored ? " (agent error)" : "")}{(result.Reason is { } why ? $" ({why})" : "")}");
    }

    static string Short(string id) => id.Length > 8 ? id[..8] : id;
}
