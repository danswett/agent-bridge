using System.Globalization;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

internal sealed class FleetDecisionFields
{
    static readonly string[] Members = ["state", "errorSupport", "error", "finished", "owner", "pr", "openAsks", "unsentLength", "senderVerified"];
    readonly Dictionary<string, (JsonElement Value, JsonElement Observation)> fields = new(StringComparer.Ordinal);
    string? publishedState;

    internal static FleetDecisionFields Read(JsonElement row)
    {
        var result = new FleetDecisionFields();
        if (Single(row, "stale") is not { ValueKind: JsonValueKind.False }
            || Single(row, "observations") is not { ValueKind: JsonValueKind.Object } observations) { return result; }
        result.publishedState = Single(row, "state") is { ValueKind: JsonValueKind.String } state ? state.GetString() : null;
        foreach (var member in Members)
        {
            if (Single(row, member) is { } value && Single(observations, member) is { } observation)
            { result.fields.Add(member, (value.Clone(), observation.Clone())); }
        }
        return result;
    }

    internal JsonElement? Get(string member, DateTimeOffset now)
    {
        if (!fields.TryGetValue(member, out var field) || !Observed(field.Observation, member, now)) { return null; }
        var value = field.Value;
        var valid = member switch
        {
            "state" => value.ValueKind == JsonValueKind.String && KnownState(value.GetString()) && value.GetString() != "unknown",
            "errorSupport" => value.ValueKind == JsonValueKind.String && value.GetString() == "durable-v1",
            "error" => value.ValueKind == JsonValueKind.Null
                ? field.Observation.GetProperty("source").GetString() == "host-observed" : ValidError(value, now),
            "finished" or "owner" or "pr" => SessionEvidence.Outcome(member, value) && value.GetProperty("state").GetString() != "unknown",
            "openAsks" or "unsentLength" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0,
            "senderVerified" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => false,
        };
        return valid ? value : null;
    }

    internal string State(DateTimeOffset now)
    {
        if (!KnownState(publishedState) || Get("errorSupport", now) is null || Get("error", now) is not { } error) { return "unknown"; }
        // Durable error wins even when the activity observation is stale; omission never clears it.
        if (error.ValueKind != JsonValueKind.Null) { return "errored"; }
        return publishedState != "errored" && Get("state", now) is { } state ? state.GetString()! : "unknown";
    }

    static bool KnownState(string? state) => state is "working" or "waiting" or "idle" or "ending" or "errored" or "unknown";

    static JsonElement? Single(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) { return null; }
        JsonElement? result = null;
        foreach (var property in obj.EnumerateObject())
        {
            if (!property.NameEquals(name)) { continue; }
            if (result.HasValue) { return null; }
            result = property.Value;
        }
        return result;
    }

    static bool Time(JsonElement? value, out DateTimeOffset at)
    {
        at = default;
        return value is { ValueKind: JsonValueKind.String } text && text.GetString() is { } stamp && stamp.EndsWith('Z')
            && (stamp.Length == 20 || stamp.Length is >= 22 and <= 28 && stamp[19] == '.' && stamp[20..^1].All(char.IsAsciiDigit))
            && DateTimeOffset.TryParseExact(stamp, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at);
    }

    static bool Observed(JsonElement observation, string member, DateTimeOffset now) =>
        observation.ValueKind == JsonValueKind.Object
        && observation.EnumerateObject().All(p => p.Name is "quality" or "revision" or "source" or "observedAt" or "expiresAt")
        && Single(observation, "quality") is { ValueKind: JsonValueKind.String } quality && quality.GetString() == "known"
        && Single(observation, "revision") is { ValueKind: JsonValueKind.Number } revision && revision.TryGetInt64(out var number) && number >= 0
        && Single(observation, "source") is { ValueKind: JsonValueKind.String } source
        && source.GetString() is "host-observed" or "relay-supplied" or "person-verified" or "provider-verified"
        && Time(Single(observation, "observedAt"), out var at) && at <= now
        && Time(Single(observation, "expiresAt"), out var expiry) && now < expiry && expiry > at
        && now - at < TimeSpan.FromSeconds(member is "unsentLength" or "senderVerified" ? 3 : 60);

    static bool ValidError(JsonElement value, DateTimeOffset now)
    {
        if (value.ValueKind != JsonValueKind.Object
            || value.EnumerateObject().Any(p => p.Name is not ("kind" or "category" or "code" or "provider" or "since" or "retryAt"))
            || Single(value, "kind") is not { ValueKind: JsonValueKind.String } kind
            || Single(value, "category") is not { ValueKind: JsonValueKind.String } category
            || category.GetString() is not ("other" or "auth" or "rate" or "quota" or "model" or "network")
            || Single(value, "code") is not { ValueKind: JsonValueKind.String } code
            || !Time(Single(value, "since"), out var since) || since > now) { return false; }
        var expected = kind.GetString() switch { "error" => category.GetString(), "sign-in-needed" => "sign-in-needed", "not-responding" => "not-responding", _ => null };
        if (value.TryGetProperty("provider", out _)
            && (Single(value, "provider") is not { ValueKind: JsonValueKind.String } provider
                || provider.GetString() is not { Length: > 0 and <= 128 } id || id.Any(c => c is < ' ' or > '~'))) { return false; }
        if (value.TryGetProperty("retryAt", out _) && !Time(Single(value, "retryAt"), out _)) { return false; }
        return expected is not null && code.GetString() == expected;
    }
}

public sealed partial class FleetList
{
    static Dictionary<string, int>? DecisionCounts(FleetMachine machine, DateTimeOffset now, DateTimeOffset? decisionAt = null)
    {
        if (!machine.Online || !machine.HasRegistryRecord || machine.Truncated || machine.Order is not { } order
            || (order.At - now).Duration() > FleetRegistryReader.LiveWindow
            || (order.At - (decisionAt ?? now)).Duration() > FleetRegistryReader.LiveWindow) { return null; }
        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        { ["working"] = 0, ["waiting"] = 0, ["idle"] = 0, ["ending"] = 0, ["errored"] = 0, ["unknown"] = 0 };
        foreach (var session in machine.Sessions)
        {
            var state = session.Decisions?.State(now) ?? "unknown";
            if (decisionAt is { } initial && session.Decisions?.State(initial) != state) { state = "unknown"; }
            counts[state]++;
        }
        return counts;
    }
}
