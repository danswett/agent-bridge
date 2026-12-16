using System.Collections.Concurrent;
using AgentBridge.Inbox.Store;

namespace AgentBridge.Inbox.Launch;

// The keeper process the host started: its pid and when it started, so a pid the OS reuses is never taken for it.
public sealed record KeeperProcess(int Pid, DateTimeOffset StartedAt)
{
    // The keeper identity HeadlessLaunch.Register commits.
    public string Identity => $"{Pid}:{StartedAt.UtcTicks}";
}

// L1 of headless launch (inbox-contract §6 and §7.6, r-t). It starts the keeper for one launch request and its nonce, and remembers
// exactly which process it started. INERT until r-t: nothing constructs it yet, and the keeper.register pipe op that calls
// KeeperRegistration is wired at activation.
public sealed class KeeperSpawner(Func<Guid, Guid, CancellationToken, Task<KeeperProcess>> start) : IKeeperSpawner
{
    // How long a registration waits for a spawn still in flight (the keeper can connect before Process.Start has returned).
    public static readonly TimeSpan StartWait = TimeSpan.FromSeconds(15);
    readonly ConcurrentDictionary<(Guid Request, Guid Nonce), Task<KeeperProcess>> spawned = new();

    public async Task SpawnAsync(Guid requestId, Guid nonce, CancellationToken ct)
    {
        // Pending before the process exists, so a keeper that registers at once finds its spawn and waits for its identity.
        var pending = new TaskCompletionSource<KeeperProcess>(TaskCreationOptions.RunContinuationsAsynchronously);
        spawned[(requestId, nonce)] = pending.Task;
        try { pending.SetResult(await start(requestId, nonce, ct)); }
        catch (Exception e) { pending.SetException(e); throw; }
    }

    // Whether this host incarnation started exactly this process for this request and nonce; a spawn that failed or never finished is not.
    public async Task<bool> SpawnedAsync(Guid requestId, Guid nonce, KeeperProcess client, CancellationToken ct = default)
    {
        if (!spawned.TryGetValue((requestId, nonce), out var process)) { return false; }
        try { return await process.WaitAsync(StartWait, ct) == client; }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return false; }
    }
}

// The keeper.register pipe op (MESSAGING and LANE-NATIVE, Dec 13). The keeper is the pipe client: its pid and start time, under the
// current-user pipe ACL, plus the one-shot nonce HeadlessLaunch.Register commits, are its permanent binding. A registration is admitted
// only from the process this host spawned for that request and nonce, or, after a host restart, as an ack replay from the very process
// whose identity the row already holds. An unregistered keeper this incarnation did not spawn is refused; it exits, and the §7.6 sweep
// replaces it under the same request id.
public sealed class KeeperRegistration(HeadlessLaunch launch, KeeperSpawner spawner, InboxStore store)
{
    public const string NotSpawned = "keeper-not-spawned";

    // client: the pipe client process, or null when the host could not read it (then nothing is admitted).
    public async Task<string?> RegisterAsync(Guid requestId, Guid nonce, KeeperProcess? client, CancellationToken ct = default)
    {
        if (client is null) { return NotSpawned; }
        var row = store.Launch(requestId);
        // A given-up row (inbox-contract §7.6) admits no keeper; its late original, refused for what it is, exits.
        if (row is { GivenUp: true }) { return LaunchRow.GiveUpCode; }
        var replay = row is { Identity: { } committed } && committed == client.Identity;
        if (!replay && !await spawner.SpawnedAsync(requestId, nonce, client, ct)) { return NotSpawned; }
        return launch.Register(requestId, nonce, client.Identity);
    }
}