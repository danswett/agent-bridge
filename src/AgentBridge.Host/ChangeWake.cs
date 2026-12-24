using AgentBridge.Host.Core;

namespace AgentBridge.Host;

// #7705 (B9): how a host service loop waits between passes once it no longer polls.
internal sealed class ChangeWake : IDisposable
{
    readonly ISessionSource source;
    readonly TimeProvider time;
    readonly TimeSpan floor, bound;

    public ChangeWake(ISessionSource source, TimeProvider time, TimeSpan floor, TimeSpan bound)
    {
        (this.source, this.time, this.floor, this.bound) = (source, time, floor, bound);
        source.Changed += Nudge;
    }

    void Nudge(object? sender, SessionChange change) { }

    public void Begin() { }

    public async Task<bool> WaitAsync(TimeSpan? due, CancellationToken ct)
    {
        try { await Task.Delay(floor, time, ct).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
    }

    public void Dispose() => source.Changed -= Nudge;
}
