namespace AgentBridge.Host.Fleet;

internal sealed class FleetNameIndex<T>
{
    readonly Dictionary<string, List<T>> rows = new(StringComparer.Ordinal);

    public void Add(string name, T row)
    {
        if (!rows.TryGetValue(name, out var matches)) { rows[name] = matches = []; }
        matches.Add(row);
    }

    public void Remove(string name, T row)
    {
        if (!rows.TryGetValue(name, out var matches)) { return; }
        matches.Remove(row);
        if (matches.Count == 0) { rows.Remove(name); }
    }

    public IEnumerable<T> Find(string name) => rows.TryGetValue(name, out var matches) ? matches : [];
}
