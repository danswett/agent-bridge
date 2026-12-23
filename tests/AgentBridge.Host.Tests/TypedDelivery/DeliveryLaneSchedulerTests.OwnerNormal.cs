using AgentBridge.Host;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #6850: an owner reply sent as normal (mode=queue) waits in the queueable lane for the turn to end; an urgent one (steer, or
    // no mode: the default for older clients) still reaches the working session now. The lane chosen survives a restart and a retry.
    [Theory]
    [InlineData("queue", false)]
    [InlineData("queue", true)]
    [InlineData("steer", false)]
    [InlineData("absent", false)]
    [InlineData("absent", true)]
    public async Task An_owner_reply_sent_as_normal_waits_for_the_turn_while_urgent_still_steers(string mode, bool restart)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture();
        const string id = "77777777-7777-4777-8777-777777777777";
        const string working = " Working \u00B7 Interactive \u00B7 esc interrupt";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { Width = 300, Footer = working };
        console.AfterPaste = () => console.Footer = "redrawing";
        var folder = Path.Combine(fixture.Root, "profile");
        OwnerReplyQueue? owner = null;
        LaneComposition Open()
        {
            var gate = new DeliveryGate();
            var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
                new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
                    ConfirmTimeout = TimeSpan.Zero, Time = fixture.Time });
            var opened = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true }, () => true, gate, replier,
                LaneScreens.Create(source, console, fixture.Time), folder, _ => { }, fixture.Time);
            owner = new(opened, source, replier, console, () => "account", _ => true, () => null, _ => null);
            return opened;
        }
        var lane = Open();
        try
        {
            var proof = new OwnerReplyAuthority("person", Local: true);
            var request = new ReplyRequest
            {
                Id = id, Request = Guid.NewGuid().ToString(), Text = "owner words",
                Mode = mode switch { "queue" => ReplyMode.Queue, "steer" => ReplyMode.Steer, _ => null },
                IntentSource = () => ReplyIntent.Steer,
            };
            ReplyMode? expected = mode == "queue" ? ReplyMode.Queue : ReplyMode.Steer;
            var accepted = await owner!.OfferAsync(request, proof, () => true);
            Assert.Equal((AnswerOutcome.Queued, expected), (accepted!.Outcome, accepted.Mode));
            if (restart) { lane.Dispose(); lane = Open(); }
            // A retry reports the lane the first offer took, whatever mode it carries now.
            var retried = await owner!.OfferAsync(request with { Mode = mode == "queue" ? null : ReplyMode.Queue }, proof, () => true);
            Assert.Equal((AnswerOutcome.Queued, expected), (retried!.Outcome, retried.Mode));
            var scheduler = lane.Resolve().Scheduler!;
            await lane.Screens.RefreshAsync(id);
            await scheduler.DeliverNextAsync(id);
            if (mode != "queue")
            {
                Assert.Contains(request.Text!, console.Text);
                return;
            }
            // Normal: nothing reaches the working session; the reply waits, never dropped, until the turn ends.
            Assert.Equal(("", 0), (console.Text, console.Submits));
            Assert.Equal(AnswerOutcome.Queued, (await owner!.OfferAsync(request, proof, () => true))!.Outcome);
            Fixture.Append(events, Copilot.TurnEnd(3));
            console.Footer = null; console.AfterPaste = null;
            await source.RefreshAsync();
            await lane.Screens.RefreshAsync(id);
            await scheduler.DeliverNextAsync(id);
            fixture.Time.Advance(ReplyService.SettleTime);
            await lane.Screens.RefreshAsync(id);
            await scheduler.DeliverNextAsync(id);
            Assert.Equal((request.Text, 1), (console.Text, console.Submits));
            var delivered = await owner!.OfferAsync(request, proof, () => true);
            Assert.Equal((AnswerOutcome.Delivered, (ReplyMode?)ReplyMode.Queue), (delivered!.Outcome, delivered.Mode));
        }
        finally { lane.Dispose(); }
    }
}
