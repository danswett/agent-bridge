using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #6806: a foreign-draft park is freed by the next timer look that proves the box empty, with no owner action. While the
    // target's turn runs the queue waits for idle as any queue does, but the lane is no longer parked, so it must not go on
    // reporting lane-parked/foreign-draft over an empty box; once the turn ends the queued typed item delivers.
    [Fact]
    public async Task TypedDelivery_Foreign_draft_park_freed_by_an_empty_box_mid_turn_stops_reporting_a_foreign_draft_and_delivers_when_idle()
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { InterruptPaste = true };
        var idle = true; var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((idle, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero }, log: logs.Add);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct) };
        var sender = new DeliverySender("agent");
        scheduler.Offer(Guid.NewGuid(), id, sender, "body", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var queued = Guid.NewGuid(); scheduler.Offer(queued, id, sender, "queued body", () => true);
        console.Text += " other"; await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal(("foreign-draft", true), (scheduler.ReadDeferral(id)!.LaneError, scheduler.CanResume(id)));
        // The box is emptied at the machine while the agent's turn runs on; only the pump's timer looks again.
        Fixture.Append(events, Copilot.User("next", 5), Copilot.TurnStart(6)); await source.RefreshAsync();
        idle = false; console.Footer = " Working \u00B7 esc interrupt"; console.Text = "";
        fixture.Time.Advance(TimeSpan.FromSeconds(2)); await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.False(scheduler.CanResume(id));
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal((0, "", true), (console.Submits, console.Text, scheduler.HasPending(id)));
        Assert.Null(scheduler.ReadDeferral(id)?.LaneError);
        // The turn ends: the queued item is typed and delivered at its own safe point, with no stale draft error.
        Fixture.Append(events, Copilot.TurnEnd(7)); await source.RefreshAsync();
        idle = true; console.Footer = null; await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.Equal((1, DeliveryOfferState.Delivered, false), (console.Submits, scheduler.Query(queued, id, sender).State, scheduler.HasPending(id)));
        Assert.Null(scheduler.ReadDeferral(id)?.LaneError);
    }
}
