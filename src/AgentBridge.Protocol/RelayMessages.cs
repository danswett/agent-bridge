using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Protocol;

public sealed record RelayMessageCorrelation(string Account, string Host, Guid Request, string Session);
public abstract record RelayMessageReceipt(RelayMessageCorrelation Correlation)
{
    // O3: the handoff may have typed (sticky history on host custody), and the target host's outcome after expiry.
    // Either means the message may have arrived: never resend it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Uncertain { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Late { get; init; }
}
public sealed record RelayMessageQueued(RelayMessageCorrelation Correlation) : RelayMessageReceipt(Correlation);
public sealed record RelayMessageAtHost(RelayMessageCorrelation Correlation) : RelayMessageReceipt(Correlation);
public sealed record RelayMessageAtSession(RelayMessageCorrelation Correlation) : RelayMessageReceipt(Correlation);
public sealed record RelayMessageFailed(RelayMessageCorrelation Correlation, string Reason) : RelayMessageReceipt(Correlation);
public sealed record RelayMessageUnknown(RelayMessageCorrelation Correlation, string? State) : RelayMessageReceipt(Correlation);
public sealed record RelayMessageExpiredRetention(RelayMessageCorrelation Correlation) : RelayMessageReceipt(Correlation);
public sealed record RelayMessageUnavailable(RelayMessageCorrelation Correlation) : RelayMessageReceipt(Correlation);
public sealed record RelayMessageRefused(RelayMessageCorrelation Correlation, string Error) : RelayMessageReceipt(Correlation);

public sealed class RelayMessageException(string code) : JsonException("Relay message result: " + code)
{
    public string Code => code;
}

public static class RelayMessages
{
    public const int MaxBytes = ProtocolJson.MaxMessageBytes;
    static readonly string[] Fields = ["t", "host", "request", "state", "error", "reason", "uncertain", "late"];
    static readonly string[] Required = ["t", "host", "request", "state"];

    // The existing reply carries host/request only. Account/session belong to the bound
    // operation, not new untrusted wire fields; parsing is neither authentication nor an ACK.
    public static RelayMessageReceipt Read(ReadOnlyMemory<byte> utf8, RelayMessageCorrelation expected)
    {
        if (expected is null || expected.Account is not { Length: > 0 and <= 20 } ||
            expected.Account.Any(c => !char.IsAsciiDigit(c)) ||
            expected.Account.Length > 1 && expected.Account[0] == '0' ||
            !TransferProtocol.IsDeviceId(expected.Host) || expected.Host != expected.Host.ToLowerInvariant() ||
            expected.Request == Guid.Empty || !Text(expected.Session))
        { throw new RelayMessageException("correlation"); }
        if (utf8.Length is 0 or > MaxBytes) { throw new RelayMessageException("size"); }
        try
        {
            using var doc = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { MaxDepth = 2 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { throw new RelayMessageException("fields"); }
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!Fields.Contains(property.Name, StringComparer.Ordinal) || !values.TryAdd(property.Name, property.Value))
                { throw new RelayMessageException("fields"); }
            }
            if (Required.Any(field => !values.ContainsKey(field))) { throw new RelayMessageException("fields"); }
            if (String(values, "t") != "message-result") { throw new RelayMessageException("type"); }
            var host = String(values, "host");
            var request = String(values, "request");
            if (host != expected.Host || !Guid.TryParseExact(request, "D", out var id) ||
                id == Guid.Empty || request != id.ToString("D") || id != expected.Request)
            { throw new RelayMessageException("correlation"); }
            var state = String(values, "state");
            var error = String(values, "error");
            var reason = String(values, "reason");
            // Present only when set: uncertain is exactly true on host custody, late is delivered or uncertain on expiry.
            var uncertain = values.TryGetValue("uncertain", out var flag)
                ? flag.ValueKind == JsonValueKind.True ? true : throw new RelayMessageException("field") : false;
            // A present late must be a string: a null would read as absent and pass a malformed expiry as a plain refusal.
            var late = values.TryGetValue("late", out var lateValue) && lateValue.ValueKind != JsonValueKind.String
                ? throw new RelayMessageException("field") : String(values, "late");
            if (uncertain && state is not ("delivered-to-host" or "delivered-to-session") ||
                late is not null && (late is not ("delivered" or "uncertain") || state != "failed" || reason != "expired"))
            { throw new RelayMessageException("outcome"); }
            if (error is not null)
            {
                if (state is not null || reason is not null) { throw new RelayMessageException("outcome"); }
                return error == "unavailable" ? new RelayMessageUnavailable(expected) : new RelayMessageRefused(expected, error);
            }
            if (state == "failed")
            {
                if (reason is null) { throw new RelayMessageException("reason"); }
                return new RelayMessageFailed(expected, reason) { Late = late };
            }
            if (reason is not null) { throw new RelayMessageException("outcome"); }
            return state switch
            {
                "queued" => new RelayMessageQueued(expected),
                "delivered-to-host" => new RelayMessageAtHost(expected) { Uncertain = uncertain },
                "delivered-to-session" => new RelayMessageAtSession(expected) { Uncertain = uncertain },
                "expired-retention" => new RelayMessageExpiredRetention(expected),
                _ => new RelayMessageUnknown(expected, state),
            };
        }
        catch (JsonException e) when (e is not RelayMessageException) { throw new RelayMessageException("json"); }
        catch (InvalidOperationException) { throw new RelayMessageException("text"); }
    }

    static string? String(Dictionary<string, JsonElement> values, string field)
    {
        if (!values.TryGetValue(field, out var value) || value.ValueKind == JsonValueKind.Null) { return null; }
        if (value.ValueKind != JsonValueKind.String || !Text(value.GetString())) { throw new RelayMessageException("field"); }
        return value.GetString();
    }

    static bool Text(string? value) => value is { Length: > 0 and <= 256 } && value.All(c => c is >= '!' and <= '~');
}
