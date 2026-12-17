using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Protocol;

// Durable errors (#6398, Decision 3; roster-contract.md "Closed state, error recovery"): the host's activation-bound error
// record, published under rosterDurableErrorV1 as activationId, errorSupport and error. With errorSupport durable-v1, error
// is the closed object or an explicit null (no error known); with unknown, error is absent. No free text.
public static class RosterDurableError
{
    public const string RelayCapability = "rosterDurableErrorV1";
    public static IReadOnlyList<string> Members { get; } = ["activationId", "errorSupport"];

    // errorSupport and activationId come together; a durable error needs durable-v1.
    public static bool ValidRow(JsonElement row)
    {
        var support = row.TryGetProperty("errorSupport", out var s);
        var activation = row.TryGetProperty("activationId", out var a);
        if (!support && !activation) { return true; }
        return support && activation && s.ValueKind == JsonValueKind.String && s.GetString() is "durable-v1" or "unknown"
            && a.ValueKind == JsonValueKind.String && a.GetString() is { Length: 32 } id && id.All(char.IsAsciiHexDigitLower)
            && (s.GetString() == "durable-v1" || !row.TryGetProperty("error", out _));
    }

    // Null, or {kind, category, code, since, provider?, retryAt?} with code the kind, or for kind error its category.
    public static bool Valid(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.Null) { return true; }
        if (error.ValueKind != JsonValueKind.Object) { return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in error.EnumerateObject())
        {
            if (p.Name is not ("kind" or "category" or "code" or "provider" or "since" or "retryAt") || !seen.Add(p.Name)) { return false; }
        }
        if (!Text(error, "kind", out var kind) || !Text(error, "category", out var category) || !Text(error, "code", out var code)
            || category is not ("other" or "auth" or "rate" or "quota" or "model" or "network")
            || (kind switch { "error" => category, "sign-in-needed" or "not-responding" => kind, _ => null }) is not { } expected || code != expected
            || !error.TryGetProperty("since", out var since) || !Time(since)) { return false; }
        if (error.TryGetProperty("provider", out var provider)
            && !(provider.ValueKind == JsonValueKind.String && provider.GetString() is { Length: > 0 and <= 128 } id && id.All(c => c is >= ' ' and <= '~'))) { return false; }
        return !error.TryGetProperty("retryAt", out var retry) || Time(retry);
    }

    static bool Text(JsonElement obj, string name, out string value)
    {
        value = obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        return value.Length > 0;
    }

    static bool Time(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 20 or 24 } stamp
        && DateTimeOffset.TryParseExact(stamp, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.fff'Z'"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _);
}
