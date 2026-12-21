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

    public Task<IDisposable?> PrepareStopAsync(TimeSpan? wait = null, CancellationToken cancellation = default) =>
        Reserve() is { } interrupt ? FenceAsync(interrupt, wait, cancellation) : Task.FromResult<IDisposable?>(null);

    // The stop's ownership, taken before anything else: another stop, or a restart's commit, is refused until Release.
    CancellationTokenSource? Reserve()
    {
        CancellationTokenSource? interrupt = null;
        lock (state)
        {
            if (!stopping) { stopping = true; interrupt = restart; }
        }
        // Said outside the lock; this refusal used to be silent, in the log too.
        if (interrupt is null) { Refuse(StopRefusalKind.StopUnderWay); }
        return interrupt;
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

    // An update's stop (#8864): a person's press first holds the headless sessions as their turns end (holdTurns, throwing past its bound),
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
