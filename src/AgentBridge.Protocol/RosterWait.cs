using System.Text.Json;

namespace AgentBridge.Protocol;

// The wait axis (#6397, Decision 4): a waiting row says what it waits on, so the state vocabulary stays six. A pending form
// is state waiting plus wait {kind: "form", since}, published under rosterWaitV1. The legacy awaitingAnswer state
// (rosterAwaitingAnswer) stays an alias that readers normalize to exactly this.
public static class RosterWait
{
    public const string RelayCapability = "rosterWaitV1";
    public const string Member = "wait";
    public const string Form = "form";
    // Roster cut 14 (#5728): a tool-permission prompt waiting on the person, published under rosterWaitKindsV1 only, and dark until
    // every reader host takes it (an older reader refuses a kind it lacks). Readers here take both.
    public const string Approval = "approval";
    public const string KindsCapability = "rosterWaitKindsV1";
    static bool Known(string? kind) => kind is Form or Approval;

    // Absent, or exactly {kind, since} with a closed kind (form, approval), and only on a waiting row.
    public static bool ValidRow(JsonElement row)
    {
        if (!row.TryGetProperty(Member, out var wait)) { return true; }
        if (wait.ValueKind != JsonValueKind.Object || !row.TryGetProperty("state", out var state)
            || state.ValueKind != JsonValueKind.String || state.GetString() != "waiting") { return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in wait.EnumerateObject()) { if (p.Name is not ("kind" or "since") || !seen.Add(p.Name)) { return false; } }
        return wait.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && Known(kind.GetString())
            && wait.TryGetProperty("since", out var since) && RosterFieldCatalog.Time(since, out _);
    }

    // The valid wait's kind and time, else null.
    public static (string Kind, DateTimeOffset Since)? Read(JsonElement row) =>
        row.TryGetProperty(Member, out var wait) && ValidRow(row) && RosterFieldCatalog.Time(wait.GetProperty("since"), out var at)
            ? (wait.GetProperty("kind").GetString()!, at) : null;
}