using System.Text.Json;

namespace AgentBridge.Protocol;

// The session a launch replaces, as replaces: "<canonical session id>", published under rosterReplacesV1. The id is exactly
// what the launcher supplied (fleet launch --replaces), never a name and never matched or guessed. Display only: it grants nothing.
public static class RosterReplaces
{
    public const string RelayCapability = "rosterReplacesV1";
    public const string Member = "replaces";

    // Absent, or a canonical full session id.
    public static bool ValidRow(JsonElement row) => !row.TryGetProperty(Member, out var id)
        || id.ValueKind == JsonValueKind.String && FleetSessionId.IsCanonical(id.GetString());

    // The valid id, else null.
    public static string? Read(JsonElement row) => row.TryGetProperty(Member, out var id) && ValidRow(row) ? id.GetString() : null;
}
