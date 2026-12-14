using System.Threading.Channels;

namespace AgentBridge.Inbox.Keeper;

// A keeper's drain as KeeperServe uses it: KeeperDrain's StartAsync, DrainAsync and timer RunAsync, and the drain itself, which owns the store.
public sealed record KeeperDrainHandle(Func<CancellationToken, Task> Start, Func<CancellationToken, Task> Drain, Func<CancellationToken, Task> Timer,
    IDisposable Owner)
{
    public static KeeperDrainHandle Of(KeeperDrain drain, TimeSpan interval, Action<Exception>? failed = null) =>
        new(drain.StartAsync, drain.DrainAsync, ct => drain.RunAsync(interval, ct, failed), drain);
}

// L3c of headless launch (inbox-contract §6; Eng's L5 ruling, Dec 13: InboxHost runs in the keeper). What the keeper does once its runtime has
// started: negotiate ACP, name its session to the host (keeper.session) before any prompt, take its session's drain (one drainer per session),
// then drain on each host wake and on its own timer until the runtime exits or the host ends it (keeper.end). Wakes are hints: a lost one
// loses nothing, and a lost host connection does not end the keeper (it outlives the host). No session, a refused name or a session another
// keeper drains ends the runtime, and nothing is sent. INERT until r-t: the keeper verb composes it.
public static class KeeperServe
{
    // The host's events to its keeper, on the keeper's own pipe connection.
    public const string Wake = "keeper.wake", End = "keeper.end";
    // Exit codes besides the runtime's own and KeeperMain.Refused.
    public const int NoSession = 4, Drained = 5, StartFailed = 8;

    // failed: a drain pass that threw (a wake's, the timer's or the start's, the start's being fatal); the keeper keeps serving otherwise.
    public static async Task<int> RunAsync(Func<CancellationToken, Task> negotiate, Func<string?> sessionId, Task<int> exited,
        Func<string, CancellationToken, Task<string?>> nameSession, Func<string, KeeperDrainHandle?> openDrain, ChannelReader<string> hostEvents,
        Func<Task> endRuntime, CancellationToken ct = default, Action<Exception>? failed = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The host's end is heard from the first moment, including while negotiation or a pass waits on the runtime. Wakes before the drain
        // runs are dropped: its start drains anyway.
        Action? wake = null;
        // Outstanding workers only: a wake's pass leaves the set when it finishes, so a long-lived keeper holds no history.
        var passes = new HashSet<Task>();
        var ended = Listen(hostEvents, () => Volatile.Read(ref wake)?.Invoke(), stop.Token);
        KeeperDrainHandle? drain = null;
        try
        {
            // A step before the drain runs, raced against the host's end and the runtime's exit; false when either stopped it.
            async Task<bool> Step(Func<CancellationToken, Task> step)
            {
                using var halt = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var work = Begin(() => step(halt.Token));
                var first = await Task.WhenAny(work, exited, ended);
                if (first == work) { await work; return true; }
                halt.Cancel();
                await Quietly(work);
                if (first == ended && await ended) { await endRuntime(); }
                return false;
            }
            if (!await Step(negotiate)) { return await exited; }
            if (sessionId() is not { } session) { await endRuntime(); return NoSession; }
            string? refused = null;
            if (!await Step(async c => refused = await nameSession(session, c))) { return await exited; }
            if (refused is not null) { await endRuntime(); return KeeperMain.Refused; }
            if ((drain = openDrain(session)) is not { } open) { await endRuntime(); return Drained; }

            // A failed start is fatal: the drain's host would stay Starting and never deliver. Fails is its one reporter; the timer and wakes
            // drain only after a start that succeeded.
            var started = Begin(() => open.Start(stop.Token));
            var startFailed = Fails(started, failed, stop.Token);
            lock (passes)
            {
                passes.Add(startFailed);
                passes.Add(Pass(async () => { if (await Succeeded(started)) { await open.Timer(stop.Token); } }, failed));
            }
            Volatile.Write(ref wake, () =>
            {
                Task pass;
                lock (passes) { passes.Add(pass = Pass(async () => { if (await Succeeded(started)) { await open.Drain(stop.Token); } }, failed)); }
                _ = pass.ContinueWith(done => { lock (passes) { passes.Remove(done); } }, TaskScheduler.Default);
            });
            var first = await Task.WhenAny(exited, ended, startFailed);
            if (first == startFailed && startFailed.IsCompletedSuccessfully) { await endRuntime(); await exited; return StartFailed; }
            if (first == ended && await ended) { await endRuntime(); }
            return await exited;
        }
        finally
        {
            // Every worker is stopped and joined before the drain (and the store it owns) goes.
            stop.Cancel();
            // The listener first, so no wake adds a worker after the snapshot.
            await Quietly(ended);
            Task[] workers;
            lock (passes) { workers = [.. passes]; }
            foreach (var task in workers) { await Quietly(task); }
            drain?.Owner.Dispose();
        }
    }

    static async Task<bool> Succeeded(Task started)
    {
        try { await started; return true; }
        catch (Exception) { return false; }
    }
    // True when the host asked the keeper to end; false never (a closed connection leaves the keeper running until cancelled).
    static async Task<bool> Listen(ChannelReader<string> events, Action wake, CancellationToken ct)
    {
        await foreach (var name in events.ReadAllAsync(ct))
        {
            if (name == End) { return true; }
            if (name == Wake) { wake(); }
        }
        await Task.Delay(Timeout.Infinite, ct);
        return false;
    }

    static async Task Pass(Func<Task> pass, Action<Exception>? failed)
    {
        try { await pass(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { failed?.Invoke(e); }
    }

    // A start that throws before its first await faults the task like any other failure.
    static async Task Begin(Func<Task> start) => await start();

    // Completes only if the start failed (reporting why); otherwise it waits until cancelled.
    static async Task Fails(Task started, Action<Exception>? failed, CancellationToken ct)
    {
        try { await started; }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { failed?.Invoke(e); return; }
        await Task.Delay(Timeout.Infinite, ct);
    }

    // Joining at the end: whatever a worker ended with has already been reported or no longer matters.
    static async Task Quietly(Task task)
    {
        try { await task; }
        catch (Exception) { }
    }
}
