using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Transport;

namespace AgentBridge.Host.Mcp;

// What the tools need of a host: one request over its pipe. McpHost is the real one; tests have fakes.
public interface IMcpCalls
{
    string? MachineId => null;
    Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default);
}

// The tools, with agent-ha-bridge's names and the results mcp/src/tools.mjs gives, over one host's pipe. Arguments arrive already
// validated (the server does that, PR7b); nothing here widens what the host allows.
public static class McpTools
{
    static readonly string[] LaunchSettings = ["agent", "workspace", "profile", "resume", "model", "effort", "context", "permissions", "role"];
    const string DefaultWorkerRole = "default";
    const int Remembered = 200;

    static JsonNode? Node(JsonElement element) => element.ValueKind is JsonValueKind.Undefined ? null : JsonNode.Parse(element.GetRawText());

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
        string? cursor = null;
        var held = false;
        do
        {
            var page = Node(await host.CallAsync("sessions.list", cursor is null ? new { } : new { cursor }, ct: ct))?.AsObject() ?? [];
            foreach (var session in page["sessions"]?.AsArray() ?? []) { if (session is not null) { sessions.Add(Typed(session, content)); } }
            held |= page["discoveryHeld"] is JsonValue h && h.TryGetValue<bool>(out var b) && b;
            cursor = page["next"] is JsonValue n && n.TryGetValue<string>(out var next) && next.Length > 0 ? next : null;
        } while (cursor is not null && sessions.Count < 500);
        var result = new JsonObject { ["sessions"] = sessions };
        if (held) { result["discoveryHeld"] = true; }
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
        var localId = id;
        if ((before is not JsonObject || before["missing"] is not null) && FleetSessionMatch.IsId(id) && id.Length != 36)
        {
            string? cursor = null;
            do
            {
                var page = Node(await host.CallAsync("sessions.list", cursor is null ? new { } : new { cursor }, ct: ct));
                var sessions = page?["sessions"] as JsonArray ?? throw new McpToolException("The host did not return its local sessions.", McpFailure.Refused);
                var match = sessions.FirstOrDefault(s => s?["id"] is JsonValue v && v.TryGetValue<string>(out var key)
                    && FleetSessionMatch.MatchesId(HookHandlers.NodeId(key), key, id));
                if (match?["id"] is JsonValue value && value.TryGetValue<string>(out var fullId))
                {
                    localId = fullId;
                    before = Node(await host.CallAsync("session.get", new { id = localId }, ct: ct));
                    break;
                }
                if (page?["discoveryHeld"] is not null) { throw new McpToolException("Local discovery is held; no remote reply was sent.", McpFailure.Refused); }
                cursor = page?["next"]?.GetValue<string>();
            } while (!string.IsNullOrEmpty(cursor));
        }
        if (before is not JsonObject b || b["missing"] is not null)
        {
            return localId == id && FleetSessionMatch.IsId(id) ? await RemoteReplyAsync(host, id, text, ct)
                : new JsonObject { ["id"] = id, ["outcome"] = "refused", ["reason"] = "No such session." };
        }
        var sent = Encoding.UTF8.GetByteCount(text);
        var since = TurnMarker(b);
        JsonObject? result;
        try { result = Node(await host.CallAsync("session.reply", new { id = localId, request = Guid.NewGuid().ToString(), text }, ct: ct))?.AsObject(); }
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

    static async Task<JsonObject> RemoteReplyAsync(IMcpCalls host, string id, string text, CancellationToken ct)
    {
        var answer = new JsonObject { ["id"] = id, ["outcome"] = "refused", ["sent"] = Encoding.UTF8.GetByteCount(text) };
        var sending = false;
        try
        {
            var found = Node(await host.CallAsync(FleetList.FindOp, new { sessionId = id }, ct: ct)) as JsonObject;
            var target = found?["session"] as JsonObject;
            var node = Text(target, "node");
            var machine = Text(target, "machine");
            if (Text(found, "result") != "found" || string.IsNullOrWhiteSpace(Text(found, "fleetScope"))
                || target is null || target["online"] is not JsonValue online || !online.TryGetValue<bool>(out var live) || !live
                || Text(target, "trust") != LiteFleetRoster.Trust || !FleetSessionMatch.Active(Text(target, "state") ?? "")
                || machine is null || !Wire.IsDeviceId(machine) || node is not { Length: 29 } || !FleetSessionMatch.IsId(node)
                || !Wire.IsDeviceId(host.MachineId) || string.Equals(machine, host.MachineId, StringComparison.OrdinalIgnoreCase)
                || !FleetSessionMatch.MatchesId(node, Text(target, "sessionId"), id))
            {
                answer["reason"] = "fleet.find did not resolve one live matching own-account session on another machine; nothing was sent.";
                return answer;
            }
            // Same pipe, same agent credential: agent.send owns scope, receiver fences and both audit records.
            sending = true;
            var receipt = Node(await host.CallAsync(LiteAgentSend.Op, new { machine, session = node, text }, ct: ct)) as JsonObject;
            var outcome = Text(receipt, "outcome");
            answer["outcome"] = outcome is "delivered" or "refused" or "undeliverable" or "unconfirmed" or "off" ? outcome : "unconfirmed";
            if (outcome is "pending" or "queued") { answer["reason"] = "Accepted by the target, but delivery is not confirmed; do not resend."; }
            else if (outcome is not ("delivered" or "refused" or "undeliverable" or "unconfirmed" or "off"))
            { answer["reason"] = "Invalid agent.send response; delivery is not confirmed; do not resend."; }
            foreach (var key in new[] { "code", "request" })
            {
                if (Text(receipt, key) is { } value) { answer[key] = value; }
            }
        }
        catch (McpToolException e)
        {
            var uncertain = sending && (e.Kind != McpFailure.Refused
                || e.Message.StartsWith("refused: auditUnwritable: the terminal", StringComparison.Ordinal));
            answer["outcome"] = uncertain ? "unconfirmed" : e.Kind == McpFailure.Unavailable ? "undeliverable" : "refused";
            answer["reason"] = e.Message;
        }
        return answer;

        static string? Text(JsonObject? value, string key) =>
            value?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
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

    public static async Task<JsonObject> LaunchOptionsAsync(IMcpCalls host, CancellationToken ct = default) =>
        Node(await host.CallAsync("launch.options", new { }, ct: ct))?.AsObject() ?? [];

    public static async Task<JsonObject> UsageAsync(IMcpCalls host, CancellationToken ct = default) =>
        Node(await host.CallAsync("usage.get", new { }, ct: ct))?.AsObject() ?? [];
}
