using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetList
{
    sealed record DiscoveryFilter(string DisplayRole, string? State, bool WithNames);
    sealed record DiscoveryCandidate(string Node, string State, string DisplayRole,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name);

    static DiscoveryFilter ReadDiscovery(JsonElement data)
    {
        var role = data.GetProperty("displayRole");
        if (role.ValueKind != JsonValueKind.String || DisplayRoles.Known(role.GetString()) is not { } known
            || data.TryGetProperty("sessionId", out _) || data.TryGetProperty("name", out _)
            || data.TryGetProperty("machine", out _) || data.TryGetProperty("machineName", out _))
        { throw new InvalidOperationException("refused: fleet.find displayRole needs an exclusive normalized display role; discovery never routes"); }
        string? state = null;
        if (data.TryGetProperty("state", out var value))
        {
            state = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (!DiscoveryState(state))
            { throw new InvalidOperationException("refused: fleet.find displayRole state must be working, waiting, idle, ending or errored"); }
        }
        var content = data.TryGetProperty("include", out var include) && include.ValueKind == JsonValueKind.String && include.GetString() == "content";
        return new(known, state, content);
    }

    static bool DiscoveryState(string? state) => state is "working" or "waiting" or "idle" or "ending" or "errored";

    object Discover(FleetRosterSnapshot snapshot, DiscoveryFilter filter)
    {
        var (sessions, machines) = Project(snapshot.Machines, filter.WithNames, (time ?? TimeProvider.System).GetUtcNow());
        var candidates = sessions.Where(s => s.MachineOnline && s.DisplayRole == filter.DisplayRole && DiscoveryState(s.State)
            && (filter.State is null || s.State == filter.State)
            && !(s.Evidence?.Copy().TryGetValue("stale", out var stale) == true && stale.ValueKind == JsonValueKind.True))
            .OrderBy(s => s.Node, StringComparer.Ordinal).ThenBy(s => s.Machine, StringComparer.Ordinal)
            .ThenBy(s => s.State, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => new DiscoveryCandidate(s.Node, s.State, filter.DisplayRole, s.Name)).ToList();
        // Descriptive candidates carry no holder/trust claim, even when there is exactly one.
        return new { result = "candidates", fleetScope = snapshot.FleetScope, candidates, machines };
    }
}
