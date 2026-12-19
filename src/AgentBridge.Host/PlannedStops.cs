using AgentBridge.Host.Delivery;

namespace AgentBridge.Host;

// A stop interrupts a restart even while the restart is waiting for delivery to finish.
sealed class PlannedStops(DeliveryGate gate, TimeSpan timeout, Action<string> log)
{
    readonly Lock state = new();
    CancellationTokenSource restart = new();
    bool stopping;
    // A hand-over never gives the host back: no restart commits after it, even once its fence wait has timed out.
    bool handedOver;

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

    public CancellationToken RestartToken()
    {
        lock (state) { return stopping || handedOver ? new CancellationToken(true) : restart.Token; }
    }

    public bool TryCommitRestart(CancellationToken interrupted, Action handover)
    {
        lock (state)
        {
            if (stopping || handedOver || interrupted.IsCancellationRequested) { return false; }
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

    // The hand-over's close (SupervisorHandOver): closed to new deliveries and restarts for good at once, then the same
    // bounded wait for those already typing. Null from the wait only says so; nothing it closed is reopened.
    public bool HandedOver { get { lock (state) { return handedOver; } } }

    public async Task<bool> CloseForHandOverAsync(TimeSpan wait)
    {
        CancellationTokenSource interrupt;
        lock (state)
        {
            handedOver = true;
            interrupt = restart;
        }
        gate.CloseForGood();
        // Outside the lock: a waiting restart's callbacks may ask this class again.
        interrupt.Cancel();
        return await PrepareStopAsync(wait).ConfigureAwait(false) is not null;
    }

    public async Task<IDisposable?> PrepareStopAsync(TimeSpan? wait = null, CancellationToken cancellation = default)
    {
        CancellationTokenSource interrupt;
        lock (state)
        {
            if (stopping) { return null; }
            stopping = true;
            interrupt = restart;
        }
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
            log("the host was not stopped: a delivery or typing is still in progress");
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
            if (restart.IsCancellationRequested && !handedOver) { restart = new CancellationTokenSource(); }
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
