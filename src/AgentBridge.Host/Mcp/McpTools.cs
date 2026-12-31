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
// validated (the server does that, PR7b); nothing here widens what the host allows. Only send, and a launch pinned to another machine,
// reach another machine, by the host's own agent.send and grantless remote launch route.
public static class McpTools
{
    const int Remembered = 200;

    static JsonNode? Node(JsonElement element) => element.ValueKind is JsonValueKind.Undefined ? null : JsonNode.Parse(element.GetRawText());

    public static async Task<JsonObject> PipeAsync(IMcpCalls host, string op, JsonObject data, CancellationToken ct = default) =>
        Node(await host.CallAsync(op, data, ct: ct)) as JsonObject ?? throw new McpToolException($"Invalid {op} response.");

    // turn.cancel (#8972). Every answer carries the request key, the tool's own when the caller gave none, so a lost or late answer
    // (unconfirmed) can be resent under the SAME key; the host's refusals stay errors in its words.
    public static async Task<JsonObject> CancelTurnAsync(IMcpCalls host, string session, string? request, CancellationToken ct = default)
    {
        request ??= Guid.NewGuid().ToString("D");
        JsonNode? reply;
        try { reply = Node(await host.CallAsync(TurnCancelOp.Op, new JsonObject { ["request"] = request, ["session"] = session }, ct: ct)); }
        catch (Exception e) when (e is McpToolException { Kind: McpFailure.Unavailable } or JsonException) { return CancelTurnUnreached(request); }
        // A missing or non-object answer proves nothing either way, so it is unconfirmed too, and keeps the key for the resend.
        if (reply is not JsonObject answer) { return new JsonObject { ["request"] = request, ["outcome"] = "unconfirmed", ["reason"] = "invalid-answer" }; }
        answer["request"] = request;
        return answer;
    }

    // No host to ask (it stopped, or never answered): unconfirmed with the key, as a lost answer is, so the resend reuses it.
    public static JsonObject CancelTurnUnreached(string? request) =>
        new() { ["request"] = request ?? Guid.NewGuid().ToString("D"), ["outcome"] = "unconfirmed", ["reason"] = "unavailable" };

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

    // Reads one session. With since (what an earlier read returned) the answer is done only once the turn marker has moved and the session is no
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

    const string NoGrant = "00000000-0000-0000-0000-000000000000";
    // Ends a session by the host's fleet.end with no grant (#4286; owner, Dec 15: any session, on this or another of the account's machines,
    // a working one only with force). Thin on purpose: every rule (own session, working, kill switch) is the host's, and a machine pin is
    // the host's remote route, as fleet end --target. A lost answer is "unknown": resend the SAME request.
    public static async Task<JsonObject> EndAsync(IMcpCalls host, string id, string? request, CancellationToken ct = default, string? machine = null, bool force = false)
    {
        request ??= Guid.NewGuid().ToString();
        JsonObject? receipt;
        var data = new JsonObject { ["version"] = 1, ["request"] = request, ["grant"] = NoGrant, ["session"] = id };
        if (machine is not null) { data["target"] = machine; }
        if (force) { data["force"] = true; }
        // A remote end may wait on the far host's answer, as fleet end does.
        try { receipt = Node(await host.CallAsync("fleet.end", data, machine is null ? null : TimeSpan.FromSeconds(45), ct))?.AsObject(); }
        catch (McpToolException e)
        {
            return new JsonObject { ["id"] = id, ["request"] = request, ["outcome"] = e.Kind == McpFailure.Unavailable ? "unknown" : "refused", ["reason"] = e.Message };
        }
        // The host's unconfirmed (a lost or late answer, here or from the far host) is the tool's "unknown": resend the SAME request.
        var outcome = (string?)receipt?["outcome"];
        var answer = new JsonObject { ["id"] = id, ["request"] = request, ["outcome"] = outcome == "unconfirmed" ? "unknown" : outcome };
        if (machine is not null) { answer["machine"] = machine; }
        if (receipt?["reason"] is JsonValue r && r.TryGetValue<string>(out var reason) && reason.Length > 0)
        {
            answer["reason"] = reason;
            if (FleetEndCommands.Hint(reason) is { } next) { answer["next"] = next; }
            // end is listed for any session.launch scope (#10155), but the host only accepts it at read+reply+launch (#10240) or from the Chief
            // (#10503). A session the host launched cannot be adopted, so adoption is never the advice.
            else if (reason == "policy" && host is IMcpConnection c && !c.Has("sessions.launch"))
            { answer["next"] = "ending another session needs read+reply+launch or the Chief role (agents.chiefRole): ask the Chief to end it"; }
        }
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

        public JsonObject Read(string request, string? machine = null) =>
            results.TryGetValue(request, out var r) && (machine is null || (string?)r["machine"] == machine) ? r.DeepClone().AsObject()
            : new JsonObject { ["status"] = "unknown", ["reason"] = machine is null ? "No launch with that request id was made through this server."
                : "No launch with that request id was made through this server to that machine." };
    }

    public static async Task<JsonObject> LaunchAsync(IMcpCalls host, LaunchLedger ledger, JsonObject options, CancellationToken ct = default,
        FleetRoleLaunch? role = null, TimeProvider? time = null)
    {
        var request = options["request"] is JsonValue rq && rq.TryGetValue<string>(out var key) && key.Length > 0 ? key : Guid.NewGuid().ToString();
        // Keep legacy MCP request keys stable across reconnects; the native route requires a UUID.
        var id = Guid.TryParseExact(request, "D", out var uuid) && uuid != Guid.Empty ? uuid : AgentPipeLaunch.LaunchId("mcp", request);
        var permissions = (string?)options["permissions"] switch { null or "Ask permission" => "ask", "Allow all" => "allowAll", var p => p };
        // #6071 (N9): the role class's brief goes first; refused before anything is sent when the two together are too long.
        var (prompt, tooLong) = FleetRoleCatalog.WithBrief(role, (string?)options["prompt"]);
        if (tooLong is not null) { throw new McpToolException(tooLong, McpFailure.Refused); }
        // shared-launch-brief.md T2: brief_role and provider as fleet launch --brief-role and --provider, composed before anything is sent.
        var (briefed, brief, briefProblem) = FleetLaunchCommands.LaunchBriefFor((string?)options["role"], role, (string?)options["brief_role"],
            (string?)options["provider"], options.ContainsKey("resume"), prompt, k => k.Replace('-', '_'));
        if (briefProblem is not null) { throw new McpToolException(briefProblem, McpFailure.Refused); }
        var machine = (string?)options["machine"];
        // Owner (Dec 14): headless as fleet launch --headless; unset, the host decides (headless by default where it can take it, Dec 15) and
        // false is typed (--typed). An effort or context (given or from a role) goes with either: the keeper's runtime applies them as a
        // console launch does (#8288). The host checks the rest (copilot, a plain workspace, agents.headless.copilot).
        bool? headless = options["headless"] is JsonValue hv && hv.TryGetValue<bool>(out var on) ? on : null;
        var (effort, context) = role is null ? ((string?)options["effort"], (string?)options["context"]) : (role.Effort, role.Context);
        // A machine pin is another device of this account: the host's grantless remote route, as fleet launch --target (G9c2).
        var data = new FleetLaunchInput(1, id, Guid.Empty, (string?)options["name"] ?? $"MCP {id:D}",
            (string?)options["workspace"] ?? "", (string)options["agent"]!, Target: machine, Model: role is null ? (string?)options["model"] : role.Model,
            LaunchProfile: (string?)options["profile"], Effort: effort, Context: context, Permissions: permissions, Prompt: briefed, Brief: brief,
            DisplayRole: role?.Kind ?? (string?)options["display_role"], Headless: headless, Resume: (string?)options["resume"], Replaces: (string?)options["replaces"],
            // #8971: false is --end-when-idle left out, so the launch binds as the CLI's.
            EndWhenIdle: options["end_when_idle"] is JsonValue ev && ev.TryGetValue<bool>(out var ends) && ends ? true : null,
            // A lead takes its seat on this host only: a pinned machine may predate seatRole and would refuse the whole launch.
            SeatRole: machine is null ? role?.Seat : null);
        var answer = new JsonObject { ["request"] = request, ["launch_request"] = id.ToString("D"), ["registered"] = false };
        if (machine is not null) { answer["machine"] = machine; }
        FleetLaunchReceipt Read(JsonElement wire)
        {
            if (wire.ValueKind != JsonValueKind.Object || !wire.TryGetProperty("grant", out _)
                || !wire.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("outcome", out var outcome) || outcome.ValueKind != JsonValueKind.String)
            { throw new JsonException("Missing native launch outcome."); }
            var receipt = wire.Deserialize<FleetLaunchReceipt>(ProtocolJson.Options);
            if (receipt?.Result is null || receipt.Request != id || receipt.Grant != Guid.Empty)
            { throw new JsonException("Invalid native launch receipt."); }
            return receipt;
        }
        void Apply(FleetLaunchReceipt receipt)
        {
            answer.Remove("reason");
            answer.Remove("detail");
            answer["outcome"] = receipt.Result!.Outcome.ToString().ToLowerInvariant();
            answer["registered"] = receipt.Registered;
            answer["permissions"] = receipt.Permissions;
            // #7524: on a started, registered launch the audit reason is a note that its proof is pending, not a refusal.
            if (receipt.Registered && receipt.Reason == FleetGrantLaunch.AuditPending) { answer["audit"] = "pending"; }
            else if ((receipt.Reason ?? receipt.Result.Reason) is { } reason) { answer["reason"] = reason; }
            // #9088: a Copilot account refusal's validated cause, beside its code, as the CLI receipt shows it.
            if (FleetLaunchCommands.Detail(receipt.Reason, receipt.Result.Reason) is { } detail) { answer["detail"] = detail; }
            if (receipt.Result.Session is { } session) { answer["session"] = session; }
        }
        try
        {
            // Held for the host's real answer, as fleet launch holds it (local or remote): the host answers within its own queue, ready and
            // registration waits, while the 15-second pipe default read a slow start (a host just restarted, a headless keeper warming up)
            // as unconfirmed (Chief, Dec 15).
            Apply(Read(await host.CallAsync(LaunchProtocol.Launch, data, Lite.FleetRemoteLaunchSender.CallerWait, ct)));
        }
        catch (McpToolException e)
        {
            answer["outcome"] = e.Kind == McpFailure.Refused ? "refused" : "unconfirmed";
            answer["reason"] = e.Message;
        }
        catch (JsonException)
        {
            answer["outcome"] = "unconfirmed";
            answer["reason"] = "Invalid native launch receipt; the session may have started. Do not retry with a new request.";
        }
        // Unconfirmed only for a true unknown: ask once by this request id, as fleet launch does, for up to FollowWait. A watch never launches;
        // it answers when the host's record settles. Started (registered), failed, or the launch's own recorded refusal (no reason code) is
        // that launch's outcome; anything else, the watch's own refusal included, leaves it unconfirmed.
        if ((string?)answer["outcome"] == "unconfirmed")
        {
            try
            {
                var until = (time ?? TimeProvider.System).GetUtcNow() + FleetLaunchCommands.FollowWait;
                var watched = Read(await host.CallAsync(FleetLaunchCommands.WatchOp, data with { WatchUntil = until },
                    FleetLaunchCommands.FollowWait + Lite.FleetRemoteLaunchSender.RequestWait, ct));
                if (watched.Result!.Outcome == LaunchOutcome.Started && watched.Registered || watched.Result.Outcome == LaunchOutcome.Failed
                    || watched.Result.Outcome is LaunchOutcome.Refused or LaunchOutcome.Busy && watched.Reason is null)
                { Apply(watched); }
                // #7799: still queueing or starting on its machine. Said so, so the agent follows it by this id and never launches it again under a new one.
                else if (watched.Reason == Delivery.Launch.LaunchService.StartingCode)
                { answer["reason"] = "starting: the launch is still starting on its machine; call again with the same request to follow it, never a new one"; }
            }
            catch (Exception e) when (e is McpToolException or JsonException) { }
        }
        ledger.Remember(request, answer);
        return answer;
    }

    // #5882: a message to a session on one of this person's machines, this one or another, through the local host's agent.send. The host
    // signs it as this session's credential, judges the target by the same-person rule (#5881) and audits it; every rule and code is the
    // host's. The common mapper preserves its evidence; MCP stays single-attempt so a caller timeout cannot leave a retry running.
    public static async Task<JsonObject> SendAsync(IMcpCalls host, string? machine, string? session, string text, CancellationToken ct = default,
        string priority = "normal", string? reason = null, bool expectsReply = false, string? role = null, string? roleId = null, string? roleClass = null, string? subject = null, IReadOnlyList<string>? attachments = null,
        string? requestId = null, string? replyTo = null)
    {
        // As CLI send --reply-to (#8970): a malformed correlation becomes Guid.Empty, which the shared send refuses as invalidArgument.
        Guid? thread = replyTo is null ? null : AgentLiteSender.ValidRequest(replyTo) ? Guid.Parse(replyTo) : Guid.Empty;
        // By role (R2, #6866) the target is the role's seat holder, resolved like an ID; the typed send checks the role.
        var seated = role is not null || roleId is not null || roleClass is not null;
        var byId = seated || machine is null || expectsReply || session!.Length != 29;
        using var error = new StringWriter();
        var result = await SendCommands.ExecuteAsync(seated ? new(machine, null, null, text, priority, reason, expectsReply, RequestId: requestId, ReplyTo: thread, Role: role, RoleId: roleId, RoleClass: roleClass, Subject: subject, Attachments: attachments)
            : new(machine, byId ? null : session, byId ? session : null, text, priority, reason, expectsReply, RequestId: requestId, ReplyTo: thread, Attachments: attachments),
            "", "default", null, CallAsync, error, ct: ct, retryBusy: false);
        var answer = JsonSerializer.SerializeToNode(result.Reply, ProtocolJson.Options)!.AsObject();
        answer["machine"] = machine;
        answer["session_id"] = session;
        if (role is not null) { answer["role"] = role; }
        if (roleId is not null) { answer["role_id"] = roleId; }
        if (roleClass is not null) { answer["role_class"] = roleClass; answer["subject"] = subject; }
        answer["exit_code"] = result.Exit;
        if (error.GetStringBuilder().Length > 0) { answer["reason"] = error.ToString().TrimEnd(); }
        return answer;

        async Task<JsonElement> CallAsync(string op, object? data)
        {
            try { return await host.CallAsync(op, data, op == LiteAgentSend.Op && attachments is not null ? SendCommands.AttachTimeout : SendTimeout, ct); }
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

    // An exact native fleet name, as sessions find --name: every fleet.list page, live current rows only. Names never route.
    public static async Task<JsonObject> FindNameAsync(IMcpCalls host, string name, string? machine, CancellationToken ct = default)
    {
        List<JsonElement> found;
        try { found = await SessionsFindCommands.FindNameAsync((op, data) => host.CallAsync(op, data, ct: ct), name, machine); }
        catch (Exception e) when (e is AgentBridge.Local.HostErrorException or InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new McpToolException(e.Message, McpFailure.Refused); }
        return found.Count switch
        {
            0 => new JsonObject { ["result"] = "notFound" },
            1 => new JsonObject { ["result"] = "found", ["session"] = Node(found[0]) },
            _ => new JsonObject { ["result"] = "ambiguous", ["candidates"] = new JsonArray([.. found.Select(Node)]) },
        };
    }
}
