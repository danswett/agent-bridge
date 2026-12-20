using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// #6858, a typed-delivery outcome: a typed send the agent took into its own queue and submitted later is journaled
// delivered once its words are recorded; one never submitted stays unconfirmed.
public sealed partial class DeliveryLaneSchedulerTests
{
    // #6858: the session was busy, so the dispatch had no recovery Enter; the agent queued the keys and submitted them itself later.
    [Theory]
    [InlineData("watched")]
    [InlineData("lingering")]
    [InlineData("never")]
    [InlineData("other")]
    public async Task TypedDelivery_A_typed_send_the_agent_submits_later_is_upgraded_to_delivered_and_one_never_submitted_stays_unconfirmed(string when)
    {
        bool? taken = null;
        using var f = new Fake(dispatch: true)
        { DispatchResult = new(AnswerOutcome.Unconfirmed, "the session did not record the reply within 60 seconds") { Recorded = () => taken } };
        var agent = new DeliverySender("agent"); var first = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", agent, "first", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.True(f.Scheduler.CanResume("target"));
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(first, "target", agent).State);
        // A fresh empty box (the busy agent took the keys into its own queue) lets the lane go on, still watching the transcript.
        f.Clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.False(f.Scheduler.CanResume("target"));
        Assert.True(f.Scheduler.HasPending("target"));
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(first, "target", agent).State);
        Assert.Equal(1, f.Dispatches);
        if (when == "lingering")
        {
            // Past the watch, the lane is no longer kept busy for it, but its next pass still looks.
            f.Clock.Advance(TimeSpan.FromMinutes(6));
            await f.Next();
            Assert.False(f.Scheduler.HasPending("target"));
        }
        taken = when switch { "never" => null, "other" => false, _ => true };
        if (when == "never") { f.Clock.Advance(TimeSpan.FromHours(25)); }
        f.DispatchResult = new(AnswerOutcome.Delivered);
        var second = Guid.NewGuid();
        f.Scheduler.Offer(second, "target", agent, "second", () => true);
        await f.Next();
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(second, "target", agent).State);
        Assert.Equal(when is "watched" or "lingering" ? DeliveryOfferState.Delivered : DeliveryOfferState.Unconfirmed,
            f.Scheduler.Query(first, "target", agent).State);
        // A send never recorded is not upgraded later either: its watch has ended.
        taken = true;
        await f.Next();
        Assert.Equal(when is "watched" or "lingering" ? DeliveryOfferState.Delivered : DeliveryOfferState.Unconfirmed,
            f.Scheduler.Query(first, "target", agent).State);
        Assert.Equal(2, f.Dispatches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedDelivery_A_typed_send_recorded_while_still_parked_is_delivered_without_waiting_for_an_empty_box_unless_first_read_never(bool never)
    {
        bool? taken = null;
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed, "unrecorded") { Recorded = () => taken } };
        var agent = new DeliverySender("agent"); var first = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", agent, "first", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        f.Screen = (false, false);
        f.Clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(LaneResult.Waiting, await f.Next());
        if (never)
        {
            // A "never" (another prompt first, an unreadable transcript) is final: a later read cannot deliver it.
            taken = false;
            Assert.Equal(LaneResult.Waiting, await f.Next());
        }
        taken = true;
        Assert.Equal(never ? LaneResult.Waiting : LaneResult.HandedOff, await f.Next());
        Assert.Equal(never, f.Scheduler.CanResume("target"));
        Assert.Equal(never ? DeliveryOfferState.Unconfirmed : DeliveryOfferState.Delivered, f.Scheduler.Query(first, "target", agent).State);
        if (!never) { Assert.False(f.Scheduler.HasPending("target")); return; }
        f.Screen = (true, true); f.Clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.False(f.Scheduler.HasPending("target"));
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(first, "target", agent).State);
    }
}
