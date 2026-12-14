using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Relay;

// S10 (#5579): a host socket's receipt lookup, through the existing RelayMessageReceiptHandler. The socket authenticates the host,
// and a host speaks only for its own agents: the asking principal is taken only when it is one of this device's (agent:<device>/...),
// otherwise the handler refuses not-approved. The queue then answers only the original sender host and principal of that mailbox's
// request, so another principal, even this host's, reads not-found and an equal request id in another mailbox is never read.
internal sealed class RelayMessageLookup(RelayMessageQueue queue, IRelayMessagePeer peer, ILoggerFactory logs)
{
    public Task HandleAsync(JsonElement message, CancellationToken ct)
    {
        var asking = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("principal", out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var own = asking is { Length: <= 256 } && Wire.IsDeviceId(peer.Device) &&
            asking.StartsWith($"agent:{peer.Device}/", StringComparison.OrdinalIgnoreCase) ? asking : "";
        return new RelayMessageReceiptHandler(queue, new Asking(peer, own), logs.CreateLogger<RelayMessageReceiptHandler>())
            .HandleAsync(message, ct);
    }

    sealed class Asking(IRelayMessagePeer peer, string principal) : IRelayMessageReceiptPeer
    {
        public string Principal => principal;
        public string Account => peer.Account;
        public string Device => peer.Device;
        public string Kind => peer.Kind;
        public CancellationToken Disconnected => peer.Disconnected;
        public Task<bool> ApprovedAsync(CancellationToken ct) => peer.ApprovedAsync(ct);
        public Task SendAsync(object control, CancellationToken ct) => peer.SendAsync(control, ct);
    }
}
