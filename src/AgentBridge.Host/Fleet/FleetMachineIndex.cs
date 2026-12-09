using System.Collections.Immutable;

namespace AgentBridge.Host.Fleet;

// Built once with the immutable publication, never from a caller's mutable roster.
internal sealed class FleetMachineIndex(ImmutableArray<FleetMachine> machines)
{
    readonly Dictionary<string, HashSet<int>> ids = Build(machines);
    readonly int[] incomplete = machines.Select((m, i) => (m, i)).Where(p => p.m.Online && p.m.Truncated).Select(p => p.i).ToArray();

    static Dictionary<string, HashSet<int>> Build(ImmutableArray<FleetMachine> machines)
    {
        var ids = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        for (var i = 0; i < machines.Length; i++)
        {
            foreach (var id in FleetSessionIndex.Get(machines[i].Sessions).LiveIds) { Add(id, i); }
        }
        return ids;

        void Add(string id, int machine)
        {
            if (!ids.TryGetValue(id, out var matches)) { ids[id] = matches = []; }
            matches.Add(machine);
        }
    }

    public IEnumerable<FleetMachine> Find(string id, string? machine)
    {
        var key = id.Length == 16 ? "agent_bridge_" + id : id;
        // A miss or pin must retain stale, unverified or missing-record evidence before claiming absence.
        if (machine is not null || !ids.TryGetValue(key, out var matches)) { return machines.Where(m => machine is null || m.Id == machine); }
        IEnumerable<int> selected = matches.Concat(incomplete).Distinct().Order();
        return selected.Select(i => machines[i]).Where(m => machine is null || m.Id == machine);
    }
}
