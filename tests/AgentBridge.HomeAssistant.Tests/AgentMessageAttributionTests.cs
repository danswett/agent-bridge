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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_full_attribution_queue_refuses_only_that_reply_and_keeps_serving_other_sessions(bool box, bool person)
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        var events = f.CopilotSession(id, 100);
        var otherEvents = f.CopilotSession(other, 101);
        Fixture.Append(events, Copilot.User("Owner prompt", 1));
        Fixture.Append(otherEvents, Copilot.User("Another task", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        f.Processes.Run(AgentKind.Copilot, 101);
        var drivers = new SessionDrivers();
        await using var source = f.Source(drivers: drivers);
        await source.RefreshAsync();
        var ha = new FakeHomeAssistant();
        var replies = new List<HaReply>();
        await using var connector = new HaConnector(new HaConnectorOptions
        {
            MachineName = "Fixture machine", Version = "0.1.0",
            StateFile = Path.Combine(f.Root, "ha-connector.json"), Drivers = drivers,
            AgentUserIds = ["agent-user"], FieldPinDelay = TimeSpan.Zero, SelectDelay = TimeSpan.Zero,
        }, ha, source, () => null, time: f.Time,
            answer: (_, _) => Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)),
            reply: (reply, _) => { replies.Add(reply); return Task.FromResult(new ReplyResult(AnswerOutcome.Unconfirmed)); });
        await connector.TickAsync();
        for (var i = 0; i < HistoryLimits.Kept; i++) { drivers.For(id).ArmAgent(f.Time.GetUtcNow(), "Agent", "pending " + i, "Agent"); }
        var generation = drivers.For(id).Generation;
        var node = HaContract.NodeId(id);
        if (box)
        {
            ha.Type(SessionEntities.Reply(node), "refused");
            connector.Observe(ha.Press(SessionEntities.Submit(node), person ? "person-user" : "agent-user"));
        }
        else { connector.Observe(ha.SendFromCard(node, "refused", driver: "agent", rid: "full")); }
        connector.Observe(ha.SendFromCard(HaContract.NodeId(other), "still served", driver: "agent"));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        await connector.DeliveredAsync();
        Assert.Equal(other, Assert.Single(replies).SessionId);
        Assert.Equal(person ? generation + 1 : generation, drivers.For(id).Generation);
        Assert.Contains(ha.To(HaContract.Topics(node).ActivityState), p => p.Payload == "Reply NOT sent");
        Assert.Contains(ha.To(HaContract.Topics(node).ActivityAttributes), p => p.Payload.Contains("Too many pending agent prompt attributions", StringComparison.Ordinal));
        if (!box)
        {
            Assert.Contains(ha.To(HaContract.Topics(node).ActivityAttributes),
                p => p.Payload.Contains("\"outcome\":\"refused\"", StringComparison.Ordinal));
        }
        await connector.TickAsync();
        Assert.Single(ha.To(HaContract.Topics(node).ActivityState), p => p.Payload == "Reply NOT sent");
    }

    // A person's box words take one attribution slot, not two (#5309).
    [Fact]
    public async Task A_persons_first_press_is_sent_with_one_attribution_slot_left()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var events = f.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("Owner prompt", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        var drivers = new SessionDrivers();
        await using var source = f.Source(drivers: drivers);
        await source.RefreshAsync();
        var ha = new FakeHomeAssistant();
        var replies = new List<HaReply>();
        await using var connector = new HaConnector(new HaConnectorOptions
        {
            MachineName = "Fixture machine", Version = "0.1.0",
            StateFile = Path.Combine(f.Root, "ha-connector.json"), Drivers = drivers,
            AgentUserIds = ["agent-user"], FieldPinDelay = TimeSpan.Zero, SelectDelay = TimeSpan.Zero,
        }, ha, source, () => null, time: f.Time,
            answer: (_, _) => Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)),
            reply: (reply, _) => { replies.Add(reply); return Task.FromResult(new ReplyResult(AnswerOutcome.Unconfirmed)); });
        await connector.TickAsync();
        for (var i = 0; i < HistoryLimits.Kept - 1; i++) { drivers.For(id).ArmAgent(f.Time.GetUtcNow(), "Agent", "pending " + i, "Agent"); }
        var node = HaContract.NodeId(id);
        ha.Type(SessionEntities.Reply(node), "the person's words");
        connector.Observe(ha.Press(SessionEntities.Submit(node), "person-user"));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        await connector.DeliveredAsync();
        Assert.Equal("the person's words", Assert.Single(replies).Text);
        Assert.DoesNotContain(ha.To(HaContract.Topics(node).ActivityState), p => p.Payload == "Reply NOT sent");
    }

    [Fact]
    public async Task A_refused_reply_without_a_republished_card_cancels_only_its_original_expectation()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var events = f.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("Owner prompt", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        var drivers = new SessionDrivers();
        await using var source = f.Source(drivers: drivers);
        await source.RefreshAsync();
        var ha = new FakeHomeAssistant();
        string? daemon = null;
        await using var connector = new HaConnector(new HaConnectorOptions
        {
            MachineName = "Fixture machine", Version = "0.1.0",
            StateFile = Path.Combine(f.Root, "ha-connector.json"), Drivers = drivers,
            FieldPinDelay = TimeSpan.Zero, SelectDelay = TimeSpan.Zero,
        }, ha, source, () => daemon, time: f.Time,
            answer: (_, _) => Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)),
            reply: (_, _) => Task.FromResult(new ReplyResult(AnswerOutcome.Refused, "no keys sent")));
        await connector.TickAsync();
        var node = HaContract.NodeId(id);
        connector.Observe(ha.SendFromCard(node, "not sent", driver: "agent"));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        await connector.DeliveredAsync();
        drivers.For(id).ArmAgent(f.Time.GetUtcNow(), "Newer", "newer send", "Newer");
        daemon = "fixture daemon";
        await connector.TickAsync();
        daemon = null;
        ha.PublishFailsFor = (topic, _) => topic == HaContract.DiscoveryTopic("sensor", node, "status");
        await connector.TickAsync();
        ha.PublishFailsFor = null;
        f.Time.Advance(TimeSpan.FromMinutes(11));
        Fixture.Append(events, Copilot.User("not sent", 10), Copilot.User("newer send", 11));
        await source.RefreshAsync();
        var history = await source.HistoryAsync(id, null, 20);
        Assert.Null(history.Turns![1].Prompt!.From);
        Assert.Equal((UserMessageFrom.Agent, "Newer"), (history.Turns[2].Prompt!.From, history.Turns[2].Prompt!.Label));
    }

    // A definite refusal is cancelled when it is known, even while the connector is paused and
    // tells no card: an owner's identical words later are the owner's.
    [Fact]
    public async Task A_refusal_while_the_connector_is_paused_cancels_its_expectation_at_once()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var events = f.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("Owner prompt", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        var drivers = new SessionDrivers();
        await using var source = f.Source(drivers: drivers);
        await source.RefreshAsync();
        var ha = new FakeHomeAssistant();
        string? daemon = null;
        var go = new TaskCompletionSource();
        await using var connector = new HaConnector(new HaConnectorOptions
        {
            MachineName = "Fixture machine", Version = "0.1.0",
            StateFile = Path.Combine(f.Root, "ha-connector.json"), Drivers = drivers,
            FieldPinDelay = TimeSpan.Zero, SelectDelay = TimeSpan.Zero,
        }, ha, source, () => daemon, time: f.Time,
            answer: (_, _) => Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)),
            reply: async (_, _) => { await go.Task; return new ReplyResult(AnswerOutcome.Refused, "no keys sent"); });
        await connector.TickAsync();
        connector.Observe(ha.SendFromCard(HaContract.NodeId(id), "not sent", driver: "agent"));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        daemon = "fixture daemon";
        go.SetResult();
        await connector.DeliveredAsync();
        await connector.TickAsync();
        f.Time.Advance(TimeSpan.FromMinutes(11));
        Fixture.Append(events, Copilot.User("not sent", 10));
        await source.RefreshAsync();
        Assert.Null(source.Get(id)!.Activity.UserMessageFrom);
        Assert.All((await source.HistoryAsync(id, null, 20)).Turns!, turn => Assert.Null(turn.Prompt?.From));
    }

    // A person's box words compete for their prompt even when an agent armed while the box was read.
    [Fact]
    public async Task A_persons_box_words_stay_the_persons_when_an_agent_arms_during_the_box_read()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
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
            StateFile = Path.Combine(f.Root, "ha-connector.json"), Drivers = drivers,
            AgentUserIds = ["agent-user"], FieldPinDelay = TimeSpan.Zero, SelectDelay = TimeSpan.Zero,
        }, ha, source, () => null, time: f.Time,
            answer: (_, _) => Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)),
            reply: (reply, _) => { Fixture.Append(events, Copilot.User(reply.Text!, 10)); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); });
        await connector.TickAsync();
        var node = HaContract.NodeId(id);
        ha.Type(SessionEntities.Reply(node), "same words");
        connector.Observe(ha.Press(SessionEntities.Submit(node), "person-user"));
        ha.AfterRead = entity =>
        {
            if (entity != SessionEntities.Reply(node)) { return; }
            ha.AfterRead = null;
            drivers.For(id).ArmAgent(f.Time.GetUtcNow(), "Agent", "same words", "Agent");
        };
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        await connector.DeliveredAsync();
        await source.RefreshAsync();
        Assert.Null(ha.AfterRead);
        Assert.Null(source.Get(id)!.Activity.UserMessageFrom);
        Assert.All((await source.HistoryAsync(id, null, 20)).Turns!, turn => Assert.Null(turn.Prompt?.From));
    }

    // A press that waited for its words arms the driver it will clean up, even if the session's
    // driver was replaced while the box was read: a refusal leaves the replacement unarmed.
    [Fact]
    public async Task A_waiting_press_refused_after_its_driver_was_replaced_leaves_the_replacement_unarmed()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var events = f.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("Owner prompt", 1));
        f.Processes.Run(AgentKind.Copilot, 100);
        var drivers = new SessionDrivers();
        await using var source = f.Source(drivers: drivers);
        await source.RefreshAsync();
        var ha = new FakeHomeAssistant();
        var sent = 0;
        await using var connector = new HaConnector(new HaConnectorOptions
        {
            MachineName = "Fixture machine", Version = "0.1.0",
            StateFile = Path.Combine(f.Root, "ha-connector.json"), Drivers = drivers, ReplyCommitWait = TimeSpan.Zero,
            AgentUserIds = ["agent-user"], FieldPinDelay = TimeSpan.Zero, SelectDelay = TimeSpan.Zero,
        }, ha, source, () => null, time: f.Time,
            answer: (_, _) => Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)),
            reply: (_, _) => { sent++; return Task.FromResult(new ReplyResult(AnswerOutcome.Refused, "no keys sent")); });
        await connector.TickAsync();
        var node = HaContract.NodeId(id);
        connector.Observe(ha.Press(SessionEntities.Submit(node), "person-user"));
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        connector.Observe(ha.Type(SessionEntities.Reply(node), "words"));
        ha.AfterRead = entity =>
        {
            if (entity != SessionEntities.Reply(node)) { return; }
            ha.AfterRead = null;
            drivers.Forget(id);
        };
        f.Time.Advance(TimeSpan.FromSeconds(1));
        await connector.TickAsync();
        await connector.DeliveredAsync();
        await connector.TickAsync();
        Assert.Null(ha.AfterRead);
        Assert.Equal(1, sent);
        Assert.Null(drivers.For(id).PendingAt);
    }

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
