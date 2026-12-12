using Azure;
using Azure.Data.Tables;
using AgentBridge.Relay;
using Xunit;
using static AgentBridge.Relay.RoleSeatFence;

namespace AgentBridge.Transport.Tests;

// Phase 1 role seats (roster-seats-phase1.md): the per-account fence orders every mutation through F with If-Match.
public sealed class RoleSeatFenceTests
{
    static readonly byte[] Key = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    readonly Table table = new();
    RoleSeatFence Fence() => new(table, Key);

    // Table service semantics for one partition: ETags, If-Match, Add conflicts, atomic transactions, the store's time.
    sealed class Table : ISessionLogTable
    {
        public readonly Dictionary<(string Partition, string Row), TableEntity> Rows = new();
        public DateTimeOffset Now = new(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
        public Func<Task>? BeforeSubmit;
        public bool Lost;
        public int Submits;
        int version;

        public Task<(TableEntity? Row, DateTimeOffset Now)> GetAsync(string partition, string row, CancellationToken ct) =>
            Task.FromResult((Rows.TryGetValue((partition, row), out var e) ? Copy(e) : null, Now));

        public Task<IReadOnlyList<TableEntity>> QueryAsync(string partition, string prefix, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TableEntity>>([.. Rows.Where(r => r.Key.Partition == partition && r.Key.Row.StartsWith(prefix, StringComparison.Ordinal))
                .Select(r => Copy(r.Value))]);

        public async Task SubmitAsync(IReadOnlyList<TableTransactionAction> actions, CancellationToken ct)
        {
            Submits++;
            if (BeforeSubmit is { } hook) { BeforeSubmit = null; await hook(); }
            var next = new Dictionary<(string, string), TableEntity>(Rows);
            foreach (var action in actions)
            {
                var row = (TableEntity)action.Entity;
                var found = next.TryGetValue((row.PartitionKey, row.RowKey), out var current);
                if (action.ActionType == TableTransactionActionType.Add && found) { throw new RequestFailedException(409, "EntityAlreadyExists"); }
                if (action.ActionType != TableTransactionActionType.Add && (!found || action.ETag != ETag.All && action.ETag != current!.ETag))
                { throw new RequestFailedException(found ? 412 : 404, "UpdateConditionNotSatisfied"); }
                next[(row.PartitionKey, row.RowKey)] = new TableEntity(row) { ETag = new ETag($"W/\"{++version}\"") };
            }
            Rows.Clear();
            foreach (var p in next) { Rows[p.Key] = p.Value; }
            if (Lost) { throw new TimeoutException(); }
        }

        static TableEntity Copy(TableEntity e) => new(e) { ETag = e.ETag };
    }

    static TableTransactionAction Put(Snapshot s, string row, string value) => s.Rows.TryGetValue(row, out var old)
        ? new(TableTransactionActionType.UpdateReplace, new TableEntity("", row) { ["value"] = value }, old.ETag)
        : new(TableTransactionActionType.Add, new TableEntity("", row) { ["value"] = value });

    [Fact]
    public async Task Every_commit_rewrites_the_fence_and_carries_the_decided_fence_forward()
    {
        var fence = Fence();
        var first = await fence.RunAsync("account-a", ["S~"], s => new Decision<string>("one", [Put(s, "S~1", "a")]));
        Assert.Equal((Status.Committed, "one"), first);
        var second = await fence.RunAsync("account-a", ["S~"], s =>
        {
            Assert.NotNull(s.Fence.ETag);
            return new Decision<string>("two", [Put(s, "S~1", "b")], s.Fence with { Generation = s.Fence.Generation + 1, Killed = true, KillEpoch = 7 });
        });
        Assert.Equal(Status.Committed, second.Status);
        var read = await fence.RunAsync("account-a", ["S~"], s => new Decision<(Fence, string?)>((s.Fence, s.Rows["S~1"].GetString("value")), []));
        Assert.Equal(Status.ReadOnly, read.Status);
        Assert.Equal((1L, true, 7L, "b"), (read.Result.Item1.Generation, read.Result.Item1.Killed, read.Result.Item1.KillEpoch, read.Result.Item2));
    }

    [Fact]
    public async Task A_lost_race_re_decides_against_the_winners_state()
    {
        var fence = Fence();
        Assert.Equal(Status.Committed, (await fence.RunAsync("account-a", ["S~"], s => new Decision<int>(0, [Put(s, "S~1", "seed")]))).Status);
        // A second mutation commits between our read and our submit: our F ETag is stale, so we re-read and see its row.
        table.BeforeSubmit = () => fence.RunAsync("account-a", ["S~"], s => new Decision<int>(0, [Put(s, "S~1", "winner")]));
        var seen = new List<string?>();
        var result = await fence.RunAsync("account-a", ["S~"], s =>
        {
            seen.Add(s.Rows["S~1"].GetString("value"));
            return new Decision<int>(seen.Count, [Put(s, "S~1", "loser-retried")]);
        });
        Assert.Equal((Status.Committed, 2), result);
        Assert.Equal(["seed", "winner"], seen);
    }

    [Fact]
    public async Task Two_lost_races_report_busy_and_commit_nothing()
    {
        var fence = Fence();
        Assert.Equal(Status.Committed, (await fence.RunAsync("account-a", [], s => new Decision<int>(0, [], s.Fence with { Generation = 1 }))).Status);
        var calls = 0;
        var result = await fence.RunAsync("account-a", [], s =>
        {
            // Every attempt loses: something else always commits first.
            table.BeforeSubmit = () => fence.RunAsync("account-a", [], other => new Decision<int>(0, [], other.Fence with { Generation = other.Fence.Generation + 1 }));
            calls++;
            return new Decision<int>(0, [], s.Fence with { Killed = true });
        });
        Assert.Equal(Status.Busy, result.Status);
        Assert.Equal(2, calls);
        var read = await fence.RunAsync("account-a", [], s => new Decision<Fence>(s.Fence, []));
        Assert.False(read.Result!.Killed);
    }

    [Fact]
    public async Task Decisions_see_the_store_time_and_a_lost_reply_is_unknown()
    {
        var fence = Fence();
        table.Now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var seen = DateTimeOffset.MinValue;
        Assert.Equal(Status.ReadOnly, (await fence.RunAsync("account-a", [], s => { seen = s.Now; return new Decision<int>(0, []); })).Status);
        Assert.Equal(table.Now, seen);
        table.Lost = true;
        Assert.Equal(Status.Unknown, (await fence.RunAsync("account-a", ["S~"], s => new Decision<int>(0, [Put(s, "S~1", "x")]))).Status);
    }

    [Fact]
    public async Task Accounts_get_separate_hmac_partitions_and_decisions_cannot_write_the_fence()
    {
        var fence = Fence();
        Assert.NotEqual(fence.Partition("account-a"), fence.Partition("account-b"));
        Assert.DoesNotContain("account-a", fence.Partition("account-a"));
        Assert.Equal(Status.Committed, (await fence.RunAsync("account-a", ["S~"], s => new Decision<int>(0, [Put(s, "S~1", "a")]))).Status);
        var other = await fence.RunAsync("account-b", ["S~"], s => new Decision<int>(s.Rows.Count, []));
        Assert.Equal((Status.ReadOnly, 0), other);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fence.RunAsync("account-a", [], s =>
            new Decision<int>(0, [new(TableTransactionActionType.UpdateReplace, new TableEntity("", FenceRow), ETag.All)])));
    }
}
