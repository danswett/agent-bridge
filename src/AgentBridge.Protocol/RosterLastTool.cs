using System.Text.Json;

namespace AgentBridge.Protocol;

// Roster cut 14 (#5728), first slice: the session's latest tool call as lastTool {kind, state, startedAt, endedAt?}, published
// under rosterLastToolV1 from the host's own Activity.CurrentTool (docs/design/roster-contract.md, lastTool). kind is a closed
// category from the tool's name, never its arguments or summary; a tool outside the known names is "other". Display and
// health evidence only: it grants nothing.
public static class RosterLastTool
{
    public const string RelayCapability = "rosterLastToolV1";
    public const string Member = "lastTool";
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>(["shell", "read", "edit", "search", "web", "agent", "other"], StringComparer.Ordinal);
    static readonly IReadOnlySet<string> States = new HashSet<string>(["running", "done", "failed"], StringComparer.Ordinal);

    // Copilot CLI and Claude Code tool names, case-insensitive.
    static readonly Dictionary<string, string> ByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bash"] = "shell", ["powershell"] = "shell", ["shell"] = "shell", ["read_bash"] = "shell", ["write_bash"] = "shell", ["stop_bash"] = "shell",
        ["read_powershell"] = "shell", ["write_powershell"] = "shell", ["stop_powershell"] = "shell", ["bashoutput"] = "shell", ["killshell"] = "shell",
        ["view"] = "read", ["read"] = "read", ["notebookread"] = "read",
        ["edit"] = "edit", ["create"] = "edit", ["write"] = "edit", ["multiedit"] = "edit", ["notebookedit"] = "edit", ["apply_patch"] = "edit",
        ["grep"] = "search", ["glob"] = "search", ["ls"] = "search",
        ["web_fetch"] = "web", ["web_search"] = "web", ["webfetch"] = "web", ["websearch"] = "web",
        ["task"] = "agent", ["read_agent"] = "agent", ["write_agent"] = "agent", ["list_agents"] = "agent",
    };

    public static string KindOf(string? name) => name is not null && ByName.TryGetValue(name, out var kind) ? kind : "other";

    // The member as sent, or null with no tool: a running tool has no endedAt, a finished one keeps it when the host saw it end
    // no earlier than its start (an end read out of order is left out, never sent for the relay to refuse the whole record).
    public static object? From(ToolCall? tool) => tool is null ? null : new
    {
        kind = KindOf(tool.Name),
        state = tool.Status switch { ToolStatus.Done => "done", ToolStatus.Failed => "failed", _ => "running" },
        startedAt = tool.StartedAt,
        endedAt = tool.Status != ToolStatus.Running && tool.EndedAt >= tool.StartedAt ? tool.EndedAt : null,
    };

    // Absent, or exactly {kind, state, startedAt, endedAt?} with closed kind and state, no end while running, and no end before the start.
    public static bool ValidRow(JsonElement row)
    {
        if (!row.TryGetProperty(Member, out var tool)) { return true; }
        if (tool.ValueKind != JsonValueKind.Object) { return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in tool.EnumerateObject()) { if (p.Name is not ("kind" or "state" or "startedAt" or "endedAt") || !seen.Add(p.Name)) { return false; } }
        if (!(tool.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && Kinds.Contains(kind.GetString()!)
            && tool.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String && States.Contains(state.GetString()!)
            && tool.TryGetProperty("startedAt", out var started) && RosterFieldCatalog.Time(started, out var startedAt))) { return false; }
        if (!tool.TryGetProperty("endedAt", out var ended)) { return true; }
        return state.GetString() != "running" && RosterFieldCatalog.Time(ended, out var endedAt) && endedAt >= startedAt;
    }

    // The valid member, else null.
    public static (string Kind, string State, DateTimeOffset StartedAt, DateTimeOffset? EndedAt)? Read(JsonElement row)
    {
        if (!row.TryGetProperty(Member, out var tool) || !ValidRow(row)) { return null; }
        RosterFieldCatalog.Time(tool.GetProperty("startedAt"), out var started);
        DateTimeOffset? ended = tool.TryGetProperty("endedAt", out var end) && RosterFieldCatalog.Time(end, out var at) ? at : null;
        return (tool.GetProperty("kind").GetString()!, tool.GetProperty("state").GetString()!, started, ended);
    }
}
