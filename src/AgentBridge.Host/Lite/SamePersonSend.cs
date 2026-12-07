using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// #5881: the one call that carries a host-verb send to another machine. Today it is the lite request on an opened relay channel.
// The doorbell mailbox (#5863, docs/design/doorbell-mailbox-delivery.md) replaces only this, and chooses its route on the receiver.
public interface ICrossMachineDelivery
{
    Task<LiteAck> DeliverAsync(LiteChannel peer, object request, CancellationToken ct);
}

// Same-person scope for a cross-machine send (docs/design/beta-messaging.md section 4). The opened channel is judged by the receiver's
// own trust rule and the account this send was signed for, before anything is sent. A machine that is not this person's present host
// is refused as notSameAccount, and one whose key does not match its device id as notPeer. Each names its code and sends nothing.
public static class SamePersonSend
{
    public static string? Refusal(LiteChannel peer, string account) => peer.Account != account ? LiteReceiver.NotSameAccount : peer.Untrusted;

    public static Task<LiteAck> SendAsync(LiteChannel peer, string account, object request, ICrossMachineDelivery delivery, CancellationToken ct) =>
        Refusal(peer, account) is { } why
            ? throw new LitePeerNotTrustedException($"not a present host of this account ({why})", why)
            : delivery.DeliverAsync(peer, request, ct);
}

// The delivery on a live relay channel the caller opened and will close.
public sealed class RelayChannelDelivery(SecureChannel channel) : ICrossMachineDelivery
{
    public async Task<LiteAck> DeliverAsync(LiteChannel peer, object request, CancellationToken ct)
    {
        var response = await channel.RequestAsync(LiteReceiver.Op, request, TimeSpan.FromSeconds(10), ct);
        if (!response.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) { return new LiteAck("refused", "peerError", "", 0); }
        return response.GetProperty("result").Deserialize<LiteAck>() ?? throw new JsonException("empty acknowledgement");
    }
}
