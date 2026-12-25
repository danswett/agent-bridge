using System.Text.Json;

namespace AgentBridge.Protocol;

// Roster cut 16a (#5743; roster-contract.md "View, identity and lifecycle": stopIntent): each session row's durable stop intent, from
// the host's verified stop journal, published under rosterStopIntentV1. Known none is explicit ({state:none}); an absent member is
// unknown (the journal could not be verified), never none. A reservation is never released: a refused stop stays reserved, so no
// reader takes it as a session free to stop again. It grants nothing and authorizes no stop.
public static class RosterStopIntent
{
    public const string RelayCapability = "rosterStopIntentV1";
    public const string Member = "stopIntent";
    public static IReadOnlyList<string> Members { get; } = [Member];
    static readonly HashSet<string> States = ["reserved", "attempted", "unconfirmed", "ended"];

    public static RosterStopIntentValue None { get; } = new("none");

    public static bool ValidRow(JsonElement row) => !row.TryGetProperty(Member, out var v) || Valid(v);

    static bool Valid(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object || !v.TryGetProperty("state", out var s) || s.ValueKind != JsonValueKind.String) { return false; }
        var names = v.EnumerateObject().Select(p => p.Name).ToList();
        if (names.Count != names.Distinct(StringComparer.Ordinal).Count()) { return false; }
        if (s.GetString() == "none") { return names.Count == 1; }
        return States.Contains(s.GetString()!) && names.Count == 3
            && v.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParseExact(id.GetString(), "D", out var g)
            && g != Guid.Empty && id.GetString() == g.ToString("D")
            && v.TryGetProperty("revision", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var n) && n > 0;
    }
}

// A row's stopIntent. None carries only its state; any other state carries the stop operation's id and the journal sequence
// of its latest row. Top level, not nested in RosterStopIntent, so the protocol vectors can name it.
public sealed record RosterStopIntentValue(string State, string? Id = null, long? Revision = null);
