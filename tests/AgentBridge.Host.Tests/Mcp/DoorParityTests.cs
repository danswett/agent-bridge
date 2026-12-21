using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentBridge.Host.Mcp;
using Xunit;

namespace AgentBridge.Host.Tests;

// Door parity (#6088, part of #6087): an agent reaches the pipe through two doors, the CLI and the MCP tools.
// Every MCP tool maps to a CLI verb, and every tool argument maps to a CLI flag of that verb, with nothing left over on
// either side. Today's gaps are listed in Gaps, which doubles as the door-gap inventory (#6090). The list may only shrink:
// a new gap fails, a closed gap whose entry stays fails, and the ceiling stops anyone growing the list to silence drift.
public sealed partial class DoorParityTests
{
    // "" = the verb takes it as a positional word; null = no CLI flag (listed in Gaps).
    sealed record Door(string? Cli, string? File, Dictionary<string, string?> Args);

    static readonly Dictionary<string, Door> Doors = new()
    {
        ["list_agent_sessions"] = new("sessions", "SessionCommands.cs", new() { ["include"] = null }),
        ["read_agent_session"] = new("get", "SessionCommands.cs", new() { ["session_id"] = "", ["since"] = null, ["wait_seconds"] = null }),
        ["send_to_agent_session"] = new("send", "SendCommands.cs", new()
        {
            ["machine"] = "--machine", ["session_id"] = "--session-id", ["role"] = "--role", ["text"] = "--text", ["priority"] = "--priority",
            ["reason"] = "--reason", ["expects_reply"] = "--expects-reply", ["attachments"] = "--attach", ["request_id"] = "--request-id",
            ["reply_to"] = "--reply-to",
        }),
        ["launch_agent_session"] = new("fleet", "FleetLaunchCommands.cs", new()
        {
            ["machine"] = "--target", ["resume"] = "--resume", ["replaces"] = "--replaces", ["name"] = "--name", ["prompt"] = "--prompt",
            ["request"] = "--request", ["agent"] = "--agent", ["workspace"] = "--workspace", ["profile"] = "--launch-profile", ["model"] = "--model",
            ["effort"] = "--effort", ["context"] = "--context", ["role"] = "--role", ["headless"] = "--headless", ["permissions"] = "--permissions",
            ["end_when_idle"] = "--end-when-idle", ["display_role"] = "--display-role",
        }),
        ["read_launch_result"] = new("launches status", "LaunchStatusCommands.cs", new() { ["machine"] = null, ["request"] = "--request" }),
        ["get_launch_options"] = new("fleet options", "FleetOptionsCommands.cs", new() { ["machine"] = "--target" }),
        ["read_agent_usage"] = new("usage", "SessionCommands.cs", new()),
        ["read_machine_load"] = new(null, null, new() { ["machine"] = null }),
        ["list_fleet_roles"] = new("fleet roles", "FleetRoleCatalog.cs", new()),
        ["end_agent_session"] = new("fleet end", "FleetEndCommands.cs", new()
        { ["session_id"] = "--session-id", ["machine"] = "--target", ["force"] = "--force", ["request"] = "--request" }),
        ["read_inbox"] = new("inbox read", "InboxReadCommand.cs", new() { ["through"] = "--through", ["page"] = "--page", ["session"] = "--session-id" }),
        ["list_fleet_sessions"] = new("fleet list", "FleetListCommands.cs", new()
        { ["include"] = null, ["fresh"] = null, ["page"] = null, ["launchOptions"] = null }),
        ["find_fleet_session"] = new("sessions find", "SessionsFindCommands.cs", new()
        {
            ["sessionId"] = "--session-id", ["name"] = "--name", ["machine"] = "--machine", ["displayRole"] = null, ["state"] = null,
            ["include"] = null, ["fresh"] = null,
        }),
        ["resume_agent_session"] = new("fleet resume", "AgentDoorCommands.cs", new() { ["version"] = null, ["request"] = "--request", ["session"] = "--session" }),
        ["wait_for_launch"] = new("launches watch", "AgentDoorCommands.cs", new() { ["request"] = "--request", ["deadline"] = "--deadline" }),
        ["cancel_turn"] = new(null, null, new() { ["session_id"] = null, ["request_id"] = null }),
    };

    // CLI verbs an agent may run that have no MCP tool. Person-only verbs (fleet flags, fleet headless, reply, history) are out of scope.
    static readonly string[] CliOnlyVerbs = ["agents claim-seat", "watch", "meter"];

    // Every CLI flag that is about the CLI itself, not the op.
    static readonly HashSet<string> CliPlumbing = ["--json", "--profile"];

    // Tools with no CLI verb by the owner's ruling, not gaps: turn.cancel is for the app or a live lead, "never a worker, a script or the
    // CLI" (owner decision 2, Dec 16, inbox-contract.md; #9034). A verb here would widen that authority.
    static readonly HashSet<string> NoCliByDesign = ["cancel_turn"];

    // #8966: tools with a CLI verb whose failures do not yet carry that verb's exit code (no DoorOutcomes row). Shrink-only, as Gaps.
    const int UnmappedCeiling = 9;
    static readonly HashSet<string> UnmappedOutcomes =
    [
        "send_to_agent_session", "launch_agent_session", "read_launch_result", "get_launch_options", "list_fleet_roles",
        "end_agent_session", "read_inbox", "list_fleet_sessions", "find_fleet_session",
    ];

    static List<string> OutcomeProblems(Dictionary<string, Door> doors, IReadOnlyCollection<string> rows, HashSet<string> unmapped)
    {
        var problems = new List<string>();
        foreach (var (name, door) in doors)
        {
            var row = rows.Contains(name);
            if (door.Cli is null && row) { problems.Add($"{name} has no CLI verb but has a DoorOutcomes row"); }
            if (door.Cli is not null && !row && !unmapped.Contains(name)) { problems.Add($"{name} has no DoorOutcomes row: map its failures to {door.Cli}'s exit codes"); }
            if (row && unmapped.Contains(name)) { problems.Add($"{name} has a DoorOutcomes row: remove it from UnmappedOutcomes and lower UnmappedCeiling"); }
        }
        foreach (var name in rows.Except(doors.Keys)) { problems.Add($"DoorOutcomes row {name} is not an MCP tool"); }
        foreach (var name in unmapped.Except(doors.Keys)) { problems.Add($"UnmappedOutcomes lists {name}, which is not an MCP tool"); }
        return problems;
    }

    [Fact]
    public void Every_tool_with_a_CLI_verb_maps_every_failure_to_its_exit_code_except_the_listed_ones()
    {
        var problems = OutcomeProblems(Doors, [.. DoorOutcomes.Codes.Keys], UnmappedOutcomes);
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(UnmappedOutcomes.Count <= UnmappedCeiling, $"UnmappedOutcomes grew to {UnmappedOutcomes.Count}; it may only shrink (ceiling {UnmappedCeiling}).");
        Assert.All(DoorOutcomes.Codes, row => Assert.Equal(Enum.GetValues<DoorOutcome>().Order(), row.Value.Keys.Order()));
        Assert.All(DoorOutcomes.Codes.Values.SelectMany(r => r.Values), code => Assert.InRange(code, 1, 7));

        // A new tool with a verb and no row, and a mapped tool still listed, both fail.
        var grown = OutcomeProblems(new(Doors) { ["new_tool"] = new("fleet new", "FleetNew.cs", new()) }, [.. DoorOutcomes.Codes.Keys], UnmappedOutcomes);
        Assert.Contains("new_tool has no DoorOutcomes row: map its failures to fleet new's exit codes", grown);
        var stale = OutcomeProblems(Doors, [.. DoorOutcomes.Codes.Keys], [.. UnmappedOutcomes, "read_agent_session"]);
        Assert.Contains("read_agent_session has a DoorOutcomes row: remove it from UnmappedOutcomes and lower UnmappedCeiling", stale);
    }

    const int Ceiling = 43;
    static readonly HashSet<string> Gaps =
    [
        "read_machine_load:no-cli",
        "list_agent_sessions.include:no-cli",
        "read_agent_session.since:no-cli",
        "read_agent_session.wait_seconds:no-cli",
        "read_launch_result.machine:no-cli",
        "list_fleet_sessions.include:no-cli",
        "list_fleet_sessions.fresh:no-cli",
        "list_fleet_sessions.page:no-cli",
        "list_fleet_sessions.launchOptions:no-cli",
        "find_fleet_session.displayRole:no-cli",
        "find_fleet_session.state:no-cli",
        "find_fleet_session.include:no-cli",
        "find_fleet_session.fresh:no-cli",
        "resume_agent_session.version:no-cli",
        "agents claim-seat:no-mcp",
        "watch:no-mcp",
        "meter:no-mcp",
        "SendCommands.cs --session:no-mcp",
        "SendCommands.cs --text-file:no-mcp",
        "SendCommands.cs --topic:no-mcp",
        "SendCommands.cs --urgent:no-mcp",
        "FleetLaunchCommands.cs --claim:no-mcp",
        "FleetLaunchCommands.cs --grant:no-mcp",
        "FleetLaunchCommands.cs --isolated:no-mcp",
        "FleetLaunchCommands.cs --prompt-file:no-mcp",
        "FleetLaunchCommands.cs --typed:no-mcp",
        "FleetLaunchCommands.cs --wait:no-mcp",
        "LaunchStatusCommands.cs --since:no-mcp",
        "LaunchStatusCommands.cs --wait:no-mcp",
        "FleetEndCommands.cs --chief-override:no-mcp",
        "FleetEndCommands.cs --grant:no-mcp",
        "FleetEndCommands.cs --session:no-mcp",
        "FleetEndCommands.cs --session-ids-file:no-mcp",
        "FleetListCommands.cs --display-role:no-mcp",
        "FleetListCommands.cs --state:no-mcp",
        "SessionsFindCommands.cs --role:no-mcp",
        "SessionCommands.cs --before:no-mcp",
        "SessionCommands.cs --claude-home:no-mcp",
        "SessionCommands.cs --codex-home:no-mcp",
        "SessionCommands.cs --compact:no-mcp",
        "SessionCommands.cs --copilot-home:no-mcp",
        "SessionCommands.cs --cursor:no-mcp",
        "SessionCommands.cs --limit:no-mcp",
    ];

    sealed class AllTools : IMcpConnection
    {
        public string? Principal => "agent:fixture/session";
        public bool IsOpen => true;
        public bool Has(string capability) => true;
        public Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { }));
    }

    static async Task<Dictionary<string, HashSet<string>>> McpTools()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}\n"));
        using var output = new MemoryStream();
        await new McpServer(() => Task.FromResult<IMcpConnection?>(new AllTools())).RunAsync(input, output);
        var tools = JsonNode.Parse(Encoding.UTF8.GetString(output.ToArray()))!["result"]!["tools"]!.AsArray();
        return tools.ToDictionary(t => (string)t!["name"]!,
            t => (t!["inputSchema"]?["properties"] as JsonObject)?.Select(p => p.Key).ToHashSet() ?? []);
    }

    static string Source(string file) => File.ReadAllText(Path.Combine(AgentPipeLaunchTests.RepositoryRoot(), "src", "AgentBridge.Host", file));

    [GeneratedRegex("\"(--[a-z][a-z-]*)\"")]
    private static partial Regex FlagLiteral();

    static HashSet<string> Flags(string file) => FlagLiteral().Matches(Source(file)).Select(m => m.Groups[1].Value).ToHashSet();

    static async Task<(List<string> Problems, SortedSet<string> Found)> Check(
        Dictionary<string, Door> doors, string[] cliOnly, Func<string, HashSet<string>> flags)
    {
        var problems = new List<string>();
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var tools = await McpTools();
        foreach (var name in tools.Keys.Except(doors.Keys)) { problems.Add($"MCP tool {name} has no row in Doors"); }
        foreach (var name in doors.Keys.Except(tools.Keys)) { problems.Add($"Doors row {name} is not an MCP tool"); }

        var program = Source("Program.cs");
        var mapped = new Dictionary<string, HashSet<string>>();
        foreach (var (name, door) in doors.Where(d => tools.ContainsKey(d.Key)))
        {
            var schema = tools[name];
            if (!schema.SetEquals(door.Args.Keys)) { problems.Add($"{name} schema [{string.Join(",", schema.Order())}] != Doors args [{string.Join(",", door.Args.Keys.Order())}]"); }
            if (door.Cli is null) { if (!NoCliByDesign.Contains(name)) { found.Add($"{name}:no-cli"); } continue; }
            if (!program.Contains($"\"{door.Cli.Split(' ')[^1]}\"")) { problems.Add($"{name}: Program.cs does not dispatch '{door.Cli}'"); }
            var have = flags(door.File!);
            var used = mapped.TryGetValue(door.File!, out var u) ? u : mapped[door.File!] = [];
            foreach (var (arg, flag) in door.Args)
            {
                if (flag is null) { found.Add($"{name}.{arg}:no-cli"); }
                else if (flag.Length > 0 && !have.Contains(flag)) { problems.Add($"{name}.{arg}: {door.File} has no {flag}"); }
                else if (flag.Length > 0) { used.Add(flag); }
            }
        }
        foreach (var (file, used) in mapped)
        {
            foreach (var flag in flags(file).Except(used).Except(CliPlumbing)) { found.Add($"{file} {flag}:no-mcp"); }
        }
        foreach (var verb in cliOnly)
        {
            if (!program.Contains($"\"{verb.Split(' ')[^1]}\"")) { problems.Add($"CLI-only verb '{verb}' is not dispatched by Program.cs"); }
            found.Add($"{verb}:no-mcp");
        }
        foreach (var gap in found.Except(Gaps)) { problems.Add($"new gap {gap}: give it the other door, or (only with #6088's owner) list it"); }
        foreach (var gap in Gaps.Except(found)) { problems.Add($"closed gap {gap}: remove it from Gaps and lower Ceiling"); }
        foreach (var name in NoCliByDesign.Where(n => !doors.TryGetValue(n, out var d) || d.Cli is not null)) { problems.Add($"{name} is listed as no-CLI by design but its Doors row has a CLI verb or is gone"); }
        return (problems, found);
    }

    [Fact]
    public async Task Every_MCP_tool_and_argument_has_a_CLI_verb_and_flag_except_the_listed_gaps()
    {
        var (problems, _) = await Check(Doors, CliOnlyVerbs, Flags);
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(Gaps.Count <= Ceiling, $"Gaps grew to {Gaps.Count}; the list may only shrink (ceiling {Ceiling}).");
    }

    [Fact]
    public async Task Drift_on_either_door_fails()
    {
        // A CLI flag added without an MCP argument.
        var (extraFlag, _) = await Check(Doors, CliOnlyVerbs, f => f == "InboxReadCommand.cs" ? [.. Flags(f), "--since"] : Flags(f));
        Assert.Contains("new gap InboxReadCommand.cs --since:no-mcp: give it the other door, or (only with #6088's owner) list it", extraFlag);
        // An MCP argument whose CLI flag goes away.
        var (lostFlag, _) = await Check(Doors, CliOnlyVerbs, f => f == "SendCommands.cs" ? [.. Flags(f).Except(["--priority"])] : Flags(f));
        Assert.Contains("send_to_agent_session.priority: SendCommands.cs has no --priority", lostFlag);
        // An MCP tool with no row.
        var (lostRow, _) = await Check(Doors.Where(d => d.Key != "read_inbox").ToDictionary(), CliOnlyVerbs, Flags);
        Assert.Contains("MCP tool read_inbox has no row in Doors", lostRow);
        // A gap that closed but stayed listed.
        var (closed, _) = await Check(Doors, [], Flags);
        Assert.Contains("closed gap watch:no-mcp: remove it from Gaps and lower Ceiling", closed);
    }
}
