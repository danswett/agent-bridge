using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// #9062 B2d (FleetAssign): run inside a session (its AGENT_BRIDGE_TOKEN) for that session's own assignment, or by the person
// with --session for any session's.
public static class FleetAssignCommands
{
    public const string Usage = "agent-bridge-host fleet assign claim --project <name> --repo <owner/name> [--item <n>]... [--pr <n>]... [--session <id>] [--profile <name>]\n"
        + "       agent-bridge-host fleet assign release [--session <id>] [--profile <name>]";

    public sealed record Command(bool Claim, string? Session, LaunchAssignment? Assignment, string Profile);

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null)
    {
        if (Parse(args) is not { } command) { error.WriteLine("usage: " + Usage); return 2; }
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, command.Profile));
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(endpoint) : connect(endpoint));
            return await ExecuteAsync(command, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"),
                async (op, data) => op == Ops.Hello ? JsonSerializer.SerializeToElement(await channel.HelloAsync()) : await channel.CallAsync(op, data));
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e)) { return SessionsFindCommands.Report("connect", e, false, output, error, "fleet assign"); }
    }

    // A named session is the person's request: no agent.hello, so the host sees the person, never a session acting for another.
    internal static async Task<int> ExecuteAsync(Command command, TextWriter output, TextWriter error, string? token, Func<string, object?, Task<JsonElement>> request)
    {
        var stage = "hello";
        try
        {
            await request(Ops.Hello, null);
            if (command.Session is null)
            {
                stage = AgentProtocol.Hello;
                if (string.IsNullOrWhiteSpace(token)) { throw new HostErrorException("refused: no session credential in AGENT_BRIDGE_TOKEN; run this inside the session, or name it with --session"); }
                await request(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            }
            stage = FleetAssign.Op;
            await request(FleetAssign.Op, new { action = command.Claim ? "claim" : "release", session = command.Session, assignment = command.Assignment });
            output.WriteLine($"{(command.Session is { } s ? "session " + s : "this session")}: assignment {(command.Claim ? "claimed" : "released")}");
            return 0;
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e)) { return SessionsFindCommands.Report(stage, e, false, output, error, "fleet assign"); }
    }

    internal static Command? Parse(IReadOnlyList<string> args)
    {
        if (args.ElementAtOrDefault(0) != "fleet" || args.ElementAtOrDefault(1) != "assign" || args.ElementAtOrDefault(2) is not ("claim" or "release")) { return null; }
        var claim = args[2] == "claim";
        string? project = null, repo = null, session = null, profile = null;
        List<int> items = [], prs = [];
        for (var i = 3; i < args.Count; i++)
        {
            var value = i + 1 < args.Count ? args[i + 1] : null;
            if (value is null) { return null; }
            switch (args[i])
            {
                case "--project" when claim && project is null: project = value; break;
                case "--repo" when claim && repo is null: repo = value; break;
                case "--item" when claim && int.TryParse(value, out var n): items.Add(n); break;
                case "--pr" when claim && int.TryParse(value, out var n): prs.Add(n); break;
                case "--session" when session is null: session = value; break;
                case "--profile" when profile is null: profile = value; break;
                default: return null;
            }
            i++;
        }
        if (!Identity.IsValidProfile(profile ?? "default") || claim && !LaunchProtocol.IsAssignment(project, repo, items, prs)) { return null; }
        return new(claim, session, claim ? new LaunchAssignment { Project = project, Repository = repo, WorkItems = items, Prs = prs } : null, profile ?? "default");
    }
}
