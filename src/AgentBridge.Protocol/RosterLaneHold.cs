using System.Text.Json;

namespace AgentBridge.Protocol;

// A delivery lane held by a draft (Chief m11, messaging): after 2 minutes of an input box read non-empty, the row carries
// laneHold {kind: "draft", since}, published under rosterLaneHoldV1, so fleet list can say why messages to it wait.
// Display only: it never grants or refuses delivery.
public static class RosterLaneHold
{
    public const string RelayCapability = "rosterLaneHoldV1";
    public const string Member = "laneHold";
    public const string Draft = "draft";

    // Absent, or exactly {kind, since} with a closed kind.
    public static bool ValidRow(JsonElement row)
    {
        if (!row.TryGetProperty(Member, out var hold)) { return true; }
        if (hold.ValueKind != JsonValueKind.Object) { return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in hold.EnumerateObject()) { if (p.Name is not ("kind" or "since") || !seen.Add(p.Name)) { return false; } }
        return hold.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == Draft
            && hold.TryGetProperty("since", out var since) && RosterFieldCatalog.Time(since, out _);
    }

    // The valid hold's kind and time, else null.
    public static (string Kind, DateTimeOffset Since)? Read(JsonElement row) =>
        row.TryGetProperty(Member, out var hold) && ValidRow(row) && RosterFieldCatalog.Time(hold.GetProperty("since"), out var at)
            ? (hold.GetProperty("kind").GetString()!, at) : null;
}
