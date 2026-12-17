using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

internal sealed class FleetDiscoveryIndex
{
    static readonly ConditionalWeakTable<ImmutableList<FleetSession>, FleetDiscoveryIndex> cache = new();
    readonly Dictionary<(string Role, string? State), List<FleetSession>> rows = new();

    FleetDiscoveryIndex(IReadOnlyList<FleetSession> sessions)
    {
        foreach (var session in sessions)
        {
            if (DisplayRoles.Known(session.DisplayRole) is not { } role || !IsState(session.State)) { continue; }
            Add((role, null), session);
            Add((role, session.State), session);
            // The legacy filter is an alias for waiting on a form (Decision 4).
            if (session is { State: "waiting", Wait.Kind: RosterWait.Form }) { Add((role, RegistrySessionStates.AwaitingAnswer), session); }
        }
    }

    void Add((string Role, string? State) key, FleetSession session)
    {
        if (!rows.TryGetValue(key, out var matches)) { rows[key] = matches = []; }
        matches.Add(session);
    }

    public static bool IsState(string? state) =>
        RegistrySessionStates.IsKnown(state) || state is "agents" or "shell" or "errored" or "parked";

    public static IEnumerable<FleetSession> Find(IReadOnlyList<FleetSession> sessions, string role, string? state)
    {
        // Mutable custom rosters must not retain an index across edits.
        var index = sessions is ImmutableList<FleetSession> immutable
            ? cache.GetValue(immutable, static rows => new(rows)) : new(sessions);
        return index.rows.TryGetValue((role, state), out var matches) ? matches : [];
    }
}
