using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Run inside a session (its AGENT_BRIDGE_TOKEN): the session claims its catalog role's seat (RoleSeatSelfClaim).
public static class SeatClaimCommands
{
    public const string Usage = "agent-bridge-host agents claim-seat --role <catalog role> [--profile <name>]";

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null)
    {
        if (Parse(args) is not { } parsed) { error.WriteLine("usage: " + Usage); return 2; }
        var (role, profile) = parsed;
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, profile));
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(endpoint) : connect(endpoint));
            return await ExecuteAsync(role, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"),
                async (op, data) => op == Ops.Hello ? JsonSerializer.SerializeToElement(await channel.HelloAsync()) : await channel.CallAsync(op, data));
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e)) { return SessionsFindCommands.Report("connect", e, false, output, error, "agents claim-seat"); }
    }

    internal static async Task<int> ExecuteAsync(string role, TextWriter output, TextWriter error, string? token, Func<string, object?, Task<JsonElement>> request)
    {
        var stage = "hello";
        try
        {
            await request(Ops.Hello, null);
            stage = AgentProtocol.Hello;
            if (string.IsNullOrWhiteSpace(token)) { throw new HostErrorException("refused: no session credential in AGENT_BRIDGE_TOKEN; run this inside the session"); }
            await request(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            stage = RoleSeatSelfClaim.Op;
            var seat = await request(RoleSeatSelfClaim.Op, new { role });
            output.WriteLine($"this session holds the {SessionsFindCommands.Text(seat, "role")} seat ({SessionsFindCommands.Text(seat, "roleClass")}), epoch {seat.GetProperty("epoch").GetInt32()}");
            return 0;
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e)) { return SessionsFindCommands.Report(stage, e, false, output, error, "agents claim-seat"); }
    }

    static (string Role, string Profile)? Parse(IReadOnlyList<string> args)
    {
        string? role = null, profile = null;
        if (args.ElementAtOrDefault(0) != "agents" || args.ElementAtOrDefault(1) != "claim-seat") { return null; }
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--role" && role is null && i + 1 < args.Count) { role = args[++i]; }
            else if (args[i] == "--profile" && profile is null && i + 1 < args.Count) { profile = args[++i]; }
            else { return null; }
        }
        return LaunchProtocol.IsRole(role) && Identity.IsValidProfile(profile ?? "default") ? (role!, profile ?? "default") : null;
    }
}
