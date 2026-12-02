using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Watch;

public sealed record StaleSessionObservation(Session Session, SessionProcess? Process);
public sealed record StaleSessionNotice(string Request, string Session, string Lead, string State)
{
    public string Text => $"Session {Session} remains {State} after one native probe attempt; a successor is needed. It has not been ended.";
}
public sealed record SupervisorSessionState(string Session, string State, DateTimeOffset EnteredAt,
    long SecondsInState, bool Marked, string NextAction, string? ProbeOutcome, string? NoticeOutcome);
public sealed record StaleSessionIntent(string Episode, string Session, SessionProcess Process, string State,
    string Operation, string Reason, string? TargetSession = null, string? NoticeText = null);

// Called by the common supervisor scheduler, not a second timer. Adapters may only refresh native
// evidence and use the generic authorized notify-session boundary; no reply, answer or end adapter.
public sealed class StaleSessionPolicy
{
    readonly TimeSpan after;
    readonly TimeProvider time;
    readonly SemaphoreSlim cycle = new(1, 1);
    readonly Lock gate = new();
    readonly Dictionary<string, Episode> episodes = new(StringComparer.Ordinal);
    long dryRunPass;
    sealed class Episode(StaleSessionObservation observation, string state, DateTimeOffset at, long tick, TimeSpan age)
    {
        public StaleSessionObservation Observation = observation;
        public readonly string State = state, Request = Guid.NewGuid().ToString("D");
        public readonly DateTimeOffset EnteredAt = at;
        public readonly long Tick = tick;
        public readonly TimeSpan InitialAge = age;
        public bool Attempted, Marked;
        public long DryRunPass;
        public string? ProbeOutcome, NoticeOutcome;
    }

    public StaleSessionPolicy(TimeSpan after, TimeProvider? time = null)
    {
        if (after < TimeSpan.FromSeconds(1) || after > TimeSpan.FromDays(1)) { throw new ArgumentOutOfRangeException(nameof(after)); }
        this.after = after;
        this.time = time ?? TimeProvider.System;
    }

    public IReadOnlyList<SupervisorSessionState> Roster()
    {
        lock (gate)
        {
            return episodes.Select(p => new SupervisorSessionState(p.Key, p.Value.State, p.Value.EnteredAt,
                Math.Max(0, (long)Age(p.Value).TotalSeconds), p.Value.Marked,
                p.Value.Marked ? p.Value.NoticeOutcome is null ? "lead-notice"
                    : p.Value.NoticeOutcome is "delivered" or "queued" ? "none" : "blocked"
                    : Bad(p.Value.State) ? "probe" : "none",
                p.Value.ProbeOutcome, p.Value.NoticeOutcome)).ToArray();
        }
    }

    public IReadOnlyList<StaleSessionIntent> PlanDryRun(IReadOnlyList<StaleSessionObservation> snapshot)
    {
        lock (gate)
        {
            var candidates = Observe(snapshot).OrderBy(e => e.DryRunPass).Take(4).ToArray();
            var pass = ++dryRunPass;
            foreach (var e in candidates) { e.DryRunPass = pass; }
            return candidates.SelectMany(e => new StaleSessionIntent[]
            {
                new(e.Request, e.Observation.Session.Id, e.Observation.Process!, e.State, "stale-probe",
                    "dry-run: native probe unavailable"),
                new(e.Request, e.Observation.Session.Id, e.Observation.Process!, e.State, "stale-mark",
                    "dry-run: requires failed probe and same-process revalidation"),
                new(e.Request, e.Observation.Session.Id, e.Observation.Process!, e.State, "notify-session",
                    "dry-run: requires failed probe, authenticated lead and delivery authority",
                    NoticeText: "[dry-run; not sent; only after failed probe] "
                        + new StaleSessionNotice(e.Request, e.Observation.Session.Id, "", e.State).Text),
            }).ToArray();
        }
    }

    Episode[] Observe(IReadOnlyList<StaleSessionObservation> snapshot)
    {
        lock (gate)
        {
            var ids = snapshot.Select(o => o.Session.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in episodes.Keys.Where(id => !ids.Contains(id)).ToArray()) { episodes.Remove(id); }
            foreach (var observation in snapshot)
            {
                var id = observation.Session.Id;
                if (!episodes.TryGetValue(id, out var e) || !Same(e, observation))
                {
                    var now = time.GetUtcNow();
                    var state = State(observation.Session);
                    // NotResponding.Since is the LAST EVENT, not when the unresponsive state began.
                    var since = state == "unresponsive" ? now : state == "agent-error"
                        ? observation.Session.Attention!.Since : observation.Session.StatusSince;
                    if (since > now) { since = now; }
                    episodes[id] = new(observation, state, since, time.GetTimestamp(), now - since);
                }
                else { e.Observation = observation; }
            }
            return episodes.Values.Where(e => Bad(e.State) && (!e.Marked || e.NoticeOutcome is null)
                && e.Observation.Process is { Id: > 0, StartedAt: not null } && Age(e) >= after).ToArray();
        }
    }

    public async Task CycleAsync(IReadOnlyList<StaleSessionObservation> snapshot, bool held, Func<bool> discoveryHeld,
        Func<string, StaleSessionObservation?> current, Func<string, string?> ownerOf,
        Func<StaleSessionObservation, CancellationToken, Task> probe,
        Func<StaleSessionNotice, CancellationToken, Task<string>> notifySession, CancellationToken ct = default)
    {
        if (held || discoveryHeld() || !await cycle.WaitAsync(0, ct)) { return; }
        try
        {
            var candidates = Observe(snapshot).Take(4);
            foreach (var e in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (discoveryHeld() || current(e.Observation.Session.Id) is not { } before || !Same(e, before)
                    || before.Process is not { Id: > 0, StartedAt: not null }) { continue; }
                if (!e.Attempted)
                {
                    lock (gate) { e.Attempted = true; e.ProbeOutcome = "pending"; }
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), time);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                    var outcome = "unconfirmed";
                    try
                    {
                        var pending = Task.Run(() => probe(before, limit.Token), limit.Token);
                        _ = pending.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        await pending.WaitAsync(limit.Token);
                        outcome = "observed";
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { outcome = "timeout"; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException)
                    { outcome = "unavailable"; }
                    finally { lock (gate) { e.ProbeOutcome = outcome; } }
                }
                if (discoveryHeld() || current(e.Observation.Session.Id) is not { } latest || !Same(e, latest)) { continue; }
                lock (gate) { e.Marked = true; }
                // Resolve only the authenticated launch record, never a title, role label or message body.
                var lead = ownerOf(latest.Session.Id);
                if (lead is null) { lock (gate) { e.NoticeOutcome = "owner-unknown"; } continue; }
                if (discoveryHeld() || current(latest.Session.Id) is not { } final || !Same(e, final)) { continue; }
                lock (gate) { e.NoticeOutcome = "pending"; }
                using var noticeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), time);
                using var noticeLimit = CancellationTokenSource.CreateLinkedTokenSource(ct, noticeTimeout.Token);
                var answered = false;
                try
                {
                    var send = Task.Run(() => notifySession(new(e.Request, latest.Session.Id, lead, e.State), noticeLimit.Token), noticeLimit.Token);
                    _ = send.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    var result = await send.WaitAsync(noticeLimit.Token);
                    lock (gate)
                    {
                        e.NoticeOutcome = result is "delivered" or "queued" or "pending" or "refused" or "unavailable"
                        ? result : "unconfirmed";
                    }
                    answered = true;
                }
                catch (OperationCanceledException)
                {
                    lock (gate) { e.NoticeOutcome = "unconfirmed"; }
                    ct.ThrowIfCancellationRequested();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException)
                { lock (gate) { e.NoticeOutcome = "unconfirmed"; } }
                finally { if (!answered) { lock (gate) { e.NoticeOutcome = "unconfirmed"; } } }
            }
        }
        finally { cycle.Release(); }
    }

    static bool Bad(string state) => state is "unresponsive" or "agent-error";
    TimeSpan Age(Episode e) => e.InitialAge + time.GetElapsedTime(e.Tick);
    static string State(Session s) => s.Status == SessionStatus.Ending ? "ending"
        : s.Question is not null || s.WaitingOn is not null ? "waiting-on-question"
        : s.Attention?.Kind switch
        {
            AttentionKind.NotResponding => "unresponsive",
            AttentionKind.Error => "agent-error",
            AttentionKind.SignInNeeded => "waiting-on-sign-in",
            _ => s.Status.ToString().ToLowerInvariant(),
        };
    static bool Same(Episode e, StaleSessionObservation o) => e.Observation.Session.Id == o.Session.Id && e.Observation.Process == o.Process
        && e.State == State(o.Session) && (Bad(e.State)
            ? e.Observation.Session.Attention?.Since == o.Session.Attention?.Since
            : e.Observation.Session.StatusSince == o.Session.StatusSince);
}
