using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core.FleetView;

// What the Fleet page is built from: the account roster only (owner rule, Dec 15; ui.md §6.6, #7650), as fleet.list answers it
// (agent-operations.md). No host hello, session snapshot or load feed reaches the page's figures.
// LoadBand: the roster's health.load band word (roster.md: healthy, tight, full or not-measured); absent or malformed is unknown.
public sealed record RosterMachine(string Id, bool Online, string? Name = null, DateTimeOffset? LastSeen = null, bool Complete = false,
    string? HostVersion = null, IReadOnlyDictionary<string, int>? SessionsByState = null, string? UpdateState = null, string? LoadBand = null);

// One session row. Stale: a cached copy from a machine that is offline or has not reported lately, never a current session.
// SessionId: the full id, only when it is canonical and names this row's node (FleetSessionId.ForNode).
public sealed record RosterSession(string Machine, string Node, string State, string? Name = null, string? Model = null,
    string? Effort = null, string? ContextTier = null, bool Stale = false, string? SessionId = null);

public sealed record FleetRoster(IReadOnlyList<RosterMachine> Machines, IReadOnlyList<RosterSession> Sessions)
{
    public static readonly FleetRoster Empty = new([], []);

    // A fleet.list read: one unpaged reply, or every page of one snapshot in order (agent-operations.md "Paging": the same snapshot,
    // count and rows, each index in turn, rows sessions in all). Anything else is a failed read (null), never a shorter fleet: a
    // machine whose sessions sit on a page not read would otherwise show a confirmed zero. An entry without its identifying fields
    // is left out; a field that is missing or malformed stays unknown. Machines come from the last page: the host re-checks them for
    // each page, so an earlier page can carry health that has since expired.
    public static FleetRoster? Read(params JsonElement[] pages)
    {
        if (pages.Length == 0 || pages.Any(r => r.ValueKind != JsonValueKind.Object)) { return null; }
        var paged = pages[0].TryGetProperty("page", out var first);
        if (!paged) { return pages.Length == 1 ? Parse(pages[0], Items(pages[0], "sessions")) : null; }
        if (first.ValueKind != JsonValueKind.Object || Text(first, "snapshot") is not { } snapshot
            || Count(first, "count") != pages.Length || Count(first, "rows") is not { } rows) { return null; }
        for (var i = 0; i < pages.Length; i++)
        {
            if (!pages[i].TryGetProperty("page", out var page) || page.ValueKind != JsonValueKind.Object || Text(page, "snapshot") != snapshot
                || Count(page, "count") != pages.Length || Count(page, "rows") != rows || Count(page, "index") != i) { return null; }
        }
        var sessions = pages.SelectMany(r => Items(r, "sessions")).ToList();
        return sessions.Count == rows ? Parse(pages[^1], sessions) : null;
    }

    static int? Count(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n >= 0 ? n : null;

    static FleetRoster Parse(JsonElement reply, IEnumerable<JsonElement> sessionItems)
    {
        var machines = new List<RosterMachine>();
        foreach (var m in Items(reply, "machines"))
        {
            if (Text(m, "machine") is not { } id) { continue; }
            DateTimeOffset? seen = m.TryGetProperty("lastSeen", out var ls) && ls.ValueKind == JsonValueKind.String && ls.TryGetDateTimeOffset(out var at) ? at : null;
            var health = m.TryGetProperty("health", out var h) ? MachineHealth.Read(h) : null;
            var version = health?.HostVersion is { } v && MachineHealth.IsVersion(v.Value) ? v.Value : null;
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
                m.TryGetProperty("complete", out var c) && c.ValueKind == JsonValueKind.True, version, counts, health?.UpdateState?.Value, Band(h)));
        }
        var sessions = new List<RosterSession>();
        foreach (var s in sessionItems)
        {
            if (Text(s, "machine") is not { } machine || Text(s, "node") is not { } node) { continue; }
            var stale = s.TryGetProperty("stale", out var st) && st.ValueKind == JsonValueKind.True
                || s.TryGetProperty("machineOnline", out var on) && on.ValueKind == JsonValueKind.False;
            sessions.Add(new(machine, node, Text(s, "state") ?? "unknown", Text(s, "name"), Text(s, "model"), Text(s, "effort"), Text(s, "contextTier"), stale,
                FleetSessionId.ForNode(Text(s, "sessionId"), node)));
        }
        return new(machines, sessions);
    }

    // health.load's value, held to the band's own rules (roster.md): stale or unavailable is only ever not-measured.
    static string? Band(JsonElement health) =>
        health.ValueKind == JsonValueKind.Object && health.TryGetProperty("load", out var l) && l.ValueKind == JsonValueKind.Object
        && Text(l, "value") is { } v and ("healthy" or "tight" or "full" or "not-measured")
        && (Text(l, "state") is "fresh" or "partial" || Text(l, "state") is "stale" or "unavailable" && v == "not-measured") ? v : null;

    static IEnumerable<JsonElement> Items(JsonElement reply, string name) =>
        reply.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];

    static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
