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
    readonly RoleSeatTestTable table = new();
    RoleSeatFence Fence() => new(table, Key);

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
            return new Decision<string>("two", [Put(s, "S~1", "b")], s.Fence with { Generation = s.Fence.Generation + 1, Killed = true, KillEpochs = s.Fence.KillEpochs.SetItem("host-a", 7) });
        });
        Assert.Equal(Status.Committed, second.Status);
        var read = await fence.RunAsync("account-a", ["S~"], s => new Decision<(Fence, string?)>((s.Fence, s.Rows["S~1"].GetString("value")), []));
        Assert.Equal(Status.ReadOnly, read.Status);
        Assert.Equal((1L, true, 7L, "b"), (read.Result.Item1.Generation, read.Result.Item1.Killed, read.Result.Item1.KillEpochs["host-a"], read.Result.Item2));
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

    // Azure.Core reports a network timeout as an OperationCanceledException nobody asked for (Eng, Dec 14; NATIVE R6). Once the
    // transaction may have been sent it is unknown, before that unavailable; the seat and review stores answer it as such.
    [Fact]
    public async Task A_network_timeout_cancellation_is_unknown_once_sent_and_unavailable_before()
    {
        var fence = Fence();
        table.BeforeSubmit = () => throw new TaskCanceledException("network timeout");
        Assert.Equal(Status.Unknown, (await fence.RunAsync("account-a", ["S~"], s => new Decision<int>(0, [Put(s, "S~1", "x")]))).Status);

        table.BeforeQuery = () => throw new TaskCanceledException("network timeout");
        Assert.Equal(Status.Unavailable, (await fence.RunAsync("account-a", ["S~"], s => new Decision<int>(0, [Put(s, "S~1", "x")]))).Status);
        table.BeforeQuery = null;

        // The caller's own cancellation is not an outage: it still propagates.
        using var cancelled = new CancellationTokenSource();
        table.BeforeSubmit = () => { cancelled.Cancel(); throw new OperationCanceledException(cancelled.Token); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fence.RunAsync("account-a", ["S~"], s => new Decision<int>(0, [Put(s, "S~1", "x")]), cancelled.Token));

        table.BeforeSubmit = () => throw new TaskCanceledException("network timeout");
        Assert.Equal("unknown", (await new TableRoleSeatStore(fence).OpenAsync("account-a", "11111111-1111-4111-8111-111111111111", "builder")).Error);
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

    // A committed decision records the store time it decided at; a later response with an earlier time cannot take time back.
    [Fact]
    public async Task Time_never_runs_back_past_the_last_committed_decision()
    {
        var fence = Fence();
        var decided = table.Now;
        Assert.Equal(Status.Committed, (await fence.RunAsync("account-a", ["S~"], s => new Decision<int>(0, [Put(s, "S~1", "a")]))).Status);
        table.Now -= TimeSpan.FromMinutes(5);
        var seen = DateTimeOffset.MinValue;
        await fence.RunAsync("account-a", [], s => { seen = s.Now; return new Decision<int>(0, []); });
        Assert.Equal(decided, seen);
        // A read-only answer records nothing; time moves on again once the store does.
        table.Now = decided + TimeSpan.FromMinutes(1);
        await fence.RunAsync("account-a", [], s => { seen = s.Now; return new Decision<int>(0, []); });
        Assert.Equal(table.Now, seen);
    }
}