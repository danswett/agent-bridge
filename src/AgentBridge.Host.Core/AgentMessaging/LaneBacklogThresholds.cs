using System.Text.Json;

namespace AgentBridge.Host.Core.AgentMessaging;

public sealed record LaneBacklogThresholds
{
    public int BackingUpDepth { get; init; } = 5;
    public int BackingUpAgeMinutes { get; init; } = 10;
    public int OverloadedDepth { get; init; } = 15;
    public int OverloadedAgeMinutes { get; init; } = 30;

    public string Classify(int depth, double oldestAgeSeconds) =>
        depth >= OverloadedDepth || oldestAgeSeconds > OverloadedAgeMinutes * 60d ? "overloaded" :
        depth >= BackingUpDepth || oldestAgeSeconds > BackingUpAgeMinutes * 60d ? "backingUp" : "normal";

    internal static LaneBacklogThresholds Read(JsonElement section, List<string> problems)
    {
        var defaults = new LaneBacklogThresholds();
        var invalid = section.ValueKind != JsonValueKind.Object;
        int Value(string name, int fallback)
        {
            if (section.ValueKind != JsonValueKind.Object || !section.TryGetProperty(name, out var value)) { return fallback; }
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0) { return number; }
            invalid = true; return fallback;
        }
        var settings = new LaneBacklogThresholds
        {
            BackingUpDepth = Value("backingUpDepth", defaults.BackingUpDepth),
            BackingUpAgeMinutes = Value("backingUpAgeMinutes", defaults.BackingUpAgeMinutes),
            OverloadedDepth = Value("overloadedDepth", defaults.OverloadedDepth),
            OverloadedAgeMinutes = Value("overloadedAgeMinutes", defaults.OverloadedAgeMinutes),
        };
        if (section.ValueKind == JsonValueKind.Object && section.EnumerateObject().Any(p =>
            p.Name is not ("backingUpDepth" or "backingUpAgeMinutes" or "overloadedDepth" or "overloadedAgeMinutes")))
        { invalid = true; }
        if (!invalid && settings.OverloadedDepth >= settings.BackingUpDepth &&
            settings.OverloadedAgeMinutes >= settings.BackingUpAgeMinutes) { return settings; }
        problems.Add("agentMessaging.laneBacklog requires positive integer depth/age thresholds, overloaded not below backing-up, and known keys; defaults are used");
        return defaults;
    }
}
