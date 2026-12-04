using System.Text.Json.Nodes;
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

    [Fact]
    public Task An_unusable_card_does_not_clear_an_earlier_agent_message_waiting_to_be_read() =>
        AssertReply(false, unusableCard: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task A_refused_HA_send_is_forgotten_after_its_arm_is_superseded_or_consumed(bool consume, bool beforeDelivery) =>
        AssertReply(false, refuse: true, consume: consume, beforeDelivery: beforeDelivery);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_empty_HA_box_cannot_cancel_a_newer_sends_arm_or_attribution(bool published)
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var node = HaContract.NodeId(id);
        var events = f.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("Owner prompt", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        var drivers = new SessionDrivers();
        await using var source = f.Source(drivers: drivers);
        await source.RefreshAsync();
        var ha = new FakeHomeAssistant();
        await using var connector = new HaConnector(new HaConnectorOptions
        {
            MachineName = "Fixture machine", Version = "0.1.0",
            StateFile = Path.Combine(f.Root, "ha-connector.json"),
            Drivers = drivers, AgentUserIds = ["agent-user"],
            FieldPinDelay = TimeSpan.Zero, SelectDelay = TimeSpan.Zero, ReplyCommitWait = TimeSpan.Zero,
        }, ha, source, () => null, time: f.Time,
            answer: (_, _) => Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)),
            reply: (_, _) => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)));
        await connector.TickAsync();
        if (published)
        {
            connector.Observe(ha.SendFromCard(node, "Earlier message", driver: "agent"));
            f.Time.Advance(TimeSpan.FromSeconds(1));
            await connector.TickAsync();
            await connector.DeliveredAsync();
            await connector.TickAsync();
        }
        var before = drivers.For(id).Generation;
        ha.AfterRead = entity =>
        {
            if (entity != SessionEntities.Reply(node) || drivers.For(id).Generation == before) { return; }
            ha.AfterRead = null;
            drivers.For(id).ArmAgent(f.Time.GetUtcNow(), "Lite", "Newer message", "Lite");
        };
        connector.Observe(ha.Press(SessionEntities.Submit(node), "agent-user"));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        Assert.Null(ha.AfterRead);
        Assert.Equal("Lite", drivers.For(id).Principal);
        Assert.NotNull(drivers.For(id).PendingAt);
        Fixture.Append(events, Copilot.User("Newer message", 10));
        await source.RefreshAsync();
        Assert.Equal("Lite", source.Get(id)!.Activity.UserMessageLabel);
        Assert.Equal("Lite", (await source.HistoryAsync(id, null, 1)).Turns![0].Prompt!.Label);
    }

    static async Task AssertReply(bool multiple, string sender = "SG Sender", string expectedPrincipal = "SG Sender", bool historyReload = false, bool unusableCard = false,
        bool refuse = false, bool consume = false, bool beforeDelivery = false)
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
            reply: async (reply, _) =>
            {
                if (refuse)
                {
                    if (consume)
                    {
                        Fixture.Append(events, Copilot.User("Owner meanwhile", 5));
                        await source.RefreshAsync();
                        Assert.Null(drivers.For(id).PendingAt);
                    }
                    else if (!beforeDelivery) { drivers.For(id).ArmAgent(f.Time.GetUtcNow(), "Lite", "Newer message", "Lite"); }
                    return new ReplyResult(AnswerOutcome.Busy);
                }
                Fixture.Append(events, Copilot.User(reply.Text!, 10), Copilot.TurnStart(11), Copilot.TurnEnd(12));
                if (multiple) { Fixture.Append(events, Copilot.User(reply.Text!, 20), Copilot.TurnStart(21), Copilot.TurnEnd(22)); }
                return new ReplyResult(AnswerOutcome.Delivered);
            });
        await connector.TickAsync();
        if (beforeDelivery)
        {
            ha.BeforePublish = _ =>
            {
                if (drivers.For(id).PendingAt is null) { return; }
                ha.BeforePublish = null;
                drivers.For(id).ArmAgent(f.Time.GetUtcNow(), "Lite", "Newer message", "Lite");
            };
        }
        connector.Observe(ha.SendFromCard(HaContract.NodeId(id), "Agent message", driver: "agent", rid: "fixture-reply", sender: sender));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        await connector.DeliveredAsync();
        if (refuse)
        {
            f.Time.Advance(TimeSpan.FromSeconds(1));
            await connector.TickAsync();
            if (!consume)
            {
                Fixture.Append(events, Copilot.User("Newer message", 8));
                await source.RefreshAsync();
                Assert.Equal("Lite", source.Get(id)!.Activity.UserMessageLabel);
            }
            f.Time.Advance(TimeSpan.FromMinutes(11));
            Fixture.Append(events, Copilot.User("Agent message", 10));
            await source.RefreshAsync();
            Assert.Null(source.Get(id)!.Activity.UserMessageFrom);
            Assert.Null((await source.HistoryAsync(id, null, 1)).Turns![0].Prompt!.From);
            return;
        }
        if (unusableCard)
        {
            connector.Observe(ha.SendFromCard(HaContract.NodeId(id), "", driver: "agent", rid: "invalid",
                images: new JsonArray(new JsonObject())));
            f.Time.Advance(TimeSpan.FromSeconds(1));
            await connector.TickAsync();
        }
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
