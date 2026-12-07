using AgentBridge.Host.Delivery;

namespace AgentBridge.Host.Lite;

// #5646: hands a pulled relay message to the existing delivery lane. Sender, body and both live fences pass through
// unchanged, and the lane's own answer comes back as is, so RelayMessageLane acknowledges only what the lane holds
// durably. Named arguments only: this adapter sets no preview, priority, dispatch or composer fit of its own.
internal sealed class LaneCompositionRelayHandoff(LaneComposition lane) : IRelayLaneHandoff
{
    public DeliveryOfferStatus Offer(RelayLaneMessage message) => lane.Offer(message.Request, message.Target, message.Sender,
        message.Body, message.Current, revoked: message.Revoked, durable: message.Durable, verifiedPrincipal: message.VerifiedPrincipal);
}
