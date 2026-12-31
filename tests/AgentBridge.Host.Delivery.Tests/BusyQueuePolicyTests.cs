using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// agentMessaging.copilotBusyQueue (#6154): one key choice for agent messages and doorbell rings.
public sealed class BusyQueuePolicyTests
{
    const DeliveryTerminalKind Unknown = DeliveryTerminalKind.Unknown;

    [Fact]
    public void A_working_copilot_queues_only_while_the_setting_is_on_and_other_adapters_are_unchanged()
    {
        Assert.Null(QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, false, true));
        using (QueueSubmitPolicy.UseBusyQueue(true))
        {
            Assert.True(QueueSubmitPolicy.CanEnqueue(AgentKind.Copilot, Unknown));
            Assert.Equal(SubmitKey.Queue, QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, false, true));
            Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, true, true));
            Assert.Null(QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, false, false));
            Assert.Null(QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, null, true));
            Assert.Null(QueueSubmitPolicy.Select(AgentKind.Codex, Unknown, false, true));
            Assert.Null(QueueSubmitPolicy.Select(AgentKind.Claude, Unknown, false, true));
        }
        Assert.False(QueueSubmitPolicy.CanEnqueue(AgentKind.Copilot, Unknown));
    }

    // #6805, owner Dec 11: the person's normal message to a working Copilot is enqueued at once (Ctrl+Q) whatever the setting; agent
    // mail, other adapters, a box that is not the plain empty prompt (a question card) and urgent sends keep today's choice.
    [Fact]
    public void An_owner_message_to_a_working_copilot_queues_with_the_setting_off()
    {
        Assert.Equal(SubmitKey.Queue, QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, false, true, owner: true));
        Assert.True(QueueSubmitPolicy.CanEnqueue(AgentKind.Copilot, Unknown, owner: true));
        Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, true, true, owner: true));
        Assert.Null(QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, null, true, owner: true));
        Assert.Null(QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, false, false, owner: true));
        Assert.Null(QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, false, null, owner: true));
        Assert.Null(QueueSubmitPolicy.Select(AgentKind.Codex, Unknown, false, true, owner: true));
        Assert.Null(QueueSubmitPolicy.Select(AgentKind.Claude, Unknown, false, true, owner: true));
        Assert.Null(QueueSubmitPolicy.Select(AgentKind.Copilot, Unknown, false, true));
        var steers = new SteerBudget(new FakeTimeProvider());
        Assert.Equal(SubmitKey.Queue, QueueSubmitPolicy.Choose(steers, "a", AgentKind.Copilot, Unknown, false, true, owner: true));
        for (var i = 0; i < 3; i++)
        { Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Choose(steers, "a", AgentKind.Copilot, Unknown, false, true, urgent: true, owner: true)); }
    }

    [Fact]
    public void An_urgent_send_steers_once_a_minute_per_session_then_queues()
    {
        var time = new FakeTimeProvider();
        var steers = new SteerBudget(time);
        SubmitKey? Urgent(string session, bool idle = false) => QueueSubmitPolicy.Choose(steers, session, AgentKind.Copilot, Unknown, idle, true, urgent: true);
        using var on = QueueSubmitPolicy.UseBusyQueue(true);
        Assert.Equal(SubmitKey.Enter, Urgent("a"));
        Assert.Equal(SubmitKey.Queue, Urgent("a"));
        Assert.Equal(SubmitKey.Enter, Urgent("b"));
        Assert.Equal(SubmitKey.Enter, Urgent("a", idle: true));
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(SubmitKey.Queue, Urgent("a"));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SubmitKey.Enter, Urgent("a"));
        Assert.Equal(SubmitKey.Queue, QueueSubmitPolicy.Choose(steers, "c", AgentKind.Copilot, Unknown, false, true));
    }

    [Fact]
    public void The_steer_window_follows_the_monotonic_clock_and_spends_are_forgotten_when_it_ends()
    {
        var time = new SplitClock();
        var steers = new SteerBudget(time);
        Assert.True(steers.TrySpend("a"));
        Assert.True(steers.TrySpend("b"));
        time.Wall += TimeSpan.FromHours(1);
        Assert.False(steers.TrySpend("a"));
        (time.Wall, time.Ticks) = (time.Wall - TimeSpan.FromHours(3), time.Ticks + TimeSpan.FromSeconds(60).Ticks);
        Assert.True(steers.TrySpend("c"));
        Assert.Equal(1, steers.Count);
        Assert.True(steers.TrySpend("a"));
    }

    sealed class SplitClock : TimeProvider
    {
        public DateTimeOffset Wall = DateTimeOffset.UnixEpoch;
        public long Ticks = 1;
        public override DateTimeOffset GetUtcNow() => Wall;
        public override long GetTimestamp() => Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    [Fact]
    public void With_the_setting_off_or_another_adapter_urgent_sends_steer_as_today()
    {
        var steers = new SteerBudget(new FakeTimeProvider());
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Choose(steers, "a", AgentKind.Copilot, Unknown, false, true, urgent: true));
            Assert.Null(QueueSubmitPolicy.Choose(steers, "a", AgentKind.Copilot, Unknown, false, true));
        }
        using var on = QueueSubmitPolicy.UseBusyQueue(true);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Choose(steers, "x", AgentKind.Codex, Unknown, false, true, urgent: true));
            Assert.Equal(SubmitKey.Enter, QueueSubmitPolicy.Choose(steers, "y", AgentKind.Claude, Unknown, false, true, urgent: true));
        }
    }
}
