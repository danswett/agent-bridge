using AgentBridge.Host.Delivery.Launch;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class LaunchStartQueueTests
{
    readonly FakeTimeProvider time = new();
    static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    [Fact]
    public async Task Equal_timestamp_requests_take_the_start_turn_in_admission_order()
    {
        using var queue = new LaunchStartQueue(time);
        using var first = await queue.EnterAsync(Id(3));
        var second = queue.EnterAsync(Id(2));
        var third = queue.EnterAsync(Id(1));
        Assert.Equal(1, queue.Position(Id(2))?.Position);
        Assert.Equal(2, queue.Position(Id(1))?.Position);
        Assert.Equal(time.GetUtcNow(), queue.Position(Id(1))?.QueuedSince);
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);

        first.Dispose();
        Assert.True(second.IsCompletedSuccessfully);
        using var next = await second;
        Assert.False(third.IsCompleted);
        first.Dispose();
        Assert.False(third.IsCompleted);
        next.Dispose();
        using var last = await third;
        Assert.Null(queue.Position(Id(1)));
    }

    [Fact]
    public async Task A_trust_or_discovery_hold_keeps_the_next_turn_queued_until_cleared()
    {
        using var queue = new LaunchStartQueue(time);
        using var first = await queue.EnterAsync(Id(1));
        queue.SetBlocked(true);
        var second = queue.EnterAsync(Id(2));
        var third = queue.EnterAsync(Id(3));
        first.Dispose();
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        queue.SetBlocked(false);
        Assert.True(second.IsCompletedSuccessfully);
        using var next = await second;
        Assert.False(third.IsCompleted);
        next.Dispose();
        using var last = await third;
    }

    [Fact]
    public async Task The_default_bound_counts_thirty_two_queued_requests_not_the_active_turn()
    {
        using var queue = new LaunchStartQueue(time);
        using var first = await queue.EnterAsync(Id(1));
        var waiting = Enumerable.Range(2, 32).Select(i => queue.EnterAsync(Id(i))).ToArray();
        Assert.Equal(32, queue.Position(Id(33))?.Position);
        var overflow = queue.EnterAsync(Id(34));
        Assert.True(overflow.IsFaulted);
        var full = await Assert.ThrowsAsync<LaunchQueueException>(() => overflow);
        Assert.Equal("queue-full", full.Code);
        time.Advance(TimeSpan.FromMinutes(10));
        foreach (var task in waiting)
        {
            Assert.True(task.IsFaulted);
            var expired = await Assert.ThrowsAsync<LaunchQueueException>(() => task);
            Assert.Equal("queue-timeout", expired.Code);
        }
        first.Dispose();
        using var next = await queue.EnterAsync(Id(34));
    }

    [Fact]
    public async Task A_shorter_deadline_expires_without_taking_a_turn_or_reordering_survivors()
    {
        using var queue = new LaunchStartQueue(time);
        using var first = await queue.EnterAsync(Id(1));
        var expired = queue.EnterAsync(Id(2), time.GetUtcNow().AddSeconds(5));
        var next = queue.EnterAsync(Id(3), time.GetUtcNow().AddHours(1));
        Assert.Equal(time.GetUtcNow().AddMinutes(10), queue.Position(Id(3))?.Deadline);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(expired.IsFaulted);
        Assert.Equal("queue-timeout", (await Assert.ThrowsAsync<LaunchQueueException>(() => expired)).Code);
        Assert.Null(queue.Position(Id(2)));
        Assert.Equal(1, queue.Position(Id(3))?.Position);
        Assert.False(next.IsCompleted);
        first.Dispose();
        using var turn = await next;
        time.Advance(TimeSpan.FromMinutes(10));
        var last = queue.EnterAsync(Id(4));
        Assert.False(last.IsCompleted);
        turn.Dispose();
        using var final = await last;
    }

    [Fact]
    public async Task Cancellation_removes_only_its_waiter_and_never_releases_an_acquired_turn()
    {
        using var queue = new LaunchStartQueue(time);
        using var first = await queue.EnterAsync(Id(1));
        using var cancelled = new CancellationTokenSource();
        var removed = queue.EnterAsync(Id(2), cancellationToken: cancelled.Token);
        using var acquired = new CancellationTokenSource();
        var next = queue.EnterAsync(Id(3), cancellationToken: acquired.Token);
        cancelled.Cancel();
        Assert.True(removed.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => removed);
        Assert.Equal(1, queue.Position(Id(3))?.Position);
        first.Dispose();
        using var turn = await next;
        acquired.Cancel();
        var last = queue.EnterAsync(Id(4));
        Assert.False(last.IsCompleted);
        turn.Dispose();
        using var final = await last;
    }

    [Fact]
    public async Task A_duplicate_pending_or_active_key_cannot_take_a_second_turn()
    {
        using var queue = new LaunchStartQueue(time);
        using var first = await queue.EnterAsync(Id(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnterAsync(Id(1)).WaitAsync(TimeSpan.Zero));
        var waiting = queue.EnterAsync(Id(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnterAsync(Id(2)).WaitAsync(TimeSpan.Zero));
        first.Dispose();
        using var next = await waiting;
    }

    [Fact]
    public async Task Disposal_fails_waiters_but_does_not_release_another_owners_turn()
    {
        var queue = new LaunchStartQueue(time);
        using var first = await queue.EnterAsync(Id(1));
        var waiting = queue.EnterAsync(Id(2));
        queue.Dispose();
        Assert.True(waiting.IsFaulted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queue.EnterAsync(Id(3)).WaitAsync(TimeSpan.Zero));
        first.Dispose();
        queue.Dispose();
    }

    [Fact]
    public async Task Expired_and_precancelled_requests_never_occupy_a_slot()
    {
        using var queue = new LaunchStartQueue(time, capacity: 1);
        queue.SetBlocked(true);
        Assert.Equal("queue-timeout", (await Assert.ThrowsAsync<LaunchQueueException>(
            () => queue.EnterAsync(Id(1), time.GetUtcNow()))).Code);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.EnterAsync(Id(2),
            cancellationToken: new CancellationToken(true)));
        var waiting = queue.EnterAsync(Id(3));
        Assert.Equal(1, queue.Position(Id(3))?.Position);
        queue.SetBlocked(false);
        using var turn = await waiting;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_or_expiry_during_timer_setup_leaves_no_waiter(bool expire)
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new SetupClock(() =>
        {
            if (expire) { time.Advance(TimeSpan.FromSeconds(5)); }
            else { cancellation.Cancel(); }
        }, time);
        using var queue = new LaunchStartQueue(clock);
        var waiting = queue.EnterAsync(Id(1), time.GetUtcNow().AddSeconds(5), cancellation.Token);
        Assert.True(waiting.IsCompleted);
        if (expire) { Assert.Equal("queue-timeout", (await Assert.ThrowsAsync<LaunchQueueException>(() => waiting)).Code); }
        else { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting); }
        Assert.Null(queue.Position(Id(1)));
        using var next = await queue.EnterAsync(Id(2));
    }

    [Fact]
    public async Task Backward_wall_clock_change_cannot_extend_the_waiting_budget()
    {
        var clock = new SetupClock(() => { }, time);
        using var queue = new LaunchStartQueue(clock);
        queue.SetBlocked(true);
        var waiting = queue.EnterAsync(Id(1), time.GetUtcNow().AddSeconds(5));
        clock.Offset = TimeSpan.FromHours(-1);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(waiting.IsFaulted);
        Assert.Equal("queue-timeout", (await Assert.ThrowsAsync<LaunchQueueException>(() => waiting)).Code);
    }

    sealed class SetupClock(Action setup, FakeTimeProvider inner) : TimeProvider
    {
        bool first = true;
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + Offset;
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (first) { first = false; setup(); }
            return inner.CreateTimer(callback, state, dueTime, period);
        }
    }
}
