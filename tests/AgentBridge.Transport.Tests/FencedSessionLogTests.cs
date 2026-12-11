using AgentBridge.Relay;
using Xunit;
using static AgentBridge.Relay.FencedSessionLog;

namespace AgentBridge.Transport.Tests;

public class FencedSessionLogTests
{
    static readonly Partition Key = new("region", "account", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    static readonly Scope Publisher = new(1, Guid.Parse("11111111-1111-1111-1111-111111111111"));
    static Operation Op(long sequence = 1, EventClass kind = EventClass.Lifecycle, string content = "value") =>
        new(Publisher, kind, sequence, Id(Publisher, kind, sequence), "execution", "generation", content);
    static FencedSessionLog Log(Store store, int count = 2048, int bytes = 2 * 1024 * 1024) => new(store, count, bytes);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Crash_before_or_after_commit_never_acknowledges_and_same_id_retry_appends_once(bool after)
    {
        var store = new Store { Crash = after ? "after" : "before" };
        Assert.Equal("unknown", (await Log(store).AppendAsync(Key, 7, Op())).Code);
        Assert.Equal(after ? 1 : 0, store.State.Offset);
        store.Crash = null;
        var retry = await Log(store).AppendAsync(Key, 7, Op());
        Assert.Equal(new Result("committed", 1), retry);
        Assert.Equal(1, store.State.Offset);
        Assert.Single(store.Entries);
    }

    [Fact]
    public async Task Success_waits_for_durable_commit_and_reopening_replays_the_original_result()
    {
        var store = new Store { Pause = true };
        var append = Log(store).AppendAsync(Key, 7, Op()).AsTask();
        await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(append.IsCompleted);
        Assert.Equal(0, store.State.Offset);
        store.Release.SetResult();
        Assert.Equal(new Result("committed", 1), await append);
        Assert.Equal(await append, await Log(store).AppendAsync(Key, 7, Op()));
        Assert.Single(store.Entries);
    }

    [Fact]
    public async Task Stale_fences_and_retired_publishers_cannot_append_or_replay()
    {
        var store = new Store();
        await Log(store).AppendAsync(Key, 7, Op());
        Assert.Equal("stale-fence", (await Log(store).AppendAsync(Key, 6, Op())).Code);
        var retired = new Scope(2, Publisher.Incarnation);
        Assert.Equal("stale-publisher", (await Log(store).AppendAsync(Key, 7,
            Op() with { Producer = retired, OperationId = Id(retired, EventClass.Lifecycle, 1) })).Code);
        store.State = store.State with { Fence = 8 };
        Assert.Equal("stale-fence", (await Log(store).AppendAsync(Key, 7, Op(2))).Code);
        Assert.Single(store.Entries);
    }

    [Fact]
    public async Task Conflicting_content_scope_and_sequence_never_rebind_an_operation()
    {
        var store = new Store();
        await Log(store).AppendAsync(Key, 7, Op());
        foreach (var changed in new[] { Op(content: "changed"), Op() with { Session = "other" },
            Op() with { Generation = "other" } })
        { Assert.Equal("operation-conflict", (await Log(store).AppendAsync(Key, 7, changed)).Code); }
        Assert.Equal("invalid-operation", (await Log(store).AppendAsync(Key, 7,
            Op(2) with { OperationId = Op().OperationId })).Code);
        Assert.Equal("sequence-gap", (await Log(store).AppendAsync(Key, 7, Op(3))).Code);
        Assert.Single(store.Entries);
    }

    [Fact]
    public async Task Expiry_uses_store_time_never_renews_and_atomically_advances_the_rejection_floor()
    {
        var store = new Store();
        await Log(store).AppendAsync(Key, 7, Op());
        store.Now += TimeSpan.FromHours(24) - TimeSpan.FromTicks(1);
        Assert.Equal("committed", (await Log(store).AppendAsync(Key, 7, Op())).Code);
        store.Now += TimeSpan.FromTicks(1);
        store.Crash = "before";
        Assert.Equal("unknown", (await Log(store).AppendAsync(Key, 7, Op())).Code);
        Assert.Equal(0, store.State.Lifecycle.RejectedThrough);
        Assert.Single(store.State.Lifecycle.Results);
        store.Crash = "after";
        Assert.Equal("unknown", (await Log(store).AppendAsync(Key, 7, Op())).Code);
        Assert.Equal(1, store.State.Lifecycle.RejectedThrough);
        Assert.Empty(store.State.Lifecycle.Results);
        store.Crash = null;
        Assert.Equal("retry-expired", (await Log(store).AppendAsync(Key, 7, Op())).Code);
        Assert.Single(store.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Count_and_byte_pressure_retire_only_their_pool_and_old_retries_never_append(bool byBytes)
    {
        var store = new Store();
        var bytes = byBytes ? Size(Op()) : 2 * 1024 * 1024;
        var count = byBytes ? 2048 : 1;
        var log = Log(store, count, bytes);
        await log.AppendAsync(Key, 7, Op());
        await log.AppendAsync(Key, 7, Op(kind: EventClass.Field));
        await log.AppendAsync(Key, 7, Op(2, EventClass.Field));
        Assert.Equal("committed", (await log.AppendAsync(Key, 7, Op())).Code);
        Assert.Equal("retry-expired", (await log.AppendAsync(Key, 7, Op(kind: EventClass.Field))).Code);
        Assert.Equal("committed", (await log.AppendAsync(Key, 7, Op(2, EventClass.Field))).Code);
        Assert.Equal(3, store.Entries.Count);
    }

    [Fact]
    public async Task Missing_state_or_result_holds_and_oversized_results_never_consume_a_sequence()
    {
        var store = new Store();
        await Log(store).AppendAsync(Key, 7, Op());
        store.State = store.State with { Lifecycle = store.State.Lifecycle with { Results = [] } };
        Assert.Equal("unknown", (await Log(store).AppendAsync(Key, 7, Op())).Code);
        Assert.Equal("capacity", (await Log(store, bytes: 1).AppendAsync(Key, 7, Op(2))).Code);
        Assert.Equal(1, store.State.Offset);
        store.Unavailable = true;
        Assert.Equal("unavailable", (await Log(store).AppendAsync(Key, 7, Op(2))).Code);
        Assert.Single(store.Entries);
    }

    [Fact]
    public async Task Retirement_is_bounded_across_both_pools_and_pending_retries_do_not_append()
    {
        var store = new Store();
        var log = new FencedSessionLog(store, retirementsPerTransaction: 1);
        await log.AppendAsync(Key, 7, Op());
        await log.AppendAsync(Key, 7, Op(kind: EventClass.Field));
        await log.AppendAsync(Key, 7, Op(2, EventClass.Field));
        store.Now += TimeSpan.FromHours(24);
        for (var retained = 2; retained >= 1; retained--)
        {
            Assert.Equal("pending", (await log.AppendAsync(Key, 7, Op(2))).Code);
            Assert.Equal(retained, store.State.Lifecycle.Results.Length + store.State.Field.Results.Length);
            Assert.Equal(3, store.State.Offset);
        }
        Assert.Equal(new Result("committed", 4), await log.AppendAsync(Key, 7, Op(2)));
        Assert.Equal(1, store.State.Lifecycle.RejectedThrough);
        Assert.Equal(2, store.State.Field.RejectedThrough);
        Assert.Equal("retry-expired", (await log.AppendAsync(Key, 7, Op())).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_or_timeout_after_commit_is_unknown_and_same_id_retry_appends_once(bool cancel)
    {
        using var cts = new CancellationTokenSource();
        var store = new Store { AfterCommit = () =>
        {
            if (cancel) { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); }
            throw new TimeoutException();
        } };
        Assert.Equal("unknown", (await Log(store).AppendAsync(Key, 7, Op(), cts.Token)).Code);
        store.AfterCommit = null;
        Assert.Equal(new Result("committed", 1), await Log(store).AppendAsync(Key, 7, Op()));
        Assert.Single(store.Entries);
    }

    [Fact]
    public async Task Invalid_envelopes_and_corrupt_cursors_never_append()
    {
        var store = new Store();
        var log = Log(store);
        Assert.Equal("invalid-partition", (await log.AppendAsync(Key with { Machine = Key.Machine.ToUpperInvariant() }, 7, Op())).Code);
        foreach (var invalid in new[] { Op() with { SchemaVersion = 2 }, Op() with { Content = "" },
            Op() with { Class = (EventClass)3 } })
        { Assert.Equal("invalid-operation", (await log.AppendAsync(Key, 7, invalid)).Code); }
        Assert.Equal(0, store.State.Offset);
        await log.AppendAsync(Key, 7, Op());
        store.State = store.State with { Lifecycle = store.State.Lifecycle with
        { Results = [store.State.Lifecycle.Results[0] with { Offset = 2 }] } };
        Assert.Equal("unavailable", (await log.AppendAsync(Key, 7, Op(2))).Code);
        Assert.Single(store.Entries);
    }

    [Fact]
    public async Task Partition_keys_are_isolated_and_two_replicas_share_one_committed_order()
    {
        var store = new Store { Pause = true };
        Assert.Equal("unavailable", (await Log(store).AppendAsync(Key with { Account = "other" }, 7, Op())).Code);
        var replicas = new[] { Log(store), Log(store) };
        var first = replicas[0].AppendAsync(Key, 7, Op()).AsTask();
        await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = replicas[1].AppendAsync(Key, 7, Op()).AsTask();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        store.Release.SetResult();
        var results = await Task.WhenAll(first, second);
        Assert.All(results, result => Assert.Equal(new Result("committed", 1), result));
        Assert.Equal(new Result("committed", 2), await replicas[1].AppendAsync(Key, 7, Op(2)));
        Assert.Equal(new long[] { 1, 2 }, store.Entries.Select(e => e.Offset));
    }

    sealed class Store : ISessionLogStore
    {
        public PartitionState State = new(7, Publisher, 0, new(0, 0, []), new(0, 0, []));
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public readonly List<CommittedEntry> Entries = [];
        public string? Crash;
        public Action? AfterCommit;
        public bool Pause, Unavailable;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly SemaphoreSlim gate = new(1);

        public async ValueTask<Result> TransactAsync(Partition partition,
            Func<PartitionState, DateTimeOffset, Transition> change, CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            try
            {
                if (Unavailable || partition != Key) { return new("unavailable"); }
                var transition = change(State, Now);
                Entered.TrySetResult();
                if (Pause) { await Release.Task.WaitAsync(ct); }
                if (Crash == "before") { return new("unknown"); }
                State = transition.State;
                if (transition.Entry is { } entry) { Entries.Add(entry); }
                AfterCommit?.Invoke();
                return Crash == "after" ? new("unknown") : transition.Result;
            }
            finally { gate.Release(); }
        }
    }
}
