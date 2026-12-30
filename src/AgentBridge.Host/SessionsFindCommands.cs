using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class SessionsFindCommands
{
    public const string Usage = "agent-bridge-host sessions find (--session-id <ID> | --name <exact> | --role <catalog role> | --role-id <seat ID> | --role-class <class> --subject <pr|issue:provider:repository:number | lane:namespace:key>) [--machine <device-ID>] [--json] [--profile <name>]";
    internal sealed record Match(string Node, string Machine, string State);

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null)
    {
        var rest = args.ToList();
        var p = -1;
        for (var i = 0; i < rest.Count; i++)
        {
            if (rest[i] is "--session-id" or "--name" or "--role" or "--role-id" or "--role-class" or "--subject" or "--machine") { i++; continue; }
            if (rest[i] != "--profile") { continue; }
            if (p >= 0) { error.WriteLine("usage: " + Usage); return 2; }
            p = i++;
        }
        var profile = p < 0 ? "default" : rest.ElementAtOrDefault(p + 1);
        if (profile is null || !Identity.IsValidProfile(profile))
        { error.WriteLine("usage: " + Usage); return 2; }
        if (p >= 0) { rest.RemoveRange(p, 2); }
        if (Parse(rest) is not { } parsed) { return InvalidSelector(rest, error); }
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, profile));
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(endpoint) : connect(endpoint));
            return await ExecuteAsync(rest, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"),
                async (op, data) => op == Ops.Hello ? JsonSerializer.SerializeToElement(await channel.HelloAsync())
                    : await channel.CallAsync(op, data, timeout: op == FleetList.FindOp ? FleetList.ClientFindReplyTimeout : null));
        }
        catch (Exception e) when (Failure(e))
        { return Report("connect", e, parsed.Json, output, error); }
    }

    internal static async Task<int> ExecuteAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        string? token, Func<string, object?, Task<JsonElement>> request)
    {
        if (Parse(args) is not { } parsed)
        { return InvalidSelector(args, error); }
        var (sessionId, name, machine, json, role, roleClass, subject, roleId) = parsed;
        var stage = "hello";
        try
        {
            await request(Ops.Hello, null);
            stage = AgentProtocol.Hello;
            if (string.IsNullOrWhiteSpace(token)) { throw new HostErrorException("refused: no session credential in AGENT_BRIDGE_TOKEN"); }
            await request(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            if (name is not null)
            {
                stage = FleetList.Op;
                var candidates = await FindNameAsync(request, name, machine);
                var nameResult = candidates.Count switch { 0 => "notFound", 1 => "found", _ => "ambiguous" };
                if (json)
                {
                    object nameReply = candidates.Count switch
                    {
                        0 => new { result = nameResult },
                        1 => new { result = nameResult, session = candidates[0] },
                        _ => new { result = nameResult, candidates }
                    };
                    output.WriteLine(JsonSerializer.Serialize(nameReply, ProtocolJson.Options));
                }
                else { foreach (var candidate in candidates) { FleetListCommands.WriteSession(candidate, output); } }
                if (candidates.Count != 1) { error.WriteLine($"sessions find: {nameResult}: {JsonSerializer.Serialize(name)}"); }
                return candidates.Count switch { 0 => 3, 1 => 0, _ => 4 };
            }
            stage = FleetList.FindOp;
            // By role the host reads the seat holder and finds it as by its ID (#6866, R2); the row's published ID is the one matched.
            // Either way the lookup waits out a relay or host outage of up to 30 s (#6877) rather than failing after the short backoff.
            // By class and subject (#6865), the subject's custody holder, custody first; the host refuses rather than guess.
            object find = roleClass is not null ? new { roleClass, subject, machine, waitMs = FleetList.ClientFindWaitMs }
                : roleId is not null ? new { roleId, machine, waitMs = FleetList.ClientFindWaitMs }
                : role is null ? new { sessionId, machine, waitMs = FleetList.ClientFindWaitMs } : new { role, machine, waitMs = FleetList.ClientFindWaitMs };
            var reply = await request(FleetList.FindOp, find);
            if ((role is not null || roleId is not null || roleClass is not null) && Text(reply, "result") is "found" or "ambiguous")
            {
                // One holder: every row (or candidate) found for it names the same published ID, which each is then matched against.
                var first = Text(reply, "result") == "found" ? reply.GetProperty("session") : reply.GetProperty("candidates").EnumerateArray().FirstOrDefault();
                sessionId = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("sessionId", out var held) && held.ValueKind == JsonValueKind.String
                    && FleetSessionMatch.IsId(held.GetString()) ? held.GetString() : throw new InvalidDataException("the role holder's row publishes no session ID");
            }
            stage = "fleet.find response";
            var result = Text(reply, "result");
            Text(reply, "fleetScope");
            var matches = new List<Match>();
            switch (result)
            {
                case "found": matches.Add(Read(reply.GetProperty("session"), sessionId!, machine)); break;
                case "ambiguous":
                    foreach (var candidate in reply.GetProperty("candidates").EnumerateArray()) { matches.Add(Read(candidate, sessionId!, machine)); }
                    if (matches.Count < 2) { throw new InvalidDataException("ambiguous requires at least two candidates"); }
                    break;
                case "notFound" or "offline" or "stale": throw new HostErrorException($"refused: sessionId {JsonSerializer.Serialize(sessionId)} is {result}");
                case "unverified": throw new HostErrorException("refused: own-account routing trust is required");
                default: throw new InvalidDataException($"unexpected result: {result}");
            }
            if (json) { output.WriteLine(JsonSerializer.Serialize(new { result, matches }, ProtocolJson.Options)); }
            else
            {
                foreach (var match in matches) { output.WriteLine($"{match.Node}\t{match.Machine}\t{match.State}"); }
                if (matches.Count != 1) { error.WriteLine($"sessions find: {(matches.Count == 0 ? "notFound" : "ambiguous")}"); }
            }
            return matches.Count switch { 0 => 3, 1 => 0, _ => 4 };
        }
        catch (Exception e) when (Failure(e)) { return Report(stage, e, json, output, error); }
    }

    static (string? SessionId, string? Name, string? Machine, bool Json, string? Role, string? RoleClass, object? Subject, string? RoleId)? Parse(IReadOnlyList<string> args)
    {
        string? sessionId = null, name = null, machine = null, role = null, roleClass = null, subjectSpec = null, roleId = null;
        var json = false;
        if (args.ElementAtOrDefault(0) != "sessions" || args.ElementAtOrDefault(1) != "find") { return null; }
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--json" && !json) { json = true; }
            else if (args[i] == "--session-id" && sessionId is null && i + 1 < args.Count) { sessionId = args[++i]; }
            else if (args[i] == "--name" && name is null && i + 1 < args.Count) { name = args[++i]; }
            else if (args[i] == "--machine" && machine is null && i + 1 < args.Count) { machine = args[++i]; }
            else if (args[i] == "--role" && role is null && i + 1 < args.Count) { role = args[++i]; }
            else if (args[i] == "--role-id" && roleId is null && i + 1 < args.Count) { roleId = args[++i]; }
            else if (args[i] == "--role-class" && roleClass is null && i + 1 < args.Count) { roleClass = args[++i]; }
            else if (args[i] == "--subject" && subjectSpec is null && i + 1 < args.Count) { subjectSpec = args[++i]; }
            else { return null; }
        }
        var subject = subjectSpec is null ? null : Subject(subjectSpec);
        if (roleClass is not null || subjectSpec is not null)
        {
            return roleClass is null || subject is null || !LaunchProtocol.IsRole(roleClass) || sessionId is not null || name is not null || role is not null || roleId is not null
                || machine is not null && !Wire.IsDeviceId(machine) ? null : (null, null, machine, json, null, roleClass, subject, null);
        }
        if (roleId is not null)
        {
            return !Fleet.RoleSeatId.IsCanonical(roleId) || sessionId is not null || name is not null || role is not null
                || machine is not null && !Wire.IsDeviceId(machine) ? null : (null, null, machine, json, null, null, null, roleId);
        }
        return (role is not null ? sessionId is not null || name is not null || !LaunchProtocol.IsRole(role)
                : name is null ? !FleetSessionMatch.IsId(sessionId) : sessionId is not null || !FleetNames.IsValidName(name))
            || machine is not null && !Wire.IsDeviceId(machine) ? null : (sessionId, name, machine, json, role, null, null, null);
    }

    // `pr:github:owner/repo:6865`, `issue:ado:org/project:12` or `lane:roster:seats`, as the relay's typed subject object. Only the
    // shape is checked here; the relay validates each member.
    internal static object? Subject(string spec)
    {
        var parts = spec.Split(':');
        if (parts.Any(p => p.Length == 0)) { return null; }
        return parts switch
        {
            ["pr" or "issue", var provider, var repository, var n] when int.TryParse(n, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number > 0
                => new { kind = parts[0], provider, repository, number },
            ["lane", var ns, var key] => new Dictionary<string, string> { ["kind"] = "lane", ["namespace"] = ns, ["key"] = key },
            _ => null,
        };
    }

    // An exact native fleet name, over every page of one fleet.list snapshot: its live, current rows, optionally on one exact device.
    // Names are untrusted display text, so an incomplete online registry refuses rather than answer from part of it.
    internal static async Task<List<JsonElement>> FindNameAsync(Func<string, object?, Task<JsonElement>> request, string name, string? machine)
    {
        var snapshot = await FleetListCommands.ReadAsync(request);
        if (snapshot.Machines.Any(m => (machine is null || Text(m, "machine") == machine)
            && Text(m, "state") == "online" && !m.GetProperty("complete").GetBoolean()))
        { throw new HostErrorException("refused: name lookup needs a complete online registry"); }
        return snapshot.Names.Find(name).Where(s =>
            (machine is null || Text(s, "machine") == machine) && s.GetProperty("machineOnline").GetBoolean()
            && FleetSessionMatch.Active(Text(s, "state"))
            && !(s.TryGetProperty("stale", out var stale) && stale.ValueKind == JsonValueKind.True)).ToList();
    }

    static int InvalidSelector(IReadOnlyList<string> args, TextWriter error)
    {
        var selector = args.ToList().FindIndex(x => x is "--session-id" or "--name" or "--role" or "--role-id" or "--role-class");
        var id = selector >= 0 ? args.ElementAtOrDefault(selector + 1) : null;
        error.WriteLine($"refused: sessions find selector {JsonSerializer.Serialize(id ?? "<missing>")} requires one exact session ID, native fleet name, catalog role, seat ID, or role class with a subject, and an exact device-ID pin");
        error.WriteLine("usage: " + Usage);
        return 2;
    }

    static Match Read(JsonElement row, string sessionId, string? pin)
    {
        var match = ReadMatch(row, sessionId, pin);
        return row.TryGetProperty("machineName", out var label) && label.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(label.GetString())
            ? match with { Machine = label.GetString()! } : match;
    }

    internal static Match ReadRoutingMatch(JsonElement row, string sessionId, string? pin)
    {
        var match = ReadMatch(row, sessionId, pin);
        if (!Wire.IsDeviceId(match.Machine)) { throw new InvalidDataException("candidate has an invalid device ID"); }
        return match;
    }

    static Match ReadMatch(JsonElement row, string sessionId, string? pin)
    {
        var node = Text(row, "node");
        var machine = Text(row, "machine");
        var machineId = machine;
        var state = Text(row, "state");
        if (node.Length != 29 || !FleetSessionMatch.IsId(node)
            || !FleetSessionMatch.Routable(state, row.TryGetProperty("activity", out var activity) && activity.ValueKind == JsonValueKind.Object)
            || row.GetProperty("online").ValueKind != JsonValueKind.True)
        { throw new InvalidDataException("candidate has an invalid node or is not live"); }
        if (Text(row, "trust") != LiteFleetRoster.Trust) { throw new HostErrorException("refused: candidate is not own-account"); }
        var fullId = row.TryGetProperty("sessionId", out var published) && published.ValueKind == JsonValueKind.String ? published.GetString() : null;
        if (!FleetSessionMatch.MatchesId(node, fullId, sessionId))
        { throw new HostErrorException($"refused: host candidate does not match sessionId {JsonSerializer.Serialize(sessionId)}"); }
        if (pin is not null && pin != machineId)
        { throw new InvalidDataException("host ignored the exact machine pin"); }
        return new(node, machine, state);
    }

    internal static string Text(JsonElement value, string field) =>
        value.GetProperty(field) is { ValueKind: JsonValueKind.String } text && !string.IsNullOrWhiteSpace(text.GetString())
            ? text.GetString()! : throw new InvalidDataException($"missing or invalid {field}");

    internal static bool Failure(Exception e) => e is IOException or InvalidDataException or HostErrorException or TimeoutException or JsonException or FormatException
        or InvalidOperationException or KeyNotFoundException or HttpRequestException;

    internal static int Report(string stage, Exception e, bool json, TextWriter output, TextWriter error, string command = "sessions find")
    {
        var refused = e is LocalRefusedException || e is HostErrorException && e.Message.StartsWith("refused:", StringComparison.Ordinal);
        var reason = e.InnerException is { } inner ? $"{e.Message}: {inner.Message}" : e.Message;
        error.WriteLine($"{command}: {stage}: {reason}");
        if (json) { output.WriteLine(JsonSerializer.Serialize(new { result = refused ? "refused" : "error", stage, reason }, ProtocolJson.Options)); }
        return refused ? 5 : 6;
    }
}
