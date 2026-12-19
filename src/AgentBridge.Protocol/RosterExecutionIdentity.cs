using System.Text.Json;

namespace AgentBridge.Protocol;

// Roster cut 7 (#6122; roster-contract.md "Exact fields": agentKind, cliVersion, hostVersion): which agent an execution runs, the
// agent CLI's version and the host's, per session row, published under rosterExecutionIdentityV1. agentKind is closed; a version is
// printable ASCII of at most 64 characters, never inferred: a member the host does not know is absent.
public static class RosterExecutionIdentity
{
    public const string RelayCapability = "rosterExecutionIdentityV1";
    public const int MaxVersion = 64;
    public static IReadOnlyList<string> Members { get; } = ["agentKind", "cliVersion", "hostVersion"];
    static readonly HashSet<string> Kinds = ["copilot", "claude", "codex", "unknown"];

    public static bool ValidRow(JsonElement row) =>
        (!row.TryGetProperty("agentKind", out var kind) || kind.ValueKind == JsonValueKind.String && Kinds.Contains(kind.GetString()!))
        && Version(row, "cliVersion") && Version(row, "hostVersion");

    // The row's agent kind as published: a known agent, else unknown.
    public static string KindOf(AgentKind agent) => agent switch
    {
        AgentKind.Copilot => "copilot",
        AgentKind.Claude => "claude",
        AgentKind.Codex => "codex",
        _ => "unknown",
    };

    // The row's agent kind if it publishes a valid one (#8544), else null.
    public static string? ReadKind(JsonElement row) =>
        row.TryGetProperty("agentKind", out var kind) && kind.ValueKind == JsonValueKind.String && Kinds.Contains(kind.GetString()!) ? kind.GetString() : null;

    // A version as published: printable ASCII, 1 to 64 characters; anything else is not known.
    public static string? Clean(string? version) => version is { Length: > 0 and <= MaxVersion } v && v.All(c => c is >= ' ' and <= '~') ? v : null;

    static bool Version(JsonElement row, string member) =>
        !row.TryGetProperty(member, out var v) || v.ValueKind == JsonValueKind.String && Clean(v.GetString()) is not null;
}
