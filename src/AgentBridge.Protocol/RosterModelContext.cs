using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Protocol;

public sealed record ContextWindowUse(long WindowTokens, long UsedTokens, double Percent, string Coverage)
{
    [JsonIgnore]
    public bool Valid => WindowTokens >= 0 && UsedTokens >= 0 && double.IsFinite(Percent) && Percent is >= 0 and <= 100
        && Coverage is "complete" or "partial" or "unknown";
}

public static class RosterModelContext
{
    public const string RelayCapability = "rosterModelContextV1";
    public static bool ValidModel(string? model) => model is { Length: > 0 and <= Limits.OptionId } && LaunchProtocol.IsTuning(model);

    public static bool Valid(JsonElement row)
    {
        if (row.TryGetProperty("model", out var model)
            && (model.ValueKind != JsonValueKind.String || !ValidModel(model.GetString()))) { return false; }
        if (!row.TryGetProperty("contextUse", out var usage)) { return true; }
        if (usage.ValueKind != JsonValueKind.Object) { return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in usage.EnumerateObject())
        {
            if (member.Name is not ("windowTokens" or "usedTokens" or "percent" or "coverage") || !seen.Add(member.Name)) { return false; }
        }
        return seen.Count == 4
            && usage.GetProperty("windowTokens") is { ValueKind: JsonValueKind.Number } window && window.TryGetInt64(out var windowTokens)
            && usage.GetProperty("usedTokens") is { ValueKind: JsonValueKind.Number } used && used.TryGetInt64(out var usedTokens)
            && usage.GetProperty("percent") is { ValueKind: JsonValueKind.Number } pct && pct.TryGetDouble(out var percent)
            && usage.GetProperty("coverage") is { ValueKind: JsonValueKind.String } coverage
            && new ContextWindowUse(windowTokens, usedTokens, percent, coverage.GetString()!).Valid;
    }
}
