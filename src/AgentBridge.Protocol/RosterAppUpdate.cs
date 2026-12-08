using System.Text.Json;

namespace AgentBridge.Protocol;

public sealed record RosterAppUpdate(string? Version, string? StagedVersion, string State, DateTimeOffset? At,
    string? Code = null, string? Step = null)
{
    public const string RelayCapability = "rosterAppUpdateV1";
    public static readonly RosterAppUpdate Unknown = new(null, null, "unknown", null);

    // Historical observations do not become live merely because the roster heartbeats.
    public RosterAppUpdate? Known(DateTimeOffset now) => At is { } at && at <= now + MachineHealth.LiveWindow ? this : null;

    internal static RosterAppUpdate? Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) { return null; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in value.EnumerateObject())
        {
            if (!seen.Add(p.Name) || p.Name is not ("version" or "stagedVersion" or "state" or "at" or "code" or "step")
                || p.Value.ValueKind != JsonValueKind.String) { return null; }
            if (p.Name is "version" or "stagedVersion" && !MachineHealth.IsVersion(p.Value.GetString()!)) { return null; }
            if (p.Name is "code" or "step" && !UpdateProtocol.IsCode(p.Value.GetString())) { return null; }
        }
        if (!value.TryGetProperty("state", out var state) || state.GetString() is not ("idle" or "staged" or "installing" or "failed" or "updated")
            || !value.TryGetProperty("at", out var stamp) || stamp.GetString() is not { Length: <= 40 }
            || !stamp.TryGetDateTimeOffset(out var at)
            || state.GetString() == "failed" && !(seen.Contains("code") && seen.Contains("step"))
            || state.GetString() != "failed" && (seen.Contains("code") || seen.Contains("step"))
            || state.GetString() == "staged" && !seen.Contains("stagedVersion")) { return null; }
        return value.Deserialize<RosterAppUpdate>(ProtocolJson.Options);
    }
}
