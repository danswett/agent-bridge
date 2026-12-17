using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class FleetOptionsCommands
{
    public const string Usage = "agent-bridge-host fleet options --target <host-device-ID> [--json] [--profile <name>]";

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null)
    {
        if (Parse(args) is not { } parsed) { error.WriteLine("usage: " + Usage); return 2; }
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, parsed.Profile));
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(endpoint) : connect(endpoint));
            return await ExecuteAsync(args, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"),
                async (op, data) => op == Ops.Hello ? JsonSerializer.SerializeToElement(await channel.HelloAsync())
                    : await channel.CallAsync(op, data));
        }
        catch (Exception e) when (Failure(e)) { return Report("connect", e, parsed.Json, output, error); }
    }

    internal static async Task<int> ExecuteAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        string? token, Func<string, object?, Task<JsonElement>> request)
    {
        if (Parse(args) is not { } parsed) { error.WriteLine("usage: " + Usage); return 2; }
        var stage = "hello";
        try
        {
            await request(Ops.Hello, null);
            stage = AgentProtocol.Hello;
            if (string.IsNullOrWhiteSpace(token)) { throw new HostErrorException("refused: missing credential"); }
            await request(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            stage = FleetList.Op;
            var reply = await request(FleetList.Op, new { launchOptions = parsed.Target, fresh = true });
            stage = "response";
            if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("result", out var found) || found.GetString() != "found"
                || !reply.TryGetProperty("machine", out var machine) || machine.GetString() != parsed.Target
                || !reply.TryGetProperty("fleetScope", out var scope) || scope.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(scope.GetString())
                || !reply.TryGetProperty("launch", out var launch) || !FleetLaunchOffers.Valid(launch)
                || !launch.GetProperty("launchRequest").GetBoolean())
            { throw new InvalidDataException("invalid launch offers"); }
            if (parsed.Json) { output.WriteLine(JsonSerializer.Serialize(new { result = "found", machine = parsed.Target, launch }, ProtocolJson.Options)); }
            else { output.WriteLine($"{parsed.Target}: {launch.GetProperty("agents").GetArrayLength()} agents, {launch.GetProperty("workspaces").GetArrayLength()} isolated workspaces"); }
            return 0;
        }
        catch (Exception e) when (Failure(e)) { return Report(stage, e, parsed.Json, output, error); }
    }

    static (string Target, string Profile, bool Json)? Parse(IReadOnlyList<string> args)
    {
        if (args.ElementAtOrDefault(0) != "fleet" || args.ElementAtOrDefault(1) != "options") { return null; }
        string? target = null, profile = null;
        var json = false;
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--json" && !json) { json = true; }
            else if (args[i] == "--target" && target is null && i + 1 < args.Count) { target = args[++i]; }
            else if (args[i] == "--profile" && profile is null && i + 1 < args.Count) { profile = args[++i]; }
            else { return null; }
        }
        return target is not null && Wire.IsDeviceId(target) && (profile is null || Identity.IsValidProfile(profile))
            ? (target, profile ?? "default", json) : null;
    }

    static bool Failure(Exception e) => e is IOException or InvalidDataException or HostErrorException or TimeoutException or JsonException
        or InvalidOperationException or KeyNotFoundException or HttpRequestException;

    static int Report(string stage, Exception e, bool json, TextWriter output, TextWriter error)
    {
        var refused = e is LocalRefusedException || e is HostErrorException && e.Message.StartsWith("refused:", StringComparison.Ordinal);
        var result = refused ? "refused" : "error";
        // Host/transport errors can contain private paths or echoed input: report closed codes only.
        var reason = refused ? "unavailable" : stage == "response" ? "invalidResponse" : "readFailed";
        error.WriteLine($"fleet options: {stage}: {reason}");
        if (json) { output.WriteLine(JsonSerializer.Serialize(new { result, stage, reason }, ProtocolJson.Options)); }
        return refused ? 5 : 6;
    }
}
