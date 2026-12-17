using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Receiver-local ceiling only. It never substitutes for the account policy or caller authentication.
public sealed record FleetRoleLaunchPolicy
{
    public static readonly FleetRoleLaunchPolicy Off = new();
    public bool Enabled { get; init; }
    public int LivePerMachine { get; init; } = 6;
    public int LaunchesPerCallerPerHour { get; init; } = 3;
    public IReadOnlyList<string> LeadRoles { get; init; } = [];

    public static FleetRoleLaunchPolicy Read(JsonElement value, List<string> problems)
    {
        const string path = "agents.fleetRoleLaunch";
        FleetRoleLaunchPolicy Invalid()
        {
            problems.Add($"{path} requires enabled, livePerMachine (1..60), launchesPerCallerPerHour (1..60) and unique leadRoles; it is off");
            return Off;
        }
        if (value.ValueKind != JsonValueKind.Object) { return Invalid(); }
        var fields = value.EnumerateObject().Select(p => p.Name).ToArray();
        string[] known = ["enabled", "livePerMachine", "launchesPerCallerPerHour", "leadRoles"];
        if (fields.Length != known.Length || fields.Distinct(StringComparer.Ordinal).Count() != fields.Length
            || fields.Any(f => !known.Contains(f, StringComparer.Ordinal))
            || !value.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("livePerMachine", out var live) || !Cap(live, out var maxLive)
            || !value.TryGetProperty("launchesPerCallerPerHour", out var hourly) || !Cap(hourly, out var maxHourly)
            || !value.TryGetProperty("leadRoles", out var roles) || roles.ValueKind != JsonValueKind.Array
            || roles.GetArrayLength() is 0 or > 16) { return Invalid(); }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roles.EnumerateArray())
        {
            if (role.ValueKind != JsonValueKind.String || role.GetString() is not { } name
                || !LaunchProtocol.IsRole(name) || !names.Add(name)) { return Invalid(); }
        }
        return new() { Enabled = enabled.GetBoolean(), LivePerMachine = maxLive,
            LaunchesPerCallerPerHour = maxHourly, LeadRoles = names.ToArray() };
    }

    static bool Cap(JsonElement value, out int cap)
    {
        cap = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out cap) && cap is >= 1 and <= 60;
    }
}
