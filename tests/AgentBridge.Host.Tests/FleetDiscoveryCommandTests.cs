using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using Xunit;

public sealed class FleetDiscoveryCommandTests
{
    const string Node = "agent_bridge_1234567890abcdef";
    const string Device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    static object Machine(bool complete) => new { machine = Device, state = "online", complete, trust = "not-discovery" };
    static object Candidate(string role, string state = "idle") =>
        new { node = Node, state, displayRole = role, name = "Builder", trust = "own-account", sessionId = "not-a-target" };
    static object Response(object[] candidates, bool complete = false) =>
        new { result = "candidates", fleetScope = "account", candidates, machines = new[] { Machine(complete) } };

    [Theory]
    [InlineData("builder", null)]
    [InlineData("reviewer", "waiting")]
    [InlineData("lead", "working")]
    [InlineData("helper", "ending")]
    [InlineData("builder", "agents")]
    [InlineData("helper", "shell")]
    [InlineData("builder", "errored")]
    [InlineData("lead", "parked")]
    public async Task Discovery_uses_the_host_operation_and_emits_only_descriptive_candidates(string role, string? state)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var calls = new List<string>();
        var args = new List<string> { "fleet", "list", "--display-role", role, "--json" };
        if (state is not null) { args.AddRange(["--state", state]); }
        Assert.Equal(0, await FleetListCommands.ExecuteAsync(args, output, error, "fixture-token", (op, data) =>
        {
            calls.Add(op);
            if (op != "fleet.find") { return Task.FromResult(Json(new { })); }
            var request = Json(data!);
            Assert.Equal(role, request.GetProperty("displayRole").GetString());
            Assert.Equal("content", request.GetProperty("include").GetString());
            Assert.Equal(state is not null, request.TryGetProperty("state", out var requestedState));
            if (state is not null) { Assert.Equal(state, requestedState.GetString()); }
            Assert.False(request.TryGetProperty("sessionId", out _));
            Assert.False(request.TryGetProperty("machine", out _));
            return Task.FromResult(Json(Response([Candidate(role, state ?? "idle")])));
        }));
        Assert.Equal(new[] { "hello", "agent.hello", "fleet.find" }, calls);
        Assert.Empty(error.ToString());
        var reply = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        Assert.Equal("candidates", reply.GetProperty("result").GetString());
        Assert.Equal("account", reply.GetProperty("fleetScope").GetString());
        Assert.False(reply.TryGetProperty("session", out _));
        Assert.False(reply.TryGetProperty("matches", out _));
        var candidate = Assert.Single(reply.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { "displayRole", "name", "node", "state" }, candidate.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(Node, candidate.GetProperty("node").GetString());
        Assert.Equal(new[] { "complete", "machine", "state" }, reply.GetProperty("machines")[0].EnumerateObject().Select(p => p.Name).Order());
        Assert.False(reply.GetProperty("machines")[0].GetProperty("complete").GetBoolean());
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Empty_discovery_is_not_notFound_and_plain_output_retains_completeness(bool empty)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(0, await FleetListCommands.ExecuteAsync(["fleet", "list", "--display-role", "builder"], output, error,
            "fixture-token", (op, _) => Task.FromResult(Json(op == "fleet.find"
                ? Response(empty ? [] : [Candidate("builder")]) : new { }))));
        Assert.Empty(error.ToString());
        Assert.Contains("candidates", output.ToString());
        Assert.Contains("complete=false", output.ToString());
        Assert.Equal(!empty, output.ToString().Contains(Node, StringComparison.Ordinal));
        Assert.DoesNotContain("own-account", output.ToString());
        Assert.DoesNotContain("notFound", output.ToString());
    }

    [Theory, InlineData(0, "idle"), InlineData(2, "idle")]
    [InlineData(2, "agents"), InlineData(2, "shell"), InlineData(2, "errored"), InlineData(2, "parked")]
    public async Task Discovery_keeps_empty_or_multiple_candidates_and_omits_withheld_names(int count, string state)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var candidates = Enumerable.Range(0, count).Select(_ => (object)new { node = Node, state, displayRole = "builder" }).ToArray();
        Assert.Equal(0, await FleetListCommands.ExecuteAsync(["fleet", "list", "--display-role", "builder", "--json"],
            output, error, "fixture-token", (op, _) => Task.FromResult(Json(op == "fleet.find" ? Response(candidates) : new { }))));
        var reply = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        Assert.Equal("candidates", reply.GetProperty("result").GetString());
        Assert.Equal(count, reply.GetProperty("candidates").GetArrayLength());
        Assert.All(reply.GetProperty("candidates").EnumerateArray(), c => Assert.False(c.TryGetProperty("name", out _)));
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("--display-role", "Builder")]
    [InlineData("--display-role", " builder")]
    [InlineData("--display-role", "quality")]
    [InlineData("--display-role")]
    [InlineData("--state", "idle")]
    [InlineData("--display-role", "builder", "--state", "Idle")]
    [InlineData("--display-role", "builder", "--state", "dead")]
    [InlineData("--display-role", "builder", "--state")]
    [InlineData("--display-role", "builder", "--display-role", "builder")]
    [InlineData("--display-role", "builder", "--state", "idle", "--state", "idle")]
    [InlineData("--display-role", "builder", "--machine", Device)]
    [InlineData("--display-role", "builder", "--session-id", Node)]
    [InlineData("--display-role", "builder", "--name", "Builder")]
    public async Task Invalid_discovery_or_routing_flags_never_contact_the_host(params string[] options)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(2, await FleetListCommands.RunAsync(["fleet", "list", .. options], Path.GetTempPath(), output, error,
            _ => throw new Exception("must not connect")));
        Assert.Empty(output.ToString());
        Assert.Contains("usage:", error.ToString());
    }

    [Theory]
    [InlineData("""{"result":"found","fleetScope":"account","candidates":[],"machines":[]}""")]
    [InlineData("""{"result":"candidates","candidates":[],"machines":[]}""")]
    [InlineData("""{"result":"candidates","fleetScope":"account","candidates":[{"node":"agent_bridge_1234567890abcdef","state":"idle","displayRole":"reviewer"}],"machines":[]}""")]
    [InlineData("""{"result":"candidates","fleetScope":"account","candidates":[{"node":"agent_bridge_1234567890abcdef","state":"working","displayRole":"builder"}],"machines":[]}""")]
    [InlineData("""{"result":"candidates","fleetScope":"account","candidates":[{"node":"bad","state":"idle","displayRole":"builder"}],"machines":[]}""")]
    [InlineData("""{"result":"candidates","fleetScope":"account","candidates":[],"machines":[{"machine":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","state":"online"}]}""")]
    [InlineData("""{"result":"candidates","fleetScope":"account","candidates":[],"machines":[{"machine":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","state":"online","complete":false,"complete":true}]}""")]
    public async Task Malformed_or_routing_responses_never_emit_success(string response)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(6, await FleetListCommands.ExecuteAsync(["fleet", "list", "--display-role", "builder", "--state", "idle", "--json"],
            output, error, "fixture-token", (op, _) => Task.FromResult(op == "fleet.find"
                ? JsonSerializer.Deserialize<JsonElement>(response) : Json(new { }))));
        Assert.Equal("error", JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("result").GetString());
        Assert.NotEmpty(error.ToString());
        Assert.DoesNotContain(Node, output.ToString());
    }

    [Theory, InlineData(null), InlineData("fixture-token")]
    public async Task Discovery_preserves_credential_and_host_refusals_without_fallback(string? token)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var finds = 0;
        Assert.Equal(5, await FleetListCommands.ExecuteAsync(["fleet", "list", "--display-role", "builder", "--json"],
            output, error, token, (op, _) =>
            {
                if (op == "fleet.find") { finds++; throw new HostErrorException("refused: off: killed"); }
                return Task.FromResult(Json(new { }));
            }));
        Assert.Equal(token is null ? 0 : 1, finds);
        Assert.Equal("refused", JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("result").GetString());
        Assert.Contains(token is null ? "credential" : "killed", error.ToString());
    }
}
