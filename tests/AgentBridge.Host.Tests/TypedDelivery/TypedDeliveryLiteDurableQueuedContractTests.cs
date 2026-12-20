using AgentBridge.Host;
using AgentBridge.Host.Lite;
using Xunit;

// #6809 A2 typed-delivery outcome: only a lane `queued` (payload and journal saved before the answer) tells the sender its custody may release.
public sealed class TypedDeliveryLiteDurableQueuedContractTests
{
    [Theory]
    [InlineData((int)DeliveryOfferState.Queued, true)]
    [InlineData((int)DeliveryOfferState.Pending, false)]
    [InlineData((int)DeliveryOfferState.Unconfirmed, false)]
    [InlineData((int)DeliveryOfferState.Delivered, false)]
    [InlineData((int)DeliveryOfferState.Refused, false)]
    public void Only_a_lane_queued_answer_is_durable_and_its_outcome_stays_queued(int state, bool durable)
    {
        var delivery = LiteDeliver.FromLane(new DeliveryOfferStatus((DeliveryOfferState)state, "why", "code"));
        Assert.Equal(durable, delivery.Durable);
        if (durable) { Assert.Equal((LiteKind.Queued, "code"), (delivery.Outcome, delivery.Code)); }
    }
}
