using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Xunit;

public sealed class SessionQueueTests
{
    static readonly PendingMessage Message = new("request", "Agent on node", Make.T0, 65, "urgent", 42, "First line\r\nNot offered");
    static SessionQueue Snapshot(int count = 1, bool truncated = false) => new(true, count, [Message], truncated);

    [Fact]
    public async Task Rows_are_fetched_once_for_the_rail_and_again_only_when_requested()
    {
        var calls = 0;
        var queue = new SessionQueueViewModel(() => { calls++; return Task.FromResult<SessionQueue?>(Snapshot(3, true)); });
        await queue.EnsureLoadedAsync();
        await queue.EnsureLoadedAsync();
        Assert.Equal(1, calls);
        Assert.True(queue.ShowBadge);
        Assert.Equal("3", queue.Badge);
        Assert.Contains("omitted", queue.Note);
        var row = Assert.Single(queue.Messages);
        Assert.Equal("Agent on node", row.Sender);
        Assert.Contains("urgent", row.Metadata);
        Assert.Contains("42", row.Metadata);
        Assert.Contains("65", row.Metadata);
        Assert.Equal("First line", row.Preview);
        await queue.RefreshAsync();
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Absent_unavailable_and_empty_queues_hide_the_badge_without_claiming_the_same_state()
    {
        SessionQueue? snapshot = Snapshot();
        var queue = new SessionQueueViewModel(() => Task.FromResult<SessionQueue?>(snapshot));
        await queue.RefreshAsync();
        Assert.True(queue.ShowBadge);
        snapshot = null;
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
        Assert.Contains("not supported", queue.Note);
        snapshot = SessionQueue.Unavailable;
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
        Assert.Contains("unavailable", queue.Note);
        snapshot = new(true, 0, []);
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
        Assert.Contains("No queued messages", queue.Note);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task Concurrent_opens_share_a_read_and_a_failure_clears_the_previous_snapshot()
    {
        var gate = new TaskCompletionSource<SessionQueue?>();
        var calls = 0;
        var fail = false;
        var queue = new SessionQueueViewModel(() =>
        {
            calls++;
            return fail ? Task.FromException<SessionQueue?>(new IOException("unavailable")) : gate.Task;
        });
        var first = queue.RefreshAsync();
        var second = queue.RefreshAsync();
        Assert.Equal(1, calls);
        gate.SetResult(Snapshot());
        await Task.WhenAll(first, second);
        Assert.True(queue.ShowBadge);
        fail = true;
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
        Assert.Empty(queue.Messages);
        Assert.Contains("Couldn't load", queue.Note);
        Assert.Contains("Refresh to retry", queue.Note);
        fail = false;
        await queue.RefreshAsync();
        Assert.True(queue.ShowBadge);
    }

    [Fact]
    public async Task A_reply_from_an_old_connection_or_a_detached_card_cannot_restore_a_badge()
    {
        var gate = new TaskCompletionSource<SessionQueue?>();
        long connection = 1;
        var current = true;
        var queue = new SessionQueueViewModel(() => gate.Task, () => current, () => connection);
        var read = queue.RefreshAsync();
        connection++;
        gate.SetResult(Snapshot());
        await read;
        Assert.False(queue.ShowBadge);
        Assert.Empty(queue.Messages);
        await queue.RefreshAsync();
        Assert.True(queue.ShowBadge);
        current = false;
        queue.RefreshAvailability();
        Assert.False(queue.ShowBadge);
        current = true;
        queue.Dispose();
        await queue.RefreshAsync();
        Assert.False(queue.ShowBadge);
    }

    [Fact]
    public async Task A_visible_rail_row_loads_when_confirmed_and_once_after_reconnect_but_not_while_hidden()
    {
        var calls = 0;
        var current = false;
        long connection = 1;
        var queue = new SessionQueueViewModel(() => { calls++; return Task.FromResult<SessionQueue?>(Snapshot()); },
            () => current, () => connection);
        queue.RailVisible = true;
        Assert.Equal(0, calls);
        current = true;
        queue.RefreshAvailability();
        await queue.EnsureLoadedAsync();
        Assert.Equal(1, calls);
        Assert.True(queue.ShowBadge);
        current = false;
        queue.RefreshAvailability();
        Assert.False(queue.ShowBadge);
        current = true;
        connection++;
        queue.RefreshAvailability();
        await queue.EnsureLoadedAsync();
        queue.RefreshAvailability();
        Assert.Equal(2, calls);
        Assert.True(queue.ShowBadge);
        queue.RailVisible = false;
        connection++;
        queue.RefreshAvailability();
        Assert.Equal(2, calls);
        Assert.False(queue.ShowBadge);
        queue.RailVisible = true;
        await queue.EnsureLoadedAsync();
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Reconnecting_during_a_rail_read_discards_the_old_reply_and_loads_the_new_connection_once()
    {
        var old = new TaskCompletionSource<SessionQueue?>();
        long connection = 1;
        var calls = 0;
        var queue = new SessionQueueViewModel(() => ++calls == 1 ? old.Task : Task.FromResult<SessionQueue?>(Snapshot(2)),
            connection: () => connection);
        queue.RailVisible = true;
        var read = queue.EnsureLoadedAsync();
        connection++;
        queue.RefreshAvailability();
        old.SetResult(Snapshot(9));
        await read;
        await queue.EnsureLoadedAsync();
        Assert.Equal(2, calls);
        Assert.Equal("2", queue.Badge);
    }
}
