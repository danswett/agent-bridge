using System.Text.Json.Nodes;
using AgentBridge.HomeAssistant;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class LaunchTests
{
    static TaskCompletionSource<LaunchResult> HeldResult() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    static readonly LaunchResult HolderStarted = new(LaunchOutcome.Started);

    async Task PressHolder(HaConnector c, string id)
    {
        ha.Now = time.GetUtcNow();
        Payload(new JsonObject
        {
            ["request"] = id, ["text"] = "private prompt must not be in the holder log",
            ["settings"] = new JsonObject { ["agent"] = "copilot", ["workspace"] = "scratch" },
        });
        c.Observe(ha.Press(Entity("button", "new_session"), AgentUser));
        await Pass(c);
    }

    [Fact]
    public async Task A_launch_holder_times_out_once_and_its_late_completion_cannot_release_the_next_holder()
    {
        var first = HeldResult();
        var second = HeldResult();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        answer = _ => { entered.TrySetResult(); return first.Task; };
        await using var c = await Ready();
        try
        {
            await PressHolder(c, "req-holder-0001");
            await entered.Task;
            var firstDelivery = c.DeliveredAsync();
            await Pass(c, 599);
            Assert.DoesNotContain(log, l => l.Contains("launch holder expired", StringComparison.Ordinal));
            await Pass(c);
            await Pass(c);
            var expired = Assert.Single(log, l => l.Contains("launch holder expired", StringComparison.Ordinal));
            Assert.Contains("request=req-holder-0001 agent=copilot folder=scratch ageSeconds=600", expired, StringComparison.Ordinal);
            Assert.DoesNotContain("private prompt", expired, StringComparison.Ordinal);

            var nextEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            answer = _ => { nextEntered.TrySetResult(); return second.Task; };
            await PressHolder(c, "req-holder-0002");
            Assert.Equal("starting", Outcome()["outcome"]!.GetValue<string>());
            await nextEntered.Task;
            first.SetResult(HolderStarted);
            await firstDelivery;
            await Pass(c);
            await PressHolder(c, "req-holder-0003");
            Assert.Equal("busy", Outcome()["outcome"]!.GetValue<string>());
            Assert.Equal(2, Volatile.Read(ref launchedCount));
            Assert.Single(log, l => l.Contains("launch holder expired", StringComparison.Ordinal));
            Assert.Contains(log, l => l.Contains("launch holder busy request=req-holder-0002 agent=copilot folder=scratch ageSeconds=", StringComparison.Ordinal));
        }
        finally
        {
            first.TrySetResult(HolderStarted);
            second.TrySetResult(HolderStarted);
            await c.DeliveredAsync();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(601)]
    public async Task A_launch_holder_that_finishes_normally_never_expires(int nextPassSeconds)
    {
        await using var c = await Ready();
        await PressHolder(c, "req-holder-0010");
        await c.DeliveredAsync();
        await Pass(c, nextPassSeconds);
        await Pass(c, 601);
        Assert.DoesNotContain(log, l => l.Contains("launch holder expired", StringComparison.Ordinal));
        await PressHolder(c, "req-holder-0011");
        await c.DeliveredAsync();
        await Pass(c);
        Assert.Equal(2, launchedCount);
        Assert.Equal("started", Outcome()["outcome"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_launch_holder_busy_log_names_the_holder_once_for_each_refused_press(bool agent)
    {
        var result = HeldResult();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        answer = _ => { entered.TrySetResult(); return result.Task; };
        await using var c = await Ready();
        try
        {
            await PressHolder(c, "req-holder-0020");
            await entered.Task;
            if (agent) { await PressHolder(c, "req-holder-0021"); }
            else { c.Observe(ha.Press(Entity("button", "new_session"))); await Pass(c); }
            await Pass(c);
            var busy = Assert.Single(log, l => l.Contains("launch holder busy", StringComparison.Ordinal));
            Assert.Contains("request=req-holder-0020 agent=copilot folder=scratch ageSeconds=1", busy, StringComparison.Ordinal);
            Assert.DoesNotContain("private prompt", busy, StringComparison.Ordinal);
            Assert.Equal(1, launchedCount);
        }
        finally { result.TrySetResult(HolderStarted); await c.DeliveredAsync(); }
    }

    [Theory]
    [InlineData(LaunchOutcome.Unconfirmed)]
    [InlineData(LaunchOutcome.Started)]
    public async Task A_launch_holder_survives_a_status_callback_failure_and_allows_the_next_launch(LaunchOutcome failsAt)
    {
        publishStatus = (_, _, r) => { if (r.Outcome == failsAt) { throw new InvalidOperationException("status unavailable"); } };
        await using var c = await Ready();
        await PressHolder(c, "req-holder-0030");
        await c.DeliveredAsync();
        await Pass(c);
        Assert.Equal("started", Outcome()["outcome"]!.GetValue<string>());
        await PressHolder(c, "req-holder-0031");
        await c.DeliveredAsync();
        await Pass(c);
        Assert.Equal(2, launchedCount);
        Assert.Contains(log, l => l.Contains("launch status publication failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_launch_holder_expires_when_its_finished_note_cannot_be_published()
    {
        await using var c = await Ready();
        ha.PublishFailsFor = (topic, payload) => topic == HaContract.LaunchResultTopic(Slug) && payload.Length == 0;
        await PressHolder(c, "req-holder-0040");
        await c.DeliveredAsync();
        await Pass(c);
        await Pass(c, 600);
        ha.PublishFailsFor = null;
        await PressHolder(c, "req-holder-0041");
        await c.DeliveredAsync();
        await Pass(c);
        Assert.Equal(2, launchedCount);
        Assert.Single(log, l => l.Contains("launch holder expired request=req-holder-0040", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_launch_holder_completion_grace_is_bounded_when_control_refresh_keeps_failing()
    {
        await using var c = await Ready();
        await PressHolder(c, "req-holder-0045");
        await c.DeliveredAsync();
        offered = offered with { Defaults = offered.Defaults with { Agent = "claude" } };
        ha.PublishFailsFor = (topic, _) => topic.EndsWith("/config", StringComparison.Ordinal);
        await Pass(c, 601);
        Assert.DoesNotContain(log, l => l.Contains("launch holder expired", StringComparison.Ordinal));
        await Pass(c, 31);
        Assert.Single(log, l => l.Contains("launch holder expired request=req-holder-0045", StringComparison.Ordinal));
        ha.PublishFailsFor = null;
        await Pass(c, 31);
        await PressHolder(c, "req-holder-0046");
        await c.DeliveredAsync();
        await Pass(c);
        Assert.Equal(2, launchedCount);
    }

    [Fact]
    public async Task A_launch_holder_uses_the_configured_timeout()
    {
        var result = HeldResult();
        await using var c = new HaConnector(new HaConnectorOptions
        {
            MachineName = Machine, Version = "0.1.0", FieldPinDelay = TimeSpan.Zero,
            SelectDelay = TimeSpan.Zero, LaunchHolderTimeout = TimeSpan.FromSeconds(5),
        }, ha, sessions, () => null, log: log.Add, time: time,
            launch: new HaLauncher(() => true, _ => Task.FromResult(offered), (_, _) => result.Task));
        try
        {
            await Pass(c);
            await Pass(c, 2);
            await Pass(c, 6);
            await PressHolder(c, "req-holder-0050");
            await Pass(c, 4);
            Assert.DoesNotContain(log, l => l.Contains("launch holder expired", StringComparison.Ordinal));
            await Pass(c);
            Assert.Contains(log, l => l.Contains("launch holder expired request=req-holder-0050 agent=copilot folder=scratch ageSeconds=5", StringComparison.Ordinal));
        }
        finally { result.TrySetResult(HolderStarted); await c.DeliveredAsync(); }
    }
}
