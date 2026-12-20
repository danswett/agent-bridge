using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

// A typed-delivery outcome: an owner's reply whose lane snapshot aged during the pre-typing checks is typed once after a
// fresh read, not refused as stale.
public sealed partial class DeliveryLaneSchedulerTests
{
    // Live, Dec 15: the checks before the typing turn took 4-6 s, past the lane's 3 s screen snapshot, so every retry of an
    // owner's reply read as stale ("the retry is no longer current") until a person typed in the window.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedDelivery_A_snapshot_aged_before_the_typing_turn_is_read_again_rather_than_read_as_stale(bool refresh)
    {
        using var fixture = new Fixture();
        const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new BatchConsole(events, "", "");
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
            ConfirmTimeout = TimeSpan.Zero,
        });
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        ReplyResult? reply = null;
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get,
            (_, _, _) => throw new InvalidOperationException(), _ => { }, fixture.Time)
        {
            Dispatch = async (request, ct) =>
            {
                fixture.Time.Advance(LaneScreens.MaxAge + TimeSpan.FromSeconds(1));
                return reply = await replier.ReplyAsync(request, cancellationToken: ct);
            },
            RefreshScreen = refresh ? session => screens.RefreshAsync(session) : null,
            BatchDispatch = true,
        };
        var request = Guid.NewGuid();
        var owner = new DeliverySender("owner", Owner: true);
        Assert.Equal(DeliveryOfferState.Pending, scheduler.Offer(request, id, owner, "body", () => console.Current).State);

        var result = await scheduler.DeliverNextAsync(id);

        if (!refresh)
        {
            Assert.Equal(LaneResult.Waiting, result);
            Assert.Equal(AnswerOutcome.Stale, Assert.IsType<ReplyResult>(reply).Outcome);
            Assert.Empty(console.Text);
            Assert.Equal(DeliveryOfferState.Pending, scheduler.Query(request, id, owner).State);
            return;
        }
        Assert.Equal(LaneResult.HandedOff, result);
        Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(request, id, owner).State);
        Assert.Equal(1, console.Submits);
    }
}
