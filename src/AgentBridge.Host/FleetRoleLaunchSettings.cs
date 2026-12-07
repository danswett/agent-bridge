using System.Text.Json;

namespace AgentBridge.Host;

internal static class FleetRoleLaunchSettings
{
    public const string Op = "host.agents.fleetRoleLaunch";

    public static object Handle(string folder, JsonElement data, Action<string> log, Action authorizeChange)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => p.Name != "value")
            || data.EnumerateObject().Count() > 1)
        { throw new InvalidOperationException("refused: supply an empty object to read or one value to set role launch settings"); }
        FleetRoleLaunchPolicy? change = null;
        if (data.TryGetProperty("value", out var value))
        {
            var problems = new List<string>();
            change = FleetRoleLaunchPolicy.Read(value, problems);
            if (problems.Count != 0) { throw new InvalidOperationException("refused: " + problems[0]); }
        }
        try
        {
            var (current, problem) = HostSettings.CurrentAgents(folder);
            if (problem is not null) { throw new InvalidOperationException("refused: fix the host configuration before reading or changing role launch settings"); }
            if (change is not null && !Same(current.FleetRoleLaunch, change))
            {
                HostConfigFile.Patch(folder, null, null, fleetRoleLaunch: change, check: (path, text) =>
                {
                    var (saved, error) = HostSettings.Parse(text, path);
                    if (error is not null || saved.AgentsProblems.Count != 0 || !Same(saved.Agents.FleetRoleLaunch, change))
                    { throw new InvalidOperationException("refused: role launch settings would not read back as requested"); }
                    authorizeChange();
                });
                log($"local pipe: {Op} changed by the local app");
            }
            var (policy, error) = HostSettings.CurrentAgents(folder);
            if (error is not null) { throw new InvalidOperationException("refused: role launch settings could not be read back"); }
            return new { value = policy.FleetRoleLaunch };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { throw new InvalidOperationException("refused: role launch settings could not be read or saved", e); }
    }

    static bool Same(FleetRoleLaunchPolicy a, FleetRoleLaunchPolicy b) =>
        a.Enabled == b.Enabled && a.LivePerMachine == b.LivePerMachine && a.LaunchesPerCallerPerHour == b.LaunchesPerCallerPerHour
        && a.LeadRoles.SequenceEqual(b.LeadRoles, StringComparer.Ordinal);
}
