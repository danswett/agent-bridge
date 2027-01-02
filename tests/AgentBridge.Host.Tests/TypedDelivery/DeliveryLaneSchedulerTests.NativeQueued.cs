using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #3856, amended by #6258: a send the agent queued natively is accepted, not taken, so it is never delivered on the receipt
    // alone; the lane watches, read-only and keyless, for the take of its own request id, and only that take delivers it.
    [Theory]
    [InlineData("taken")]
    [InlineData("untaken")]
    [InlineData("other")]
    public async Task A_native_queued_receipt_is_delivered_only_on_its_take_and_never_replays_the_handoff(string when)
    {
        bool? taken = null;
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Delivered) { Stage = ReplyStage.Queued, Recorded = () => taken } };
        List<string> lines = []; f.Scheduler.Log = lines.Add;
        var id = Guid.NewGuid(); var sender = new DeliverySender("sender");
        f.Scheduler.Offer(id, "target", sender, "next turn", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(id, "target", sender).State);
        Assert.True(f.Scheduler.HasPending("target"));
        await f.Next();
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(id, "target", sender).State);
        taken = when switch { "taken" => true, "other" => false, _ => null };
        await f.Next();
        if (when == "other") { taken = true; await f.Next(); }
        Assert.Equal(when == "taken" ? DeliveryOfferState.Delivered : DeliveryOfferState.Unconfirmed, f.Scheduler.Query(id, "target", sender).State);
        Assert.Equal(when == "taken" ? 1 : 0, lines.Count(l => l == $"lane deliver: to target request {id:D}: delivered"));
        Assert.Equal(when == "untaken", f.Scheduler.HasPending("target"));
        Assert.Equal(1, f.Dispatches);
    }
}
