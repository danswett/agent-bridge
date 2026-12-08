using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Mcp;

// What the tools need of a host: one request over its pipe. McpHost is the real one; tests have fakes.
public interface IMcpCalls
{
    Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default);
}

// The tools, with agent-ha-bridge's names and the results mcp/src/tools.mjs gives, over one host's pipe. Arguments arrive already
// validated (the server does that, PR7b); nothing here widens what the host allows, and only send reaches another machine, by the host's own agent.send.
public static class McpTools
{
    static readonly string[] LaunchSettings = ["agent", "workspace", "profile", "resume", "model", "effort", "context", "permissions", "role"];
    const string DefaultWorkerRole = "default";
    const int Remembered = 200;

    static JsonNode? Node(JsonElement element) => element.ValueKind is JsonValueKind.Undefined ? null : JsonNode.Parse(element.GetRawText());

    public static async Task<JsonObject> PipeAsync(IMcpCalls host, string op, JsonObject data, CancellationToken ct = default) =>
        Node(await host.CallAsync(op, data, ct: ct)) as JsonObject ?? throw new McpToolException($"Invalid {op} response.");

    public static async Task<JsonObject> ResumeAsync(IMcpCalls host, JsonObject data, CancellationToken ct = default)
    {
        try
        {
            var reply = await host.CallAsync(FleetResumeCommands.Op, data, ct: ct);
            AgentDoorCommands.Exit(FleetResumeCommands.Op, data, reply);
            return Node(reply)!.AsObject();
        }
        catch (Exception e) when (e is McpToolException { Kind: McpFailure.Unavailable } or JsonException)
        {
            return new JsonObject { ["request"] = data["request"]?.DeepClone(), ["outcome"] = "unconfirmed", ["reason"] = "unavailable" };
        }
    }

    // What a reply is answered against: changes whenever the session's visible turn changes (not statusSince, which moves with every
    // status change without a new turn).
    public static string TurnMarker(JsonNode? session)
    {
        var turn = session?["activity"]?["turnCount"];
        var count = turn is JsonValue v && v.TryGetValue<string>(out var s) ? s : turn?.ToJsonString() ?? "";
        var response = session?["activity"]?["response"] is JsonValue r && r.TryGetValue<string>(out var text) ? text : "";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{count}|{response}")), 0, 8).ToLowerInvariant();
    }

    // The default list: status and metadata without the working folder (a host path). The path and the latest answer and question come
    // only with content.
    static JsonObject Typed(JsonNode session, bool content)
    {
        var result = new JsonObject();
        string[] keys = ["id", "agent", "title", "repository", "branch", "model", "status", "statusSince", "startedAt", "updatedAt"];
        foreach (var key in content ? [.. keys, "cwd", "activity", "question"] : keys)
        {
            if (session.AsObject().TryGetPropertyValue(key, out var value)) { result[key] = value?.DeepClone(); }
        }
        return result;
    }

    public static async Task<JsonObject> ListSessionsAsync(IMcpCalls host, bool content, CancellationToken ct = default)
    {
        var sessions = new JsonArray();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        JsonNode? held = null, revision = null;
        do
        {
            if (Node(await host.CallAsync("sessions.list", cursor is null ? new { } : new { cursor }, ct: ct)) is not JsonObject page
                || page["sessions"] is not JsonArray rows) { throw new McpToolException("Session list incomplete: invalid page."); }
            if (cursor is null) { revision = page["revision"]?.DeepClone(); }
            else if (!JsonNode.DeepEquals(revision, page["revision"])) { throw new McpToolException("Session list incomplete: revision changed while paging; request a fresh list."); }
            foreach (var session in rows)
            {
                if (session is not JsonObject) { throw new McpToolException("Session list incomplete: invalid session."); }
                sessions.Add(Typed(session, content));
            }
            if (page["discoveryHeld"] is { } h)
            {
                if (h is not JsonObject || held is not null && !JsonNode.DeepEquals(held, h))
                { throw new McpToolException("Session list incomplete: discovery hold changed or is invalid."); }
                held = h.DeepClone();
            }
            cursor = page["next"] switch
            {
                null => null,
                JsonValue n when n.TryGetValue<string>(out var next) && next.Length > 0 => next,
                _ => throw new McpToolException("Session list incomplete: invalid cursor."),
            };
            if (cursor is not null && !cursors.Add(cursor)) { throw new McpToolException("Session list incomplete: repeated cursor."); }
        } while (cursor is not null);
        var result = new JsonObject { ["sessions"] = sessions };
        if (held is not null) { result["discoveryHeld"] = held; }
        return result;
    }

    // Reads one session. With since (what reply returned) the answer is done only once the turn marker has moved and the session is no
    // longer working, so a stale answer is never handed back as the reply.
    public static async Task<JsonObject> ReadSessionAsync(IMcpCalls host, string id, string? since, double waitSeconds, Func<TimeSpan, Task>? sleep = null, CancellationToken ct = default)
    {
        sleep ??= d => Task.Delay(d, ct);
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(0, waitSeconds));
        while (true)
        {
            var session = Node(await host.CallAsync("session.get", new { id }, ct: ct));
            if (session is not JsonObject s || s["missing"] is not null) { return new JsonObject { ["id"] = id, ["found"] = false, ["done"] = false }; }
            var moved = string.IsNullOrEmpty(since) || TurnMarker(s) != since;
            var status = s["status"] is JsonValue st && st.TryGetValue<string>(out var sv) ? sv : null;
            var done = moved && status != "working";
            if (done || DateTime.UtcNow >= deadline)
            {
                var result = new JsonObject
                {
                    ["id"] = id, ["found"] = true, ["done"] = done, ["status"] = s["status"]?.DeepClone(), ["statusSince"] = s["statusSince"]?.DeepClone(),
                    ["response"] = moved && s["activity"]?["response"] is JsonNode resp ? resp.DeepClone() : "",
                };
                if (s["activity"]?["responseTruncated"] is JsonValue t && t.TryGetValue<bool>(out var tr) && tr) { result["responseTruncated"] = true; }
                if (s["question"] is { } q && !(q is JsonValue qv && qv.TryGetValue<string>(out var qs) && qs.Length == 0)) { result["question"] = q.DeepClone(); }
                result["since"] = TurnMarker(s);
                return result;
            }
            await sleep(TimeSpan.FromMilliseconds(Math.Min(1000, Math.Max(50, (deadline - DateTime.UtcNow).TotalMilliseconds))));
        }
    }

    public static async Task<JsonObject> ReplyAsync(IMcpCalls host, string id, string text, CancellationToken ct = default)
    {
        var before = Node(await host.CallAsync("session.get", new { id }, ct: ct));
        if (before is not JsonObject b || b["missing"] is not null) { return new JsonObject { ["id"] = id, ["outcome"] = "refused", ["reason"] = "No such session." }; }
        var sent = Encoding.UTF8.GetByteCount(text);
        var since = TurnMarker(b);
        JsonObject? result;
        try { result = Node(await host.CallAsync("session.reply", new { id, request = Guid.NewGuid().ToString(), text }, ct: ct))?.AsObject(); }
        catch (McpToolException e)
        {
            // A timeout leaves the reply possibly delivered: say so, with since, rather than throwing.
            return e.Kind == McpFailure.Unavailable
                ? new JsonObject { ["id"] = id, ["outcome"] = "unknown", ["reason"] = e.Message, ["sent"] = sent, ["since"] = since }
                : new JsonObject { ["id"] = id, ["outcome"] = "refused", ["reason"] = e.Message, ["sent"] = sent };
        }
        var outcome = result?["outcome"] is JsonValue o && o.TryGetValue<string>(out var ov) ? ov : null;
        var answer = new JsonObject { ["id"] = id, ["outcome"] = outcome };
        if (result?["reason"] is JsonValue r && r.TryGetValue<string>(out var reason) && reason.Length > 0) { answer["reason"] = reason; }
        answer["sent"] = sent;
        if (outcome != "refused") { answer["since"] = since; }
        return answer;
    }

    const string NoGrant = "00000000-0000-0000-0000-000000000000";
    // Ends a session the host's own launch record shows an agent started (#4286), by the host's fleet.end with no grant. Thin on purpose:
    // every rule (provenance, own session, unpushed work, kill switch) is the host's. A lost answer is "unknown": resend the SAME request.
    public static async Task<JsonObject> EndAsync(IMcpCalls host, string id, string? request, CancellationToken ct = default)
    {
        request ??= Guid.NewGuid().ToString();
        JsonObject? receipt;
        try { receipt = Node(await host.CallAsync("fleet.end", new { version = 1, request, grant = NoGrant, session = id }, ct: ct))?.AsObject(); }
        catch (McpToolException e)
        {
            return new JsonObject { ["id"] = id, ["request"] = request, ["outcome"] = e.Kind == McpFailure.Unavailable ? "unknown" : "refused", ["reason"] = e.Message };
        }
        var answer = new JsonObject { ["id"] = id, ["request"] = request, ["outcome"] = receipt?["outcome"]?.DeepClone() };
        if (receipt?["reason"] is JsonValue r && r.TryGetValue<string>(out var reason) && reason.Length > 0) { answer["reason"] = reason; }
        return answer;
    }

    // What launches made through this server came to, newest 200.
    public sealed class LaunchLedger
    {
        readonly OrderedDictionary<string, JsonObject> results = [];

        public void Remember(string request, JsonObject result)
        {
            results[request] = result.DeepClone().AsObject();  // a copy: a JSON node can have one parent, and the caller's goes into a reply
            if (results.Count > Remembered) { results.RemoveAt(0); }
        }

        public JsonObject Read(string request) => results.TryGetValue(request, out var r) ? r.DeepClone().AsObject()
            : new JsonObject { ["status"] = "unknown", ["reason"] = "No launch with that request id was made through this server." };
    }

    public static async Task<JsonObject> LaunchAsync(IMcpCalls host, LaunchLedger ledger, JsonObject options, CancellationToken ct = default)
    {
        var request = options["request"] is JsonValue rq && rq.TryGetValue<string>(out var key) && key.Length > 0 ? key : Guid.NewGuid().ToString();
        var data = new JsonObject { ["request"] = request };
        foreach (var setting in LaunchSettings)
        {
            var value = options[setting];
            if (setting == "role" && !options.ContainsKey("role")) { value = DefaultWorkerRole; }
            if (value is null) { continue; }
            if (setting == "permissions" && value is JsonValue pv && pv.TryGetValue<string>(out var perm)) { value = perm switch { "Ask permission" => "ask", "Allow all" => "allowAll", _ => perm }; }
            data[setting] = value.DeepClone();
        }
        if (options["prompt"] is JsonValue p && p.TryGetValue<string>(out var prompt) && prompt.Length > 0) { data["prompt"] = prompt; }
        JsonNode? result;
        try { result = Node(await host.CallAsync("session.launch", data, ct: ct)); }
        catch (McpToolException e) when (e.Kind == McpFailure.Refused) { result = new JsonObject { ["outcome"] = "refused", ["reason"] = e.Message }; }
        var answer = new JsonObject { ["request"] = request, ["outcome"] = result?["outcome"]?.DeepClone() };
        if (result?["reason"] is JsonValue r && r.TryGetValue<string>(out var reason) && reason.Length > 0) { answer["reason"] = reason; }
        if (result?["session"] is { } session) { answer["session"] = session.DeepClone(); }
        ledger.Remember(request, answer);
        return answer;
    }

    // #5882: a message to a session on one of this person's machines, this one or another, through the local host's agent.send. The host
    // signs it as this session's credential, judges the target by the same-person rule (#5881) and audits it; every rule and code is the
    // host's. The common mapper preserves its evidence; MCP stays single-attempt so a caller timeout cannot leave a retry running.
    public static async Task<JsonObject> SendAsync(IMcpCalls host, string? machine, string session, string text, CancellationToken ct = default,
        string priority = "normal", string? reason = null, bool expectsReply = false)
    {
        var byId = machine is null || expectsReply || session.Length != 29;
        using var error = new StringWriter();
        var result = await SendCommands.ExecuteAsync(new(machine, byId ? null : session, byId ? session : null, text, priority, reason, expectsReply),
            "", "default", null, CallAsync, error, ct: ct, retryBusy: false);
        var answer = JsonSerializer.SerializeToNode(result.Reply, ProtocolJson.Options)!.AsObject();
        answer["machine"] = machine;
        answer["session_id"] = session;
        answer["exit_code"] = result.Exit;
        if (error.GetStringBuilder().Length > 0) { answer["reason"] = error.ToString().TrimEnd(); }
        return answer;

        async Task<JsonElement> CallAsync(string op, object? data)
        {
            try { return await host.CallAsync(op, data, SendTimeout, ct); }
            // McpHost wraps wire refusals; restore their type for the shared fleet.find retry and fresh-target fences.
            catch (McpToolException e) when (e.Kind == McpFailure.Refused) { throw new AgentBridge.Local.HostErrorException(e.Message); }
        }
    }

    // The host may wait up to 30 s for its signing key's file lock and then 10 s for the far host's acknowledgement (AgentLiteSender).
    static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(45);
    public static async Task<JsonObject> LaunchOptionsAsync(IMcpCalls host, CancellationToken ct = default) =>
        Node(await host.CallAsync("launch.options", new { }, ct: ct))?.AsObject() ?? [];

    public static async Task<JsonObject> UsageAsync(IMcpCalls host, CancellationToken ct = default) =>
        Node(await host.CallAsync("usage.get", new { }, ct: ct))?.AsObject() ?? [];
}
