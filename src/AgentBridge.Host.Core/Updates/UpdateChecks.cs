namespace AgentBridge.Host.Core.Updates;

// R5 (#6579, docs/design/session-watch.md "R5"): the watch's own view of a pending update, with no Home Assistant in the way. A watch pass
// reads it; a read that finds the last check half an hour old starts IHostUpdates.CheckAsync off the pass, one at a time. A check that
// fails leaves the update unknown, which is never a notice. Disposing cancels the check in flight and starts no more.
public sealed class UpdateChecks(IHostUpdates updates, Action<string> log) : IDisposable
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(30);
    readonly CancellationTokenSource stop = new();
    readonly Lock gate = new();
    DateTimeOffset? started;
    Task? inFlight;
    UpdateRelease? pending;

    // The check in flight, or a finished task; it never throws.
    public Task Checking { get { lock (gate) { return inFlight ?? Task.CompletedTask; } } }

    public UpdateRelease? Read(DateTimeOffset now)
    {
        lock (gate)
        {
            if (!stop.IsCancellationRequested && inFlight is null && (started is not { } last || now - last >= Every))
            {
                started = now;
                inFlight = Task.Run(CheckAsync);
            }
            return pending;
        }
    }

    async Task CheckAsync()
    {
        UpdateRelease? found = null;
        try { found = await updates.CheckAsync(stop.Token).ConfigureAwait(false); }
        catch (Exception e) when (!stop.IsCancellationRequested) { log($"session watch: the update check failed ({e.GetType().Name})"); }
        catch (OperationCanceledException) { }
        finally { lock (gate) { pending = found; inFlight = null; } }
    }

    public void Dispose() => stop.Cancel();
}
