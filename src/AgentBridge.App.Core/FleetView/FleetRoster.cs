using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core.FleetView;

// What the Fleet page is built from: the account roster only (owner rule, Dec 15; ui.md §6.6, #7650), as fleet.list answers it
// (agent-operations.md). No host hello, session snapshot or load feed reaches the page's figures.
public sealed record RosterMachine(string Id, bool Online, string? Name = null, DateTimeOffset? LastSeen = null, bool Complete = false,
    string? HostVersion = null, IReadOnlyDictionary<string, int>? SessionsByState = null);

// One session row. Stale: a cached copy from a machine that is offline or has not reported lately, never a current session.
public sealed record RosterSession(string Machine, string Node, string State, string? Name = null, string? Model = null,
    string? Effort = null, string? ContextTier = null, bool Stale = false);

public sealed record FleetRoster(IReadOnlyList<RosterMachine> Machines, IReadOnlyList<RosterSession> Sessions)
{
    public static readonly FleetRoster Empty = new([], []);

    // A fleet.list reply. An entry without its identifying fields is left out; a field that is missing or malformed stays unknown.
    public static FleetRoster Read(JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Object) { return Empty; }
        var machines = new List<RosterMachine>();
        foreach (var m in Items(reply, "machines"))
        {
            if (Text(m, "machine") is not { } id) { continue; }
            DateTimeOffset? seen = m.TryGetProperty("lastSeen", out var ls) && ls.ValueKind == JsonValueKind.String && ls.TryGetDateTimeOffset(out var at) ? at : null;
            var version = m.TryGetProperty("health", out var h) && MachineHealth.Read(h)?.HostVersion is { } v && MachineHealth.IsVersion(v.Value) ? v.Value : null;
            Dictionary<string, int>? counts = null;
            if (m.TryGetProperty("sessionsByState", out var byState) && byState.ValueKind == JsonValueKind.Object)
            {
                counts = new(StringComparer.Ordinal);
                foreach (var p in byState.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out var n) || n < 0) { counts = null; break; }
                    counts[p.Name] = n;
                }
            }
            machines.Add(new(id, Text(m, "state") == "online", Text(m, "machineName"), seen,
                m.TryGetProperty("complete", out var c) && c.ValueKind == JsonValueKind.True, version, counts));
        }
        var sessions = new List<RosterSession>();
        foreach (var s in Items(reply, "sessions"))
        {
            if (Text(s, "machine") is not { } machine || Text(s, "node") is not { } node) { continue; }
            var stale = s.TryGetProperty("stale", out var st) && st.ValueKind == JsonValueKind.True
                || s.TryGetProperty("machineOnline", out var on) && on.ValueKind == JsonValueKind.False;
            sessions.Add(new(machine, node, Text(s, "state") ?? "unknown", Text(s, "name"), Text(s, "model"), Text(s, "effort"), Text(s, "contextTier"), stale));
        }
        return new(machines, sessions);
    }

    static IEnumerable<JsonElement> Items(JsonElement reply, string name) =>
        reply.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];

    static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
