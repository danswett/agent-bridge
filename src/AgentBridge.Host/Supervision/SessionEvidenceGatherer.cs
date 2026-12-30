using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace AgentBridge.Host.Supervision;

internal delegate Task<SessionHealthObservation?> SessionEvidenceRead(SessionHealthIdentity identity,
    CancellationToken cancel);

internal sealed record SessionEvidenceSnapshot(long Tick, DateTimeOffset At,
    ImmutableDictionary<SessionHealthIdentity, SessionHealthState> Sessions, int PendingReads);

// Evidence only: one shared bounded tick reads every listed session and publishes an immutable
// snapshot. It never probes, notifies, stops, plans or acts, and it never stacks a read on one
// still running from an earlier tick.
internal sealed class SessionEvidenceGatherer
{
    readonly Func<IReadOnlyCollection<SessionHealthIdentity>> sessions;
    readonly SessionEvidenceRead read;
    readonly TimeSpan budget;
    readonly TimeProvider clock;
    readonly ConcurrentDictionary<SessionHealthIdentity, byte> pending = new();
    SessionEvidenceSnapshot current;
    int ticking;

    public SessionEvidenceGatherer(Func<IReadOnlyCollection<SessionHealthIdentity>> sessions,
        SessionEvidenceRead read, TimeSpan budget, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(budget, TimeSpan.Zero);
        (this.sessions, this.read, this.budget, this.clock) = (sessions, read, budget, clock);
        current = new(0, clock.GetUtcNow(), ImmutableDictionary<SessionHealthIdentity, SessionHealthState>.Empty, 0);
    }

    public SessionEvidenceSnapshot Current => Volatile.Read(ref current);

    public int PendingReads => pending.Count;

    public async Task<SessionEvidenceSnapshot> TickAsync(CancellationToken cancel)
    {
        if (Interlocked.Exchange(ref ticking, 1) != 0)
            throw new InvalidOperationException("An evidence tick is already running.");
        CancellationTokenSource? timing = null;
        var published = false;
        try
        {
            cancel.ThrowIfCancellationRequested();
            // The caller link only ends the deadline timer; no read callback runs on the caller's thread.
            timing = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var previous = Current;
            var discovered = sessions()?.ToArray()
                ?? throw new InvalidDataException("Session discovery is unavailable.");
            if (discovered.Any(id => id is null))
                throw new InvalidDataException("Session discovery contains an unknown identity.");
            var targets = discovered.Distinct().ToArray();
            var started = clock.GetTimestamp();
            var deadline = Task.Delay(budget, clock, timing.Token);
            var observed = await Task.WhenAll(targets.Select(id => Gather(id, deadline, started)));
            cancel.ThrowIfCancellationRequested();
            var states = ImmutableDictionary.CreateBuilder<SessionHealthIdentity, SessionHealthState>();
            for (var i = 0; i < targets.Length; i++)
            {
                // The prior state always feeds its terminal and revision guards; only its age cannot cross a gap.
                var prior = previous.Sessions.GetValueOrDefault(targets[i]);
                // After the clock stepped back, the gap restarts the clock baseline; revision and Ended guards stay,
                // and the last verified observation keeps refusing older ones unless it is now in the future.
                var now = clock.GetUtcNow();
                if (prior is { Evidence: not SessionHealthEvidence.Current } && prior.EvaluatedAt > now)
                    prior = prior with
                    {
                        EvaluatedAt = now,
                        EnteredAt = null,
                        LastVerifiedAt = prior.LastVerifiedAt > now ? null : prior.LastVerifiedAt,
                    };
                var state = SessionHealthState.Reduce(targets[i], prior, observed[i], clock);
                states[targets[i]] = prior is { Evidence: not SessionHealthEvidence.Current }
                    && state.Evidence == SessionHealthEvidence.Current ? state with { EnteredAt = state.EvaluatedAt } : state;
            }
            var snapshot = new SessionEvidenceSnapshot(previous.Tick + 1, clock.GetUtcNow(),
                states.ToImmutable(), pending.Count);
            Volatile.Write(ref current, snapshot);
            published = true;
            return snapshot;
        }
        finally
        {
            if (!published) Invalidate();
            Volatile.Write(ref ticking, 0);
            if (timing is not null)
            {
                timing.Cancel();
                timing.Dispose();
            }
        }
    }

    // A gap in evidence: keep last-known kinds, but no state age may cross it.
    internal void Invalidate()
    {
        while (true)
        {
            var snapshot = Current;
            var unknown = snapshot with
            {
                Sessions = snapshot.Sessions.ToImmutableDictionary(pair => pair.Key,
                    pair => pair.Value with { Evidence = SessionHealthEvidence.Unknown })
            };
            if (ReferenceEquals(Interlocked.CompareExchange(ref current, unknown, snapshot), snapshot))
                return;
        }
    }

    Task<SessionHealthObservation?> Gather(SessionHealthIdentity target, Task deadline, long started)
    {
        if (!pending.TryAdd(target, 0))
            return Task.FromResult<SessionHealthObservation?>(null);
        var result = new TaskCompletionSource<SessionHealthObservation?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var decided = 0;
        // Each read has its own source: one shared source ran every read's callbacks serially, so a
        // blocking callback kept later reads from ever seeing cancellation, pending and never retried.
        // Whichever side wins the claim below owns the source afterwards.
        var source = new CancellationTokenSource();
        var token = source.Token;
        _ = deadline.ContinueWith(expired =>
        {
            if (Interlocked.Exchange(ref decided, 1) != 0) return;
            result.TrySetResult(null);
            // Overrun or caller cancellation: callbacks run off this thread, so none can hold the tick or caller.
            _ = source.CancelAsync().ContinueWith(t => { _ = t.Exception; source.Dispose(); },
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _ = Task.Run(() => read(target, token), CancellationToken.None).ContinueWith(t =>
        {
            _ = t.Exception;
            // One atomic winner; a read finishing at or past the shared monotonic budget is late, so Unknown.
            // Only a non-blocking TryRemove separates the claim from publication.
            var onTime = t.IsCompletedSuccessfully && clock.GetElapsedTime(started) < budget;
            var won = Interlocked.Exchange(ref decided, 1) == 0;
            pending.TryRemove(target, out _);
            if (!won) return;
            source.Dispose();
            result.TrySetResult(onTime ? t.Result : null);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return result.Task;
    }
}
