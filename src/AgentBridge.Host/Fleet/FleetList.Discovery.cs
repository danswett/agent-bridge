using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetList
{
    sealed record DiscoveryFilter(string DisplayRole, string? State, bool WithNames);
    sealed record DiscoveryCandidate(string Node, string State, string DisplayRole,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FleetWait? Wait = null);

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
            if (!FleetDiscoveryIndex.IsState(state))
            { throw new InvalidOperationException("refused: fleet.find displayRole state must be working, waiting, idle, ending, awaitingAnswer, agents, shell, errored or parked"); }
        }
        var content = data.TryGetProperty("include", out var include) && include.ValueKind == JsonValueKind.String && include.GetString() == "content";
        return new(known, state, content);
    }

    object Discover(FleetRosterSnapshot snapshot, DiscoveryFilter filter)
    {
        var machines = ProjectMachines(snapshot.Machines, (time ?? TimeProvider.System).GetUtcNow());
        var candidates = snapshot.Machines.Where(m => m.Online)
            .SelectMany(m => FleetDiscoveryIndex.Find(m.Sessions, filter.DisplayRole, filter.State).Select(s => (m, s)))
            .Where(p => !(p.s.Evidence?.Copy().TryGetValue("stale", out var stale) == true && stale.ValueKind == JsonValueKind.True))
            .OrderBy(p => p.s.Node, StringComparer.Ordinal).ThenBy(p => p.m.Id, StringComparer.Ordinal)
            .ThenBy(p => p.s.State, StringComparer.Ordinal).ThenBy(p => filter.WithNames ? p.s.Name : null, StringComparer.Ordinal)
            .Select(p => new DiscoveryCandidate(p.s.Node, p.s.State, filter.DisplayRole, filter.WithNames ? p.s.Name : null, p.s.Wait)).ToList();
        // Descriptive candidates carry no holder/trust claim, even when there is exactly one.
        return new { result = "candidates", fleetScope = snapshot.FleetScope, candidates, machines };
    }
}
