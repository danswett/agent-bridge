using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentBridge.Relay;

// Best-effort checkpoint in the roster container (#6420). Recovery stays stale until a host put,
// removal or expiry; flushing must not erase unconfirmed recovery. Draining never overwrites it.
public sealed class RegistrySnapshot(RelayHub hub, RelayOptions options, RelayMetrics metrics, ILogger<RegistrySnapshot> log, IRosterStore? store) : BackgroundService
{
    public const string Name = "registry/v1.json";
    public const long MaxBytes = 16 * 1024 * 1024;
    string? etag;
    long written;
    int writtenRows;
    string[] rehydratedAccounts = [];

    // Memory or off keeps the registry volatile, as before; azure uses the roster container.
    public static IRosterStore? CreateStore(RosterOptions o) => o.RegistryStore
        ?? (string.Equals(o.Backend, "azure", StringComparison.OrdinalIgnoreCase) ? new AzureRosterStore(o, maxBytes: MaxBytes) : null);

    sealed record Row([property: JsonPropertyName("a")] string Account, [property: JsonPropertyName("m")] string Machine, [property: JsonPropertyName("j")] string Json);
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
                var added = doc is { V: 1, Rows: not null } ? hub.Registry.Rehydrate(doc.Rows.Where(r => r is { Account: not null, Machine: not null, Json: not null }).Select(r => (r.Account, r.Machine, r.Json))) : 0;
                if (doc is { V: 1, Rows: not null })
                {
                    writtenRows = doc.Rows.Count;
                    rehydratedAccounts = [.. doc.Rows.Select(r => r?.Account).OfType<string>().Distinct(StringComparer.Ordinal)];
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
        var version = hub.Registry.Version;
        var rows = hub.Registry.Snapshot();
        rows.AddRange(rehydratedAccounts.SelectMany(account => hub.Registry.Read(account)
            .Where(r => r.Fresh && hub.Registry.IsStale(account, r.Machine))
            .Select(r => (account, r.Machine, r.Json))));
        // Checked after the snapshot: a drain that began during it has already dropped sockets.
        // Expiry shrinks the snapshot even without a subscriber's sweep bumping Version.
        if (hub.Draining || version == written && rows.Count == writtenRows) { return; }
        var body = JsonSerializer.SerializeToUtf8Bytes(new Doc(1, [.. rows.Select(r => new Row(r.Account, r.Machine, r.Json))]));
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
