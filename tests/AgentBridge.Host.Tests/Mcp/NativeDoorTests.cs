using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Mcp;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class NativeDoorTests
{
    const string Request = "11111111-1111-4111-8111-111111111111";
    const string Session = "22222222-2222-4222-8222-222222222222";
    sealed class Conn(string? principal = "agent:fixture/session") : IMcpConnection
    {
        public string? Principal => principal;
        public bool IsOpen => true;
        public bool Launch = true;
        public bool Has(string capability) => capability == "fleet.list" || Launch && capability == "sessions.launch";
        public readonly List<(string Op, JsonNode? Data)> Calls = [];
        public JsonObject Reply = new() { ["result"] = "incomplete", ["machines"] = new JsonArray("offline") };
        public McpToolException? Failure;
        public Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Assert.Null(timeout); // launch.watch must let LocalChannel derive its deadline, not force 15 seconds.
            Calls.Add((op, JsonSerializer.SerializeToNode(data)));
            if (Failure is not null) { throw Failure; }
            return Task.FromResult(JsonSerializer.SerializeToElement(Reply));
        }
    }
    static async Task<JsonNode> Call(Conn conn, string tool, string args)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + args + "}}\n"));
        using var output = new MemoryStream();
        await new McpServer(() => Task.FromResult<IMcpConnection?>(conn)).RunAsync(input, output);
        return JsonNode.Parse(Encoding.UTF8.GetString(output.ToArray()))!["result"]!;
    }
    [Theory]
    [InlineData("list_fleet_sessions", "fleet.list", "{}")]
    [InlineData("list_fleet_sessions", "fleet.list", """{"include":"content","fresh":true,"page":{"cursor":"next"}}""")]
    [InlineData("list_fleet_sessions", "fleet.list", """{"launchOptions":"0123456789abcdef0123456789abcdef","fresh":true}""")]
    [InlineData("find_fleet_session", "fleet.find", """{"sessionId":"agent_bridge_0123456789abcdef","machine":"0123456789abcdef0123456789abcdef","fresh":true}""")]
    [InlineData("find_fleet_session", "fleet.find", """{"displayRole":"builder","state":"idle","include":"content"}""")]
    [InlineData("wait_for_launch", "launch.watch", """{"request":"11111111-1111-4111-8111-111111111111","deadline":"2027-01-01T00:00:00Z"}""")]
    public async Task Each_read_door_carries_the_pipe_arguments_and_reply_without_reinterpreting_evidence(string tool, string op, string args)
    {
        var conn = new Conn();
        var result = await Call(conn, tool, args);
        Assert.Null(result["isError"]);
        Assert.True(JsonNode.DeepEquals(conn.Reply, result["structuredContent"]));
        Assert.Equal(op, Assert.Single(conn.Calls).Op);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(args), conn.Calls[0].Data));
    }
    [Theory]
    [InlineData("resumed", null)]
    [InlineData("refused", "policy")]
    [InlineData("refused", "busy")]
    [InlineData("unconfirmed", "audit-unavailable")]
    public async Task Resume_keeps_the_request_outcome_reason_and_session_exactly_once(string outcome, string? reason)
    {
        var conn = new Conn { Reply = new() { ["request"] = Request, ["outcome"] = outcome, ["reason"] = reason, ["sessionId"] = Session } };
        var args = $$"""{"version":1,"request":"{{Request}}","session":"{{Session}}"}""";
        var result = await Call(conn, "resume_agent_session", args);
        Assert.True(JsonNode.DeepEquals(conn.Reply, result["structuredContent"]));
        Assert.Equal("fleet.resume", Assert.Single(conn.Calls).Op);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(args), conn.Calls[0].Data));
    }
    [Theory]
    [InlineData(null)]
    [InlineData("script:fixture/session")]
    [InlineData("agent:fixture/")]
    public async Task The_new_doors_require_an_accepted_agent_session(string? principal)
    {
        var conn = new Conn(principal);
        foreach (var tool in new[] { "list_fleet_sessions", "find_fleet_session", "resume_agent_session", "wait_for_launch" })
        { Assert.True((bool?)(await Call(conn, tool, "{}"))["isError"]); }
        Assert.Empty(conn.Calls);
    }
    [Fact]
    public async Task Resume_and_wait_require_launch_scope()
    {
        var conn = new Conn { Launch = false };
        Assert.True((bool?)(await Call(conn, "resume_agent_session", $$"""{"version":1,"request":"{{Request}}","session":"{{Session}}"}"""))["isError"]);
        Assert.True((bool?)(await Call(conn, "wait_for_launch", $$"""{"request":"{{Request}}","deadline":"2027-01-01T00:00:00Z"}"""))["isError"]);
        Assert.Empty(conn.Calls);
    }
    [Theory]
    [InlineData(false, "resumed", null, 0)]
    [InlineData(false, "refused", "running", 5)]
    [InlineData(false, "refused", "busy", 5)]
    [InlineData(false, "unconfirmed", "failed", 7)]
    [InlineData(true, "launched", null, 0)]
    [InlineData(true, "queued", null, 7)]
    [InlineData(true, "launching", null, 7)]
    [InlineData(true, "refused", "policy", 5)]
    [InlineData(true, "failed", "restarted", 5)]
    public async Task Cli_authenticates_then_calls_the_same_op_once_and_keeps_its_codes(bool watch, string outcome, string? reason, int exit)
    {
        var args = watch ? new[] { "launches", "watch", "--request", Request, "--deadline", "2027-01-01T00:00:00Z" }
            : new[] { "fleet", "resume", "--request", Request, "--session", Session };
        var reply = watch ? JsonNode.Parse($$"""{"request":"{{Request}}","state":"{{outcome}}","session":null,"code":{{JsonSerializer.Serialize(reason)}},"queuedAt":"2026-01-01T00:00:00Z","changedAt":"2026-01-01T00:00:00Z","keptUntil":null}""")!
            : JsonSerializer.SerializeToNode(new { request = Request, outcome, reason, sessionId = Session })!;
        var ops = new List<string>();
        using var output = new StringWriter(); using var error = new StringWriter();
        var code = await AgentDoorCommands.RunAsync(args, Path.GetTempPath(), output, error, "fixture-credential", (op, data) =>
        {
            ops.Add(op);
            var sent = JsonSerializer.SerializeToNode(data, ProtocolJson.Options)!;
            if (op == "agent.hello") { Assert.Equal("fixture-credential", (string?)sent["token"]); }
            if (op is "fleet.resume" or "launch.watch")
            {
                var expected = watch ? $$"""{"request":"{{Request}}","deadline":"2027-01-01T00:00:00Z"}"""
                    : $$"""{"version":1,"request":"{{Request}}","session":"{{Session}}"}""";
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), sent));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(reply));
        });
        Assert.Equal(exit, code);
        Assert.Equal(new[] { "hello", "agent.hello", watch ? "launch.watch" : "fleet.resume" }, ops);
        Assert.True(JsonNode.DeepEquals(reply, JsonNode.Parse(output.ToString())));
    }
    [Theory]
    [InlineData("resume_agent_session", """{"version":1,"request":"bad","session":"22222222-2222-4222-8222-222222222222"}""")]
    [InlineData("resume_agent_session", """{"version":1,"request":"11111111-1111-4111-8111-111111111111","session":"short"}""")]
    [InlineData("wait_for_launch", """{"request":"11111111-1111-4111-8111-111111111111","deadline":"soon"}""")]
    [InlineData("wait_for_launch", """{"request":"11111111-1111-4111-8111-111111111111","deadline":"2027-01-01T00:00:00Z","extra":true}""")]
    public async Task Malformed_action_arguments_are_refused_before_sending(string tool, string args)
    {
        var conn = new Conn();
        Assert.True((bool?)(await Call(conn, tool, args))["isError"]);
        Assert.Empty(conn.Calls);
    }
    [Fact]
    public async Task Cli_never_connects_with_bad_arguments_or_without_its_own_credential_and_never_retries_uncertainty()
    {
        string[] args = ["fleet", "resume", "--request", Request, "--session", Session];
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(2, await AgentDoorCommands.RunAsync([.. args, "--deadline", "bad"], "", output, error, "fixture", (_, _) => throw new Exception("called")));
        Assert.Equal(4, await AgentDoorCommands.RunAsync(args, "", output, error, null, (_, _) => throw new Exception("called")));
        var calls = 0;
        Assert.Equal(7, await AgentDoorCommands.RunAsync(args, "", output, error, "fixture", (_, _) =>
            ++calls < 3 ? Task.FromResult(JsonSerializer.SerializeToElement(new { })) : throw new TimeoutException()));
        Assert.Equal(3, calls);
        Assert.Contains("unconfirmed", output.ToString());
    }
    [Theory]
    [InlineData("list_fleet_sessions", "{}")]
    [InlineData("find_fleet_session", """{"sessionId":"agent_bridge_0123456789abcdef"}""")]
    [InlineData("resume_agent_session", """{"version":1,"request":"11111111-1111-4111-8111-111111111111","session":"22222222-2222-4222-8222-222222222222"}""")]
    [InlineData("wait_for_launch", """{"request":"11111111-1111-4111-8111-111111111111","deadline":"2027-01-01T00:00:00Z"}""")]
    public async Task A_host_refusal_is_surfaced_without_a_retry_or_fallback(string tool, string args)
    {
        var conn = new Conn { Failure = new McpToolException("refused: policy", McpFailure.Refused) };
        var result = await Call(conn, tool, args);
        Assert.True((bool?)result["isError"]);
        Assert.Contains("refused: policy", result.ToJsonString());
        Assert.Single(conn.Calls);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lost_or_invalid_resume_answer_is_unconfirmed_with_the_original_request_and_no_retry(bool lost)
    {
        var conn = new Conn { Reply = new() };
        if (lost) { conn.Failure = new McpToolException("connection closed", McpFailure.Unavailable); }
        var result = await Call(conn, "resume_agent_session", $$"""{"version":1,"request":"{{Request}}","session":"{{Session}}"}""");
        Assert.Null(result["isError"]);
        Assert.Equal(Request, (string?)result["structuredContent"]?["request"]);
        Assert.Equal("unconfirmed", (string?)result["structuredContent"]?["outcome"]);
        Assert.Equal("unavailable", (string?)result["structuredContent"]?["reason"]);
        Assert.Single(conn.Calls);
    }
}
