using System.Text.Json;

namespace AgentBridge.Host;

public sealed record AgentLaunchLimits
{
    public static readonly AgentLaunchLimits Default = new();
    public int LaunchesPerOriginPerHour { get; init; } = 3;
    public int LaunchesPerMachinePerHour { get; init; } = 10;
    public int LaunchAttemptsPerOriginPerHour { get; init; } = 20;
    public int LiveAgentLaunched { get; init; } = 6;
    public int AgentLaunchedIdleHours { get; init; } = 2;
    public const int AgentLaunchCeiling = 60;
    public const int AgentAttemptCeiling = 120;
    public const int AgentIdleHoursCeiling = 24;
    // The fleet route (the dispatcher's workers, agents.fleetLaunch): owner-set in config.json only, raisable to a hard ceiling, never unlimited (#2770).
    public const int FleetCeiling = 60;
    public int FleetPerHour { get; init; } = 8;
    public int LiveFleetWorkers { get; init; } = 6;
    // A temporary raise (agents.limits.raise, #2768): the owner's block in config.json; the 4-hour expiry is the host's own stamp (LimitRaise), never a config value.
    public int? FleetPerHourRaise { get; init; }
    public int? LiveFleetWorkersRaise { get; init; }
    public bool HasRaise => FleetPerHourRaise is not null || LiveFleetWorkersRaise is not null;

    internal static AgentLaunchLimits Read(JsonElement? limits, bool required, List<string> problems)
    {
        var d = Default;
        return new()
        {
            LaunchesPerOriginPerHour = ReadLimit("launchesPerOriginPerHour", d.LaunchesPerOriginPerHour, AgentLaunchCeiling),
            LaunchesPerMachinePerHour = ReadLimit("launchesPerMachinePerHour", d.LaunchesPerMachinePerHour, AgentLaunchCeiling),
            LaunchAttemptsPerOriginPerHour = ReadLimit("launchAttemptsPerOriginPerHour", d.LaunchAttemptsPerOriginPerHour, AgentAttemptCeiling, optional: true),
            LiveAgentLaunched = ReadLimit("liveAgentLaunched", d.LiveAgentLaunched, AgentLaunchCeiling),
            AgentLaunchedIdleHours = ReadLimit("agentLaunchedIdleHours", d.AgentLaunchedIdleHours, AgentIdleHoursCeiling),
            FleetPerHour = ReadFleet("fleetPerHour", d.FleetPerHour),
            LiveFleetWorkers = ReadFleet("liveFleetWorkers", d.LiveFleetWorkers),
            FleetPerHourRaise = ReadRaise("fleetPerHour"),
            LiveFleetWorkersRaise = ReadRaise("liveFleetWorkers"),
        };

        // The raise block: each value a whole number from 1, clamped to the hard ceiling; anything else is no raise for that limit. An unknown key is said.
        int? ReadRaise(string key)
        {
            if (limits is not { } section || !section.TryGetProperty("raise", out var raise) || raise.ValueKind != JsonValueKind.Object) { return null; }
            foreach (var p in raise.EnumerateObject())
            {
                if (p.Name is not ("fleetPerHour" or "liveFleetWorkers") && key == "fleetPerHour") { problems.Add($"agents.limits.raise.{p.Name} is not a setting; ignored"); }
            }
            return raise.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= 1 ? Math.Min(n, FleetCeiling) : null;
        }

        // A whole number from 1: above the hard ceiling it is the ceiling, and anything else is the default, so never unlimited. Neither is reported as a problem: a
        // problem in the agents section turns the whole policy (and so the route) off, and a clamp or a fallback only ever narrows what was asked.
        int ReadFleet(string key, int fallback)
        {
            if (limits is not { } section || !section.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) { return fallback; }
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= 1)
            { return Math.Min(n, FleetCeiling); }
            return fallback;
        }

        int ReadLimit(string key, int fallback, int ceiling, bool optional = false)
        {
            if (limits is { } section && section.TryGetProperty(key, out var value))
            {
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= 1 && n <= ceiling) { return n; }
                problems.Add($"agents.limits.{key} must be a whole number from 1 to {ceiling}; agent launch is refused");
            }
            else if (required && !optional) { problems.Add($"agents.limits.{key} is missing; agent launch is refused"); }
            return fallback;
        }
    }
}
