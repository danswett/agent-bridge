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
        console.RecordQueue = budget && mode != "budget-nonqueued";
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
        if (mode == "budget-unknown") { console.InterruptSubmit = true; console.SubmitUnknown = true; }
        await source.RefreshAsync();
        await lane.Screens.RefreshAsync(id);
        var safe = mode is "busy" or "question" or "turn-end" or "budget-free" or "budget-spent" or "budget-idle";
        var submits = safe || mode == "budget-nonqueued" ? 1 : 0;
        await scheduler.DeliverNextAsync(id);
        Assert.Equal(submits, console.Submits);
        if (budget)
        {
            if (submits > 0) { Assert.Equal(mode is "budget-spent" or "budget-nonqueued" ? SubmitKey.Queue : SubmitKey.Enter, console.LastSubmit); }
            Assert.Equal(mode is "budget-idle" or "budget-fence", replier.Steers.Count == 0);
        }
        Assert.Null(console.Cleared);
        Assert.Equal(mode == "draft" ? typed + " person's edit" : typed, console.Text);
        var again = await owner.OfferAsync(request, proof, () => true);
        Assert.Equal(safe ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed, again!.Outcome);
        await lane.Screens.RefreshAsync(id);
        await scheduler.DeliverNextAsync(id);
        Assert.Equal(submits, console.Submits);
        worker.TrySetResult();
    }
}
