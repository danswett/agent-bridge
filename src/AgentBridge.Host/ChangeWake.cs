using AgentBridge.Host.Core;

namespace AgentBridge.Host;

// #7705 (B9): how a host service loop waits between passes once it no longer polls. It wakes for a session change, the nearest
// deadline its last pass found, or Bound for inputs that raise no change (a settings switch, the inbox, a discovery hold clearing).
// Floor, the old poll, stays the least time between passes: a burst of changes is read once per Floor, and nothing is seen later
// than the fixed poll saw it.
internal sealed class ChangeWake : IDisposable
{
    readonly ISessionSource source;
    readonly TimeProvider time;
    readonly TimeSpan floor, bound;
    TaskCompletionSource changed = New();
    long began;

    public ChangeWake(ISessionSource source, TimeProvider time, TimeSpan floor, TimeSpan bound)
    {
        (this.source, this.time, this.floor, this.bound) = (source, time, floor, bound);
        began = time.GetTimestamp();
        source.Changed += Nudge;
    }

    static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    void Nudge(object? sender, SessionChange change) => Volatile.Read(ref changed).TrySetResult();

    // Called before a pass reads the sessions, so a change during the pass wakes the wait after it.
    public void Begin()
    {
        began = time.GetTimestamp();
        Volatile.Write(ref changed, New());
    }

    // Due is how long until the last pass has something to do (zero: try again after Floor; null: nothing). False once stopped.
    public async Task<bool> WaitAsync(TimeSpan? due, CancellationToken ct)
    {
        var wait = due is { } d && d < bound ? d : bound;
        var signal = Volatile.Read(ref changed).Task;
        if (wait > floor && !signal.IsCompleted)
        {
            using var cut = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(signal, Task.Delay(wait, time, cut.Token)).ConfigureAwait(false);
            await cut.CancelAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested) { return false; }
        }
        var rest = floor - time.GetElapsedTime(began);
        if (rest <= TimeSpan.Zero) { return !ct.IsCancellationRequested; }
        try { await Task.Delay(rest, time, ct).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
    }

    public void Dispose() => source.Changed -= Nudge;
}