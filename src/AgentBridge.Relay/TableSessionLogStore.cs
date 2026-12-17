using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using static AgentBridge.Relay.FencedSessionLog;
using Operation = AgentBridge.Relay.FencedSessionLog.Operation;

namespace AgentBridge.Relay;

// Smallest seam over Azure Tables: point reads (with store time), a bounded RowKey prefix range
// [prefix, prefix + "~") in one partition, and one entity-group transaction.
internal interface ISessionLogTable
{
    Task<(TableEntity? Row, DateTimeOffset Now)> GetAsync(string partition, string row, CancellationToken ct);
    Task<IReadOnlyList<TableEntity>> QueryAsync(string partition, string prefix, CancellationToken ct);
    Task SubmitAsync(IReadOnlyList<TableTransactionAction> actions, CancellationToken ct);
}

// SDK retries are off and each attempt fits the budget: the adapter owns backoff and read-back.
internal sealed class AzureSessionLogTable(Uri endpoint, string name, Azure.Core.TokenCredential credential) : ISessionLogTable
{
    readonly TableClient client = new(endpoint, name, credential,
        new TableClientOptions { Retry = { MaxRetries = 0, NetworkTimeout = TimeSpan.FromSeconds(2) } });

    public async Task<(TableEntity? Row, DateTimeOffset Now)> GetAsync(string partition, string row, CancellationToken ct)
    {
        var response = await client.GetEntityIfExistsAsync<TableEntity>(partition, row, cancellationToken: ct);
        return (response.HasValue ? response.Value : null,
            response.GetRawResponse().Headers.Date ?? throw new RequestFailedException("Missing store time."));
    }

    public async Task<IReadOnlyList<TableEntity>> QueryAsync(string partition, string prefix, CancellationToken ct) =>
        await client.QueryAsync<TableEntity>(TableClient.CreateQueryFilter(
            $"PartitionKey eq {partition} and RowKey ge {prefix} and RowKey lt {prefix + "~"}"), cancellationToken: ct).ToListAsync(ct);

    public Task SubmitAsync(IReadOnlyList<TableTransactionAction> actions, CancellationToken ct) =>
        client.SubmitTransactionAsync(actions, ct);
}

// Dark durable adapter (backend record: Azure Table Storage). Not registered or provisioned.
internal sealed class TableSessionLogStore(ISessionLogTable table, byte[] partitionKey,
    Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? budget = null) : ISessionLogStore
{
    readonly TimeSpan budget = budget ?? TimeSpan.FromSeconds(5);
    internal const int MaxActions = 100, MaxPayload = 4 * 1024 * 1024, MaxProperty = 64 * 1024;
    readonly Func<TimeSpan, CancellationToken, Task> delay = delay ?? Task.Delay;
    readonly ConcurrentDictionary<string, bool> degraded = new();

    internal bool IsDegraded(Partition partition) => degraded.GetValueOrDefault(Key(partition));

    internal string Key(Partition partition) =>
        Convert.ToHexString(HMACSHA256.HashData(partitionKey, JsonSerializer.SerializeToUtf8Bytes(partition)));

    internal static string ResultKey(Operation op) => FormattableString.Invariant(
        $"R~{(int)op.Class}~{op.Producer.Membership:D19}~{op.Producer.Incarnation:N}~{op.Sequence:D19}");

    // Conservative wire size: base64 binary, UTF-8 strings, fixed per-property and entity framing.
    internal static int WireBytes(TableEntity row) => 256 + row.Sum(p => p.Key.Length + 32
        + (p.Value is byte[] b ? (b.Length + 2) / 3 * 4 : p.Value is string s ? Encoding.UTF8.GetByteCount(s) : 32));

    // Lease/fence CAS on the state row: create fence 1, otherwise Fence + 1 under If-Match.
    internal async Task<long?> AcquireAsync(Partition partition, Scope producer, CancellationToken ct = default)
    {
        var pk = Key(partition);
        var (s, _) = await table.GetAsync(pk, "S", ct);
        var next = s is null ? new PartitionState(1, producer, 0, new(0, 0, []), new(0, 0, []))
            : Parse(s, [], []) is { } state ? state with { Fence = state.Fence + 1 } : null;
        if (next is null) { return null; }
        try { await table.SubmitAsync([s is null ? new(TableTransactionActionType.Add, StateRow(pk, next))
                : new(TableTransactionActionType.UpdateReplace, StateRow(pk, next), s.ETag)], ct); return next.Fence; }
        catch (RequestFailedException e) when (e.Status is 409 or 412) { return null; }
    }

    public async ValueTask<Result> TransactAsync(Partition partition,
        Func<PartitionState, DateTimeOffset, Transition> change, CancellationToken ct)
    {
        var pk = Key(partition);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        var (token, started, conflicts, failures, sent) = (deadline.Token, DateTimeOffset.UtcNow, 0, 0, false);
        try
        {
            while (true)
            {
                Transition? transition = null;
                try
                {
                    var (s, now) = await table.GetAsync(pk, "S", token);
                    if (s is null || Parse(s, [], []) is not { } head) { return new("unavailable"); }
                    var state = Parse(s, await table.QueryAsync(pk, Prefix(head.Producer, EventClass.Lifecycle), token),
                        await table.QueryAsync(pk, Prefix(head.Producer, EventClass.Field), token));
                    if (state is null) { return new("unavailable"); }
                    transition = change(state, now);
                    var actions = Actions(pk, s.ETag, state, transition);
                    if (actions.Count == 0) { return transition.Result; }
                    if (actions.Count > MaxActions || actions.Sum(a => WireBytes((TableEntity)a.Entity)) >= MaxPayload) { return new("capacity"); }
                    sent = true;
                    await table.SubmitAsync(actions, token);
                    degraded[pk] = false;
                    return transition.Result;
                }
                catch (RequestFailedException e) when (e.Status == 412) { sent = false; if (++conflicts >= 3) { return new("pending"); } }
                catch (RequestFailedException e) when (e.Status is 400 or 404) { return new("unavailable"); }
                catch (Exception e) when (e is RequestFailedException or TimeoutException)
                {
                    if (transition is null && e is not RequestFailedException { Status: 503 or 500 }) { return new("unavailable"); }
                    // Appends resolve by point reads, never blind retry; retirement-only batches re-derive on reload.
                    if (transition?.Entry is not null && await ReadBackAsync(pk, transition, token) is { } r) { return r; }
                    sent &= transition?.Entry is null;
                    var wait = TimeSpan.FromMilliseconds(Math.Min(2000, 100 << failures) * (1 + Random.Shared.NextDouble() / 10));
                    if (++failures >= 4 || DateTimeOffset.UtcNow - started + wait > budget) { degraded[pk] = true; return new("pending"); }
                    await delay(wait, token);
                }
            }
        }
        // Deadline (any read, submit, read-back or backoff): unresolved after a submit is unknown, else pending.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { degraded[pk] = true; return new(sent ? "unknown" : "pending"); }
    }

    // Null means "not committed, same fence": the caller re-evaluates the SAME transition.
    async Task<Result?> ReadBackAsync(string pk, Transition transition, CancellationToken ct)
    {
        var op = transition.Entry!.Operation;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var (s1, _) = await table.GetAsync(pk, "S", ct);
                var (r, _) = await table.GetAsync(pk, ResultKey(op), ct);
                var (s2, now) = await table.GetAsync(pk, "S", ct);
                if (s1 is null || s2 is null || s1.ETag != s2.ETag) { continue; }
                if (Parse(s2, [], []) is not { } state) { return new("unavailable"); }
                var cursor = op.Class == EventClass.Lifecycle ? state.Lifecycle : state.Field;
                if (r is not null)
                {
                    if (Entry(r) is not { } stored || stored.Operation != op) { return new("operation-conflict"); }
                    if (op.Sequence <= cursor.RejectedThrough) { return new("unavailable"); }
                    return now - stored.At >= TimeSpan.FromHours(24) ? new("pending") : new("committed", stored.Offset);
                }
                if (state.Fence != transition.State.Fence) { return new("stale-fence"); }
                if (op.Sequence <= cursor.RejectedThrough) { return new("retry-expired"); }
                if (op.Sequence <= cursor.HighWater) { return new("unknown"); }
                return op.Sequence == cursor.HighWater + 1 ? null : new("unavailable");
            }
            catch (Exception e) when (e is RequestFailedException or TimeoutException) { return new("unknown"); }
        }
        return new("unknown");
    }

    static string Prefix(Scope producer, EventClass kind) => ResultKey(new(producer, kind, 0, "", "", "", ""))[..^19];

    static List<TableTransactionAction> Actions(string pk, ETag etag, PartitionState old, Transition transition)
    {
        var next = transition.State;
        var deletes = old.Lifecycle.Results.Except(next.Lifecycle.Results)
            .Concat(old.Field.Results.Except(next.Field.Results)).ToList();
        if (transition.Entry is null && deletes.Count == 0 && next == old) { return []; }
        var actions = new List<TableTransactionAction> { new(TableTransactionActionType.UpdateReplace, StateRow(pk, next), etag) };
        if (transition.Entry is { } entry)
        {
            actions.Add(new(TableTransactionActionType.Add, EntryRow(pk, FormattableString.Invariant($"E~{entry.Offset:D19}"), entry)));
            actions.Add(new(TableTransactionActionType.Add, EntryRow(pk, ResultKey(entry.Operation), entry)));
        }
        // If-Match * on deletes: a missing result row fails the whole batch, never an unproved floor.
        actions.AddRange(deletes.Select(d => new TableTransactionAction(TableTransactionActionType.Delete,
            new TableEntity(pk, ResultKey(d.Operation)), ETag.All)));
        return actions;
    }

    static TableEntity StateRow(string pk, PartitionState s) => new(pk, "S")
    {
        ["Fence"] = s.Fence, ["Membership"] = s.Producer.Membership, ["Incarnation"] = s.Producer.Incarnation.ToString("N"),
        ["Offset"] = s.Offset, ["LifecycleHighWater"] = s.Lifecycle.HighWater,
        ["LifecycleRejectedThrough"] = s.Lifecycle.RejectedThrough, ["FieldHighWater"] = s.Field.HighWater, ["FieldRejectedThrough"] = s.Field.RejectedThrough,
    };

    static TableEntity EntryRow(string pk, string rk, CommittedEntry entry)
    {
        var row = new TableEntity(pk, rk);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry);
        for (var i = 0; i * MaxProperty < bytes.Length; i++)
        { row[$"D{i}"] = bytes.AsSpan(i * MaxProperty, Math.Min(MaxProperty, bytes.Length - i * MaxProperty)).ToArray(); }
        return row;
    }

    static CommittedEntry? Entry(TableEntity row)
    {
        var bytes = new List<byte>();
        try { for (var i = 0; row.GetBinary($"D{i}") is { } part; i++) { bytes.AddRange(part); } return JsonSerializer.Deserialize<CommittedEntry>([.. bytes]); }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    // Unparseable or missing properties are unavailable, never initialized defaults.
    static PartitionState? Parse(TableEntity s, IReadOnlyList<TableEntity> lifecycle, IReadOnlyList<TableEntity> field)
    {
        long? Get(string name) => s.TryGetValue(name, out var v) && v is long l ? l : null;
        if (Get("Fence") is not { } fence || Get("Membership") is not { } membership
            || !Guid.TryParseExact(s.GetString("Incarnation") ?? "", "N", out var incarnation) || Get("Offset") is not { } offset
            || Get("LifecycleHighWater") is not { } lh || Get("LifecycleRejectedThrough") is not { } lr
            || Get("FieldHighWater") is not { } fh || Get("FieldRejectedThrough") is not { } fr) { return null; }
        List<CommittedEntry?> l = [.. lifecycle.Select(Entry)], f = [.. field.Select(Entry)];
        return l.Contains(null) || f.Contains(null) ? null : new(fence, new(membership, incarnation), offset,
            new(lh, lr, [.. l.OfType<CommittedEntry>()]), new(fh, fr, [.. f.OfType<CommittedEntry>()]));
    }
}
