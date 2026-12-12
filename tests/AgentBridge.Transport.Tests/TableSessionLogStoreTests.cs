using Azure;
using Azure.Data.Tables;
using AgentBridge.Relay;
using Xunit;
using static AgentBridge.Relay.FencedSessionLog;
using Operation = AgentBridge.Relay.FencedSessionLog.Operation;

namespace AgentBridge.Transport.Tests;

public class TableSessionLogStoreTests
{
    static readonly Partition Key = new("region", "account", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    static readonly Scope Publisher = new(1, Guid.Parse("11111111-1111-1111-1111-111111111111"));
    static Operation Op(long sequence = 1) =>
        new(Publisher, EventClass.Lifecycle, sequence, Id(Publisher, EventClass.Lifecycle, sequence), "execution", "generation", "value");
    static string E(long offset) => $"E~{offset:D19}";

    static async Task<(TableSessionLogStore, FakeTable, List<TimeSpan>)> New(TimeSpan? budget = null)
    {
        var (table, waits) = (new FakeTable(), new List<TimeSpan>());
        var store = new TableSessionLogStore(table, new byte[32], (d, t) => { waits.Add(d); return budget is null ? Task.CompletedTask : Task.Delay(Timeout.Infinite, t); }, budget);
        Assert.Equal(1, await store.AcquireAsync(Key, Publisher));
        return (store, table, waits);
    }

    [Fact]
    public async Task Conditional_append_is_atomic_with_floor_and_result_across_ambiguous_commit()
    {
        var (store, table, _) = await New();
        var log = new FencedSessionLog(store, resultsPerPool: 1);
        Assert.Equal(new Result("committed", 1), await log.AppendAsync(Key, 1, Op()));
        table.Faults.Enqueue("applied");
        Assert.Equal(new Result("committed", 2), await log.AppendAsync(Key, 1, Op(2)));
        Assert.Equal([E(1), E(2), TableSessionLogStore.ResultKey(Op(2)), "S"], table.Rows.Keys);
        Assert.Equal(1L, table.Rows["S"]["LifecycleRejectedThrough"]);
        table.BeforeSubmit = () => table.Rows.Remove(TableSessionLogStore.ResultKey(Op(2)));
        Assert.Equal("unavailable", (await log.AppendAsync(Key, 1, Op(3))).Code);
        Assert.Equal((2L, 1L, false), ((long)table.Rows["S"]["Offset"], (long)table.Rows["S"]["LifecycleRejectedThrough"],
            table.Rows.ContainsKey(E(3))));
    }

    [Fact]
    public async Task Etag_conflict_fences_a_stale_writer()
    {
        var (store, table, _) = await New();
        var log = new FencedSessionLog(store);
        await log.AppendAsync(Key, 1, Op());
        table.BeforeSubmit = () => { table.BeforeSubmit = null; Assert.Equal(2, store.AcquireAsync(Key, Publisher).Result); };
        Assert.Equal(("stale-fence", false), ((await log.AppendAsync(Key, 1, Op(2))).Code, table.Rows.ContainsKey(E(2))));
        var submits = table.Submits;
        table.BeforeSubmit = table.Touch;
        Assert.Equal("pending", (await log.AppendAsync(Key, 2, Op(2))).Code);
        Assert.Equal(submits + 3, table.Submits);
        table.BeforeSubmit = null;
        Assert.Equal(new Result("committed", 2), await log.AppendAsync(Key, 2, Op(2)));
    }

    [Fact]
    public async Task Ambiguous_commit_is_resolved_by_point_reads_never_blind_retry()
    {
        var (store, table, waits) = await New();
        var log = new FencedSessionLog(store);
        table.Faults.Enqueue("applied");
        var (gets, queries) = (table.Gets, table.Queries);
        Assert.Equal(new Result("committed", 1), await log.AppendAsync(Key, 1, Op()));
        Assert.Equal((gets + 4, queries + 2, 2), (table.Gets, table.Queries, table.Submits));
        table.Faults.Enqueue("lost");
        Assert.Equal(new Result("committed", 2), await log.AppendAsync(Key, 1, Op(2)));
        Assert.Equal((4, 1), (table.Submits, waits.Count));
        table.Faults.Enqueue("applied");
        table.AfterApply = () => { table.AfterApply = null; table.Now += TimeSpan.FromHours(24); };
        Assert.Equal("pending", (await log.AppendAsync(Key, 1, Op(3))).Code);
        Assert.Equal("retry-expired", (await log.AppendAsync(Key, 1, Op(3))).Code);
        table.Faults.Enqueue("applied");
        table.OnGet = row => { if (row != "S") { table.Touch(); } };
        gets = table.Gets;
        Assert.Equal("unknown", (await log.AppendAsync(Key, 1, Op(4))).Code);
        Assert.Equal(gets + 1 + 9, table.Gets);
        table.OnGet = null;
        Assert.Equal(new Result("committed", 4), await log.AppendAsync(Key, 1, Op(4)));
        table.BeforeSubmit = () =>
        { table.BeforeSubmit = null; store.AcquireAsync(Key, Publisher).Wait(); table.Faults.Enqueue("lost"); };
        Assert.Equal(("stale-fence", false), ((await log.AppendAsync(Key, 1, Op(5))).Code, table.Rows.ContainsKey(E(5))));
    }

    [Fact(Timeout = 30_000)]
    public async Task Throttling_is_explicit_pending_not_loss()
    {
        var (store, table, waits) = await New();
        var log = new FencedSessionLog(store);
        for (var i = 0; i < 4; i++) { table.Faults.Enqueue("throttle"); }
        Assert.Equal("pending", (await log.AppendAsync(Key, 1, Op())).Code);
        Assert.True(store.IsDegraded(Key) && waits.Count == 3 && waits[0] >= TimeSpan.FromMilliseconds(100)
            && waits.Sum(w => w.Ticks) < TimeSpan.FromSeconds(5).Ticks);
        Assert.Equal(new Result("committed", 1), await log.AppendAsync(Key, 1, Op()));
        Assert.False(store.IsDegraded(Key));
        log = new FencedSessionLog(store, retirementsPerTransaction: 1);
        (_, table.Now) = (await log.AppendAsync(Key, 1, Op(2)), table.Now + TimeSpan.FromHours(24));
        waits.Clear();
        for (var i = 0; i < 4; i++) { table.Faults.Enqueue("throttle"); }
        Assert.Equal("pending", (await log.AppendAsync(Key, 1, Op(3))).Code);
        Assert.True(store.IsDegraded(Key) && waits.Count == 3);
        foreach (var (fault, hang, code) in new[] { ("", "submit", "unknown"), ("applied", "read", "unknown"), ("lost", "", "pending") })
        {
            (store, table, _) = await New(TimeSpan.FromMilliseconds(200));
            (table.Hang, table.AfterApply) = (hang == "submit" ? hang : null, () => table.Hang = hang);
            table.Faults.Enqueue(fault);
            Assert.Equal((code, true), ((await new FencedSessionLog(store).AppendAsync(Key, 1, Op())).Code, store.IsDegraded(Key)));
        }
    }

    [Fact]
    public async Task Transaction_limits_100_entities_4_MiB_are_honoured()
    {
        var (store, table, _) = await New();
        TableTransactionAction[] Batch(int count, int bytes) => [.. Enumerable.Range(0, count).Select(i =>
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("p", $"X{i}") { ["D0"] = new byte[bytes] }))];
        foreach (var refused in new[] { Batch(101, 1), Batch(100, 32_000), Batch(1, 64 * 1024 + 1) })
        { Assert.Equal(400, (await Assert.ThrowsAsync<RequestFailedException>(() => table.SubmitAsync(refused, default))).Status); }
        await table.SubmitAsync(Batch(100, 30_000), default);
        Assert.Equal(101, table.Rows.Count);
        (store, table, _) = await New();
        var log = new FencedSessionLog(store, resultsPerPool: 98, retirementsPerTransaction: 98);
        for (var i = 1; i <= 98; i++) { Assert.Equal("committed", (await log.AppendAsync(Key, 1, Op(i))).Code); }
        table.Now += TimeSpan.FromHours(24);
        var (submits, rows) = (table.Submits, table.Rows.Count);
        Assert.Equal("capacity", (await log.AppendAsync(Key, 1, Op(99))).Code);
        Assert.Equal((submits, rows), (table.Submits, table.Rows.Count));
    }

    sealed class FakeTable : ISessionLogTable
    {
        public SortedDictionary<string, TableEntity> Rows = new(StringComparer.Ordinal);
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public readonly Queue<string> Faults = new();
        public Action? BeforeSubmit, AfterApply;
        public Action<string>? OnGet;
        public int Gets, Queries, Submits, version;
        public string? Hang;

        TableEntity Stamp(TableEntity row) => new(row) { ETag = new ETag($"W/\"{++version}\"") };
        public void Touch() => Rows["S"] = Stamp(Rows["S"]);

        public async Task<(TableEntity? Row, DateTimeOffset Now)> GetAsync(string partition, string row, CancellationToken ct)
        {
            Gets++; OnGet?.Invoke(row); if (Hang == "read") { await Task.Delay(Timeout.Infinite, ct); }
            return (Rows.TryGetValue(row, out var e) ? new(e) { ETag = e.ETag } : null, Now);
        }

        public Task<IReadOnlyList<TableEntity>> QueryAsync(string partition, string prefix, CancellationToken ct)
        {
            Queries++;
            return Task.FromResult<IReadOnlyList<TableEntity>>([.. Rows.Where(r => r.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(r => new TableEntity(r.Value) { ETag = r.Value.ETag })]);
        }

        static RequestFailedException Fail(int status, string code) => new(status, code, code, null);

        // Service semantics: one partition, each row once, at most 100 actions and under 4 MiB, atomic.
        public Task SubmitAsync(IReadOnlyList<TableTransactionAction> actions, CancellationToken ct)
        {
            Submits++;
            if (Hang == "submit") { return Task.Delay(Timeout.Infinite, ct); }
            BeforeSubmit?.Invoke();
            var fault = Faults.Count > 0 ? Faults.Dequeue() : null;
            if (fault is "throttle" or "lost") { throw fault == "lost" ? Fail(500, "OperationTimedOut") : Fail(503, "ServerBusy"); }
            var rows = actions.Select(a => (TableEntity)a.Entity).ToList();
            if (rows.Count is 0 or > TableSessionLogStore.MaxActions || rows.Select(r => r.PartitionKey).Distinct().Count() != 1
                || rows.Select(r => r.RowKey).Distinct().Count() != rows.Count
                || rows.Sum(TableSessionLogStore.WireBytes) >= TableSessionLogStore.MaxPayload
                || rows.Any(r => r.Any(p => p.Value is byte[] { Length: > TableSessionLogStore.MaxProperty })))
            { throw Fail(400, "InvalidInput"); }
            var next = new SortedDictionary<string, TableEntity>(Rows, StringComparer.Ordinal);
            foreach (var action in actions)
            {
                var row = (TableEntity)action.Entity;
                var found = next.TryGetValue(row.RowKey, out var current);
                if (action.ActionType == TableTransactionActionType.Add == found)
                { throw found ? Fail(409, "EntityAlreadyExists") : Fail(404, "ResourceNotFound"); }
                if (found && action.ETag != ETag.All && action.ETag != current!.ETag) { throw Fail(412, "UpdateConditionNotSatisfied"); }
                if (action.ActionType == TableTransactionActionType.Delete) { next.Remove(row.RowKey); }
                else { next[row.RowKey] = Stamp(row); }
            }
            Rows = next;
            AfterApply?.Invoke();
            return fault == "applied" ? throw new TimeoutException() : Task.CompletedTask;
        }
    }
}
