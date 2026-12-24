using AgentBridge.AgentEnvelope;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Lite;

// A relay message this host has already opened and authenticated, carrying the exact sender, body and live
// fences the existing lane Offer takes. Opening the capsule and checking its evidence belong to the pull source
// (docs/design/relay-store-and-forward-slices.md S2/S5/S6); the lane never derives or replaces authority.
internal sealed record RelayLaneMessage(Guid Request, string Target, DeliverySender Sender, string Body, Func<bool> Current,
    Func<bool>? Revoked = null, AgentPrincipal? VerifiedPrincipal = null, DeliveryQueueItem? Durable = null)
{
    // #7468: the envelope's verified body digest (dataSha256), so a direct probe after a lost relay ack can carry it.
    public string? DataSha256 { get; init; }

    // The generated record ToString prints every member, body included; a logged or interpolated message must not.
    public override string ToString() => $"RelayLaneMessage {{ Request = {Request:D}, Target = {Target} }}";
}

// Pulls the relay messages queued for this host. A message stays queued at the relay until it is acknowledged.
internal interface IRelayPullSource { Task<IReadOnlyList<RelayLaneMessage>> PullAsync(CancellationToken cancellation); }

// The existing lane entry (LaneComposition.Offer), passed the message and its fences unchanged. The later wiring
// slice adapts it; this lane does not edit or wrap the composition.
internal interface IRelayLaneHandoff { DeliveryOfferStatus Offer(RelayLaneMessage message); }

// Tells the relay the host holds the request, so the relay may retire its copy.
internal interface IRelayAckSink { Task AckAsync(Guid request, CancellationToken cancellation); }

internal readonly record struct RelayLaneTick(bool Ran, int Pulled, int Acked, int Held);

// The receiving host's relay message lane (S7): pull what the relay holds for this host, hand each message to the
// delivery lane, and acknowledge only what the lane holds durably. Anything else stays queued at the relay, so a
// refusal, a failure or a lost ACK is retried by the next pull; the lane's journal answers a repeated request ID
// with its recorded state instead of a second entry, so a retry never types twice.
internal sealed class RelayMessageLane(IRelayPullSource source, IRelayLaneHandoff handoff, IRelayAckSink acks, Action<string> log)
{
    int ticking;

    // One tick at a time: a tick that arrives while another runs returns without pulling, so the same queued
    // message is never pulled and offered twice concurrently.
    public async Task<RelayLaneTick> TickAsync(CancellationToken cancellation)
    {
        if (Interlocked.Exchange(ref ticking, 1) == 1) { return new(false, 0, 0, 0); }
        try
        {
            IReadOnlyList<RelayLaneMessage> pulled;
            try { pulled = await source.PullAsync(cancellation) ?? []; }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Only the type: a source's exception text could echo what it was reading.
                Canceled(cancellation);
                log($"relay message lane: pull failed ({e.GetType().Name}); queued messages stay at the relay");
                return new(true, 0, 0, 0);
            }
            var seen = new HashSet<Guid>();
            int acked = 0, held = 0;
            foreach (var message in pulled)
            {
                cancellation.ThrowIfCancellationRequested();
                if (message is null || !seen.Add(message.Request)) { continue; }
                if (await Deliver(message, cancellation)) { acked++; } else { held++; }
            }
            return new(true, pulled.Count, acked, held);
        }
        finally { Volatile.Write(ref ticking, 0); }
    }

    async Task<bool> Deliver(RelayLaneMessage message, CancellationToken cancellation)
    {
        var id = message.Request.ToString("D");
        DeliveryOfferStatus status;
        try { status = handoff.Offer(message); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // The last message's handoff has no next iteration to notice a token it canceled.
            Canceled(cancellation);
            log($"relay message {id}: lane handoff failed ({e.GetType().Name}); left queued at the relay");
            return false;
        }
        if (!HeldDurably(status.State))
        {
            // State and code only: a reason is free text and is never needed to retry.
            log($"relay message {id}: lane answered {status.State}{(status.Code is null ? "" : $" ({status.Code})")}; left queued at the relay");
            return false;
        }
        try
        {
            await acks.AckAsync(message.Request, cancellation);
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Canceled(cancellation);
            log($"relay message {id}: acknowledgement failed ({e.GetType().Name}); the relay offers it again");
            return false;
        }
    }

    // A collaborator's exception never leaves the lane, even on cancellation: its text could carry the message.
    static void Canceled(CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) { throw new OperationCanceledException(cancellation); }
    }

    // Queued means the payload and journal are both saved on this host; Delivered is already past that. Pending is
    // memory-only, and an Unconfirmed handoff's typing is unproven: whether that may retire relay custody is the
    // recovery and outcome slices' call (S8/S9), not this lane's. A refused or dropped offer stays for the relay.
    static bool HeldDurably(DeliveryOfferState state) => state is DeliveryOfferState.Queued or DeliveryOfferState.Delivered;
}
