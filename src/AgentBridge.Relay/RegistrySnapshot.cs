using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentBridge.Relay;

// Keeps a copy of the session registry in the relay's roster container, one blob, so a restarted
// relay shows every machine at once instead of an empty fleet until each host reconnects (#6420).
// Rehydrated rows are stale until their host puts again and expire after a quiet minute like any
// other. The store is best effort: a failed read starts empty, a failed write keeps memory as is,
// and neither ever blocks a put. Last writer wins; a draining relay never writes, so its emptied
// registry is never kept. The blob holds account ids and records at rest (controls: #6406).
public sealed class RegistrySnapshot : BackgroundService
{
    readonly SessionRegistry registry;
    readonly Func<bool> draining;
    readonly RelayOptions options;
    readonly RelayMetrics metrics;
    readonly ILogger<RegistrySnapshot> log;
    readonly IRosterStore? store;

    public RegistrySnapshot(RelayHub hub, RelayOptions options, RelayMetrics metrics, ILogger<RegistrySnapshot> log, IRosterStore? store)
        : this(hub.Registry, () => hub.Draining, options, metrics, log, store) { }

    internal RegistrySnapshot(SessionRegistry registry, Func<bool> draining, RelayOptions options, RelayMetrics metrics, ILogger<RegistrySnapshot> log, IRosterStore? store)
    { this.registry = registry; this.draining = draining; this.options = options; this.metrics = metrics; this.log = log; this.store = store; }

    public const string Name = "registry/v1.json";
    // About 2 KiB a machine: thousands of machines, and far below what a read would trust.
    public const long MaxBytes = 16 * 1024 * 1024;
    string? etag;
    long written;
    int writtenRows;

    // Memory or off keeps the registry volatile, as before; azure uses the roster container.
    public static IRosterStore? CreateStore(RosterOptions o) => o.RegistryStore
        ?? (string.Equals(o.Backend, "azure", StringComparison.OrdinalIgnoreCase) ? new AzureRosterStore(o, maxBytes: MaxBytes) : null);

    sealed record Row([property: JsonPropertyName("a")] string Account, [property: JsonPropertyName("m")] string Machine,
        [property: JsonPropertyName("j")] string Json, [property: JsonPropertyName("seen")] DateTimeOffset? ReceivedAt = null);
    sealed record Doc([property: JsonPropertyName("v")] int V, [property: JsonPropertyName("rows")] List<Row> Rows);

    // Hosted services start before the relay listens, so no host can put before this load ends.
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (store is not null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(options.Roster.StoreTimeout);
                var stored = await store.ReadAsync(Name, cts.Token);
                etag = stored?.ETag;
                var doc = stored is { Body.Length: > 0 } ? JsonSerializer.Deserialize<Doc>(stored.Body) : null;
                var added = doc is { V: 1, Rows: not null } ? registry.Rehydrate(doc.Rows.Where(r => r is { Account: not null, Machine: not null, Json: not null }).Select(r => (r.Account, r.Machine, r.Json, r.ReceivedAt))) : 0;
                if (doc is { V: 1, Rows: not null })
                {
                    writtenRows = doc.Rows.Count;
                    // Upgrade legacy checkpoints on the first flush, even without a new host put.
                    if (doc.Rows.Any(r => r is { ReceivedAt: null })) { written = -1; }
                }
                log.LogInformation("Registry rehydrated with {Count} machines", added);
                metrics.Roster("registry-load", "ok");
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Not the exception's message: a storage error can quote the account URL.
                log.LogWarning("Registry not rehydrated, starting empty ({Error})", e.GetType().Name);
                metrics.Roster("registry-load", "failed");
            }
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (store is null) { return; }
        using var timer = new PeriodicTimer(options.Roster.FlushEvery, options.Roster.Time);
        try { while (await timer.WaitForNextTickAsync(stoppingToken)) { await FlushAsync(stoppingToken); } }
        catch (OperationCanceledException) { }
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        if (store is null) { return; }
        var version = registry.Version;
        var rows = registry.Snapshot();
        // Checked after the snapshot: a drain that began during it has already dropped sockets.
        // Expiry shrinks the snapshot even without a subscriber's sweep bumping Version.
        if (draining() || version == written && rows.Count == writtenRows) { return; }
        var body = JsonSerializer.SerializeToUtf8Bytes(new Doc(1, [.. rows.Select(r => new Row(r.Account, r.Machine, r.Json, r.ReceivedAt))]));
        if (body.Length > MaxBytes)
        {
            log.LogWarning("Registry snapshot not written, {Bytes} bytes is over the cap", body.Length);
            metrics.Roster("registry-write", "too-large");
            return;
        }
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(options.Roster.StoreTimeout);
            if (await store.WriteAsync(Name, body, etag, cts.Token) is { } next) { (etag, written, writtenRows) = (next, version, rows.Count); metrics.Roster("registry-write", "ok"); return; }
            // Another writer got there first: take its ETag, and overwrite it on the next tick.
            etag = (await store.ReadAsync(Name, cts.Token))?.ETag;
            metrics.Roster("registry-write", "conflict");
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning("Registry snapshot not written, will retry ({Error})", e.GetType().Name);
            metrics.Roster("registry-write", "failed");
        }
    }
}
