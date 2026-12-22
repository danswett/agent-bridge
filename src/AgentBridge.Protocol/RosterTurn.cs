using System.Text.Json;

namespace AgentBridge.Protocol;

// Roster cut 14 (#5728), second slice: the session's latest turn as turn {id, startedAt, running}, published under rosterTurnV1
// (docs/design/roster-contract.md, turn). id is activity.turn, the 16-character hash of the record that started it (v1-history.md),
// never its text; startedAt is that record's own time; running is whether the session is working. A turn whose id or start the
// host cannot read is absent, which readers treat as unknown. Evidence only: it grants nothing.
public static class RosterTurn
{
    public const string RelayCapability = "rosterTurnV1";
    public const string Member = "turn";
    const int IdLength = 16;

    public static bool IsId(string? id) => id is { Length: IdLength } && id.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');

    // The member as sent, or null when the turn's id or start is unknown.
    public static object? From(Session s) => IsId(s.Activity.Turn) && s.TurnStartedAt is { } started
        ? new { id = s.Activity.Turn, startedAt = started, running = s.Status == SessionStatus.Working } : null;

    // Absent, or exactly {id, startedAt, running}.
    public static bool ValidRow(JsonElement row)
    {
        if (!row.TryGetProperty(Member, out var turn)) { return true; }
        if (turn.ValueKind != JsonValueKind.Object) { return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in turn.EnumerateObject()) { if (p.Name is not ("id" or "startedAt" or "running") || !seen.Add(p.Name)) { return false; } }
        return turn.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && IsId(id.GetString())
            && turn.TryGetProperty("startedAt", out var started) && RosterFieldCatalog.Time(started, out _)
            && turn.TryGetProperty("running", out var running) && running.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    // The valid member, else null.
    public static (string Id, DateTimeOffset StartedAt, bool Running)? Read(JsonElement row)
    {
        if (!row.TryGetProperty(Member, out var turn) || !ValidRow(row)) { return null; }
        RosterFieldCatalog.Time(turn.GetProperty("startedAt"), out var started);
        return (turn.GetProperty("id").GetString()!, started, turn.GetProperty("running").GetBoolean());
    }
}
