using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Credentialed CLI doors only; the host retains every role, scope, kill-switch and provenance check.
public static class AgentDoorCommands
{
    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        RunAsync(args, root, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"), null);

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        string? token, Func<string, object?, Task<JsonElement>>? exchange)
    {
        var op = args.Take(2).SequenceEqual(["fleet", "resume"]) ? FleetResumeCommands.Op : LaunchWatch.Op;
        var stage = "arguments";
        var sent = false;
        JsonObject data = [];
        try
        {
            if (!args.Take(2).SequenceEqual(op == FleetResumeCommands.Op ? ["fleet", "resume"] : ["launches", "watch"]))
            { throw new ArgumentException("expected fleet resume or launches watch"); }
            var profile = "default";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 2; i < args.Count; i++)
            {
                var flag = args[i];
                if (!seen.Add(flag)) { throw new ArgumentException("duplicate option"); }
                if (flag == "--json") { continue; }
                if (i + 1 >= args.Count || flag is not ("--profile" or "--request" or "--session" or "--deadline"))
                { throw new ArgumentException("unknown option or missing value"); }
                var value = args[++i];
                if (flag == "--profile") { profile = value; } else { data[flag[2..]] = value; }
            }
            if (!Identity.IsValidProfile(profile)) { throw new ArgumentException("invalid profile"); }
            if (op == FleetResumeCommands.Op) { data["version"] = 1; }
            Validate(op, data);
            if (string.IsNullOrWhiteSpace(token)) { error.WriteLine("refused: own session credential required"); return 4; }
            stage = "connect";
            await using var channel = exchange is null ? await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, profile))) : null;
            exchange ??= async (verb, body) => verb == Ops.Hello
                ? JsonSerializer.SerializeToElement(await channel!.HelloAsync(), ProtocolJson.Options) : await channel!.CallAsync(verb, body);
            stage = Ops.Hello; await exchange(Ops.Hello, null);
            stage = AgentProtocol.Hello; await exchange(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            stage = op; sent = true;
            var reply = await exchange(op, data);
            var exit = Exit(op, data, reply);
            output.WriteLine(reply.GetRawText());
            return exit;
        }
        catch (Exception e) when (e is ArgumentException or IOException or TimeoutException or JsonException or InvalidOperationException or HostErrorException)
        {
            error.WriteLine($"{op}: stage={stage} reason={e.GetType().Name}: {Mcp.McpHost.Scrub(e.Message, token)}");
            if (stage == "arguments") { error.WriteLine("usage: fleet resume --request <UUID> --session <UUID> | launches watch --request <UUID> --deadline <timestamp> [--profile <name>] [--json]"); }
            if (sent && op == FleetResumeCommands.Op && e is not HostErrorException)
            {
                output.WriteLine(new JsonObject { ["request"] = data["request"]?.DeepClone(), ["outcome"] = "unconfirmed", ["reason"] = "unavailable" }.ToJsonString());
                return 7;
            }
            return stage == "arguments" ? 2 : e is HostErrorException or LocalRefusedException ? sent ? 5 : 4 : 6;
        }
    }

    internal static void Validate(string op, JsonObject data)
    {
        var wire = JsonSerializer.SerializeToElement(data);
        if (op == LaunchWatch.Op) { LaunchWatch.Read(wire); return; }
        if (data.Count != 3 || !wire.TryGetProperty("version", out var version) || !version.TryGetInt32(out var v) || v != 1
            || !wire.TryGetProperty("request", out var request) || request.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(request.GetString(), "D", out var id) || id == Guid.Empty
            || !wire.TryGetProperty("session", out var session) || session.ValueKind != JsonValueKind.String || !FleetSessionId.IsCanonical(session.GetString()))
        { throw new ArgumentException("fleet.resume needs only version:1, request (nonzero UUID) and session (full canonical UUID)"); }
    }

    internal static int Exit(string op, JsonObject data, JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Object || reply.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)
            || !reply.TryGetProperty("request", out var request) || request.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(request.GetString(), "D", out var id) || id != Guid.Parse((string)data["request"]!))
        { throw new JsonException("invalid or mismatched response"); }
        if (!reply.TryGetProperty(op == LaunchWatch.Op ? "state" : "outcome", out var state) || state.ValueKind != JsonValueKind.String)
        { throw new JsonException("missing outcome"); }
        var outcome = state.GetString();
        return outcome switch
        {
            "resumed" when op == FleetResumeCommands.Op => 0,
            "launched" when op == LaunchWatch.Op => 0,
            "refused" => 5,
            "failed" when op is LaunchWatch.Op or FleetResumeCommands.Op => 5,
            "queued" or "launching" when op == LaunchWatch.Op => 7,
            "unconfirmed" when op == FleetResumeCommands.Op => 7,
            _ => throw new JsonException("invalid outcome"),
        };
    }
}
