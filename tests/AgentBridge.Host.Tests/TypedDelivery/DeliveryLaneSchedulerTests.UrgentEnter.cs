using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    [Theory]
    [InlineData("busy")]
    [InlineData("question")]
    [InlineData("turn-end")]
    [InlineData("ended")]
    [InlineData("restarted")]
    [InlineData("draft")]
    [InlineData("uncertain")]
    [InlineData("trust")]
    [InlineData("permission")]
    [InlineData("shell")]
    [InlineData("vim")]
    [InlineData("narrow")]
    [InlineData("unknown-submit")]
    [InlineData("attach-question")]
    [InlineData("attach-permission")]
    [InlineData("budget-free")]
    [InlineData("budget-spent")]
    [InlineData("budget-idle")]
    [InlineData("budget-fence")]
    [InlineData("budget-unknown")]
    [InlineData("budget-partial")]
    [InlineData("budget-nonqueued")]
    public async Task An_owner_paste_waiting_for_a_redraw_submits_once_without_waiting_for_the_busy_turn(string mode)
    {
        using var fixture = new Fixture();
        const string id = "77777777-7777-4777-8777-777777777777";
        const string working = " Working \u00B7 Interactive \u00B7 esc interrupt";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Working, source.GetForDelivery(id)!.Status);
        var console = new BatchConsole(events, "", "") { Width = 300, Footer = working };
        // A transient, unanchored redraw after the complete paste proves no Enter went.
        console.AfterPaste = () => console.Footer = "redrawing";
        if (mode == "unknown-submit")
        { console.AfterPaste = null; console.InterruptSubmit = true; console.SubmitUnknown = true; }
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions
            {
                CopilotHome = fixture.CopilotHome,
                PlatformSupported = true,
                PreRead = false,
                ConfirmTimeout = TimeSpan.Zero,
                Time = fixture.Time,
            });
        var budget = mode.StartsWith("budget-", StringComparison.Ordinal);
        if (mode is "budget-spent" or "budget-nonqueued") { Assert.True(replier.Steers.TrySpend(id)); }
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true, CopilotBusyQueue = budget },
            () => true, gate, replier, LaneScreens.Create(source, console, fixture.Time),
            Path.Combine(fixture.Root, "profile"), _ => { }, fixture.Time);
        var owner = new OwnerReplyQueue(lane, source, replier, console, () => "account", _ => true, () => null, _ => null);
        var proof = new OwnerReplyAuthority("person", Local: true);
        var request = new ReplyRequest
        {
            Id = id,
            Request = Guid.NewGuid().ToString(),
            Text = "owner urgent words",
            IntentSource = () => ReplyIntent.Steer,
        };
        if (!OperatingSystem.IsWindows())
        {
            await OwnerLaneDeclinesWithoutDpapi(owner, request, proof, console);
            return;
        }
        Assert.Equal(AnswerOutcome.Queued, (await owner.OfferAsync(request, proof, () => true))!.Outcome);
        var scheduler = lane.Resolve().Scheduler!;
        await lane.Screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var typed = console.Text;
        Assert.Contains(request.Text!, typed);
        Assert.Equal(0, console.Submits);
        console.AfterPaste = null;
        console.Footer = working;

        if (mode == "question")
        {
            Fixture.Append(events, Copilot.ToolStart("q", "ask_user",
                new { message = "Which?", requestedSchema = new { properties = new { pick = new { type = "string" } } } }, 3));
            await source.RefreshAsync();
            await lane.Screens.RefreshAsync(id);
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
            Assert.Equal((typed, 0), (console.Text, console.Submits));
            Fixture.Append(events, Copilot.ToolDone("q", 4));
        }
        if (mode is "turn-end" or "budget-idle")
        {
            Fixture.Append(events, Copilot.TurnEnd(5));
            console.Footer = null;
        }
        if (mode == "ended") { fixture.Processes.Exit(AgentKind.Copilot, 100); }
        if (mode == "restarted") { fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0.AddSeconds(1)); }
        if (mode == "draft") { console.Text += " person's edit"; }
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (mode == "uncertain") { gate.MarkWorkerUncertain(worker.Task); }
        if (mode is "trust" or "permission")
        { console.Footer = mode == "trust" ? "Do you trust this folder?" : "Allow this command?"; }
        if (mode == "shell") { console.Footer = " Shell \u00B7 esc interrupt"; }
        if (mode == "vim") { console.Footer = " -- NORMAL -- \u00B7 esc interrupt"; }
        if (mode == "narrow") { console.Width = 60; }
        if (mode is "attach-question" or "attach-permission" or "budget-fence")
        {
            console.Attached = () =>
            {
                Fixture.Append(events, mode == "attach-question"
                    ? Copilot.ToolStart("q", "ask_user", new { message = "Which?" }, 6)
                    : Copilot.Event("permission.requested", new { requestId = "r", permissionRequest = new { kind = "shell" } }, 6));
                console.Attached = null;
            };
        }
        if (mode is "budget-unknown" or "budget-partial")
        { console.InterruptSubmit = true; console.SubmitUnknown = mode == "budget-unknown"; }
        await source.RefreshAsync();
        await lane.Screens.RefreshAsync(id);
        var safe = mode is "busy" or "question" or "turn-end" or "budget-free" or "budget-spent" or "budget-idle" or "budget-nonqueued";
        var submits = safe || mode == "budget-nonqueued" ? 1 : 0;
        await scheduler.DeliverNextAsync(id);
        Assert.Equal(submits, console.Submits);
        if (budget)
        {
            if (submits > 0) { Assert.Equal(SubmitKey.Enter, console.LastSubmit); }
            Assert.Equal(mode is "budget-spent" or "budget-nonqueued" ? 1 : 0, replier.Steers.Count);
        }
        Assert.Null(console.Cleared);
        Assert.Equal(mode == "draft" ? typed + " person's edit" : typed, console.Text);
        var again = await owner.OfferAsync(request, proof, () => true);
        Assert.Equal(safe ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed, again!.Outcome);
        await lane.Screens.RefreshAsync(id);
        await scheduler.DeliverNextAsync(id);
        Assert.Equal(submits, console.Submits);
        if (mode is "attach-question" or "attach-permission" or "budget-fence")
        {
            Fixture.Append(events, mode == "attach-question" ? Copilot.ToolDone("q", 7)
                : Copilot.Event("permission.completed", new { requestId = "r", result = new { kind = "cancelled" } }, 7));
            await source.RefreshAsync();
            await lane.Screens.RefreshAsync(id);
            await scheduler.DeliverNextAsync(id);
            Assert.Equal((typed, 1, SubmitKey.Enter, 0), (console.Text, console.Submits, console.LastSubmit, replier.Steers.Count));
            Assert.Equal(AnswerOutcome.Delivered, (await owner.OfferAsync(request, proof, () => true))!.Outcome);
            await lane.Screens.RefreshAsync(id);
            await scheduler.DeliverNextAsync(id);
            Assert.Equal((typed, 1), (console.Text, console.Submits));
        }
        worker.TrySetResult();
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("normal")]
    [InlineData("partial")]
    [InlineData("person")]
    [InlineData("unknown")]
    [InlineData("question")]
    [InlineData("restarted")]
    [InlineData("revoked")]
    [InlineData("attach-revoked")]
    [InlineData("attach-person")]
    public async Task An_owner_can_reach_a_busy_session_past_bridge_owned_unsent_text_but_never_a_persons_draft(string mode)
    {
        using var fixture = new Fixture();
        const string id = "77777777-7777-4777-8777-777777777777";
        const string working = " Working \u00B7 Interactive \u00B7 esc interrupt";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        if (mode != "owner") { Fixture.Append(events, Copilot.TurnEnd(3)); }
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        if (mode == "owner") { Assert.Equal(SessionStatus.Working, source.GetForDelivery(id)!.Status); }
        var console = new BatchConsole(events, "", "") { Width = 300 };
        console.AfterPaste = () => console.Footer = "redrawing";
        if (mode == "partial") { console.InterruptPaste = true; }
        if (mode == "unknown")
        { console.AfterPaste = null; console.InterruptSubmit = true; console.SubmitUnknown = true; }
        var observedSubmits = 0;
        console.AfterInject = () =>
        {
            if (console.Submits > observedSubmits) { observedSubmits = console.Submits; console.Text = ""; }
        };
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions
            {
                CopilotHome = fixture.CopilotHome,
                PlatformSupported = true,
                PreRead = false,
                ConfirmTimeout = TimeSpan.Zero,
                Time = fixture.Time,
            });
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true, CopilotBusyQueue = true },
            () => true, gate, replier, LaneScreens.Create(source, console, fixture.Time),
            Path.Combine(fixture.Root, "profile"), _ => { }, fixture.Time);
        var authorized = true;
        var owner = new OwnerReplyQueue(lane, source, replier, console, () => "account", _ => authorized, () => null, _ => null);
        var proof = new OwnerReplyAuthority("person", Local: true);
        var original = Guid.NewGuid();
        var first = new ReplyRequest { Id = id, Request = original.ToString(), Text = "bridge unsent words", IntentSource = () => ReplyIntent.Steer };
        if (!OperatingSystem.IsWindows())
        {
            await OwnerLaneDeclinesWithoutDpapi(owner, first, proof, console);
            return;
        }
        if (mode == "owner") { Assert.Equal(AnswerOutcome.Queued, (await owner.OfferAsync(first, proof, () => true))!.Outcome); }
        else { Assert.Equal(DeliveryOfferState.Pending, lane.Offer(original, id, new("agent"), first.Text!, () => true).State); }
        var scheduler = lane.Resolve().Scheduler!;
        await lane.Screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var typed = console.Text;
        Assert.NotEmpty(typed);
        Assert.Equal(0, console.Submits);
        console.AfterPaste = null;
        console.Footer = working;
        Fixture.Append(events, Copilot.TurnStart(4));
        await source.RefreshAsync();
        if (mode == "person") { console.Text += " person's edit"; }
        var next = first with { Request = Guid.NewGuid().ToString(), Text = "owner reach the chief now" };
        Assert.Equal(AnswerOutcome.Queued, (await owner.OfferAsync(next, proof, () => true))!.Outcome);
        Assert.True(replier.Steers.TrySpend(id));
        if (mode == "revoked") { authorized = false; }
        if (mode == "restarted") { fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0.AddSeconds(1)); }
        if (mode == "question") { Fixture.Append(events, Copilot.Event("permission.requested", new { requestId = "r", permissionRequest = new { kind = "shell" } }, 5)); }
        console.Attached = mode switch
        {
            "attach-revoked" => () => authorized = false,
            "attach-person" => () => console.Text += " person's edit",
            _ => null,
        };
        await source.RefreshAsync();
        for (var pass = 0; pass < 4; pass++)
        {
            await lane.Screens.RefreshAsync(id);
            await scheduler.DeliverNextAsync(id);
        }
        var safe = mode is "owner" or "normal" or "partial";
        Assert.Equal(safe ? mode == "owner" ? 2 : 1 : 0, console.Submits);
        if (safe)
        {
            Assert.Equal(SubmitKey.Enter, console.LastSubmit);
            Assert.Equal(AnswerOutcome.Delivered, (await owner.OfferAsync(next, proof, () => true))!.Outcome);
            Assert.Equal(mode != "owner", console.Cleared is not null);
            Assert.Equal(SessionStatus.Working, source.GetForDelivery(id)!.Status);
        }
        else
        {
            Assert.Null(console.Cleared);
            Assert.Equal(mode is "person" or "attach-person" ? typed + " person's edit" : typed, console.Text);
            Assert.Equal(mode == "person" ? "foreign-draft" : "composer-unverified", scheduler.ReadDeferral(id)!.LaneError);
        }
        Assert.Equal(1, replier.Steers.Count);
    }

    [Theory]
    [InlineData(ReplyMode.Queue)]
    [InlineData(null)]
    public async Task A_busy_session_takes_an_owners_queue_mode_reply_with_CtrlQ_and_an_urgent_one_with_Enter(ReplyMode? replyMode)
    {
        using var fixture = new Fixture();
        const string id = "77777777-7777-4777-8777-777777777777";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { Width = 300, Footer = " Working \u00B7 Interactive \u00B7 esc interrupt" };
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero, Time = fixture.Time });
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true, CopilotBusyQueue = true },
            () => true, gate, replier, LaneScreens.Create(source, console, fixture.Time),
            Path.Combine(fixture.Root, "profile"), _ => { }, fixture.Time);
        var owner = new OwnerReplyQueue(lane, source, replier, console, () => "account", _ => true, () => null, _ => null);
        var proof = new OwnerReplyAuthority("person", Local: true);
        var request = new ReplyRequest
        { Id = id, Request = Guid.NewGuid().ToString(), Text = "owner words", Mode = replyMode, IntentSource = () => ReplyIntent.Steer };
        if (!OperatingSystem.IsWindows())
        {
            await OwnerLaneDeclinesWithoutDpapi(owner, request, proof, console);
            return;
        }
        Assert.Equal(AnswerOutcome.Queued, (await owner.OfferAsync(request, proof, () => true))!.Outcome);
        var scheduler = lane.Resolve().Scheduler!;
        await lane.Screens.RefreshAsync(id);
        await scheduler.DeliverNextAsync(id);
        Assert.Equal((1, replyMode == ReplyMode.Queue ? SubmitKey.Queue : SubmitKey.Enter, 0),
            (console.Submits, console.LastSubmit, replier.Steers.Count));
        Assert.Equal(SessionStatus.Working, source.GetForDelivery(id)!.Status);
    }

    [Fact]
    public async Task An_owners_queue_mode_reply_is_restored_normal_and_in_lane_order_behind_an_urgent_one()
    {
        using var original = new Fake(dispatch: true);
        var agent = Guid.NewGuid(); var queued = Guid.NewGuid(); var urgent = Guid.NewGuid(); var sender = new DeliverySender("user");
        original.Scheduler.Offer(agent, "target", sender, "agent", () => true);
        original.Scheduler.Offer(queued, "target", Person, "queued", () => true, priority: new());
        original.Scheduler.Offer(urgent, "target", Person, "urgent", () => true);
        using var f = new Fake(original.Records, dispatch: true);
        f.Scheduler.Restore([Saved(agent, "agent", sender), Saved(queued, "queued", Person), Saved(urgent, "urgent", Person)],
            _ => (() => true, () => false));
        for (var i = 0; i < 3; i++) { Assert.Equal(LaneResult.HandedOff, await f.Next()); }
        Assert.Equal([(urgent.ToString(), "urgent"), (agent.ToString(), "normal"), (queued.ToString(), "normal")],
            f.Sent.Select(h => (h.Id, h.Priority)));
    }

    // The lane journal and owner queue keep their state under DPAPI, so off Windows the lane refuses to open
    // and the owner queue declines (null, leaving the legacy path) before reading the screen or typing.
    static async Task OwnerLaneDeclinesWithoutDpapi(OwnerReplyQueue owner, ReplyRequest request, OwnerReplyAuthority proof, BatchConsole console)
    {
        Assert.Null(await owner.OfferAsync(request, proof, () => true));
        Assert.Equal(("", 0), (console.Text, console.Submits));
        Assert.Null(console.Cleared);
    }
}
