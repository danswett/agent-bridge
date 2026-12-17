namespace AgentBridge.Inbox.Keeper;

// f2 keeper side of launch once (§7.6): one startup latch per request. The runtime starts only after a registration ack, and at most once
// however often the ack is replayed (a retry after host reattach, a repeated ack). A refused registration (replaced nonce, another identity)
// never starts it. The register call is the keeper's pipe to HeadlessLaunch.Register; null is the ack.
public sealed class KeeperLaunch(Guid requestId, Guid nonce, string identity, Func<Guid, Guid, string, CancellationToken, Task<string?>> register,
    Func<CancellationToken, Task> startRuntime)
{
    int started;

    public bool Started => Volatile.Read(ref started) == 1;

    public async Task<string?> RegisterAsync(CancellationToken ct = default)
    {
        var refused = await register(requestId, nonce, identity, ct);
        if (refused is null && Interlocked.Exchange(ref started, 1) == 0) { await startRuntime(ct); }
        return refused;
    }
}
