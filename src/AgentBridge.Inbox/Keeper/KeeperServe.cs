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
    public const int NoSession = 4, Drained = 5;

    // failed: a drain pass that threw (a wake's or the start's); the keeper keeps serving, as the timer's own failures do.
    public static async Task<int> RunAsync(Func<CancellationToken, Task> negotiate, Func<string?> sessionId, Task<int> exited,
        Func<string, CancellationToken, Task<string?>> nameSession, Func<string, KeeperDrainHandle?> openDrain, ChannelReader<string> hostEvents,
        Func<Task> endRuntime, CancellationToken ct = default, Action<Exception>? failed = null)
    {
        await negotiate(ct);
        if (sessionId() is not { } session) { await endRuntime(); return NoSession; }
        if (await nameSession(session, ct) is not null) { await endRuntime(); return KeeperMain.Refused; }
        if (openDrain(session) is not { } drain) { await endRuntime(); return Drained; }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var passes = new List<Task>();
        try
        {
            // The host's end is heard at once, even while a pass waits on the runtime: passes run beside the listener, never in it.
            var started = Pass(() => drain.Start(stop.Token), failed);
            passes.Add(started);
            var timer = drain.Timer(stop.Token);
            passes.Add(timer);
            var ended = Listen(hostEvents, () => { lock (passes) { passes.Add(Pass(async () => { await started; await drain.Drain(stop.Token); }, failed)); } },
                stop.Token);
            lock (passes) { passes.Add(ended); }
            if (await Task.WhenAny(exited, ended) == ended && await ended) { await endRuntime(); }
            return await exited;
        }
        finally
        {
            // Every worker is stopped and joined before the drain (and the store it owns) goes.
            stop.Cancel();
            Task[] workers;
            lock (passes) { workers = [.. passes]; }
            foreach (var task in workers) { await Quietly(task); }
            drain.Owner.Dispose();
        }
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

    static async Task Quietly(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
    }
}
