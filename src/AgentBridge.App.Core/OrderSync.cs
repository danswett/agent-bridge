namespace AgentBridge.App.Core;

public enum OrderSyncState { Waiting, Synced, NotFullySynced }
public enum OrderTransportStatus { Ok, Waiting, Conflict, Error }
public sealed record OrderSyncResult(OrderSyncState State, string? Reason = null);
public sealed record OrderGetResult(OrderTransportStatus Status, long Version = 0, byte[]? Body = null);
public sealed record OrderPutResult(OrderTransportStatus Status, long Version = 0);

// Get: absent is Ok, version 0, null body. Put: Ok with the new version, or Conflict.
public interface IOrderTransport
{
    Task<OrderGetResult> Get();
    Task<OrderPutResult> Put(long version, byte[] body);
}

public interface IOrderSealer
{
    Task<byte[]> Seal(string text);
    Task<string> Open(byte[] body);
}

// Read/Write persist canonical S2 plaintext; only ApplyBatch changes the drawn list.
public interface IOrderStore
{
    string Read();
    void Write(string text);
    void ApplyBatch(string text);
    // A record written but not yet drawn, kept across a restart.
    bool Staged => false;
}

// The unwired C1 boundary, rule for rule pwa/js/order-sync.js (session-order-roaming.md §§4-7).
// No timers: Pull retries queued work on reconnect or after the budget window. States describe
// this record only, never trust or live-set coverage.
public sealed class OrderSync(IOrderTransport transport, IOrderSealer sealer, IOrderStore order, TimeProvider clock)
{
    const int Overhead = 106, MaxBytes = 65536, Budget = 30;
    const double Window = 60000;
    readonly IOrderTransport transport = transport ?? throw new ArgumentNullException(nameof(transport));
    readonly IOrderSealer sealer = sealer ?? throw new ArgumentNullException(nameof(sealer));
    readonly IOrderStore order = order ?? throw new ArgumentNullException(nameof(order));
    readonly TimeProvider clock = clock ?? throw new ArgumentNullException(nameof(clock));
    readonly object gate = new();
    readonly List<double> writes = [];
    long version;
    string? remoteText;
    bool staged, again;
    Task<OrderSyncResult>? flight;
    double lastTime = double.NegativeInfinity;

    public OrderSyncResult Result { get; private set; } = new(OrderSyncState.Waiting);

    OrderSyncResult Report(OrderSyncState state, string? reason = null) => Result = new(state, reason);
    OrderSyncResult Fail(string reason) => Report(OrderSyncState.NotFullySynced, reason);
    static bool ValidVersion(long n) => n is >= 0 and <= 9007199254740991;
    static bool ValidBody(byte[]? body) => body is { Length: >= Overhead and <= MaxBytes };

    static string MergeText(string local, string remote)
    {
        var merged = OrderMerge.MergeOrder(OrderRecord.ToMergeForm(OrderRecord.ParseOrder(local)),
            OrderRecord.ToMergeForm(OrderRecord.ParseOrder(remote)));
        var text = OrderRecord.Canonical(OrderRecord.FromMergeForm(merged, 0));
        OrderRecord.ParseOrder(text);
        return text;
    }

    // False when the clock went back or the rolling budget is spent.
    bool Spend(bool reserve, out string? reason)
    {
        reason = null;
        var now = (double)clock.GetTimestamp() / clock.TimestampFrequency * 1000;
        if (!double.IsFinite(now) || now < lastTime) { reason = "clock"; return false; }
        lastTime = now;
        writes.RemoveAll(t => now - t >= Window);
        if (writes.Count >= Budget) { reason = "write-budget"; return false; }
        if (reserve) { writes.Add(now); }
        return true;
    }

    async Task<OrderSyncResult> Cycle()
    {
        var phase = "transport-get";
        try
        {
            // Always re-read, including after an uncertain put. Never replay an unacknowledged effect.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                phase = "transport-get";
                var got = await transport.Get();
                if (got?.Status == OrderTransportStatus.Waiting) { return Report(OrderSyncState.Waiting, "transport-waiting"); }
                if (got?.Status != OrderTransportStatus.Ok || !ValidVersion(got.Version) || got.Version < version) { return Fail(phase); }
                string? opened = null;
                if (got.Body is not null)
                {
                    if (!ValidBody(got.Body) || got.Version == 0) { return Fail("remote-body"); }
                    phase = "sealer-open";
                    opened = await sealer.Open(got.Body.ToArray());
                    phase = "remote-record";
                    OrderRecord.ParseOrder(opened);
                }
                else if (got.Version != 0) { return Fail("remote-body"); }
                phase = "local-record";
                var local = order.Read();
                OrderRecord.ParseOrder(local);
                phase = "merge-record";
                var merged = opened is null ? local : MergeText(local, opened);
                if (merged != local)
                {
                    phase = "order-write";
                    order.Write(merged);
                    staged = true;
                }
                version = got.Version;
                remoteText = opened;
                if (merged == remoteText) { return Report(OrderSyncState.Synced); }
                phase = "clock";
                if (!Spend(false, out var refused)) { return Fail(refused!); }
                phase = "sealer-seal";
                var body = await sealer.Seal(merged);
                if (!ValidBody(body)) { return Fail("sealed-body"); }
                phase = "clock";
                // Reserve before awaiting put, so conflicts, failures and lost replies all count.
                if (!Spend(true, out refused)) { return Fail(refused!); }
                phase = "transport-put";
                var put = await transport.Put(version, body.ToArray());
                if (put?.Status == OrderTransportStatus.Conflict) { continue; }
                if (put?.Status != OrderTransportStatus.Ok || put.Version != version + 1 || !ValidVersion(put.Version)) { return Fail(phase); }
                version = put.Version;
                remoteText = merged;
                phase = "local-record";
                if (order.Read() == merged) { return Report(OrderSyncState.Synced); }
            }
            return Fail("retry-limit");
        }
        catch (Exception) { return Fail(phase); }
    }

    async Task<OrderSyncResult> Fly()
    {
        await Task.Yield();
        while (true)
        {
            lock (gate)
            {
                if (!again) { flight = null; return Result; }
                again = false;
            }
            await Cycle();
        }
    }

    Task<OrderSyncResult> Schedule()
    {
        lock (gate)
        {
            again = true;
            return flight ??= Fly();
        }
    }

    public Task<OrderSyncResult> Push() => Schedule();
    public Task<OrderSyncResult> Pull() => Schedule();

    public Task<OrderSyncResult> OnChanged(long next)
    {
        if (!ValidVersion(next)) { return Task.FromResult(Fail("changed-version")); }
        return next > version || Result.State != OrderSyncState.Synced ? Schedule() : Task.FromResult(Result);
    }

    // Draws the latest staged record as one batch; false when nothing is staged.
    public bool ReleaseBatch()
    {
        if (!staged && !order.Staged) { return false; }
        var text = order.Read();
        OrderRecord.ParseOrder(text);
        order.ApplyBatch(text);
        staged = false;
        return true;
    }
}
