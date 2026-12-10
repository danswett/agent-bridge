using AgentBridge.Host.Delivery;

namespace AgentBridge.Host.Lite;

// #5646: hands a pulled relay message to the existing delivery lane. Sender and body pass through unchanged, and the
// lane's own answer comes back as is, so RelayMessageLane acknowledges only what the lane holds durably. Named
// arguments only: this adapter sets no preview, priority, dispatch or composer fit of its own.
// #5672 (F1): only a durable offer is taken, marked as relay, and the message's own fences are joined with the lane's
// recovery fence (account, trust, live session, exact process, kill), so admission and drain apply the same fence a
// restart restores, and none of them reads launch records.
internal sealed class LaneCompositionRelayHandoff(LaneComposition lane) : IRelayLaneHandoff
{
    public DeliveryOfferStatus Offer(RelayLaneMessage message)
    {
        if (message.Durable is not { } durable || lane.Recovery is not { } recovery)
        { return new(DeliveryOfferState.Refused, $"Target {message.Target}: relay messages need durable custody and a recovery fence"); }
        var relay = durable with { Relay = true };
        var (current, revoked) = recovery(relay);
        var admit = (lane.RelayAdmission ?? recovery)(relay).Current;
        // The first fence call is the admission check (the lane registers the item for drain only after it), so a question
        // showing then queues the message and defers typing, as at drain, instead of refusing it for good.
        var admitted = 0;
        return lane.Offer(message.Request, message.Target, message.Sender, message.Body,
            () => message.Current() && (Interlocked.Exchange(ref admitted, 1) == 0 ? admit() : current()),
            revoked: () => message.Revoked?.Invoke() == true || revoked(), durable: relay, verifiedPrincipal: message.VerifiedPrincipal);
    }
}
