using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static partial class FleetListCommands
{
    public const string Usage = "agent-bridge-host fleet list [--display-role <lead|builder|reviewer|helper> [--state <working|waiting|idle|ending|agents|shell|errored|parked>]] [--json] [--profile <name>]";
    internal sealed record Snapshot(List<JsonElement> Sessions, List<JsonElement> Machines, FleetNameIndex<JsonElement> Names);

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null) =>
        RunAsync(args, root, output, error, connect, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"));

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect, string? token, string? localMinimum = null)
    {
        var rest = args.ToList();
        var p = -1;
        for (var i = 2; i < rest.Count; i++)
        {
            if (rest[i] is "--display-role" or "--state") { i++; continue; }
            if (rest[i] != "--profile") { continue; }
            if (p >= 0) { error.WriteLine("usage: " + Usage); return 2; }
            p = i++;
        }
        var profile = p < 0 ? "default" : rest.ElementAtOrDefault(p + 1);
        if (profile is null || !Identity.IsValidProfile(profile))
        { error.WriteLine("usage: " + Usage); return 2; }
        if (p >= 0) { rest.RemoveRange(p, 2); }
        if (Parse(rest) is null) { error.WriteLine("usage: " + Usage); return 2; }
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, profile));
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(endpoint) : connect(endpoint));
            return await ExecuteAsync(rest, output, error, token,
                async (op, data) => op == Ops.Hello ? JsonSerializer.SerializeToElement(await channel.HelloAsync(), ProtocolJson.Options) : await channel.CallAsync(op, data), localMinimum);
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e))
        { return SessionsFindCommands.Report("connect", e, rest.Contains("--json"), output, error, "fleet list"); }
    }

    internal static async Task<int> ExecuteAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        string? token, Func<string, object?, Task<JsonElement>> request, string? localMinimum = null)
    {
        if (Parse(args) is not { } options) { error.WriteLine("usage: " + Usage); return 2; }
        var stage = Ops.Hello;
        try
        {
            var hello = await request(Ops.Hello, null);
            var minimum = localMinimum ?? FleetHostBuild.LocalMinimum;
            if (hello.TryGetProperty("machine", out var host))
            {
                var sourceVersion = host.TryGetProperty("hostVersion", out var version) && version.ValueKind == JsonValueKind.String
                    ? version.GetString()! : "";
                var sourceId = host.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : "unknown";
                var observedVersion = string.IsNullOrWhiteSpace(sourceVersion) ? "unknown" : sourceVersion;
                if (host.TryGetProperty("dev", out var dev) && dev.ValueKind == JsonValueKind.True) { minimum = "unknown"; }
                else if (FleetHostBuild.Numeric(sourceVersion) is not null)
                { minimum = minimum == "unknown" ? minimum : FleetHostBuild.Minimum(sourceVersion, minimum); }
                else { error.WriteLine($"fleet list: source host build unknown; host={sourceId}; observed={observedVersion}; minimum={minimum} (CLI baseline)"); }
                if (minimum == "unknown") { error.WriteLine($"fleet list: release build baseline unknown (development source host or CLI); host={sourceId}; observed={observedVersion}; minimum={minimum}"); }
            }
            stage = AgentProtocol.Hello;
            if (string.IsNullOrWhiteSpace(token)) { throw new HostErrorException("refused: no session credential in AGENT_BRIDGE_TOKEN"); }
            await request(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            if (options.DisplayRole is not null)
            {
                stage = FleetList.FindOp;
                var data = new Dictionary<string, object> { ["displayRole"] = options.DisplayRole, ["include"] = "content" };
                if (options.State is not null) { data["state"] = options.State; }
                var reply = await request(FleetList.FindOp, data);
                stage = "fleet.find response";
                WriteDiscovery(reply, options, output);
                return 0;
            }
            stage = FleetList.Op;
            var snapshot = await ReadAsync(request);
            var byMachine = snapshot.Sessions.ToLookup(s => SessionsFindCommands.Text(s, "machine"), StringComparer.Ordinal);
            foreach (var machine in snapshot.Machines)
            {
                var id = SessionsFindCommands.Text(machine, "machine");
                var sessions = byMachine[id].ToList();
                // FleetHostBuild.Read's online/order check: the host gates health on record and order freshness; a row that is not
                // online (an older host, or a machine that went offline) shows no build, channel or architecture.
                var health = Live(machine);
                var build = FleetHostBuild.Read(health.ValueKind == JsonValueKind.Object ? MachineHealth.Read(health) : null,
                    minimum, DateTimeOffset.UtcNow);
                if (args.Contains("--json"))
                {
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        machine,
                        sessions,
                        build.HostVersion,
                        build.MinimumHostVersion,
                        buildStatus = build.Status
                    }, ProtocolJson.Options));
                }
                else
                {
                    output.WriteLine($"{id}\t{Label(machine)}\t{SessionsFindCommands.Text(machine, "state")}\t{build.HostVersion ?? "unknown"}\t{build.Status}\tminimum={minimum}{Build(health)}");
                    foreach (var row in sessions) { WriteSession(row, output); }
                }
            }
            return 0;
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e))
        { return SessionsFindCommands.Report(stage, e, args.Contains("--json"), output, error, "fleet list"); }
    }

    // The host's channel and architecture from its roster health (MachineHealth.HostChannel, HostArch), as a trailing column; none when
    // the roster has neither, so the columns before it keep their meaning.
    static string Build(JsonElement health)
    {
        var h = health.ValueKind == JsonValueKind.Object ? MachineHealth.Read(health)?.Fresh(DateTimeOffset.UtcNow) : null;
        return h?.HostChannel is null && h?.HostArch is null ? "" : $"\t{h?.HostChannel?.Value ?? "unknown"}/{h?.HostArch?.Value ?? "unknown"}";
    }

    static JsonElement Live(JsonElement machine) => SessionsFindCommands.Text(machine, "state") == "online"
        && machine.TryGetProperty("health", out var health) ? health : default;

    internal static string Label(JsonElement row) => row.TryGetProperty("machineName", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : "";
    internal static string? Name(JsonElement row) => row.TryGetProperty("name", out var name) ? name.GetString() : null;
    internal static void WriteSession(JsonElement row, TextWriter output, DateTimeOffset? now = null) =>
        output.WriteLine($"{SessionsFindCommands.Text(row, "node")}\t{SessionsFindCommands.Text(row, "machine")}\t{Label(row)}\t{Name(row)}\t{SessionsFindCommands.Text(row, "state")}{Held(row)}{TurnHeld(row, now ?? DateTimeOffset.UtcNow)}");

    // A trailing column only on a lane held by a draft, so the five columns before it keep their meaning.
    static string Held(JsonElement row) => row.TryGetProperty(RosterLaneHold.Member, out var hold) && hold.ValueKind == JsonValueKind.Object
        && hold.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == RosterLaneHold.Draft
        ? "\theld: input box not empty" : "";

    // Mail a headless keeper holds behind the open turn, with the turn's local start time; a turn open 10 min or more with mail held
    // is marked as one that may be looping (the loop report, Chief S54): a lead or the person ends it with turn.cancel.
    internal static string TurnHeld(JsonElement row, DateTimeOffset now) => RosterTurnHold.Read(row) is { } hold
        ? $"\theld: {hold.Held} behind a turn since {hold.Since.ToLocalTime():HH:mm}{(hold.Urgent > 0 ? $" ({hold.Urgent} urgent)" : "")}"
            + (now - hold.Since >= HeldMailNotice.After ? ", may be looping" : "") : "";

    internal static async Task<Snapshot> ReadAsync(Func<string, object?, Task<JsonElement>> request)
    {
        var sessions = new List<JsonElement>();
        var names = new FleetNameIndex<JsonElement>();
        var machines = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null, snapshot = null;
        int? count = null, rows = null;
        for (var index = 0; ; index++)
        {
            object page = cursor is null ? new { } : new { cursor };
            var reply = await request(FleetList.Op, new { include = "content", page });
            foreach (var machine in reply.GetProperty("machines").EnumerateArray())
            {
                var id = SessionsFindCommands.Text(machine, "machine");
                ValidateMachine(machine);
                machines.TryAdd(id, machine.Clone());
            }
            foreach (var row in reply.GetProperty("sessions").EnumerateArray())
            {
                var node = SessionsFindCommands.Text(row, "node");
                if (node.Length != 29 || !FleetSessionMatch.IsId(node) || !machines.ContainsKey(SessionsFindCommands.Text(row, "machine"))
                    || row.GetProperty("machineOnline").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    || row.TryGetProperty("name", out var name) && name.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                { throw new InvalidDataException("invalid fleet session"); }
                SessionsFindCommands.Text(row, "state");
                var accepted = row.Clone();
                sessions.Add(accepted);
                if (Name(accepted) is { } label) { names.Add(label, accepted); }
            }
            if (!reply.TryGetProperty("page", out var info))
            {
                if (index == 0) { return new(sessions, machines.Values.ToList(), names); }
                throw new InvalidDataException("missing fleet page");
            }
            var current = SessionsFindCommands.Text(info, "snapshot");
            snapshot ??= current; count ??= info.GetProperty("count").GetInt32(); rows ??= info.GetProperty("rows").GetInt32();
            if (current != snapshot || info.GetProperty("index").GetInt32() != index || count <= index || rows < 0
                || info.GetProperty("count").GetInt32() != count || info.GetProperty("rows").GetInt32() != rows)
            { throw new InvalidDataException("inconsistent fleet page"); }
            var next = info.GetProperty("next");
            if (next.ValueKind == JsonValueKind.Null)
            {
                if (index + 1 != count || sessions.Count != rows) { throw new InvalidDataException("incomplete fleet snapshot"); }
                return new(sessions, machines.Values.ToList(), names);
            }
            cursor = SessionsFindCommands.Text(info, "next");
            if (index + 1 >= count || !cursors.Add(cursor)) { throw new InvalidDataException("invalid fleet cursor"); }
        }
    }

    static void ValidateMachine(JsonElement machine)
    {
        if (!Wire.IsDeviceId(SessionsFindCommands.Text(machine, "machine"))
            || SessionsFindCommands.Text(machine, "state") is not ("online" or "offline")
            || machine.GetProperty("complete").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        { throw new InvalidDataException("invalid fleet machine"); }
    }
}
