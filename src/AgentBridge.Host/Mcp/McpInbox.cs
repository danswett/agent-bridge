using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentBridge.Host.Mcp;

// read_inbox (#5920, docs/design/doorbell-mailbox-delivery.md section 3): the MCP door to the host's inbox.read and inbox.commit.
// The mailbox is the attributed session's own; the host also binds it to this process's ancestry and decides everything else.
// Read = ack: a fresh page is committed only after its tool result is written and flushed (McpServer.RunAsync); a replay
// (`page`) commits nothing. A refusal surfaces only as its closed reason, never host text, a body or a sender.
public static class McpInbox
{
    public const string Capability = "inbox.read";
    static readonly HashSet<string> Reasons = ["unavailable", "request", "session-mismatch", "ancestry-unreadable", "ancestry-ambiguous",
        "through", "uncertain", "pageBudget", "page"];

    // The session of an `agent:<machine>/<session>` principal: exactly one '/', both parts non-empty. A script, unattributed or
    // malformed principal has no mailbox.
    public static string? SessionOf(string? principal) =>
        principal is not null && principal.StartsWith("agent:", StringComparison.Ordinal) && principal.Split('/') is [var machine, var session]
            && machine.Length > "agent:".Length && session.Length > 0 ? session : null;

    // Arguments are already validated. Returns the result and, for an ordinary read, the page to commit once it is written.
    public static async Task<(JsonObject Result, string? Commit)> ReadAsync(IMcpCalls host, string session, JsonObject args, CancellationToken ct = default)
    {
        if (args["session"] is JsonValue s && (string?)s != session) { throw Refused("session-mismatch"); }
        var data = new JsonObject { ["session"] = session };
        foreach (var key in new[] { "through", "page" }) { if (args[key] is JsonValue v) { data[key] = (string?)v; } }
        var reply = await host.CallAsync("inbox.read", data, ct: ct);
        if (reply.ValueKind != JsonValueKind.Object) { throw new McpToolException("The host's inbox reply was not understood."); }
        if (reply.TryGetProperty("refused", out var r)) { throw Refused(r.ValueKind == JsonValueKind.String ? r.GetString() : null); }
        if (!reply.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String
            || !reply.TryGetProperty("page", out var page) || page.ValueKind != JsonValueKind.String)
        { throw new McpToolException("The host's inbox reply was not understood."); }
        // The text goes in structuredContent too: a client that shows only structuredContent must never see a cursor without messages.
        var structured = new JsonObject { ["text"] = text.GetString(), ["page"] = page.GetString() };
        if (reply.TryGetProperty("through", out var through)) { structured["through"] = JsonNode.Parse(through.GetRawText()); }
        if (reply.TryGetProperty("more", out var more)) { structured["more"] = JsonNode.Parse(more.GetRawText()); }
        var result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text.GetString() }), ["structuredContent"] = structured };
        return (result, data.ContainsKey("page") ? null : page.GetString());
    }

    // After the result is out. A commit that fails or is refused leaves the page unread, so it is shown again; true only when confirmed.
    public static async Task<bool> CommitAsync(IMcpCalls host, string session, string page, CancellationToken ct = default)
    {
        try { return (await host.CallAsync("inbox.commit", new JsonObject { ["session"] = session, ["page"] = page }, ct: ct)) is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("page", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() == page; }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }

    // Design section 5 (#6156): this server serves read_inbox, so it proves its session's reader to the host, which holds
    // the proof until this connection closes. A refusal or an older host only leaves the session on the typed route.
    public static async Task<bool> RegisterAsync(IMcpCalls host, string session, CancellationToken ct = default)
    {
        try
        {
            var reply = await host.CallAsync(InboxReadOps.Register, new JsonObject { ["session"] = session, ["reader"] = ProvenReaderGate.Capability, ["verbs"] = new JsonArray("read") }, ct: ct);
            return reply.ValueKind == JsonValueKind.Object && !reply.TryGetProperty("refused", out _)
                && reply.TryGetProperty("registered", out var registered) && registered.ValueKind == JsonValueKind.True;
        }
        catch (McpToolException) { return false; }
    }

    static McpToolException Refused(string? reason) =>
        new($"read_inbox refused: {(reason is not null && Reasons.Contains(reason) ? reason : "refused")}", McpFailure.Refused);
}
