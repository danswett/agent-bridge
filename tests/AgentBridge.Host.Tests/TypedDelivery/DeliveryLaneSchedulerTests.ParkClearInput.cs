using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #6806: the owner's Clear input box (#7484's session.input.clear, now in the app too) is the way to free a lane parked
    // on someone's draft. After the confirmed clear, the pump's next look (its backoff never waits past 2 s) unparks the lane
    // and the queued item is delivered, with no other step.
    [Fact]
    public async Task TypedDelivery_Owner_clear_of_a_foreign_draft_unparks_the_lane_within_two_seconds_and_the_queued_item_delivers()
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999998";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { InterruptPaste = true };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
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
        // The owner presses Clear input box: the host asks first, since the box may hold a person's words; the confirmed call clears.
        var asked = new List<string?>();
        var clear = new SessionInputClear((_, _, confirm) =>
        {
            asked.Add(confirm);
            if (confirm is null) { return new(ClearInputOutcome.Confirm, Confirm: "digest", Chars: console.Text.Length); }
            console.Text = ""; return new(ClearInputOutcome.Cleared);
        }, gate, logs.Add);
        Assert.Equal(ClearInputOutcome.Confirm, (await clear.ClearAsync(new(id))).Outcome);
        Assert.Equal(ClearInputOutcome.Cleared, (await clear.ClearAsync(new(id, "digest"))).Outcome);
        Assert.Equal([null, "digest"], asked);
        fixture.Time.Advance(TimeSpan.FromSeconds(2)); await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.False(scheduler.CanResume(id));
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.Equal((1, DeliveryOfferState.Delivered), (console.Submits, scheduler.Query(queued, id, sender).State));
        await source.RefreshAsync(); await screens.RefreshAsync(id); await scheduler.DeliverNextAsync(id);
        Assert.Equal((1, false), (console.Submits, scheduler.HasPending(id)));
        Assert.Null(scheduler.ReadDeferral(id)?.LaneError);
    }
}
