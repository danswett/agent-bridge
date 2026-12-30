using AgentBridge.Host.Delivery;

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

    // How long an update's stop waits for the fence; tests shorten it.
    internal TimeSpan UpdateFence { get; init; } = Local.HostStopRequest.ReplacementFence;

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

    // giveBack (an update's holds, #8974) is disposed before the stop's ownership is released when the fence is not taken.
    async Task<IDisposable?> FenceAsync(CancellationTokenSource interrupt, TimeSpan? wait, CancellationToken cancellation, IDisposable? giveBack = null)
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
        }
        catch
        {
            GiveBackThenRelease(giveBack);
            throw;
        }
        // Outside the try (#8979 review): a give-back that throws here must not give back and let go a second time;
        // in a finally, so a log that throws still gives back and lets go.
        try { log("the host was not stopped: a delivery or typing is still in progress"); }
        finally { GiveBackThenRelease(giveBack); }
        return null;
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
        // The holds are given back on every path before the stop is (#8974), so no restart or other stop takes the host meanwhile;
        // a no-op once the suspension has taken them (TurnHold.Take).
        var fence = await FenceAsync(interrupt, UpdateFence, cancellation, taken);
        if (fence is null) { return null; }
        // #8979 review: a hold or suspension whose disposal throws still lets the fence (and the suspension) go, then rethrows.
        void Close() { try { taken?.Dispose(); } finally { fence.Dispose(); } }
        if (suspend is null) { GiveBack(fence); return fence; }
        IDisposable? suspended;
        try { suspended = await suspend(taken, cancellation); }
        catch { Close(); throw; }
        if (suspended is null) { Close(); return null; }
        var lease = new Released(() => { try { suspended.Dispose(); } finally { fence.Dispose(); } });
        GiveBack(lease);
        return lease;

        // Gives the holds back once the stop goes on; if that throws, the lease is let go before rethrowing.
        void GiveBack(IDisposable lease)
        {
            try { taken?.Dispose(); }
            catch { lease.Dispose(); throw; }
        }
    }

    void GiveBackThenRelease(IDisposable? giveBack)
    {
        try { giveBack?.Dispose(); }
        finally { Release(); }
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
