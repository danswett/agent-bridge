using System.Collections.Immutable;

namespace AgentBridge.Host.Fleet;

// Built once with the immutable publication, never from a caller's mutable roster. Given the previous
// publication's index over the same machine ids in the same order, only machines whose session list
// changed are re-indexed (https://github.com/danswett/agent-bridge/issues/6440).
internal sealed class FleetMachineIndex
{
    readonly ImmutableArray<FleetMachine> machines;
    readonly ImmutableDictionary<string, ImmutableArray<int>> ids;
    readonly int[] incomplete;

    public FleetMachineIndex(ImmutableArray<FleetMachine> machines, FleetMachineIndex? previous = null)
    {
        this.machines = machines;
        incomplete = machines.Select((m, i) => (m, i)).Where(p => p.m.Online && p.m.Truncated).Select(p => p.i).ToArray();
        ids = previous is not null && SameMachines(previous.machines, machines) ? Update(previous, machines) : Build(machines);
    }

    static bool SameMachines(ImmutableArray<FleetMachine> before, ImmutableArray<FleetMachine> after)
    {
        if (before.Length != after.Length) { return false; }
        for (var i = 0; i < after.Length; i++)
        {
            // A reused mutable list could have changed in place, so only immutable rows are diffed.
            if (!string.Equals(before[i].Id, after[i].Id, StringComparison.Ordinal)
                || before[i].Sessions is not ImmutableList<FleetSession> || after[i].Sessions is not ImmutableList<FleetSession>) { return false; }
        }
        return true;
    }

    static ImmutableDictionary<string, ImmutableArray<int>> Build(ImmutableArray<FleetMachine> machines)
    {
        var ids = ImmutableDictionary.CreateBuilder<string, ImmutableArray<int>>(StringComparer.Ordinal);
        for (var i = 0; i < machines.Length; i++) { Add(ids, machines[i], i); }
        return ids.ToImmutable();
    }

    static ImmutableDictionary<string, ImmutableArray<int>> Update(FleetMachineIndex previous, ImmutableArray<FleetMachine> machines)
    {
        var ids = previous.ids;
        ImmutableDictionary<string, ImmutableArray<int>>.Builder? changed = null;
        for (var i = 0; i < machines.Length; i++)
        {
            var before = previous.machines[i].Sessions;
            if (ReferenceEquals(before, machines[i].Sessions)) { continue; }
            changed ??= ids.ToBuilder();
            foreach (var id in FleetSessionIndex.Get(before).LiveIds)
            {
                if (!changed.TryGetValue(id, out var matches)) { continue; }
                matches = matches.Remove(i);
                if (matches.IsEmpty) { changed.Remove(id); } else { changed[id] = matches; }
            }
            Add(changed, machines[i], i);
        }
        return changed?.ToImmutable() ?? ids;
    }

    static void Add(ImmutableDictionary<string, ImmutableArray<int>>.Builder ids, FleetMachine machine, int index)
    {
        foreach (var id in FleetSessionIndex.Get(machine.Sessions).LiveIds)
        {
            var matches = ids.TryGetValue(id, out var found) ? found : [];
            if (matches.Contains(index)) { continue; }
            var at = 0;
            while (at < matches.Length && matches[at] < index) { at++; }
            ids[id] = matches.Insert(at, index);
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
