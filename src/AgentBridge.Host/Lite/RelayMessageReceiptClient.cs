using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// S10 (#5579): the original sender's receipt for a relay message, over the bound relay connection. The answer is read by the strict
// receipt reader, so queued, delivered-to-host, delivered-to-session and failed (with S9's uncertain and late), unknown (the relay has
// no receipt for this sender: not-found), expired-retention, unavailable and a refusal all stay distinct, each keeping the request's
// correlation. A lookup never resends or retypes anything, and unknown or unavailable never means the message was not delivered.
internal static class RelayMessageReceiptClient
{
    internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    internal static async Task<RelayMessageReceipt> LookupAsync(Func<RelayMessageConnection> bound, RelayMessageCorrelation expected,
        string principal, CancellationToken ct, TimeSpan? wait = null, TimeProvider? time = null)
    {
        // A relay that never answers ends the lookup as unavailable; the caller's own cancellation still throws.
        using var limit = new CancellationTokenSource(wait ?? Wait, time ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        RelayMessageResult result;
        try { result = await bound().ReceiptAsync(expected.Request, expected.Host, principal, linked.Token); }
        catch (RelayMessageClosedException) { return new RelayMessageUnavailable(expected); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new RelayMessageUnavailable(expected); }
        if (result.Error == "not-found") { return new RelayMessageUnknown(expected, null); }
        var frame = new Dictionary<string, object?>
        { ["t"] = "message-result", ["host"] = result.Host, ["request"] = result.Request.ToString("D"), ["state"] = result.State };
        if (result.Error is not null) { frame["error"] = result.Error; }
        if (result.Reason is not null) { frame["reason"] = result.Reason; }
        if (result.Uncertain is { } uncertain) { frame["uncertain"] = uncertain; }
        if (result.Late is { } late) { frame["late"] = late; }
        try { return RelayMessages.Read(JsonSerializer.SerializeToUtf8Bytes(frame), expected); }
        catch (RelayMessageException) { return new RelayMessageUnknown(expected, null); }
    }
}
