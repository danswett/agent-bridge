using AgentBridge.Host.Delivery;

namespace AgentBridge.Host;

// A stop interrupts a restart even while the restart is waiting for delivery to finish.
sealed class PlannedStops(DeliveryGate gate, TimeSpan timeout, Action<string> log)
{
    readonly Lock state = new();
    CancellationTokenSource restart = new();
    bool stopping;
    // A supervisor's hand-over (#8403) never gives the host back: no restart commits after it, even once its fence wait has timed out.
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

    public bool HandedOver { get { lock (state) { return handedOver; } } }

    // The hand-over's close (SupervisorHandOver): shut to new deliveries, typing and restarts for good at once, then the same
    // bounded wait as a stop for what is already typing. False says the wait did not end quiet; nothing it shut is reopened.
    public async Task<bool> CloseForHandOverAsync(TimeSpan wait)
    {
        CancellationTokenSource interrupt;
        lock (state)
        {
            handedOver = true;
            interrupt = restart;
        }
        gate.CloseForGood();
        // Copilot on #8507: the lane pump stops admitting with the close, not only once the fence is held, which a busy fence never is.
        BeginPumpStop();
        // Outside the lock: a waiting restart's callbacks may ask this class again.
        interrupt.Cancel();
        // A fence lease this takes is kept on purpose, never given back: the host exits within moments, and a host.stop asked
        // meanwhile answers busy.
        return await PrepareStopAsync(wait).ConfigureAwait(false) is not null;
    }

    public Task<IDisposable?> PrepareStopAsync(TimeSpan? wait = null, CancellationToken cancellation = default) =>
        Reserve() is { } interrupt ? FenceAsync(interrupt, wait, cancellation) : Task.FromResult<IDisposable?>(null);

    // The stop's ownership, taken before anything else: another stop, or a restart's commit, is refused until Release.
    CancellationTokenSource? Reserve()
    {
        lock (state)
        {
            if (stopping) { return null; }
            stopping = true;
            return restart;
        }
    }

    async Task<IDisposable?> FenceAsync(CancellationTokenSource interrupt, TimeSpan? wait, CancellationToken cancellation)
    {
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

    // An update's stop (#8864): a person's press first holds the headless sessions as their turns end (holdTurns, going on past its bound, #9043),
    // before the fence, so a turn still running can be delivered to and commit; then the fence, then the keepers are suspended. Null if busy.
    public async Task<IDisposable?> PrepareUpdateStopAsync(Func<CancellationToken, Task<IDisposable>>? holdTurns,
        Func<IDisposable?, CancellationToken, Task<IDisposable?>>? suspend, CancellationToken cancellation = default)
    {
        // The stop is owned before the holds are taken (#8945 b), so no other stop or restart races them; the fence is taken after.
        if (Reserve() is not { } interrupt) { return null; }
        IDisposable? taken;
        try { taken = holdTurns is null ? null : await holdTurns(cancellation); }
        catch { Release(); throw; }
        // Disposed on every path: a no-op once the suspension has taken the holds (TurnHold.Take), otherwise they are given back.
        using var held = taken;
        var fence = await FenceAsync(interrupt, Local.HostStopRequest.ReplacementFence, cancellation);
        if (fence is null || suspend is null) { return fence; }
        IDisposable? suspended;
        try { suspended = await suspend(held, cancellation); }
        catch { fence.Dispose(); throw; }
        if (suspended is null) { fence.Dispose(); return null; }
        return new Released(() => { suspended.Dispose(); fence.Dispose(); });
    }

    void Release(bool abortPump = false)
    {
        lock (state)
        {
            // A refused stop never cancelled the token a waiting restart holds, so it stays.
            if (restart.IsCancellationRequested) { restart = new CancellationTokenSource(); }
            // A hand-over's pump stop is for good: a stop given back after it does not restart the pump.
            try { if (abortPump && !handedOver) { AbortPumpStop(); } }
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
