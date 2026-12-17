using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class FleetFindTests
{
    const string CliMachine = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string CliPeer = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string CliName = "Lookup fixture";

    [WindowsTheory("Fleet reads use Windows credential attribution")]
    [InlineData("builder", null, 3)]
    [InlineData("reviewer", null, 3)]
    [InlineData("lead", null, 3)]
    [InlineData("helper", null, 3)]
    [InlineData("builder", "idle", 1)]
    [InlineData("reviewer", "awaitingAnswer", 1)]
    [InlineData("lead", "ending", 1)]
    [InlineData("helper", "waiting", 1)]
    public async Task Cli_role_and_state_filters_reach_the_host_and_keep_empty_discovery_distinct(
        string role, string? state, int expected)
    {
        var idle = new FleetSession(Node, CliName, "idle", Started, DisplayRole: role);
        // A reader normalizes a legacy awaitingAnswer row to waiting with a form wait (Decision 4); the filter is its alias.
        var question = idle with { Node = "agent_bridge_2234567890abcdef", State = "waiting", Wait = new(RosterWait.Form, Started) };
        var ending = idle with { Node = "agent_bridge_3234567890abcdef", State = "ending" };
        var stale = idle with
        {
            Node = "agent_bridge_4234567890abcdef",
            Evidence = SessionEvidence.Read(Body(new { stale = true }))
        };
        var otherRole = idle with
        {
            Node = "agent_bridge_5234567890abcdef",
            DisplayRole = role == "builder" ? "reviewer" : "builder"
        };
        var offline = idle with { Node = "agent_bridge_6234567890abcdef" };
        var operation = Op(DiscoveryMachine(CliMachine, idle, question, ending, stale, otherRole),
            DiscoveryMachine(CliPeer, offline) with { Online = false });
        var args = new List<string> { "fleet", "list", "--display-role", role, "--json" };
        if (state is not null) { args.AddRange(["--state", state]); }
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = await FleetListCommands.ExecuteAsync(args, output, error, "fixture-token", async (op, data) =>
        {
            calls.Add(op);
            if (op != "fleet.find")
            {
                Assert.Contains(op, new[] { "hello", "agent.hello" });
                return Body(new { });
            }
            var request = Body(data!);
            Assert.Equal(role, request.GetProperty("displayRole").GetString());
            Assert.Equal("content", request.GetProperty("include").GetString());
            Assert.Equal(state is not null, request.TryGetProperty("state", out var requestedState));
            if (state is not null) { Assert.Equal(state, requestedState.GetString()); }
            Assert.False(request.TryGetProperty("sessionId", out _));
            Assert.False(request.TryGetProperty("machine", out _));
            return await Find(operation, data!);
        });

        Assert.Equal(0, code);
        Assert.Empty(error.ToString());
        Assert.Equal(new[] { "hello", "agent.hello", "fleet.find" }, calls);
        var reply = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        Assert.Equal("candidates", reply.GetProperty("result").GetString());
        var candidates = reply.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal(expected, candidates.Length);
        var wanted = new[] { idle, question, ending }.Where(row => state is null || row.State == state || state == "awaitingAnswer" && row.Wait is not null);
        Assert.Equal(wanted.Select(row => row.Node), candidates.Select(row => row.GetProperty("node").GetString()));
        Assert.All(candidates, row =>
        {
            Assert.Equal(role, row.GetProperty("displayRole").GetString());
            Assert.Equal(CliName, row.GetProperty("name").GetString());
            Assert.False(row.TryGetProperty("machine", out _));
            Assert.False(row.TryGetProperty("trust", out _));
            Assert.Equal(row.GetProperty("node").GetString() == question.Node, row.TryGetProperty("wait", out var wait) && wait.GetProperty("kind").GetString() == "form");
        });
        Assert.False(reply.TryGetProperty("session", out _));
        Assert.Equal(new[] { "online", "offline" },
            reply.GetProperty("machines").EnumerateArray().Select(row => row.GetProperty("state").GetString()));
    }

    [Theory]
    [InlineData("idle", true, false, 0)]
    [InlineData("working", true, false, 0)]
    [InlineData("waiting", true, false, 0)]
    [InlineData("awaitingAnswer", true, false, 0)]
    [InlineData("agents", true, false, 0)]
    [InlineData("shell", true, false, 0)]
    [InlineData("errored", true, false, 0)]
    [InlineData("parked", true, false, 0)]
    [InlineData("ending", true, false, 3)]
    [InlineData("ended", true, false, 3)]
    [InlineData("idle", false, false, 3)]
    [InlineData("idle", true, true, 3)]
    public async Task Cli_machine_pinned_name_lookup_filters_liveness_without_selecting_a_live_neighbor(
        string state, bool online, bool stale, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var calls = new List<string>();
        var snapshot = Body(new
        {
            machines = new[]
            {
                new { machine = CliMachine, state = online ? "online" : "offline", complete = online },
                new { machine = CliPeer, state = "online", complete = true },
            },
            sessions = new[]
            {
                new { node = Node, machine = CliMachine, name = CliName, state, machineOnline = online, stale },
                new { node = "agent_bridge_2234567890abcdef", machine = CliPeer, name = CliName,
                    state = "idle", machineOnline = true, stale = false },
            },
        });

        var code = await SessionsFindCommands.ExecuteAsync(
            ["sessions", "find", "--name", CliName, "--machine", CliMachine, "--json"],
            output, error, "fixture-token", (op, _) =>
            {
                calls.Add(op);
                Assert.Contains(op, new[] { "hello", "agent.hello", "fleet.list" });
                return Task.FromResult(op == "fleet.list" ? snapshot : Body(new { }));
            });

        Assert.Equal(expected, code);
        Assert.Equal(new[] { "hello", "agent.hello", "fleet.list" }, calls);
        var reply = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        Assert.Equal(expected == 0 ? "found" : "notFound", reply.GetProperty("result").GetString());
        if (expected == 0)
        {
            var session = reply.GetProperty("session");
            Assert.Equal(Node, session.GetProperty("node").GetString());
            Assert.Equal(CliMachine, session.GetProperty("machine").GetString());
            Assert.Equal(state, session.GetProperty("state").GetString());
            Assert.Empty(error.ToString());
        }
        else
        {
            Assert.Equal(new[] { "result" }, reply.EnumerateObject().Select(property => property.Name));
            Assert.Contains("notFound", error.ToString());
            Assert.Contains(CliName, error.ToString());
        }
        Assert.DoesNotContain(CliPeer, output.ToString());
    }

    [Theory]
    [InlineData(null, true, 4)]
    [InlineData(CliPeer, true, 0)]
    [InlineData("cccccccccccccccccccccccccccccccc", true, 3)]
    [InlineData(CliMachine, false, 0)]
    [InlineData(null, false, 5)]
    public async Task Cli_machine_scope_distinguishes_ambiguity_absence_and_an_incomplete_neighbor(
        string? machine, bool peerComplete, int expected)
    {
        var args = new List<string> { "sessions", "find", "--name", CliName, "--json" };
        if (machine is not null) { args.AddRange(["--machine", machine]); }
        using var output = new StringWriter();
        using var error = new StringWriter();
        var snapshot = Body(new
        {
            machines = new[]
            {
                new { machine = CliMachine, machineName = "Renamed fixture", state = "online", complete = true },
                new { machine = CliPeer, machineName = CliMachine, state = "online", complete = peerComplete },
            },
            sessions = new[]
            {
                new { node = Node, machine = CliMachine, name = CliName, state = "idle", machineOnline = true },
                new { node = "agent_bridge_2234567890abcdef", machine = CliPeer, name = CliName, state = "idle", machineOnline = true },
            },
        });
        var calls = new List<string>();
        var code = await SessionsFindCommands.ExecuteAsync(args, output, error, "fixture-token", (op, _) =>
        {
            calls.Add(op);
            Assert.Contains(op, new[] { "hello", "agent.hello", "fleet.list" });
            return Task.FromResult(op == "fleet.list" ? snapshot : Body(new { }));
        });

        Assert.Equal(expected, code);
        Assert.Equal(new[] { "hello", "agent.hello", "fleet.list" }, calls);
        var reply = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        Assert.Equal(expected switch { 0 => "found", 3 => "notFound", 4 => "ambiguous", _ => "refused" },
            reply.GetProperty("result").GetString());
        if (expected == 0)
        {
            Assert.Equal(machine, reply.GetProperty("session").GetProperty("machine").GetString());
            Assert.Empty(error.ToString());
        }
        else if (expected == 4)
        {
            Assert.Equal(new[] { CliMachine, CliPeer },
                reply.GetProperty("candidates").EnumerateArray().Select(row => row.GetProperty("machine").GetString()));
            Assert.Contains("ambiguous", error.ToString());
        }
        else { Assert.Contains(expected == 3 ? "notFound" : "complete online registry", error.ToString()); }
    }
}
