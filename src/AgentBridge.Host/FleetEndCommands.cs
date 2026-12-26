using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// `fleet end`: the agent-side CLI for fleet.end (docs/design/fleet-grants-cli.md). It only carries the
// caller's own agent credential to the host; the grant check, scope and audit all happen there.
public static class FleetEndCommands
{
    sealed record Remaining(int Hour, int Day, int Live);
    sealed record View(Guid? Request = null, Guid? Grant = null, long? Generation = null, string? Target = null,
        string Outcome = "refused", string? Session = null, string? SessionId = null, string? Reason = "bad-argument",
        bool Uncertain = false, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Remaining? Remaining = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<FleetEndBatchResult>? Results = null)
    {
        public int Version => 1;
        public string Action => "end";
        public bool Registered => false;
        public string Time => DateTime.UtcNow.ToString("O");
    }
    internal static readonly string[] Reasons = ["grant-missing", "grant-expired", "grant-revoked", "grant-exhausted", "scope",
        "duplicate-id", "kill-switch", "person-required", "audit-unavailable", "policy", "bad-argument", "still-running", "unavailable",
        // A remote end (G10) is refused by the sending host before anything is sent for these two (fleet-grants-cli.md, Refusal codes).
        "target-offline", "peer-not-trusted",
        // A record-backed agent end of a standing worker, which only a person ends (#6860).
        "standing",
        // A working (mid-turn) session, which an end by the record ends only with --force (owner, Dec 15).
        "working",
        // #9129: what the caller's own fleet.find said of a local end's target; made here, so no older peer meets them.
        "target-not-found", "target-ambiguous", "target-stale", "roster-incomplete"];
    internal static string? Lookup(string? result) => result switch
    {
        "notFound" => "target-not-found", "ambiguous" => "target-ambiguous", "offline" => "target-offline",
        "incomplete" => "roster-incomplete", "unverified" => "peer-not-trusted", "stale" => "target-stale", _ => null,
    };
    // The cause and the next step for a refusal (#9072), for a person or agent reading the CLI or MCP answer.
    internal static string? Hint(string? reason) => reason switch
    {
        "scope" => "the target host refused this session as out of reach (its host log names the check); check the session id and machine with sessions find",
        "target-not-found" => "sessions find has no live session with this id on that machine; check the id, or it has already ended",
        "target-ambiguous" => "the id matches more than one session; pass the full session id",
        "target-stale" => "the roster row for this session is out of date or its machine is unreachable; retry in a few seconds",
        "target-offline" => "the target machine is offline; retry when it is back",
        "roster-incomplete" => "the roster for that machine is incomplete; retry in a few seconds",
        "peer-not-trusted" => "the target machine is not verified for this account; check fleet list",
        _ => null,
    };
    internal static readonly JsonSerializerOptions BatchJson = new(ProtocolJson.Options)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true, PropertyNameCaseInsensitive = false };

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        RunAsync(args, root, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"), null);
    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        string? token, Func<string, object?, Task<JsonElement>>? exchange, Func<LocalEndpoint, Task<IClientChannel>>? connect = null)
    {
        var view = new View();
        var exit = 2;
        var stage = "arguments";
        var sent = false;
        var json = args.Contains("--json") || !args.Any(a => a is "--session-id" or "--session-ids-file");
        // #9072: --help (or -h) right after the command prints the usage, exits 0 and sends nothing.
        if (args.Count > 2 && args[2] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        try
        {
            var (input, profile, sessions) = Parse(args);
            json |= sessions is null; // a --force single --session-id prints as --session does
            view = view with { Request = input.Request, Grant = input.Grant, Target = input.Target ?? "local" };
            if (string.IsNullOrWhiteSpace(token)) { view = view with { Reason = "person-required" }; exit = 4; }
            else
            {
                stage = "connect";
                await using var channel = exchange is not null ? null : connect is not null
                    ? await connect(LocalEndpoint.For(Path.Combine(root, profile)))
                    : await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, profile)));
                exchange ??= async (op, data) => op == Ops.Hello
                    ? JsonSerializer.SerializeToElement(await channel!.HelloAsync(), ProtocolJson.Options)
                    : await channel!.CallAsync(op, data, timeout: op == FleetEndBatch.Op ? Timeout.InfiniteTimeSpan
                        : op == FleetStopCommands.Op ? TimeSpan.FromSeconds(45) : null);
                stage = Ops.Hello;
                await exchange(Ops.Hello, null);
                stage = AgentProtocol.Hello;
                await exchange(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
                stage = sessions is null ? FleetStopCommands.Op : FleetEndBatch.Op;
                sent = true;
                (view, exit) = sessions is null ? Received(input, await exchange(stage, input))
                    : ReceivedBatch(new(input.Request, input.Grant, sessions, input.Target),
                        await exchange(stage, new FleetEndBatchRequest(input.Request, input.Grant, sessions, input.Target, input.ChiefOverride)));
                stage = "complete";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or HostErrorException or TimeoutException or System.Security.Cryptography.CryptographicException or ArgumentException or NotSupportedException)
        {
            error.WriteLine($"fleet end: stage={stage} error={e.GetType().Name}");
            if (e is FleetLaunchCommands.ArgumentRefused) { error.WriteLine("fleet end: " + e.Message); }
            if (stage != "complete")
            {
                var invalid = stage == "arguments" && e is JsonException or FleetLaunchDenied or IOException
                    or UnauthorizedAccessException or ArgumentException or NotSupportedException;
                var caller = !sent && (e is LocalRefusedException || stage == AgentProtocol.Hello && e is HostErrorException);
                exit = sent ? 7 : invalid ? 2 : caller ? 4 : 6;
                view = view with { Outcome = sent ? "unconfirmed" : invalid || caller ? "refused" : "failed",
                    Reason = invalid ? "bad-argument" : caller ? "person-required" : "unavailable", Uncertain = sent };
            }
        }
        if (exit != 0) { error.WriteLine($"fleet end: stage={stage} reason={view.Reason}"); }
        if (exit != 0 && Hint(view.Reason) is { } hint) { error.WriteLine($"fleet end: {hint}"); }
        // A completed batch exits 0 whatever its rows say, so each refused row gets its own next step.
        foreach (var row in view.Results ?? [])
        {
            if (row.Outcome == "refused" && Hint(row.Reason) is { } next) { error.WriteLine($"fleet end: {row.Session}: {next}"); }
        }
        if (json) { output.WriteLine(JsonSerializer.Serialize(view, ProtocolJson.Options)); }
        else if (view.Results is { Count: > 0 } results)
        {
            foreach (var row in results) { output.WriteLine($"{row.Session}: {row.Outcome}{(row.Reason is null ? "" : ":" + row.Reason)}"); }
        }
        else { output.WriteLine($"fleet end: {view.Outcome}:{view.Reason}"); }
        return exit;
    }

    internal sealed record TargetRead(string? Session = null, string? Problem = null);

    internal static async Task<TargetRead> ReadTargetAsync(string session, string machine, Func<string, object?, Task<JsonElement>> exchange)
    {
        try
        {
            var reply = await exchange(FleetList.FindOp, new { sessionId = session, machine, fresh = true });
            SessionsFindCommands.Text(reply, "fleetScope");
            var result = SessionsFindCommands.Text(reply, "result");
            // #9129: the lookup's own answer, never "scope", which says the session is out of reach of this caller.
            if (Lookup(result) is { } problem) { return new(Problem: problem); }
            if (result != "found") { throw new JsonException("invalid fleet.find result"); }
            var row = reply.GetProperty("session");
            var match = SessionsFindCommands.ReadRoutingMatch(row, session, machine);
            var full = FleetSessionId.ForNode(SessionsFindCommands.Text(row, "sessionId"), match.Node);
            return row.TryGetProperty("stale", out var stale) && stale.ValueKind != JsonValueKind.False || full is null
                ? new(Problem: "target-stale") : new(Session: full);
        }
        // A row for the id that is stale, not ended or cached from an offline machine, still after fleet.find's retries.
        catch (Exception e) when (e is InvalidOperationException or HostErrorException && e.Message == "refused: " + FleetLookupOutcome.TargetUnreachable)
        { return new(Problem: "target-stale"); }
        catch (Exception e) when (SessionsFindCommands.Failure(e) || e is UnauthorizedAccessException)
        { return new(Problem: "unavailable"); }
    }

    internal const string Usage = "usage: fleet end [--grant <uuid>] --request <uuid> (--session <session id> [--force] | --session-id <id>... | --session-ids-file <path>)"
        + " [--target <node id>] [--profile <name>] [--chief-override] [--json]";

    // #9072: each refusal before a send names its argument on stderr, as fleet launch does; the reason stays bad-argument (exit 2).
    static (FleetStopInput Input, string Profile, IReadOnlyList<string>? Sessions) Parse(IReadOnlyList<string> args)
    {
        static void Refuse(string why) => throw new FleetLaunchCommands.ArgumentRefused(why);
        if (args.Count < 2 || args[0] != "fleet" || args[1] != "end") { throw new FleetLaunchDenied("bad-argument"); }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new Dictionary<string, string>();
        var sessions = new List<string>();
        var profile = "default";
        for (var i = 2; i < args.Count; i++)
        {
            var flag = args[i];
            if (flag is not ("--json" or "--chief-override" or "--force" or "--profile" or "--session-id" or "--request" or "--grant"
                or "--session" or "--target" or "--session-ids-file"))
            { Refuse($"unknown argument {flag}"); }
            if (!seen.Add(flag) && flag != "--session-id") { Refuse($"{flag} is given twice"); }
            if (flag is "--json" or "--chief-override" or "--force") { continue; }
            if (i + 1 >= args.Count) { Refuse($"{flag} needs a value"); }
            var value = args[++i];
            if (flag == "--profile") { profile = value; }
            else if (flag == "--session-id")
            {
                sessions.Add(value);
                if (sessions.Count > AgentBridge.Protocol.FleetEndBatch.MaxSessions) { Refuse($"more than {AgentBridge.Protocol.FleetEndBatch.MaxSessions} --session-id"); }
            }
            else { values[flag[2..]] = value; }
        }
        values.TryGetValue("request", out var request);
        // Phase 1 is grantless (#6381, owner Dec 13): no --grant is the all-zero grant, an end by the host's own launch record.
        var grant = values.GetValueOrDefault("grant", Guid.Empty.ToString("D"));
        values.TryGetValue("session", out var session);
        values.TryGetValue("target", out var target);
        // #9072: --force with exactly one --session-id is that one session's single end, the same as --session.
        if (seen.Contains("--force") && sessions.Count == 1 && session is null && !seen.Contains("--session-ids-file"))
        { session = sessions[0]; sessions.Clear(); seen.Remove("--session-id"); }
        var batch = seen.Contains("--session-id") || seen.Contains("--session-ids-file");
        if (batch && session is not null) { Refuse("--session cannot be combined with --session-id or --session-ids-file"); }
        if (seen.Contains("--session-id") && seen.Contains("--session-ids-file")) { Refuse("--session-id cannot be combined with --session-ids-file"); }
        if (values.TryGetValue("session-ids-file", out var file))
        {
            if (string.IsNullOrWhiteSpace(file)) { Refuse("--session-ids-file must name a file of at most 16384 bytes"); }
            string? content = null;
            try
            {
                if (new FileInfo(file).Length <= 16384)
                {
                    using var reader = File.OpenText(file);
                    // Bound the actual read too: the file may grow after the metadata check.
                    var text = new char[16385];
                    var count = reader.ReadBlock(text, 0, text.Length);
                    if (count <= 16384) { content = new string(text, 0, count); }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException
                or ArgumentException and not FleetLaunchCommands.ArgumentRefused)
            {
                // The path is the caller's, so it is never echoed back.
                Refuse("--session-ids-file could not be read");
            }
            if (content is null) { Refuse("--session-ids-file must name a file of at most 16384 bytes"); }
            using var lines = new StringReader(content!);
            while (lines.ReadLine() is { } line) { sessions.Add(line); }
        }
        IReadOnlyList<string>? targets = null;
        if (batch)
        {
            try { targets = AgentBridge.Protocol.FleetEndBatchRequest.Create(sessions).Sessions; }
            catch (System.Text.Json.JsonException e) when (e.Message.StartsWith("batch end", StringComparison.Ordinal))
            {
                // Name the flag the caller used, not the wire request's "batch end".
                Refuse((file is null ? "--session-id" : "--session-ids-file") + e.Message["batch end".Length..]);
            }
        }
        if (!Identity.IsValidProfile(profile)) { Refuse("--profile is not a valid profile name"); }
        if (request is null) { Refuse("missing --request"); }
        if (!Guid.TryParseExact(request, "D", out var requestId) || requestId == Guid.Empty) { Refuse("--request must be a non-zero uuid"); }
        if (!Guid.TryParseExact(grant, "D", out var grantId)) { Refuse("--grant must be a uuid"); }
        // The Chief's standing override (#6860) is only for the end by the host's launch record; the host decides who is the Chief.
        if (seen.Contains("--chief-override") && grantId != Guid.Empty) { Refuse("--chief-override takes no --grant"); }
        // --force (owner, Dec 15) ends a working session too, by the record only; one session at a time.
        if (seen.Contains("--force") && grantId != Guid.Empty) { Refuse("--force takes no --grant"); }
        if (seen.Contains("--force") && batch) { Refuse("--force ends one session: use --session, or a single --session-id"); }
        if (!batch && session is null) { Refuse("missing --session (or --session-id / --session-ids-file)"); }
        // The all-zero grant ends by the host's launch record, which names exact canonical ids only (host-launch.md, Stopping).
        if (grantId == Guid.Empty && !(batch ? targets!.All(FleetSessionId.IsCanonical) : FleetSessionId.IsCanonical(session)))
        { Refuse((batch ? "--session-id" : "--session") + " needs the canonical (full) session id without --grant, not a 16-hex id"); }
        if (!batch && !(FleetSessionId.IsCanonical(session) || session is { Length: 16 } && session.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
        { Refuse("--session must be a canonical session id or a 16-hex id"); }
        if (target is not null && !(target.Length == 32 && target.All(char.IsAsciiHexDigit)
                || target.Length == 29 && target.StartsWith("agent_bridge_", StringComparison.Ordinal)
                    && target[13..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
        { Refuse("--target must be a 32-hex device id or an agent_bridge_<16 hex> node id"); }
        return (new FleetStopInput(1, requestId, grantId, targets?[0] ?? session!, target, seen.Contains("--chief-override") ? true : null,
            seen.Contains("--force") ? true : null), profile, targets);
    }

    internal static void BatchObject(JsonElement data, params string[] fields)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => !fields.Contains(p.Name, StringComparer.Ordinal))
            || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1))
        { throw new JsonException("invalid batch object"); }
    }

    static (View View, int Exit) ReceivedBatch(FleetEndBatchRequest input, JsonElement data)
    {
        BatchObject(data, "request", "results", "reason");
        var receipt = data.Deserialize<FleetEndBatchReceipt>(BatchJson);
        if (receipt is null || receipt.Request != input.Request || receipt.Results is null) { throw new JsonException("invalid batch receipt"); }
        bool Reason(string? reason) => reason is null || Reasons.Contains(reason, StringComparer.Ordinal)
            || reason is "journal-full" or "caller" or "unrecorded-result" or "single-end-failure" or "invalid-receipt";
        if (receipt.Reason is { } refused)
        {
            if (!Reason(refused) || receipt.Results.Count != 0) { throw new JsonException("invalid batch refusal"); }
            return (new(Request: input.Request, Grant: input.Grant, Target: input.Target ?? "local", Reason: refused),
                refused is "audit-unavailable" or "unavailable" ? 6 : refused == "bad-argument" ? 2 : 5);
        }
        if (receipt.Results.Count != input.Sessions.Count) { throw new JsonException("incomplete batch receipt"); }
        foreach (var row in data.GetProperty("results").EnumerateArray()) { BatchObject(row, "session", "outcome", "reason"); }
        for (var i = 0; i < receipt.Results.Count; i++)
        {
            var row = receipt.Results[i];
            if (row is null || row.Session != input.Sessions[i] || row.Outcome is not ("ended" or "already-ended" or "refused" or "unproved")
                || !Reason(row.Reason) || row.Outcome == "refused" && row.Reason is null
                || row.Outcome is "ended" or "already-ended" && row.Reason is not null)
            { throw new JsonException("invalid batch result"); }
        }
        return (new(Request: input.Request, Grant: input.Grant, Target: input.Target ?? "local", Outcome: "completed", Reason: null,
            Uncertain: receipt.Results.Any(r => r.Outcome == "unproved"), Results: receipt.Results), 0);
    }

    static (View View, int Exit) Received(FleetStopInput input, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1))
        { throw new JsonException("invalid receipt"); }
        var receipt = data.Deserialize<FleetStopReceipt>(ProtocolJson.Options);
        if (receipt is null || receipt.Request != input.Request || receipt.Grant != input.Grant || receipt.Generation < 0
            || receipt.Outcome is not ("ended" or "refused" or "unconfirmed")
            || receipt.Outcome == "ended" != (receipt.Reason is null)
            || receipt.Reason is { } reason && !Reasons.Contains(reason, StringComparer.Ordinal)
            || receipt.Caps is { } caps && (!GrantValidator.Positive(caps) || caps.Hourly > 1000 || caps.Daily > 5000 || caps.Live > 100)
            || receipt.Usage is { } usage && (usage.Hourly < 0 || usage.Daily < 0 || usage.Live < 0))
        { throw new JsonException("invalid receipt fields"); }
        string? session = null;
        if (receipt.SessionId is { } full)
        {
            if ((!Guid.TryParseExact(full, "D", out var id) && !Guid.TryParseExact(full, "N", out id)) || id == Guid.Empty)
            { throw new JsonException("invalid session"); }
            session = id.ToString("D");
        }
        var uncertain = receipt.Outcome == "unconfirmed";
        var remaining = receipt.Caps is { } limit && receipt.Usage is { } spent
            ? new Remaining(Math.Max(0, limit.Hourly - spent.Hourly), Math.Max(0, limit.Daily - spent.Daily), Math.Max(0, limit.Live - spent.Live)) : null;
        return (new(input.Request, input.Grant, receipt.Generation > 0 ? receipt.Generation : null, input.Target ?? "local",
            receipt.Outcome, session is null ? null : Guid.Parse(session).ToString("N")[..16], session, receipt.Reason, uncertain, remaining),
            receipt.Outcome == "ended" ? 0 : uncertain ? 7 : receipt.Reason is "audit-unavailable" or "unavailable" ? 6 : receipt.Reason == "bad-argument" ? 2 : 5);
    }
}
