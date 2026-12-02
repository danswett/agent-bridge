using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

internal sealed class FleetSessionIndex
{
    static readonly ConditionalWeakTable<ImmutableList<FleetSession>, FleetSessionIndex> cache = new();
    readonly Dictionary<string, List<FleetSession>> rows = new(StringComparer.Ordinal);

    FleetSessionIndex(IReadOnlyList<FleetSession> sessions)
    {
        foreach (var session in sessions)
        {
            Add(session.Node, session);
            if (FleetSessionId.ForNode(session.SessionId, session.Node) is { } uuid) { Add(uuid, session); }
        }
    }

    void Add(string key, FleetSession session)
    {
        if (!rows.TryGetValue(key, out var matches)) { rows[key] = matches = []; }
        matches.Add(session);
    }

    public static IEnumerable<FleetSession> Find(IReadOnlyList<FleetSession> sessions, string id)
    {
        // Only immutable published rows are reusable; custom mutable roster implementations
        // must not retain an index after replacing or editing their contents.
        var index = sessions is ImmutableList<FleetSession> immutable
            ? cache.GetValue(immutable, static rows => new(rows)) : new(sessions);
        var key = id.Length == 16 ? "agent_bridge_" + id : id;
        return index.rows.TryGetValue(key, out var matches)
            ? matches.Where(s => FleetSessionMatch.Matches(s, id)) : [];
    }
}
