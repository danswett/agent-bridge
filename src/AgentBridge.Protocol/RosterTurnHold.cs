using System.Text.Json;

namespace AgentBridge.Protocol;

// FABLE-TURNS-REVIEW step 2: mail a headless session's keeper holds behind its open turn, as turnHold {since, held, urgent},
// published under rosterTurnHoldV1. since is when that turn began, held how many messages wait behind it, urgent how many of
// them are urgent. Present only while the keeper's fresh report holds at least one message; readers treat absence as none or
// unknown. Counts only: no sender, text or id, and it grants nothing.
public static class RosterTurnHold
{
    public const string RelayCapability = "rosterTurnHoldV1";
    public const string Member = "turnHold";

    // The member as sent, or null when nothing is held.
    public static object? From(DateTimeOffset since, int held, int urgent) => held > 0
        ? new { since, held, urgent = Math.Clamp(urgent, 0, held) } : null;

    // Absent, or exactly {since, held, urgent} with 0 <= urgent <= held and held >= 1.
    public static bool ValidRow(JsonElement row)
    {
        if (!row.TryGetProperty(Member, out var hold)) { return true; }
        if (hold.ValueKind != JsonValueKind.Object) { return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in hold.EnumerateObject()) { if (p.Name is not ("since" or "held" or "urgent") || !seen.Add(p.Name)) { return false; } }
        return hold.TryGetProperty("since", out var since) && RosterFieldCatalog.Time(since, out _)
            && hold.TryGetProperty("held", out var held) && held.ValueKind == JsonValueKind.Number && held.TryGetInt32(out var h) && h >= 1
            && hold.TryGetProperty("urgent", out var urgent) && urgent.ValueKind == JsonValueKind.Number && urgent.TryGetInt32(out var u) && u >= 0 && u <= h;
    }

    // The valid member, else null.
    public static (DateTimeOffset Since, int Held, int Urgent)? Read(JsonElement row)
    {
        if (!row.TryGetProperty(Member, out var hold) || !ValidRow(row)) { return null; }
        RosterFieldCatalog.Time(hold.GetProperty("since"), out var since);
        return (since, hold.GetProperty("held").GetInt32(), hold.GetProperty("urgent").GetInt32());
    }
}
