using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using Xunit;

public sealed class AgentMessageAttributionTests
{
    [Fact]
    public Task Host_armed_reply_card_keeps_the_sending_session_principal() => AssertReply(false);

    [Fact]
    public Task Host_armed_reply_card_cleans_and_bounds_the_sending_session_principal() =>
        AssertReply(false, "\u202eSG\u0001 Sender\r\n\t  " + new string('x', 80), "SG Sender " + new string('x', 54));

    [Fact]
    public Task Host_armed_reply_card_bounds_a_multibyte_sender_to_the_principal_byte_limit() =>
        AssertReply(false, new string('\u754c', 64), new string('\u754c', 42));

    [Fact]
    public Task Host_armed_reply_card_does_not_claim_two_matching_prompts_read_together() => AssertReply(true);

    [Fact]
    public Task Host_armed_reply_history_reload_keeps_the_sender_after_the_driver_and_prompt_change() =>
        AssertReply(false, historyReload: true);

    [Theory]
    [InlineData(AnswerOutcome.Refused)]
    [InlineData(AnswerOutcome.Delivered)]
    [InlineData(AnswerOutcome.Unconfirmed)]
    public async Task A_reply_finishing_during_an_HA_pause_cleans_only_definitely_failed_expectations(AnswerOutcome outcome)
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var events = f.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("Owner prompt", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        var drivers = new SessionDrivers();
        await using var source = f.Source(drivers: drivers);
        await source.RefreshAsync();
        var ha = new FakeHomeAssistant();
        var release = new TaskCompletionSource<ReplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? daemon = null;
        await using var connector = Connector(f, ha, source, drivers, () => daemon, (_, _) => release.Task);
        await connector.TickAsync();
        connector.Observe(ha.SendFromCard(HaContract.NodeId(id), "Original message", driver: "agent", rid: "paused-reply", sender: "Original"));
        await connector.TickAsync();
        var drive = drivers.For(id);
        var newer = drive.ArmAgent(f.Time.GetUtcNow(), "Newer", "Newer message", "Newer");
        var pending = drive.PendingAt;
        daemon = "agent-ha-bridge is running";
        await connector.TickAsync();
        release.SetResult(new ReplyResult(outcome));
        await connector.DeliveredAsync();
        await connector.TickAsync();
        Assert.Equal(newer.Generation, drive.Generation);
        Assert.Equal(pending, drive.PendingAt);

        f.Time.Advance(TimeSpan.FromMinutes(11));
        Fixture.Append(events, Copilot.User("Original message", 10), Copilot.User("Newer message", 11));
        await source.RefreshAsync();
        var history = await source.HistoryAsync(id, null, 20);
        var original = Assert.Single(history.Turns!, t => t.Prompt?.Text == "Original message").Prompt!;
        Assert.Equal(outcome == AnswerOutcome.Refused ? null : UserMessageFrom.Agent, original.From);
        Assert.Equal(outcome == AnswerOutcome.Refused ? null : "Original", original.Label);
        var latest = Assert.Single(history.Turns!, t => t.Prompt?.Text == "Newer message").Prompt!;
        Assert.Equal((UserMessageFrom.Agent, "Newer"), (latest.From, latest.Label));
    }

    [Fact]
    public async Task A_failed_reply_sent_publish_retried_late_cannot_renew_an_expired_arm()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var events = f.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("Owner prompt", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        var drivers = new SessionDrivers();
        await using var source = f.Source(drivers: drivers);
        await source.RefreshAsync();
        var ha = new FakeHomeAssistant();
        await using var connector = Connector(f, ha, source, drivers, () => null,
            (_, _) => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)));
        await connector.TickAsync();
        connector.Observe(ha.SendFromCard(HaContract.NodeId(id), "Queued message", driver: "agent", rid: "retry-reply", sender: "Original"));
        await connector.TickAsync();
        await connector.DeliveredAsync();
        ha.PublishFailsFor = (_, payload) => payload == "Reply sent";
        await connector.TickAsync();
        var completed = drivers.For(id).PendingAt;
        Assert.NotNull(completed);

        f.Time.Advance(TimeSpan.FromMinutes(11));
        ha.PublishFailsFor = null;
        await connector.TickAsync();
        Assert.Equal(completed, drivers.For(id).PendingAt);
        Fixture.Append(events, Copilot.User("Owner's next prompt", 10), Copilot.TurnStart(11));
        await source.RefreshAsync();
        Assert.Null(source.Get(id)!.Driver);
        Assert.Null(source.Get(id)!.Activity.UserMessageFrom);
    }

    static HaConnector Connector(Fixture f, FakeHomeAssistant ha, ISessionSource source, SessionDrivers drivers,
        Func<string?> daemon, Func<HaReply, CancellationToken, Task<ReplyResult>> reply) => new(new HaConnectorOptions
        {
            MachineName = "Fixture machine",
            Version = "0.1.0",
            StateFile = Path.Combine(f.Root, "ha-connector.json"),
            Drivers = drivers,
            FieldPinDelay = TimeSpan.Zero,
            SelectDelay = TimeSpan.Zero,
        }, ha, source, daemon, time: f.Time,
            answer: (_, _) => Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)), reply: reply);

    static async Task AssertReply(bool multiple, string sender = "SG Sender", string expectedPrincipal = "SG Sender", bool historyReload = false)
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var events = f.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("Owner prompt", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        var drivers = new SessionDrivers();
        await using var source = f.Source(drivers: drivers);
        await source.RefreshAsync();
        var ha = new FakeHomeAssistant();
        await using var connector = new HaConnector(new HaConnectorOptions
        {
            MachineName = "Fixture machine",
            Version = "0.1.0",
            StateFile = Path.Combine(f.Root, "ha-connector.json"),
            Drivers = drivers,
            FieldPinDelay = TimeSpan.Zero,
            SelectDelay = TimeSpan.Zero,
        }, ha, source, () => null, time: f.Time,
            answer: (_, _) => Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)),
            reply: (reply, _) =>
            {
                Fixture.Append(events, Copilot.User(reply.Text!, 10), Copilot.TurnStart(11), Copilot.TurnEnd(12));
                if (multiple) { Fixture.Append(events, Copilot.User(reply.Text!, 20), Copilot.TurnStart(21), Copilot.TurnEnd(22)); }
                return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
            });
        await connector.TickAsync();
        connector.Observe(ha.SendFromCard(HaContract.NodeId(id), "Agent message", driver: "agent", rid: "fixture-reply", sender: sender));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        await connector.DeliveredAsync();
        await source.RefreshAsync();

        if (multiple)
        {
            // Matching words cannot decide which of two prompts an agent sent.
            Assert.Null(source.Get(id)!.Activity.UserMessageFrom);
            var history = await source.HistoryAsync(id, null, 20);
            var prompts = history.Turns!.Where(turn => turn.Prompt?.Text == "Agent message").ToList();
            Assert.Equal(2, prompts.Count);
            Assert.All(prompts, turn => Assert.Null(turn.Prompt!.From));
        }
        else
        {
            var live = source.Get(id)!;
            Assert.Equal(UserMessageFrom.Agent, live.Activity.UserMessageFrom);
            Assert.Equal(DriverKind.Agent, live.Driver);
            Assert.Equal(expectedPrincipal, live.DriverPrincipal);
            var expectedLabel = Limits.KeepStart(expectedPrincipal, Limits.UserMessageLabel);
            if (!historyReload) { Assert.Equal(expectedLabel, live.Activity.UserMessageLabel); }
            else
            {
                var first = await source.HistoryAsync(id, null, 20);
                Assert.Equal(expectedLabel, Assert.Single(first.Turns!, turn => turn.Prompt?.Text == "Agent message").Prompt!.Label);
                drivers.For(id).Answered(SessionDrivers.Agent, "Later driver");
                await source.RefreshAsync();
                Assert.Equal(expectedLabel, source.Get(id)!.Activity.UserMessageLabel);
                Fixture.Append(events, Copilot.User("Owner's later prompt", 30), Copilot.TurnStart(31), Copilot.TurnEnd(32));
                await source.RefreshAsync();
                var reloaded = await source.HistoryAsync(id, null, 20);
                var recorded = Assert.Single(reloaded.Turns!, turn => turn.Prompt?.Text == "Agent message").Prompt!;
                Assert.Equal(UserMessageFrom.Agent, recorded.From);
                Assert.Equal(expectedLabel, recorded.Label);
                Assert.Null(Assert.Single(reloaded.Turns!, turn => turn.Prompt?.Text == "Owner's later prompt").Prompt!.Label);
            }
        }
    }
}
