using AgentBridge.Host.Core;
using AgentBridge.Host.Lite;

namespace AgentBridge.Host;

// Read the scheduler, then update presentation; never nest delivery/source locks.
internal sealed class LaneBacklogMonitor(LaneComposition lane, ISessionSource source, Action<string> log) : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    Task? loop;

    public void Start()
    {
        if (loop is not null) { throw new InvalidOperationException("The backlog monitor is already running."); }
        loop = RunAsync();
    }

    internal async Task<Exception?> PollAsync(CancellationToken ct = default)
    {
        Exception? failure = null;
        foreach (var session in source.Snapshot())
        {
            ct.ThrowIfCancellationRequested();
            try { await source.SetDeliveryBacklogAsync(session.Id, lane.ObserveBacklog(session.Id), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failure ??= e;
                try { await source.SetDeliveryBacklogAsync(session.Id, null, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception clear) when (clear is not OutOfMemoryException)
                { failure = new AggregateException(e, clear); }
            }
        }
        return failure;
    }

    async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), lane.Time);
        var failed = false;
        void Failed(Exception e)
        {
            if (!failed) { log($"lane backlog observation failed ({e.GetType().Name}); retrying observations only"); }
            failed = true;
        }
        do
        {
            try
            {
                if (await PollAsync(stop.Token) is { } failure) { Failed(failure); }
                else { if (failed) { log("lane backlog observation recovered"); } failed = false; }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Failed(e);
            }
        } while (await timer.WaitForNextTickAsync(stop.Token));
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try { if (loop is not null) { await loop; } }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        stop.Dispose();
    }
}
