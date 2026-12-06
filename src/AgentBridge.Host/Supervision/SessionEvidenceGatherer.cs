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

    public async Task RunAsync(TimeSpan interval, CancellationToken cancel)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, budget);
        using var timer = new PeriodicTimer(interval, clock);
        while (await timer.WaitForNextTickAsync(cancel))
            await TickAsync(cancel);
    }

    public async Task<SessionEvidenceSnapshot> TickAsync(CancellationToken cancel)
    {
        if (Interlocked.Exchange(ref ticking, 1) != 0)
            throw new InvalidOperationException("An evidence tick is already running.");
        CancellationTokenSource? stop = null;
        try
        {
            stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var previous = Current;
            var targets = (sessions() ?? []).Where(id => id is not null).Distinct().ToArray();
            var started = clock.GetTimestamp();
            var deadline = Task.Delay(budget, clock, stop.Token);
            var observed = await Task.WhenAll(targets.Select(id => Gather(id, deadline, started, stop.Token)));
            cancel.ThrowIfCancellationRequested();
            var states = ImmutableDictionary.CreateBuilder<SessionHealthIdentity, SessionHealthState>();
            for (var i = 0; i < targets.Length; i++)
                states[targets[i]] = SessionHealthState.Reduce(targets[i],
                    previous.Sessions.GetValueOrDefault(targets[i]), observed[i], clock);
            var snapshot = new SessionEvidenceSnapshot(previous.Tick + 1, clock.GetUtcNow(),
                states.ToImmutable(), pending.Count);
            Volatile.Write(ref current, snapshot);
            return snapshot;
        }
        finally
        {
            Volatile.Write(ref ticking, 0);
            // Overrunning reads' cancel callbacks run off the tick; a slow or throwing one cannot hold it.
            if (stop is not null)
                _ = stop.CancelAsync().ContinueWith(t => { _ = t.Exception; stop.Dispose(); },
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    Task<SessionHealthObservation?> Gather(SessionHealthIdentity target, Task deadline, long started,
        CancellationToken token)
    {
        if (!pending.TryAdd(target, 0))
            return Task.FromResult<SessionHealthObservation?>(null);
        var result = new TaskCompletionSource<SessionHealthObservation?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var decided = 0;
        _ = deadline.ContinueWith(_ =>
        {
            if (Interlocked.Exchange(ref decided, 1) == 0) result.TrySetResult(null);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _ = Task.Run(() => read(target, token), CancellationToken.None).ContinueWith(t =>
        {
            _ = t.Exception;
            // One atomic winner; a read finishing at or past the shared monotonic budget is late, so Unknown.
            // Only a non-blocking TryRemove separates the claim from publication.
            var onTime = t.IsCompletedSuccessfully && clock.GetElapsedTime(started) < budget;
            var won = Interlocked.Exchange(ref decided, 1) == 0;
            pending.TryRemove(target, out _);
            if (won) result.TrySetResult(onTime ? t.Result : null);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return result.Task;
    }
}
