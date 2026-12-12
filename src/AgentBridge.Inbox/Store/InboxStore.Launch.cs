namespace AgentBridge.Inbox.Store;

// Starting while Keeper is null; registered once an authenticated keeper identity is committed for the row's current nonce.
public sealed record LaunchRow(Guid Nonce, string? Keeper, DateTimeOffset StartedAt) { public bool Registered => Keeper is not null; }

// f2 launch-once rows (§7.6, `launches`): one per request ID, never a second start. Rows are kept (no GC yet); MaxLaunches bounds them and
// BootstrapDb charges them.
public sealed partial class InboxStore
{
    internal const int MaxLaunches = 128;

    public LaunchRow? Launch(Guid requestId) => Rows("SELECT nonce, keeper, started FROM launches WHERE request = $0",
        r => new LaunchRow(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetString(1), new DateTimeOffset(r.GetInt64(2), TimeSpan.Zero)), requestId).SingleOrDefault();

    public IReadOnlyList<(Guid Request, LaunchRow Row)> StartingLaunches() => Rows("SELECT request, nonce, started FROM launches WHERE keeper IS NULL",
        r => (r.GetGuid(0), new LaunchRow(r.GetGuid(1), null, new DateTimeOffset(r.GetInt64(2), TimeSpan.Zero))));

    // Persists `starting(request, nonce)` before any spawn; a known request keeps its row and nonce.
    public string? BeginLaunch(Guid requestId, Guid nonce) => Progress(() =>
    {
        using var t = Begin();
        if (Scalar<long>("SELECT count(*) FROM launches WHERE request = $0", requestId) > 0) { return "known-request"; }
        if (Scalar<long>("SELECT count(*) FROM launches") >= MaxLaunches) { return "backpressure: launches"; }
        // New custody, like an admission: it leaves the completion headroom above the admission threshold to accepted work (§4).
        if (Measure().Wal + LaunchWal > limits.WalBackpressure) { retry.Change(0, Timeout.Infinite); return "backpressure: wal"; }
        Exec("INSERT INTO launches VALUES($0, $1, NULL, $2)", requestId, nonce, clock().UtcTicks);
        Commit();
        return (string?)null;
    });

    // Registration compare-and-set: an unregistered row with this nonce commits the keeper identity before the caller acks. A registered row
    // acks again only for the same nonce and identity; a replaced nonce or another identity is refused.
    public string? Register(Guid requestId, Guid nonce, string keeper)
    {
        if (string.IsNullOrEmpty(keeper) || !Fits(keeper, MaxNameBytes)) { return "invalid-keeper"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Launch(requestId) is not { } row) { return "unknown-request"; }
            if (row.Nonce != nonce) { return "stale-nonce"; }
            if (row.Keeper is { } registered) { return registered == keeper ? null : "wrong-keeper"; }
            Exec("UPDATE launches SET keeper = $1 WHERE request = $0 AND keeper IS NULL", requestId, keeper);
            Commit();
            Fault?.Invoke("after-register");
            return (string?)null;
        });
    }

    // Replaces the nonce of a still-starting, unregistered row; false means a registration (or another replacement) won.
    public bool ReplaceNonce(Guid requestId, Guid old, Guid fresh) => Progress(() =>
    {
        using var t = Begin();
        if (Exec("UPDATE launches SET nonce = $2 WHERE request = $0 AND nonce = $1 AND keeper IS NULL", requestId, old, fresh) != 1) { return false; }
        Commit();
        Fault?.Invoke("after-replace");
        return true;
    });
}
