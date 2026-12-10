using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

internal sealed class FleetSessionIndex
{
    static readonly ConditionalWeakTable<ImmutableList<FleetSession>, FleetSessionIndex> cache = new();
    readonly Dictionary<string, List<FleetSession>> rows = new(StringComparer.Ordinal);
    readonly FleetNameIndex<FleetSession> names = new();

    FleetSessionIndex(IReadOnlyList<FleetSession> sessions)
    {
        foreach (var session in sessions)
        {
            Add(session.Node, session);
            if (FleetSessionId.ForNode(session.SessionId, session.Node) is { } uuid) { Add(uuid, session); }
            if (session.Name?.Trim() is { Length: > 0 } name) { names.Add(name, session); }
        }
    }

    void Add(string key, FleetSession session)
    {
        if (!rows.TryGetValue(key, out var matches)) { rows[key] = matches = []; }
        matches.Add(session);
    }

    public static FleetSessionIndex Get(IReadOnlyList<FleetSession> sessions)
    {
        // Only immutable published rows are reusable; custom mutable roster implementations
        // must not retain an index after replacing or editing their contents.
        return sessions is ImmutableList<FleetSession> immutable
            ? Prepared(immutable) ?? cache.GetValue(immutable, static rows => new(rows)) : new(sessions);
    }

    public static FleetSessionIndex? Prepared(ImmutableList<FleetSession> sessions) =>
        cache.TryGetValue(sessions, out var index) ? index : null;

    string[]? live;

    // Rows are immutable once indexed, so live ids are computed once per index.
    public IReadOnlyList<string> LiveIds => live ??= rows.Keys.Where(id => Find(id).Any()).ToArray();

    public IEnumerable<FleetSession> Find(string id)
    {
        var key = id.Length == 16 ? "agent_bridge_" + id : id;
        return rows.TryGetValue(key, out var matches)
            ? matches.Where(s => FleetSessionMatch.Matches(s, id)) : [];
    }

    public static IEnumerable<FleetSession> Find(IReadOnlyList<FleetSession> sessions, string id) =>
        Get(sessions).Find(id);

    public static IEnumerable<FleetSession> FindName(IReadOnlyList<FleetSession> sessions, string name) =>
        Get(sessions).names.Find(name);
}
