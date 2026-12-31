using AgentBridge.Host.Core;
using AgentBridge.Host.Lite;
using System.Runtime.CompilerServices;

namespace AgentBridge.Host;

internal sealed class DeliveryDispatchPump : IAsyncDisposable
{
    sealed class Run
    {
        public readonly object Sync = new();
        public bool Uncertain;
        // Why and when this run first stopped uncertain (audit item 5): journal, worker or pump-exception.
        public string? Reason;
        public DateTimeOffset? Since;
        public DeliveryDispatchPump? Owner;
    }
    sealed class Slot
    {
        public Task Flight = Task.CompletedTask;
        public ITimer? Timer;
        public bool Dirty, Running;
        public int Delay = 250, Epoch;
        public string? Deferral;
        public DateTimeOffset? At;
    }
    // Session discovery lives for the host run: replacing a pump or toggling the flag cannot clear journal/worker uncertainty.
    static readonly ConditionalWeakTable<ISessionSource, Run> runs = new();
    readonly Run run;
    readonly LaneComposition lane;
    readonly ISessionSource source;
    readonly Action<string> log;
    readonly Dictionary<string, Slot> slots = new(StringComparer.Ordinal);
    enum PumpState { Running, Quiescing, Stopped }
    PumpState state;
    bool stopping => state != PumpState.Running;
    bool started;
    Task warming = Task.CompletedTask;

    public DeliveryDispatchPump(LaneComposition lane, ISessionSource source, Action<string> log, bool startHeld = false)
    {
        this.lane = lane; this.source = source; this.log = log;
        run = runs.GetValue(source, _ => new());
        lock (run.Sync)
        {
            if (run.Owner is not null) { throw new InvalidOperationException("The host already owns a lane pump."); }
            run.Owner = this;
        }
        lane.ObservePump(() => { lock (run.Sync) { return !stopping && !run.Uncertain; } },
            () => { lock (run.Sync) { return run.Uncertain && run.Reason is { } reason && run.Since is { } since ? (reason, since) : null; } });
        lane.Offered += Wake; lane.Notices += Notice; source.Changed += Changed;
        if (!startHeld) { Start(); }
    }

    // background: the host's start. The first wake opens the lane (journal replay, then every queued payload read and decrypted),
    // which took 20 to 100 s on a busy machine, and the relay connection must not wait for it: a machine is unreachable until it
    // connects. The payload files are read once first, outside the lane's lock, so the open's own hold of that lock (which offers
    // and the published health wait on) is the warm read of a few seconds rather than the cold one.
    internal void Start(bool background = false)
    {
        lock (run.Sync)
        {
            if (started || state == PumpState.Stopped) { return; }
            started = true;
            if (stopping) { return; }
            if (background) { warming = Task.Run(Warm); return; }
        }
        WakePending();
    }

    void Warm()
    {
        try
        {
            lane.Prefetch(() => { lock (run.Sync) { return stopping; } });
            // A stop during the warm ends it here: the lane stays unopened, and no recovery probe is left to hold back the backlog
            // for its 30 s should the stop be called off (AbortStop wakes the pending work itself).
            lock (run.Sync) { if (stopping) { return; } }
            WakePending();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Stop(true, lane.Uncertain || lane.JournalUncertain ? lane.UncertainReason : "pump-exception");
            log($"lane pump failed at start ({e.GetType().Name}); stopped for this host run, no retry");
        }
    }

    void WakePending()
    {
        var targets = lane.Initialized ? lane.PendingTargets() : lane.RecoverTargets();
        foreach (var target in targets) { Wake(target); }
    }

    bool Available()
    {
        if (lane.Uncertain || lane.JournalUncertain) { Stop(true, lane.UncertainReason); return false; }
        lock (run.Sync) { return started && !stopping && !run.Uncertain; }
    }
    bool Current(string session, Slot slot)
    {
        lock (run.Sync) { return !stopping && !run.Uncertain; }
    }
    public void Wake(string session)
    {
        // Pending work first: Enabled() re-reads the settings file, so a session change with nothing to send never pays for it.
        if (!lane.HasPending(session))
        {
            // A wake with nothing pending still keeps a due look (after a restart, say) without refreshing the console.
            // #6858: a session holding a lingering watch goes on to a flight instead, which reads that watch keyless.
            if (lane.WakeAt(session) is { } at && !lane.Lingering(session) && !lane.Sighting(session))
            {
                if (!Available() || !lane.Enabled()) { return; }
                lock (run.Sync)
                {
                    if (stopping || run.Uncertain) { return; }
                    if (!slots.TryGetValue(session, out var idle)) { slots[session] = idle = new(); }
                    // A running flight re-reads the deadline as it ends; an armed reminder moves only earlier.
                    if (idle.Running) { idle.Dirty = true; }
                    else if (idle.Timer is null || idle.At > at) { Cancel(idle); Arm(session, idle, at); }
                }
                return;
            }
            // The deadline can pass between the two reads: look at pending work once more before giving up.
            if (!lane.HasPending(session) && !lane.Lingering(session) && !lane.Sighting(session)) { return; }
        }
        if (!Available() || !lane.Enabled()) { return; }
        lock (run.Sync)
        {
            if (stopping || run.Uncertain) { return; }
            if (!slots.TryGetValue(session, out var slot)) { slots[session] = slot = new(); }
            Cancel(slot); slot.Dirty = true; slot.Delay = 250;
            if (!slot.Running) { Start(session, slot); }
        }
    }
    void Changed(object? sender, SessionChange change)
    {
        lock (run.Sync)
        {
            if (!started || stopping) { return; }
        }
        if (change.Kind != SessionChangeKind.Removed)
        {
            if (!lane.Initialized) { foreach (var target in lane.RecoverTargets()) { Wake(target); } }
        }
        // Removal wakes the final journaled refusal; it must not abandon accepted pending work.
        Wake(change.Id);
    }
    void Notice(LaneNoticeEvent notice) { if (notice.JournalUncertain) { Stop(true, "journal"); } }
    void Start(string session, Slot slot)
    {
        slot.Running = true;
        slot.Flight = Task.Run(() => DispatchAsync(session, slot));
    }

    async Task DispatchAsync(string session, Slot slot)
    {
        var drained = false;
        try
        {
            lock (run.Sync) { slot.Dirty = false; }
            while (Current(session, slot) && Available() && lane.Enabled())
            {
                if (!lane.HasPending(session))
                {
                    // #6858: no console refresh and no key, only the lingering watches' transcript reads.
                    if (lane.Lingering(session) && lane.Resolve() is { Status: LaneStatus.Ready, Scheduler: { } watcher })
                    { await watcher.ObserveLingeringAsync(session); }
                    // Chief S54: and a Submitted ring's sighting, read the same way inside its proof window.
                    if (lane.Sighting(session) && lane.Resolve() is { Status: LaneStatus.Ready, Scheduler: { } sighter }) { sighter.ObserveSighting(session); }
                    drained = true; break;
                }
                lock (run.Sync) { slot.Dirty = false; }
                if (lane.Resolve() is not { Status: LaneStatus.Ready, Scheduler: { } scheduler }) { return; }
                await lane.Screens.RefreshAsync(session);
                if (!Current(session, slot) || !Available() || !lane.Enabled()) { return; }
                var result = await scheduler.DeliverNextAsync(session);
                // Handed-off UUIDs are already removed and journaled; only later items may reach the next screen refresh.
                var deferral = scheduler.ReadDeferral(session);
                var reason = deferral?.LaneError;
                // Chief S54: a doorbell park names itself and its missing proof; a typed park's wire reason alone already says what it is.
                var ring = deferral is { Reason: "doorbell-parked" } ? $" (doorbell ring not yet seen in the transcript, blocker={deferral.Blocker ?? "unknown"})" : "";
                if (reason is not null && reason != slot.Deferral) log($"lane parked {session} reason={reason}{ring}; retry at safe point");
                slot.Deferral = reason;
                if (!Current(session, slot) || !Available()) { return; }
                if (!lane.HasPending(session)) { drained = true; return; }
                lock (run.Sync)
                {
                    if (result is LaneResult.HandedOff or LaneResult.Unconfirmed) { slot.Delay = 250; }
                    else if (!slot.Dirty && Current(session, slot))
                    {
                        var epoch = ++slot.Epoch;
                        slot.Timer = lane.Time.CreateTimer(_ => Retry(session, slot, epoch), null,
                            TimeSpan.FromMilliseconds(slot.Delay), Timeout.InfiniteTimeSpan);
                        slot.Delay = Math.Min(slot.Delay * 2, 2000);
                        return;
                    }
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A failed journal write throws after the lane records the doubt; name that cause, not the throw.
            Stop(true, lane.Uncertain || lane.JournalUncertain ? lane.UncertainReason : "pump-exception");
            log($"lane pump failed ({e.GetType().Name}); stopped for this host run, no retry");
        }
        finally
        {
            // #5979 F4: a ring awaiting its proof or a re-ring in backoff is not pending, but no event will say when it is.
            var wake = Current(session, slot) ? lane.WakeAt(session) : null;
            // The deadline can pass between the last HasPending and WakeAt; look once more rather than drop due mail.
            var again = drained && wake is null && Current(session, slot) && lane.HasPending(session);
            lock (run.Sync)
            {
                if ((slot.Dirty || again) && Current(session, slot)) { Start(session, slot); }
                else
                {
                    slot.Running = false;
                    if (slot.Timer is null && wake is { } at && Current(session, slot)) { Arm(session, slot, at); }
                    if (slot.Timer is null) { Cancel(slot); slots.Remove(session); }
                }
            }
        }
    }
    void Retry(string session, Slot slot, int epoch)
    {
        lock (run.Sync)
        {
            if (slot.Epoch != epoch || !Current(session, slot)) { return; }
            Cancel(slot); slot.Dirty = true;
            if (!slot.Running) { Start(session, slot); }
        }
    }
    static void Cancel(Slot slot) { slot.Epoch++; slot.Timer?.Dispose(); slot.Timer = null; slot.At = null; }
    // Under run.Sync: one bounded look at `at`, between 250 ms and an hour away.
    void Arm(string session, Slot slot, DateTimeOffset at)
    {
        var (epoch, delay) = (++slot.Epoch, (at - lane.Time.GetUtcNow()).Ticks);
        slot.At = at;
        slot.Timer = lane.Time.CreateTimer(_ => Retry(session, slot, epoch), null,
            TimeSpan.FromTicks(Math.Clamp(delay, TimeSpan.TicksPerMillisecond * 250, TimeSpan.TicksPerHour)), Timeout.InfiniteTimeSpan);
    }
    void Stop(bool uncertain, string? reason = null)
    {
        // Read the lane first: its lock is taken before run.Sync elsewhere. Keep the lane's own failure time only while that doubt is current.
        var since = uncertain ? (lane.Uncertain ? lane.StoppedSince : null) ?? lane.Time.GetUtcNow() : default;
        lock (run.Sync)
        {
            if (uncertain && !run.Uncertain) { (run.Reason, run.Since) = (reason ?? "worker", since); }
            run.Uncertain |= uncertain;
            if (state == PumpState.Stopped) { return; }
            state = PumpState.Stopped;
            foreach (var slot in slots.Values) { Cancel(slot); slot.Dirty = false; }
        }
        lane.Offered -= Wake; lane.Notices -= Notice; source.Changed -= Changed;
    }
    public void BeginStop()
    {
        lock (run.Sync)
        {
            if (stopping) { return; }
            state = PumpState.Quiescing;
            foreach (var slot in slots.Values) { Cancel(slot); slot.Dirty = false; }
        }
    }

    public void AbortStop()
    {
        lock (run.Sync)
        {
            if (state != PumpState.Quiescing || run.Uncertain) { return; }
            state = PumpState.Running;
        }
        if (!Available()) { return; }
        // A session change may have happened while quiescing; no future event is guaranteed.
        WakePending();
    }

    internal async Task WhenIdleAsync()
    {
        Task first;
        lock (run.Sync) { first = warming; }
        await first;
        while (true)
        {
            Task[] flights;
            lock (run.Sync) { flights = slots.Values.Select(s => s.Flight).Where(t => !t.IsCompleted).ToArray(); }
            if (flights.Length == 0) { return; }
            await Task.WhenAll(flights);
        }
    }
    public async ValueTask DisposeAsync()
    {
        Stop(false); await WhenIdleAsync();
        lock (run.Sync) { if (ReferenceEquals(run.Owner, this)) { run.Owner = null; } }
    }
}
