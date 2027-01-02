using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Host.Mcp;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class SendCommands
{
    public const string Usage = "agent-bridge-host send ((--session-id <id> | --role <catalog role> | --role-id <seat ID> | --role-class <class> --subject <subject>) [--machine <device-id>] [--expects-reply] | --machine <device-id> --session <node>) (--text <text> | --text-file <path|->) [--reply-to <correlation>] [--request-id <id>] [(--urgent | --priority urgent) --reason <text> | --priority normal] [--topic <word>] [--attach <path>]... [--profile <name>]";

    // A send with files to another machine waits while they are sealed into the relay's blob store and the target host fetches them
    // (AgentLiteSender.StageFor, 20 minutes), then for the usual acknowledgement.
    internal static readonly TimeSpan AttachTimeout = TimeSpan.FromMinutes(22);
    static readonly TimeSpan[] BusyRetryDelays = [TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(180)];

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        RunAsync(args, root, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"), null);

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        string? token, Func<string, object?, Task<JsonElement>>? exchange, TextReader? input = null, Func<Stream>? standardInput = null,
        Func<TimeSpan, Task>? lookupRetryDelay = null, Func<TimeSpan, Task>? busyRetryDelay = null, Func<Task<JsonElement>>? unread = null)
    {
        try
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var urgent = false;
            var expects = false;
            var attach = new List<string>();
            if (args.Count == 0 || args[0] != "send") { throw new ArgumentException(); }
            for (var i = 1; i < args.Count; i++)
            {
                var flag = args[i];
                if (flag == "--urgent" && !urgent) { urgent = true; continue; }
                if (flag == "--expects-reply" && !expects) { expects = true; continue; }
                // Agent attachments (S1): a file on this machine, read by the host when it sends; repeatable.
                if (flag == "--attach" && i + 1 < args.Count && args[i + 1].Length > 0 && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                { attach.Add(Path.GetFullPath(args[++i])); continue; }
                if (flag.StartsWith("--text=", StringComparison.Ordinal) || flag.StartsWith("--reason=", StringComparison.Ordinal))
                {
                    var equals = flag.IndexOf('=');
                    if (!values.TryAdd(flag[..equals], flag[(equals + 1)..])) { throw new ArgumentException(); }
                    continue;
                }
                if (flag is not ("--machine" or "--session" or "--session-id" or "--role" or "--role-id" or "--role-class" or "--subject" or "--text" or "--text-file" or "--reason" or "--topic" or "--profile" or "--priority" or "--request-id" or "--reply-to") ||
                    i + 1 == args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                    !values.TryAdd(flag, args[++i])) { throw new ArgumentException(); }
            }
            var profile = values.GetValueOrDefault("--profile", "default");
            var machine = values.GetValueOrDefault("--machine");
            var session = values.GetValueOrDefault("--session");
            var sessionId = values.GetValueOrDefault("--session-id");
            var role = values.GetValueOrDefault("--role");
            var roleId = values.GetValueOrDefault("--role-id");
            var roleClass = values.GetValueOrDefault("--role-class");
            var subject = values.GetValueOrDefault("--subject");
            var byId = sessionId is not null || role is not null || roleId is not null || roleClass is not null || subject is not null;
            var text = values.GetValueOrDefault("--text");
            var textFile = values.GetValueOrDefault("--text-file");
            var reason = values.GetValueOrDefault("--reason");
            var requestId = values.GetValueOrDefault("--request-id");
            var replyToText = values.GetValueOrDefault("--reply-to");
            if (replyToText is not null && !AgentLiteSender.ValidRequest(replyToText)) { throw new ArgumentException(); }
            Guid? replyTo = replyToText is null ? null : Guid.Parse(replyToText);
            if (urgent && values.ContainsKey("--priority")) { throw new ArgumentException(); }
            var priority = values.GetValueOrDefault("--priority", urgent ? "urgent" : "normal");
            var topic = values.GetValueOrDefault("--topic");
            DeliveryPriorityRequest.Validate(priority, reason, topic);
            if (requestId is not null && !AgentLiteSender.ValidRequest(requestId)) { throw new ArgumentException(); }
            if (!Identity.IsValidProfile(profile) || machine is not null && !Wire.IsDeviceId(machine) ||
                (byId ? !ById(sessionId, role, roleId, roleClass, subject) || session is not null
                    : machine is null || session is not { Length: 29 } || !FleetSessionMatch.IsId(session)) ||
                (text is null) == (textFile is null)) { throw new ArgumentException(); }
            // S12b: --expects-reply needs the fleet.find row the by-id path reads, which names the addressee's full session id.
            if (expects && !byId) { throw new ArgumentException(); }
            if (attach.Count > AttachmentLimits.PerReply) { throw new ArgumentException($"refused: badAttachments: at most {AttachmentLimits.PerReply} attachments go with one message"); }
            if (textFile is not null)
            {
                using var file = textFile == "-" ? null : File.OpenText(textFile);
                using var stdin = textFile == "-" && input is null
                    ? new StreamReader(standardInput?.Invoke() ?? Console.OpenStandardInput(), new UTF8Encoding(false, true), true, leaveOpen: true) : null;
                text = await LongMessages.ReadAsync(file ?? input ?? stdin!);
            }
            // Over 4096 characters goes as a saved file to a session on this machine (LongMessages); only past that is it refused here.
            if (text is { Length: > LongMessages.MaxChars })
            {
                error.WriteLine($"send: refused; textTooLong: text is over {LongMessages.MaxChars} characters");
                return Finish(new("refused", "textTooLong", ""));
            }
            if (string.IsNullOrWhiteSpace(text) ||
                text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) { throw new ArgumentException(); }
            if (string.IsNullOrWhiteSpace(token))
            { error.WriteLine("send: agent credential required"); return Finish(new("refused", "credentialMissing", "")); }
            var result = await ExecuteAsync(new(machine, session, sessionId, text, priority, reason, expects, requestId, topic, replyTo, role, roleId, roleClass, subject, attach.Count == 0 ? null : attach),
                root, profile, token, exchange, error, lookupRetryDelay, busyRetryDelay, longMessages: Path.Combine(root, LongMessages.Folder));
            var exit = Finish(result.Reply);
            // A test's injected exchange asks only through the `unread` seam, so its pinned op list stays the send's own.
            if (exchange is null || unread is not null) { await UnreadNotice(root, profile, unread, error); }
            return exit;
        }
        catch (ArgumentException e)
        {
            // Name a priority or topic rule the arguments broke (urgent with no --reason), not only the usage.
            if (e.Message.StartsWith("refused: ", StringComparison.Ordinal)) { error.WriteLine("send: " + e.Message); }
            error.WriteLine("usage: " + Usage);
            return Finish(new("refused", "invalidArgument", ""));
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e) || e is UnauthorizedAccessException)
        {
            error.WriteLine($"send: not sent; {e.GetType().Name}");
            return Finish(new("refused", "notSent", ""));
        }

        int Finish(LiteSendReply reply)
        {
            // CLI vocabulary is independent of the shared MCP/wire outcomes.
            var (outcome, exit) = reply.Outcome switch
            {
                "delivered" => ("acknowledged", 0),
                "pending" or "queued" => ("queued", 6),
                // #10725 (Eng, Dec 30, 2026): busy past every retry took nothing; its own exit, so a sender knows to resend later.
                "refused" when reply is { Code: "busyExhausted", NothingSent: true } => ("notSent", 8),
                "refused" or "off" or "undeliverable" => ("refused", 1),
                "unconfirmed" or "discarded" => ("unconfirmed", 2),
                _ => throw new JsonException(),
            };
            output.WriteLine(JsonSerializer.Serialize(reply with { Outcome = outcome }, ProtocolJson.Options));
            // #8536: the receiver typed or held it because the target has no proven inbox reader; the exit code is unchanged.
            if (reply.Doorbell == LiteDoorbell.Unproven) { error.WriteLine("send: doorbell off: the target session has no proven inbox reader (it never read its inbox, or its reader disconnected), so this went typed (or is held for a probe)"); }
            // #9847: a full sender outbox refuses cross-machine sends; say what clears it. The exit code is unchanged.
            if (reply.Code == LiteSenderOutbox.Full) { error.WriteLine("send: this host's sender outbox is full (see 'agent-bridge-host outbox status'); kept items are archived after a day and idle ones after a week, then sends go again"); }
            return exit;
        }
    }

    // #9085 S3b-2: `--session-id` names the target, so the host binds the caller's own session from its ancestry (session omitted).
    // Best effort and after the result: any refusal or failure prints nothing, and stdout and the exit never change.
    static async Task UnreadNotice(string root, string profile, Func<Task<JsonElement>>? unread, TextWriter error)
    {
        var budget = TimeSpan.FromSeconds(2);
        try
        {
            JsonElement reply;
            if (unread is not null) { reply = await unread(); }
            else
            {
                using var cut = new CancellationTokenSource(budget);
                await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, profile)), budget, cut.Token);
                await channel.HelloAsync(cut.Token);
                reply = await channel.CallAsync(InboxReadOps.Unread, new { }, budget);
            }
            if (reply.ValueKind != JsonValueKind.Object || reply.TryGetProperty("refused", out _)) { return; }
            if (reply.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                && text.GetString() is { } line && line.StartsWith("[ab:inbox ", StringComparison.Ordinal) && !line.Any(char.IsControl))
            { error.WriteLine(line); }
            // #9085 S3f: the caller's own session refuses typed input (elevated), so no [ab:inbox] line is ever typed into it.
            if (reply.TryGetProperty("wait", out var wait) && wait.ValueKind == JsonValueKind.String && wait.GetString() is { } id
                && id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            { error.WriteLine($"send: typed [ab:inbox] lines cannot reach this session; run `agent-bridge-host inbox wait --session-id {id}{(profile == "default" ? "" : " --profile " + profile)}` for its mail"); }
        }
        catch (Exception) { }
    }

    internal sealed record Input(string? Machine, string? Session, string? SessionId, string Text,
        string Priority = "normal", string? Reason = null, bool ExpectsReply = false, string? RequestId = null, string? Topic = null, Guid? ReplyTo = null,
        string? Role = null, string? RoleId = null, string? RoleClass = null, string? Subject = null, IReadOnlyList<string>? Attachments = null);

    // A by-id send names exactly one of a session ID, a catalog role, a canonical seat ID or a role class with a subject (both together), whose seat holder fleet.find resolves (#6866, R2).
    static bool ById(string? sessionId, string? role, string? roleId, string? roleClass, string? subject) =>
        (sessionId, role, roleId, roleClass is null && subject is null) switch
        {
            (_, null, null, true) => FleetSessionMatch.IsId(sessionId),
            (null, _, null, true) => LaunchProtocol.IsRole(role),
            (null, null, _, true) => RoleSeatId.IsCanonical(roleId),
            (null, null, null, false) => LaunchProtocol.IsRole(roleClass) && subject is not null && SessionsFindCommands.Subject(subject) is not null,
            _ => false,
        };

    // Both doors use this typed operation; a supplied MCP exchange is already authenticated by McpHost.
    internal static async Task<(LiteSendReply Reply, int Exit)> ExecuteAsync(Input input, string root, string profile,
        string? token, Func<string, object?, Task<JsonElement>>? exchange, TextWriter error,
        Func<TimeSpan, Task>? lookupRetryDelay = null, Func<TimeSpan, Task>? busyRetryDelay = null, CancellationToken ct = default,
        bool retryBusy = true, string? longMessages = null)
    {
        var (machine, session, sessionId, text, priority, reason, expects, requestId, topic, replyTo, role, roleId, roleClass, subject, attachments) = input;
        var seated = role is not null || roleId is not null || roleClass is not null;
        var byId = sessionId is not null || seated;
        var sent = false;
        string? redirectedTo = null;
        var busyExhausted = false;
        try
        {
            DeliveryPriorityRequest.Validate(priority, reason, topic);
            if (machine is not null && !Wire.IsDeviceId(machine) ||
                (byId ? !ById(sessionId, role, roleId, roleClass, subject) || session is not null
                    : machine is null || session is not { Length: 29 } || !FleetSessionMatch.IsId(session)) ||
                expects && !byId || replyTo == Guid.Empty || requestId is not null && !AgentLiteSender.ValidRequest(requestId) ||
                string.IsNullOrWhiteSpace(text) || text.Length > (longMessages is null ? LiteAgentSend.MaxText : LongMessages.MaxChars) ||
                text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) ||
                attachments is not null && (attachments.Count is 0 or > AttachmentLimits.PerReply || attachments.Any(a => string.IsNullOrEmpty(a) || !Path.IsPathFullyQualified(a))))
            { throw new ArgumentException(); }
            var reply = await SendAsync();
            var exit = busyExhausted ? 8 : reply.Outcome switch
            {
                "delivered" => 0, "pending" or "queued" => 6, "unconfirmed" or "discarded" => 2,
                "refused" or "off" or "undeliverable" => 1, _ => throw new JsonException(),
            };
            if (reply.Outcome == "discarded") { reply = reply with { Code = null }; }
            // Only this send's own lookup says where it went, and only once the text went there; a refusal names no successor.
            var went = reply.Outcome is "delivered" or "pending" or "queued" or "unconfirmed";
            reply = reply with { RedirectedTo = went ? redirectedTo : null };
            if (went && redirectedTo is not null) { error.WriteLine($"send: redirected to {redirectedTo}"); }
            return (reply, exit);

            async Task<LiteSendReply> SendAsync()
            {
                await using var channel = exchange is null ? await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, profile))) : null;
                exchange ??= async (op, data) => op == Ops.Hello
                    ? JsonSerializer.SerializeToElement(await channel!.HelloAsync(), ProtocolJson.Options)
                    : await channel!.CallAsync(op, data, timeout: op == FleetList.FindOp ? FleetList.ClientFindReplyTimeout
                        : op == LiteAgentSend.Op && attachments is not null ? AttachTimeout : null);
                // This host's own device id, from hello: a long send goes only to a session on this machine.
                string? self = null;
                if (token is not null)
                {
                    var hello = await exchange(Ops.Hello, null);
                    self = hello.ValueKind == JsonValueKind.Object && hello.TryGetProperty("machine", out var own) && own.ValueKind == JsonValueKind.Object
                        && own.TryGetProperty("id", out var ownId) && ownId.ValueKind == JsonValueKind.String && Wire.IsDeviceId(ownId.GetString()) ? ownId.GetString() : null;
                    await exchange(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
                }
                Func<Task<LiteSendReply?>>? recheckTarget = null;
                // By role, the seat the target was resolved through (R2b): sent with the message so the relay admits it only for that seat.
                string? seatId = null;
                int? seatEpoch = null;
                // The checked row's full id for the routed node (#7151), sent beside it so a held agent's session still resolves.
                string? checkedFull = null;
                if (byId)
                {
                    var pin = machine;
                    // The id the caller named: after a redirect every look still asks for it (#8236 read), so a second
                    // successor declaring the same ended id makes the fresh re-check ambiguous instead of silently passing.
                    var asked = sessionId;
                    // Hosts before #6328 refuse an absent, stale or offline ID with this one wording; changed wording deliberately fails closed.
                    string Unknown() => $"refused: fleet.find sessionId {JsonSerializer.Serialize(Looked())} is unknown, stale or offline";
                    string? Looked() => redirectedTo is null ? sessionId : asked;
                    JsonElement found;
                    try { found = await FindAsync(); }
                    catch (HostErrorException e) when (NoHolder(e))
                    {
                        // Custody or seat load the host could not read is unavailable, not a seat without a holder.
                        var code = ClassUnreadable(e) ? "unavailable" : "noRoleHolder";
                        error.WriteLine($"send: refused; {code}: {e.Message["refused: ".Length..]}");
                        return new("refused", code, "");
                    }
                    var result = SessionsFindCommands.Text(found, "result");
                    if (result is "ambiguous" or "notFound" or "offline" or "incomplete" or "unverified" or "stale")
                    {
                        error.WriteLine($"send: refused; fleet.find {result}");
                        return new("refused", result, AgentLiteSender.ValidRequest(requestId) ? requestId! : "");
                    }
                    if (result != "found") { throw new InvalidDataException("invalid fleet.find result"); }
                    if (seated)
                    {
                        // The seat names its holder by full session ID: the row is matched and re-checked against that ID, and the
                        // fresh re-check asks the seat again, so a seat that moves on before delivery is a changed target.
                        sessionId = found.GetProperty("session").TryGetProperty("sessionId", out var holder) && holder.ValueKind == JsonValueKind.String
                            && FleetSessionMatch.IsId(holder.GetString()) ? holder.GetString() : null;
                        if (sessionId is null)
                        {
                            error.WriteLine("send: refused; badSessionId: fleet.find published no session id for the role's holder; nothing was sent");
                            return new("refused", "badSessionId", "");
                        }
                        (seatId, seatEpoch) = Seat(found);
                        // A seat named by ID, or chosen for a subject, is sent only through that seat: a host that answers another, or none, is refused.
                        if (roleId is not null ? seatId != roleId : roleClass is not null && seatId is null)
                        {
                            error.WriteLine("send: refused; noRoleHolder: fleet.find answered no holding of that seat; nothing was sent");
                            return new("refused", "noRoleHolder", "");
                        }
                    }
                    // An ended full id answered by its declared successor (owner S54): from here on the send names the successor,
                    // so the fresh re-check and the reply marker check that exact execution.
                    else if (found.TryGetProperty("redirectedFrom", out var from))
                    {
                        var successor = found.GetProperty("session").TryGetProperty("sessionId", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
                        if (from.ValueKind != JsonValueKind.String || from.GetString() != sessionId || !FleetSessionId.IsCanonical(successor))
                        {
                            error.WriteLine("send: refused; badSessionId: fleet.find redirected without a full successor session id; nothing was sent");
                            return new("refused", "badSessionId", "");
                        }
                        sessionId = redirectedTo = successor;
                    }
                    var target = Target(found);
                    // A registry read that misses during publication answers from remembered activity (RecentFleetActivity): a session
                    // that messaged this host, with no published execution. It names the session, never an execution.
                    var hinted = Hint(found);
                    if (await RecheckAsync() is { } changed) { return changed; }
                    recheckTarget = RecheckAsync;
                    machine = target.Machine;
                    session = target.Node;
                    checkedFull = FleetSessionId.ForNode(FleetSessionId.IsCanonical(sessionId) ? sessionId
                        : found.GetProperty("session").TryGetProperty("sessionId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null, session);
                    if (expects)
                    {
                        // The host's reply marker names the addressee by full session id: take it from the checked row when a
                        // short id was given (#5658 regression), and never send one that does not name the routed node.
                        var full = FleetSessionId.IsCanonical(sessionId) ? sessionId
                            : found.GetProperty("session").TryGetProperty("sessionId", out var published)
                                && published.ValueKind == JsonValueKind.String ? published.GetString() : null;
                        if (FleetSessionId.ForNode(full, session) is null)
                        {
                            error.WriteLine("send: refused; badSessionId: fleet.find published no full session id for this node; nothing was sent");
                            return new("refused", "badSessionId", "");
                        }
                        sessionId = full;
                    }

                    // Roster cut 12b: the first answer can be a cached read, and in the gap the session may move, end, or another
                    // execution may take over the same node. Deliver only if a fresh read still names the exact same execution.
                    async Task<LiteSendReply?> RecheckAsync()
                    {
                        for (var look = 0; ; look++)
                        {
                            JsonElement? again;
                            try { again = await exchange(FleetList.FindOp, Selector(fresh: true)); }
                            // Custody or seat load the fresh read could not read says nothing about the target either.
                            catch (HostErrorException e) when (NoHolder(e) && ClassUnreadable(e))
                            {
                                error.WriteLine($"send: refused; unavailable on the fresh re-check: {e.Message["refused: ".Length..]}");
                                return new("refused", "unavailable", "");
                            }
                            catch (HostErrorException e) when (Unavailable(e) || NoHolder(e)) { again = null; }
                            // A fresh read that could not check the row says nothing about the target: refuse with its own reason, not as a change.
                            if (again is { ValueKind: JsonValueKind.Object } unsure && unsure.TryGetProperty("result", out var code)
                                && code.ValueKind == JsonValueKind.String && code.GetString() is { } reason && reason is "offline" or "incomplete" or "unverified" or "stale")
                            {
                                error.WriteLine($"send: refused; fleet.find {reason} on the fresh re-check");
                                return new("refused", reason, "");
                            }
                            if (again is { } fresh && Same(fresh)) { return null; }
                            if (again is { } other && SameSession(other))
                            {
                                // The published row of the hinted session is no change: its execution is pinned from here on.
                                if (hinted && !Hint(other)) { target = Target(other); hinted = false; return null; }
                                // A hint where a published execution was resolved checks nothing: read again while publication settles.
                                if (!hinted && Hint(other) && look < 2)
                                {
                                    var delay = TimeSpan.FromSeconds(1);
                                    await (lookupRetryDelay is null ? Task.Delay(delay, ct) : lookupRetryDelay(delay));
                                    continue;
                                }
                            }
                            error.WriteLine("send: refused; targetChanged: the session moved, ended or was replaced after it was resolved");
                            return new("refused", "targetChanged", "");
                        }
                    }

                    // startedAt is the host's published process start: a resume as a new process under the same session ID changes it,
                    // unless it started in the same whole second. A host that publishes none cannot be told apart this way (roster
                    // activationId is not produced yet).
                    (string Scope, string Machine, string Node, string? SessionId, string? StartedAt) Target(JsonElement reply)
                    {
                        var scope = SessionsFindCommands.Text(reply, "fleetScope");
                        var row = reply.GetProperty("session");
                        var match = SessionsFindCommands.ReadRoutingMatch(row, sessionId!, pin);
                        return (scope, match.Machine, match.Node, Optional(row, "sessionId"), Optional(row, "startedAt"));
                    }

                    // A host before R2b answers no seat: the send then carries none, as before.
                    static (string?, int?) Seat(JsonElement reply) =>
                        reply.TryGetProperty("seat", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("roleId", out var id)
                            && id.ValueKind == JsonValueKind.String && Guid.TryParseExact(id.GetString(), "D", out _) && s.TryGetProperty("epoch", out var e)
                            && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var epoch) && epoch >= 1 ? (id.GetString(), epoch) : (null, null);

                    bool Same(JsonElement reply)
                    {
                        // By role the seat must also be the same one: a new epoch is a new holding, even of the same session.
                        try { return SessionsFindCommands.Text(reply, "result") == "found" && Redirect(reply) && Target(reply) == target && (!seated || Seat(reply) == (seatId, seatEpoch)); }
                        catch (Exception e) when (e is InvalidDataException or HostErrorException or KeyNotFoundException or InvalidOperationException)
                        { return false; }
                    }

                    // The same scope, machine, node, session ID and seat, whatever either read says of the execution.
                    bool SameSession(JsonElement reply)
                    {
                        try
                        {
                            return SessionsFindCommands.Text(reply, "result") == "found" && Redirect(reply) && Target(reply) is var t
                                && (t.Scope, t.Machine, t.Node, t.SessionId) == (target.Scope, target.Machine, target.Node, target.SessionId)
                                && (!seated || Seat(reply) == (seatId, seatEpoch));
                        }
                        catch (Exception e) when (e is InvalidDataException or HostErrorException or KeyNotFoundException or InvalidOperationException)
                        { return false; }
                    }

                    // A redirected send is still the same target only while the asked id still redirects (Target then checks it is to the
                    // same successor execution); an unredirected one only while no redirect answers it.
                    bool Redirect(JsonElement reply) => reply.TryGetProperty("redirectedFrom", out var f)
                        ? redirectedTo is not null && f.ValueKind == JsonValueKind.String && f.GetString() == asked
                        : redirectedTo is null;

                    // By role, every look names the role, never the holder it last named, so each one asks the seat again.
                    // The first look rides out a host restart or relay blip like `sessions find` (#6877); the fresh re-check reads once.
                    object Selector(bool fresh) => (role, fresh) switch
                    {
                        _ when roleId is not null => fresh ? (object)new { roleId, machine = pin, fresh = true } : new { roleId, machine = pin, waitMs = FleetList.ClientFindWaitMs },
                        _ when roleClass is not null => fresh
                            ? (object)new { roleClass, subject = SessionsFindCommands.Subject(subject!), machine = pin, fresh = true }
                            : new { roleClass, subject = SessionsFindCommands.Subject(subject!), machine = pin, waitMs = FleetList.ClientFindWaitMs },
                        (null, false) => new { sessionId = Looked(), machine = pin, waitMs = FleetList.ClientFindWaitMs, followSuccessor = true },
                        (null, true) => new { sessionId = Looked(), machine = pin, fresh = true, followSuccessor = true },
                        (_, false) => new { role, machine = pin, waitMs = FleetList.ClientFindWaitMs },
                        _ => new { role, machine = pin, fresh = true },
                    };

                    // By role the holder's ID is not known up front, so any ID in the host's one wording counts.
                    bool Unavailable(HostErrorException e) => !seated ? e.Message == Unknown()
                        : e.Message.StartsWith("refused: fleet.find sessionId \"", StringComparison.Ordinal) && e.Message.EndsWith("\" is unknown, stale or offline", StringComparison.Ordinal);

                    bool NoHolder(HostErrorException e) => seated && e.Message.StartsWith("refused: fleet.find role", StringComparison.Ordinal);

                    bool ClassUnreadable(HostErrorException e) => roleClass is not null
                        && (e.Message.Contains(": custody ", StringComparison.Ordinal) || e.Message.Contains(": seats ", StringComparison.Ordinal));

                    async Task<JsonElement> FindAsync()
                    {
                        try { return await exchange(FleetList.FindOp, Selector(fresh: false)); }
                        catch (HostErrorException e) when (Unavailable(e))
                        {
                            var delay = TimeSpan.FromSeconds(1);
                            await (lookupRetryDelay is null ? Task.Delay(delay, ct) : lookupRetryDelay(delay));
                            try { return await exchange(FleetList.FindOp, Selector(fresh: true)); }
                            catch (HostErrorException retry) when (Unavailable(retry) ||
                                retry.Message == "refused: local fleet registry update is still being published")
                            {
                                throw new HostErrorException(Unavailable(retry)
                                    ? "refused: lookupUnavailable" : "refused: registryIncomplete");
                            }
                        }
                    }
                }
                if (text.Length > LiteAgentSend.MaxText)
                {
                    if (longMessages is null || self is null || machine != self)
                    {
                        error.WriteLine($"send: refused; textTooLong: text over {LiteAgentSend.MaxText} characters goes only to a session on this machine; nothing was sent");
                        return new("refused", "textTooLong", AgentLiteSender.ValidRequest(requestId) ? requestId! : "", NothingSent: true);
                    }
                    var length = text.Length;
                    var saved = LongMessages.Stage(longMessages, machine + "/" + session, text, DateTimeOffset.UtcNow);
                    text = LongMessages.Note(saved, length);
                }
                // #5412: a busy refusal is retried, and only it, at most three times, like the retired reply-session.ps1;
                // retries carry the first send time. Any other outcome or code is final.
                // #6036 (exactly-once): LiteDeliver also reports busy after MayHaveBeenSent keys; without a supplied request id,
                // a new agent.send cannot be deduplicated. Even with an id, only a busy the host vouches
                // nothingSent for is retried; any other is unconfirmed under its own request id (exit 2, do not resend).
                var firstSent = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                for (var attempt = 0; ; attempt++)
                {
                    var sentAt = attempt == 0 ? (long?)null : firstSent;
                    object body = expects ? new { machine, session, text, priority, reason, topic, sentAt, request = requestId, expectsReply = true, sessionId, replyTo, roleId = seatId, epoch = seatEpoch, attachments } : new { machine, session, text, priority, reason, topic, sentAt, request = requestId, replyTo, roleId = seatId, epoch = seatEpoch, sessionId = seatId is null ? checkedFull : sessionId, attachments };
                    sent = true;
                    var response = (await exchange(LiteAgentSend.Op, body)).Deserialize<LiteSendReply>(ProtocolJson.Options)
                        ?? throw new JsonException();
                    if ((response.Outcome != "off" || response.Request != "") &&
                        (!Guid.TryParseExact(response.Request, "D", out var request) || request == Guid.Empty)) { throw new JsonException(); }
                    // A receipt naming another request is not the caller's outcome: unconfirmed (exit 2, do not resend).
                    if (requestId is not null && response.Request != "" &&
                        !string.Equals(response.Request, requestId, StringComparison.OrdinalIgnoreCase)) { throw new JsonException(); }
                    // A host that ignored expectsReply wrote no marker: a send that may have left without one is never reported as handled.
                    if (expects && response.Correlation is null && response.Outcome is not ("off" or "refused" or "undeliverable")) { throw new JsonException(); }
                    if (replyTo is not null && response.ReplyTo != replyTo && response.Outcome is not ("off" or "refused" or "undeliverable")) { throw new JsonException(); }
                    // A receiver refusal (deliveryFailed, or busy/notReplyTarget after MayHaveBeenSent) can follow keys already typed,
                    // and an older host reports it as plain refused with no marker. Only a host that vouches nothingSent is believed;
                    // any other expects-reply refusal, or busy refusal, is unconfirmed (exit 2, do not resend), keeping its code.
                    if (response is { Outcome: "refused", NothingSent: not true } && (expects || response.Code == LiteCodes.Busy))
                    {
                        error.WriteLine($"send: unconfirmed; do not resend; {response.Code}");
                        return response with { Outcome = "unconfirmed" };
                    }
                    // #10725 (Dec 30, 2026): a receiver's inbox-busy (its inbox took nothing; the host vouches nothingSent) is retried like busy.
                    // It used to come back pending and read queued (exit 6, never resend), and mail to a backpressured inbox was lost for hours.
                    var vouchedBusy = response is { Outcome: "refused", NothingSent: true } && (response.Code == LiteCodes.Busy || LiteDeliver.IsInboxBusy(response.Code));
                    if (!vouchedBusy || !retryBusy || replyTo is not null) { return response; }
                    sent = false; // Only the validated nothingSent receipt clears dispatch uncertainty before a retry.
                    if (attempt == BusyRetryDelays.Length)
                    {
                        error.WriteLine($"send: not sent; busyExhausted: the receiver was busy {attempt + 1} times and took nothing ({response.Code}); resend later");
                        busyExhausted = true;
                        return response with { Outcome = "refused", Code = "busyExhausted", NothingSent = true };
                    }
                    var delay = BusyRetryDelays[attempt];
                    error.WriteLine($"send: receiver busy ({response.Code}); retrying in {delay.TotalSeconds:0} s");
                    await (busyRetryDelay is null ? Task.Delay(delay, ct) : busyRetryDelay(delay));
                    // Minutes may have passed: a by-id retry re-checks the exact execution first, as before the first send.
                    if (recheckTarget is not null && await recheckTarget() is { } changed) { return changed; }
                }
            }
        }
        catch (ArgumentException) when (!sent)
        { error.WriteLine("send: refused; invalidArgument"); return (new("refused", "invalidArgument", ""), byId ? 1 : 2); }
        catch (Exception e) when (SessionsFindCommands.Failure(e) || e is UnauthorizedAccessException or ArgumentException or McpToolException)
        {
            var detail = e switch
            {
                HostErrorException or McpToolException => McpHost.Scrub(e.Message, token),
                // #9085: a typed pipe refusal names why (elevation-mismatch, pipe-owner, ...), not only its type.
                LocalRefusedException { Code: { } refusal } => $"refused {refusal}: {e.Message}",
                _ => e.GetType().Name,
            };
            var code = sent && Regex.Match(detail, @"\Arefused: ([A-Za-z]+):", RegexOptions.CultureInvariant) is { Success: true } match ? match.Groups[1].Value : null;
            if (!sent && e is HostErrorException or McpToolException && FleetLookupOutcome.Code(detail) is { } lookup)
            { code = lookup; }
            // Exception wording is not a structured nothingSent receipt, including terminal audit failures.
            var refused = !sent;
            error.WriteLine($"send: {(refused ? "not sent" : "unconfirmed; do not resend")}; {detail}");
            // Text that may have left went to the successor: say so, as a settled send does (#8236 read); a send that never left names none.
            if (sent && redirectedTo is not null) { error.WriteLine($"send: redirected to {redirectedTo}"); }
            // A caller-supplied request id is still the lookup key for what may have been sent (#6399); never answer it with "".
            return (new(refused ? "refused" : "unconfirmed", code ?? (sent ? "unconfirmed" : "notSent"),
                AgentLiteSender.ValidRequest(requestId) ? requestId! : "", NothingSent: refused ? true : null, RedirectedTo: sent ? redirectedTo : null), refused ? 1 : 2);
        }
    }

    // Raw JSON so an absent, null or retyped field on the fresh read never compares equal to a published value.
    static string? Optional(JsonElement row, string field) => row.TryGetProperty(field, out var value) ? value.GetRawText() : null;

    // fleet.find's row for remembered activity (#6397 Decision 4): an activity hint from an authenticated message and no published start.
    static bool Hint(JsonElement reply) =>
        reply.TryGetProperty("session", out var row) && row.ValueKind == JsonValueKind.Object
        && row.TryGetProperty("activity", out var activity) && activity.ValueKind == JsonValueKind.Object
        && activity.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.String && source.GetString() == RecentFleetActivity.Source
        && (!row.TryGetProperty("startedAt", out var started) || started.ValueKind == JsonValueKind.Null);

    internal static async Task<int> PriorityAsync(string[] args, string folder, Func<bool> refused, TextWriter output, TextWriter error)
    {
        object input;
        var op = args.ElementAtOrDefault(2);
        if (args is ["grants", "priority", "issue", var principal, var hour, var minutes] &&
            int.TryParse(hour, out var hourly) && hourly is > 0 and <= 3 &&
            int.TryParse(minutes, out var lifetime) && lifetime is > 0 and <= 1440)
        { input = new { principal, hourly, minutes = lifetime }; }
        else if (args is ["grants", "priority", "revoke", var id] && Guid.TryParseExact(id, "D", out var uuid) && uuid != Guid.Empty)
        { input = new { id = uuid }; }
        else { error.WriteLine("grants priority issue <principal> <hourly:1-3> <minutes:1-1440> | grants priority revoke <id>"); return 2; }
        var json = JsonSerializer.Serialize(input, ProtocolJson.Options);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        output.WriteLine($"{op}: {json}\nConfirm this exact priority capability digest: {digest}");
        output.Flush();
        if (refused() || Console.ReadLine() != digest || refused()) { error.WriteLine("refused: exact person confirmation required"); return 4; }
        try
        {
            await using var local = await LocalClient.ConnectAsync(LocalEndpoint.For(folder));
            await local.HelloAsync();
            var result = await local.CallAsync("priority." + op, input);
            output.WriteLine(result.GetRawText());
            return 0;
        }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException)
        { error.WriteLine($"refused: priority capability unavailable ({e.GetType().Name})"); return 4; }
    }
}
