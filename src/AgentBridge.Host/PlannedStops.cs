using AgentBridge.Host.Delivery;
using AgentBridge.Local;

namespace AgentBridge.Host;

// A stop interrupts a restart even while the restart is waiting for delivery to finish.
sealed class PlannedStops(DeliveryGate gate, TimeSpan timeout, Action<string> log)
{
    readonly Lock state = new();
    CancellationTokenSource restart = new();
    bool stopping;

    // Called when a stop holds the delivery fence, or a restart commits (S6): the lane pump stops draining then, never before.
    public Action? StopHeld { get; set; }
    public Action? StopAborted { get; set; }

    // A hook that fails never refuses or delays the stop; the pump is also disposed when the host exits.
    void BeginPumpStop()
    {
        try { StopHeld?.Invoke(); }
        catch (Exception ex) { log($"the lane pump did not begin to stop: {ex.GetType().Name}"); }
    }

    void AbortPumpStop()
    {
        try { StopAborted?.Invoke(); }
        catch (Exception ex) { log($"the lane pump did not abort its stop: {ex.GetType().Name}"); }
    }

    // Why a stop was refused, for the app (HostStatus.StopRefused); the log line carries the same words. A hook that fails changes nothing.
    public Action<StopRefusal>? Refused { get; set; }

    void Refuse(StopRefusalKind kind)
    {
        var why = new StopRefusal(kind);
        log($"the host was not stopped: {why.Says()}");
        try { Refused?.Invoke(why); }
        catch (Exception ex) { log($"the stop's refusal could not be reported: {ex.GetType().Name}"); }
    }

    public CancellationToken RestartToken()
    {
        lock (state) { return stopping ? new CancellationToken(true) : restart.Token; }
    }

    public bool TryCommitRestart(CancellationToken interrupted, Action handover)
    {
        lock (state)
        {
            if (stopping || interrupted.IsCancellationRequested) { return false; }
            BeginPumpStop();
            try { handover(); }
            catch
            {
                AbortPumpStop();
                throw;
            }
            return true;
        }
    }

    public async Task<IDisposable?> PrepareStopAsync(TimeSpan? wait = null, CancellationToken cancellation = default)
    {
        CancellationTokenSource interrupt;
        bool underWay;
        lock (state)
        {
            underWay = stopping;
            stopping = true;
            interrupt = restart;
        }
        // Said outside the lock; this refusal used to be silent, in the log too.
        if (underWay) { Refuse(StopRefusalKind.StopUnderWay); return null; }
        try
        {
            // The restart is interrupted only once this stop holds the fence: a stop that is then
            // refused (a delivery outlasting the timeout) must leave a waiting restart to go on.
            // Meanwhile `stopping` keeps the restart from committing its handover, and a restart
            // already holding the fence gives it up when that commit is refused.
            var lease = await gate.PrepareStopAsync(wait ?? timeout, cancellation);
            if (lease is not null)
            {
                interrupt.Cancel();
                BeginPumpStop();
                return new StopLease(this, lease);
            }
            Refuse(gate.HasUncertainWorker ? StopRefusalKind.WorkerUncertain : StopRefusalKind.Delivery);
            Release();
            return null;
        }
        catch
        {
            Release();
            throw;
        }
    }

    void Release(bool abortPump = false)
    {
        lock (state)
        {
            // A refused stop never cancelled the token a waiting restart holds, so it stays.
            if (restart.IsCancellationRequested) { restart = new CancellationTokenSource(); }
            try { if (abortPump) { AbortPumpStop(); } }
            finally { stopping = false; }
        }
    }

    sealed class StopLease(PlannedStops owner, IDisposable lease) : IDisposable
    {
        int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
            lease.Dispose();
            owner.Release(abortPump: true);
        }
    }
}
