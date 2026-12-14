using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Relay;

// Supplied only by authenticated admission; Principal is never a control's claimed identity.
public interface IRelayMessageReceiptPeer : IRelayMessagePeer
{
    string Principal { get; }
}

// Inert, separate from the host's short-lived replay lookup; no production dispatch registration.
public sealed class RelayMessageReceiptHandler(RelayMessageQueue queue, IRelayMessageReceiptPeer peer,
    ILogger<RelayMessageReceiptHandler> log)
{
    public async Task HandleAsync(JsonElement message, CancellationToken ct = default)
    {
        Guid.TryParse(Text(message, "request"), out var request);
        var host = Text(message, "host");
        host = host is not null && Wire.IsDeviceId(host) ? host.ToLowerInvariant() : null;
        RelayMessageQueue.Receipt? receipt = null;
        string? error = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, peer.Disconnected);
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (peer.Kind != "host" || !Wire.IsDeviceId(peer.Device) ||
                string.IsNullOrWhiteSpace(peer.Principal) || peer.Principal.Length > 256 ||
                !await peer.ApprovedAsync(lifetime.Token).WaitAsync(lifetime.Token))
            { throw new RelayQueueException("not-approved"); }
            if (Text(message, "t") != "message-receipt" || request == Guid.Empty ||
                host is null || !Wire.IsDeviceId(host))
            { throw new RelayQueueException("bad-request"); }
            receipt = await queue.LookupAsync(peer.Account, host, peer.Device, peer.Principal, request, lifetime.Token);
            if (receipt is null) { throw new RelayQueueException("not-found"); }
        }
        catch (RelayQueueException e) { error = e.Code; }
        catch (ArgumentException) { error = "bad-request"; }
        if (error is not null) { log.LogWarning("Relay receipt lookup refused: {Code}", error); }
        var result = new Dictionary<string, object?>
        {
            ["t"] = "message-receipt-result", ["host"] = host, ["request"] = request,
            ["state"] = receipt?.State, ["reason"] = receipt?.Reason, ["error"] = error
        };
        RelayMessageQueue.AddOutcome(result, receipt);
        await peer.SendAsync(result, lifetime.Token);
    }

    static string? Text(JsonElement message, string name) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
