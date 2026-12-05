using System.Text.Json;

namespace AgentBridge.Protocol;

public static class LaneErrors
{
    public const string RelayCapability = "registryLaneErrors";
    public static bool Valid(JsonElement value) => value.ValueKind == JsonValueKind.Object
        && value.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "code", "kind", "reason" })
        && value.GetProperty("kind").ValueKind == JsonValueKind.String && value.GetProperty("kind").GetString() == "not-responding"
        && value.GetProperty("code").ValueKind == JsonValueKind.String && value.GetProperty("code").GetString() == "lane-parked"
        && value.GetProperty("reason").ValueKind == JsonValueKind.String
        && value.GetProperty("reason").GetString() is "composer-unverified" or "foreign-draft";
}
