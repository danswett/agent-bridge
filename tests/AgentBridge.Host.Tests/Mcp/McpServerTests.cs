using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Lite;
using AgentBridge.Host.Mcp;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

// C3 PR7b: the MCP stdio server (docs/design/beta-messaging.md section 5): JSON-RPC lines in and out, the tools of PR7a behind
// capability and principal gates, argument validation as mcp/src/server.mjs does it, and nothing sent to the host but its agent ops.
public sealed class McpServerTests
{
    sealed class Conn(string? principal, params string[] caps) : IMcpConnection
    {
        public readonly List<string> Ops = [];
        public readonly List<JsonNode?> Data = [];
        public JsonArray? LocalSessions;
        public Func<string, JsonNode?, Task<JsonElement>>? Handle;
        public bool Open = true;
        public Func<string, JsonNode?> Answer = op => op == "session.get" ? new JsonObject { ["status"] = "idle", ["activity"] = new JsonObject { ["response"] = "r" } } : new JsonObject { ["sessions"] = new JsonArray(), ["outcome"] = "delivered", ["session"] = "s9" };
        public string? Principal => principal;
        public bool IsOpen => Open;
        public bool Has(string capability) => caps.Contains(capability);
        public Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Ops.Add(op);
            var node = JsonSerializer.SerializeToNode(data);
            Data.Add(node);
            if (Handle is not null) { return Handle(op, node); }
            if (op == "sessions.list" && LocalSessions is not null) { return Task.FromResult(JsonSerializer.SerializeToElement(new { sessions = LocalSessions })); }
            return Task.FromResult(JsonSerializer.SerializeToElement(Answer(op)));
        }
    }

    static async Task<List<JsonNode>> RunAsync(Func<Task<IMcpConnection?>> ensure, params string[] lines)
    {
        var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        var output = new MemoryStream();
        await new McpServer(ensure).RunAsync(input, output);
        return Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
    }

    static string Call(int id, string name, string args = "{}") =>
        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":" + args + "}}";
    const string List = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
    static Func<Task<IMcpConnection?>> With(Conn? c) => () => Task.FromResult<IMcpConnection?>(c);
    static string[] Names(JsonNode reply) => reply["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!).ToArray();

    [Fact]
    public async Task Initialize_names_the_server_and_its_tools_capability_and_tells_agents_to_use_it_and_not_work_around_a_refusal()
    {
        var replies = await RunAsync(With(null), """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"x","version":"1"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        var result = replies.Single()["result"]!;
        Assert.Equal("2025-03-26", (string?)result["protocolVersion"]);
        Assert.NotNull(result["capabilities"]!["tools"]);
        Assert.Equal("slipgates", (string?)result["serverInfo"]!["name"]);
        Assert.Contains("refused", (string?)result["instructions"]);
    }

    [Fact]
    public async Task With_no_host_it_lists_no_tools_so_agents_fall_back_and_a_call_says_the_product_is_not_running()
    {
        var replies = await RunAsync(With(null), List, Call(2, "list_agent_sessions"));
        Assert.Empty(Names(replies[0]));
        Assert.True((bool?)replies[1]["result"]!["isError"]);
    }

    [Fact]
    public async Task Tools_are_listed_by_the_capabilities_the_host_names_and_the_acting_ones_need_an_accepted_principal()
    {
        var unattributed = await RunAsync(With(new Conn(null, "sessions.read", "sessions.reply", "sessions.launch", "usage")), List);
        Assert.Equal(["list_agent_sessions", "read_agent_session"], Names(unattributed[0]));
        var agent = await RunAsync(With(new Conn("agent:m/s", "sessions.read", "sessions.reply", "sessions.launch", "usage")), List);
        Assert.Equal(["list_agent_sessions", "read_agent_session", "reply_to_agent_session", "launch_agent_session", "read_launch_result", "get_launch_options", "read_agent_usage", "end_agent_session"], Names(agent[0]));
        var readOnly = await RunAsync(With(new Conn("agent:m/s", "sessions.read")), List);
        Assert.Equal(["list_agent_sessions", "read_agent_session"], Names(readOnly[0]));
    }

    [Fact]
    public async Task A_call_returns_the_result_as_text_and_structured_content_and_a_launch_is_readable_afterwards()
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.launch");
        var replies = await RunAsync(With(conn), Call(1, "list_agent_sessions"), Call(2, "launch_agent_session", """{"prompt":"go","request":"k1"}"""), Call(3, "read_launch_result", """{"request":"k1"}"""));
        Assert.True(replies[0]["result"]?["structuredContent"]?["sessions"] is not null, replies[0].ToJsonString());
        Assert.Contains("sessions", (string?)replies[0]["result"]!["content"]![0]!["text"]);
        Assert.Equal("s9", (string?)replies[2]["result"]!["structuredContent"]!["session"]);
    }

    [Theory]
    [InlineData("list_agent_sessions", """{"include":"all"}""")]
    [InlineData("read_agent_session", "{}")]
    [InlineData("read_agent_session", """{"session_id":"s","wait_seconds":"soon"}""")]
    [InlineData("reply_to_agent_session", """{"session_id":"s","text":""}""")]
    [InlineData("launch_agent_session", """{"role":"  "}""")]
    [InlineData("launch_agent_session", """{"request":"has space"}""")]
    [InlineData("read_launch_result", "{}")]
    [InlineData("read_agent_usage", """{"x":1}""")]
    [InlineData("end_agent_session", "{}")]
    [InlineData("end_agent_session", """{"session_id":"0123456789abcdef"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111","request":"not-a-uuid"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111 "}""")]
    [InlineData("end_agent_session", """{"session_id":"0x111111-1111-4111-8111-111111111111"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-+111-4111-8111-111111111111"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111","request":" 11111111-1111-4111-8111-111111111111"}""")]
    [InlineData("launch_agent_session", """{"request":"k1\n"}""")]
    [InlineData("launch_agent_session", """{"role":"\ufeff"}""")]
    [InlineData("list_agent_sessions", "null")]
    public async Task Bad_arguments_are_refused_before_anything_is_sent_to_the_host(string tool, string args)
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.reply", "sessions.launch", "usage");
        var replies = await RunAsync(With(conn), Call(1, tool, args));
        Assert.True((bool?)replies[0]["result"]!["isError"]);
        Assert.Empty(conn.Ops);
    }

    [Fact]
    public async Task A_value_over_its_size_cap_is_refused_for_its_size_before_anything_is_sent()
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.reply", "sessions.launch");
        var big = new string('x', 16 * 1024 + 1);
        var replies = await RunAsync(With(conn), Call(1, "reply_to_agent_session", $$"""{"session_id":"s","text":"{{big}}"}"""),
            Call(2, "launch_agent_session", $$"""{"prompt":"{{big}}"}"""), Call(3, "read_agent_session", $$"""{"session_id":"{{new string('s', 513)}}"}"""));
        Assert.All(replies, r => Assert.Contains("is too large", (string?)r["result"]!["content"]![0]!["text"]));
        Assert.Empty(conn.Ops);
    }

    [Fact]
    public async Task An_unknown_or_unlisted_tool_is_an_error_not_a_call()
    {
        var conn = new Conn(null, "sessions.read", "sessions.reply");
        var replies = await RunAsync(With(conn), Call(2, "reply_to_agent_session", """{"session_id":"s","text":"hi"}"""), Call(3, "end_the_world"), Call(4, "read_agent_usage"));
        Assert.All(replies, r => Assert.True((bool?)r["result"]!["isError"]));
        Assert.Empty(conn.Ops);
    }

    [Fact]
    public async Task A_host_that_fails_a_call_gives_an_error_result_with_its_words_and_the_server_goes_on()
    {
        var conn = new Conn("agent:m/s", "sessions.read") { Answer = op => throw new McpToolException("the host said no", McpFailure.Refused) };
        var replies = await RunAsync(With(conn), Call(1, "list_agent_sessions"), """{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        Assert.Equal("the host said no", (string?)replies[0]["result"]!["content"]![0]!["text"]);
        Assert.NotNull(replies[1]["result"]);
    }

    [Fact]
    public async Task An_unknown_method_or_broken_line_gets_a_json_rpc_error()
    {
        var replies = await RunAsync(With(null), """{"jsonrpc":"2.0","id":3,"method":"nope"}""", "{not json");
        Assert.Equal(-32601, (int?)replies[0]["error"]!["code"]);
        Assert.Equal(-32700, (int?)replies[1]["error"]!["code"]);
        Assert.Null(replies[1]["id"]);
    }

    [Fact]
    public async Task The_stdio_server_waits_for_a_host_proves_the_sessions_token_and_connects_again_after_the_host_goes()
    {
        var root = Directory.CreateTempSubdirectory("mcp-stdio-").FullName;
        var endpoint = LocalEndpoint.For(Directory.CreateDirectory(Path.Combine(root, "default")).FullName);
        var tokens = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        LocalServer Serve() => LocalServer.Start(endpoint, (_, op, data) =>
        {
            if (op == "agent.hello") { tokens.Enqueue(data.GetProperty("token").GetString()); return Task.FromResult<object?>(new { principal = "agent:m/s" }); }
            return Task.FromResult<object?>(new { protocol = 1, machine = new { id = "00000000000000000000000000000001", name = "test", os = "windows", hostVersion = "0" }, capabilities = new[] { "sessions.reply" } });
        });
        var (input, output) = (new Pipe(), new Pipe());
        var running = McpServer.RunStdioAsync(k => k == "AGENT_BRIDGE_ROOT" ? root : k == "AGENT_BRIDGE_TOKEN" ? "tok" : null, input.Reader.AsStream(), output.Writer.AsStream());
        var send = new StreamWriter(input.Writer.AsStream()) { AutoFlush = true };
        var receive = new StreamReader(output.Reader.AsStream());
        async Task<string[]> Listed()
        {
            await send.WriteLineAsync(List);
            return Names(JsonNode.Parse((await receive.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!)!);
        }
        Assert.Empty(await Listed());
        await using (Serve()) { Assert.Equal(["reply_to_agent_session"], await Listed()); }
        await using (Serve())
        {
            for (var i = 0; i < 100 && tokens.Count < 2; i++) { await Task.Delay(50); await Listed(); }
            Assert.Equal(["tok", "tok"], tokens);
        }
        send.Close();
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        Directory.Delete(root, true);
    }

    // Whatever it is asked, the server asks the host only for the ops of an agent's tools; the host classifies the caller by ancestry
    // and refuses the app-only ones to it (tests/AgentBridge.Host.Tests LocalApi), so this is the server's half of that.
    [Fact]
    public async Task Whatever_it_is_asked_the_server_sends_the_host_only_the_agent_ops_of_its_tools()
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.reply", "sessions.launch", "usage");
        await RunAsync(With(conn), Call(1, "list_agent_sessions"), Call(2, "read_agent_session", """{"session_id":"s"}"""), Call(3, "reply_to_agent_session", """{"session_id":"s","text":"x"}"""),
            Call(4, "launch_agent_session", "{}"), Call(5, "get_launch_options"), Call(6, "read_agent_usage"), Call(7, "host.stop"), Call(8, "session.stop"), Call(9, "read_agent_session", """{"session_id":"host.stop"}"""), Call(10, "end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111"}"""));
        string[] allowed = ["sessions.list", "session.get", "session.reply", "session.launch", "launch.options", "usage.get", "fleet.end"];
        Assert.All(conn.Ops, op => Assert.Contains(op, allowed));
    }

    const string Remote = "agent_bridge_0123456789abcdef";
    const string Device = "33333333333333333333333333333333";

    [Theory]
    [InlineData("uuid")]
    [InlineData("node")]
    [InlineData("short")]
    public async Task Every_local_id_form_keeps_the_person_only_reply_path(string form)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var pipe = new AgentPipe();
        await using var host = await McpHost.OpenAsync(pipe.Server.Endpoint, pipe.Token);
        var node = HaContract.NodeId(pipe.Local);
        var id = form == "uuid" ? pipe.Local : form == "node" ? node : node[13..];
        var result = await McpTools.ReplyAsync(host, id, "hello");
        Assert.Equal("refused", (string?)result["outcome"]);
        Assert.Contains("for the person", (string?)result["reason"]);
        Assert.Equal("session.reply", pipe.Ops[^1]);
        Assert.DoesNotContain("fleet.find", pipe.Ops);
        Assert.Equal(0, pipe.Sender.Calls);
        Assert.Empty(pipe.Audits());
    }

    [Fact]
    public async Task Real_agent_hello_exposes_remote_reply_but_never_person_only_local_reply()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var pipe = new AgentPipe();
        await using var host = await McpHost.OpenAsync(pipe.Server.Endpoint, pipe.Token);
        Assert.False(host.Has("sessions.reply"));
        var replies = await RunAsync(() => Task.FromResult<IMcpConnection?>(host), List,
            Call(2, "reply_to_agent_session", $$"""{"session_id":"{{Remote}}","text":"hello"}"""),
            Call(3, "reply_to_agent_session", $$"""{"session_id":"{{pipe.Local}}","text":"hello"}"""));
        Assert.Contains("reply_to_agent_session", Names(replies[0]));
        Assert.Equal("delivered", (string?)replies[1]["result"]!["structuredContent"]!["outcome"]);
        Assert.Equal("refused", (string?)replies[2]["result"]!["structuredContent"]!["outcome"]);
        Assert.Contains("for the person", (string?)replies[2]["result"]!["structuredContent"]!["reason"]);
        Assert.Equal(["hello", "agent.hello", "session.get", "sessions.list", "fleet.find", "agent.send", "session.get", "session.reply"], pipe.Ops);
        Assert.Equal(1, pipe.Sender.Calls);
        await using var unattributed = await McpHost.OpenAsync(pipe.Server.Endpoint, null);
        Assert.DoesNotContain("reply_to_agent_session", Names((await RunAsync(() => Task.FromResult<IMcpConnection?>(unattributed), List))[0]));
    }

    [Theory]
    [InlineData("sender", "unconfirmed", 1)]
    [InlineData("senderRefusal", "unconfirmed", 1)]
    [InlineData("badText", "refused", 0)]
    public async Task Real_mcp_pipe_distinguishes_post_dispatch_faults_from_pre_send_refusals(string failure, string expected, int sends)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var pipe = new AgentPipe();
        pipe.Sender.Failure = failure == "sender" ? new IOException("private sender detail")
            : failure == "senderRefusal" ? new InvalidOperationException("refused: private sender detail") : null;
        await using var host = await McpHost.OpenAsync(pipe.Server.Endpoint, pipe.Token);
        var result = await McpTools.ReplyAsync(host, Remote, failure == "badText" ? " " : "hello");
        Assert.Equal(expected, (string?)result["outcome"]);
        Assert.Equal(sends, pipe.Sender.Calls);
        Assert.Equal(["hello", "agent.hello", "session.get", "sessions.list", "fleet.find", "agent.send"], pipe.Ops);
        if (sends == 0) { Assert.Empty(pipe.Audits()); }
        else
        {
            var audits = pipe.Audits();
            Assert.Equal(["attempted", "unconfirmed"], audits.Select(e => e.GetProperty("outcome").GetString()));
            Assert.All(audits, e => Assert.Equal(host.Principal, e.GetProperty("principal").GetString()));
            Assert.DoesNotContain("private sender detail", result.ToJsonString());
        }
    }

    sealed class AgentPipe : IAsyncDisposable
    {
        readonly string root = Directory.CreateTempSubdirectory("mcp-agent-").FullName;
        public LocalServer Server { get; }
        public string Token { get; }
        public string Local { get; }
        public AuditSender Sender { get; } = new();
        public List<string> Ops { get; } = [];

        public AgentPipe()
        {
            var credentials = new AgentCredentials(root, "fixture-machine");
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            Token = credentials.Mint("caller", "launch", Environment.ProcessId, process.StartTime.ToUniversalTime(), AgentProtocol.ScopeRead);
            var source = new FleetPublisherTests.Source();
            source.Sessions[0] = source.Sessions[0] with { Id = "11111111-1111-4111-8111-111111111111" };
            Local = source.Sessions[0].Id;
            var handler = LocalApi.Handler(new SessionService(source, new(Device, "fixture", "windows", "0")),
                null!, new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")), credentials: credentials, lite: Sender, audit: new AgentAuditLog(root));
            Server = LocalServer.Start(LocalEndpoint.For(root), (channel, op, data) =>
            {
                Ops.Add(op);
                var found = Found();
                if (op == "fleet.find" && data.GetProperty("sessionId").GetString() is { } id
                    && (id == HaContract.NodeId(Local) || id == HaContract.NodeId(Local)[13..]))
                { found["session"]!["node"] = HaContract.NodeId(Local); found["session"]!["sessionId"] = Local; }
                return op == "fleet.find" ? Task.FromResult<object?>(found) : handler(channel, op, data);
            });
        }

        public JsonElement[] Audits() => Directory.Exists(Path.Combine(root, AgentAuditLog.FolderName))
            ? Directory.GetFiles(Path.Combine(root, AgentAuditLog.FolderName), "*.jsonl").SelectMany(File.ReadAllLines)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).Where(e => e.TryGetProperty("action", out _)).ToArray() : [];

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    static JsonObject Found() => new()
    {
        ["result"] = "found", ["fleetScope"] = "own-account",
        ["session"] = new JsonObject { ["node"] = Remote, ["machine"] = Device, ["state"] = "idle", ["online"] = true, ["trust"] = "own-account" },
    };
    static Conn RemoteHost() => new("agent:m/s", "sessions.reply")
    {
        LocalSessions = [],
        Answer = op => op switch
        {
            "session.get" => new JsonObject { ["missing"] = true },
            "fleet.find" => Found(),
            _ => new JsonObject { ["outcome"] = "delivered", ["request"] = "relay-request" },
        },
    };

    [Theory]
    [InlineData("delivered", "delivered")]
    [InlineData("refused", "refused")]
    [InlineData("undeliverable", "undeliverable")]
    [InlineData("unconfirmed", "unconfirmed")]
    [InlineData("off", "off")]
    [InlineData("pending", "unconfirmed")]
    [InlineData("queued", "unconfirmed")]
    [InlineData("unexpected", "unconfirmed")]
    public async Task A_nonlocal_reply_resolves_the_exact_id_and_sends_once_on_the_same_agent_connection(string outcome, string expected)
    {
        var conn = RemoteHost();
        conn.Answer = op => op == "session.get" ? new JsonObject { ["missing"] = true } : op == "fleet.find" ? Found()
            : new JsonObject { ["outcome"] = outcome, ["request"] = "relay-request", ["code"] = "receiver-code" };
        var replies = await RunAsync(With(conn), Call(1, "reply_to_agent_session", $$"""{"session_id":"{{Remote}}","text":"hello","principal":"person"}"""));
        var result = replies.Single()["result"]!["structuredContent"]!;
        Assert.Equal(expected, (string?)result["outcome"]);
        Assert.Equal("relay-request", (string?)result["request"]);
        Assert.Equal("receiver-code", (string?)result["code"]);
        Assert.Null(result["since"]);
        Assert.Equal(["session.get", "sessions.list", "fleet.find", "agent.send"], conn.Ops);
        Assert.Equal(Remote, (string?)conn.Data[2]!["sessionId"]);
        Assert.Equal(Device, (string?)conn.Data[3]!["machine"]);
        Assert.Equal(Remote, (string?)conn.Data[3]!["session"]);
        Assert.Equal("hello", (string?)conn.Data[3]!["text"]);
        Assert.Null(conn.Data[3]!["principal"]);
    }

    [Fact]
    public async Task A_local_reply_keeps_its_turn_marker_and_does_not_consult_the_fleet()
    {
        var conn = new Conn("agent:m/s", "sessions.reply");
        var replies = await RunAsync(With(conn), Call(1, "reply_to_agent_session", """{"session_id":"s","text":"hello"}"""));
        var result = replies.Single()["result"]!["structuredContent"]!;
        Assert.Equal("delivered", (string?)result["outcome"]);
        Assert.NotNull(result["since"]);
        Assert.Equal(["session.get", "session.reply"], conn.Ops);
    }

    [Theory]
    [InlineData("0123456789abcdef")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    public async Task Remote_short_and_full_session_ids_send_only_to_the_matching_registry_node(string id)
    {
        var conn = RemoteHost();
        var found = Found();
        found["session"]!["sessionId"] = "01234567-89ab-cdef-0123-456789abcdef";
        conn.Answer = op => op == "session.get" ? new JsonObject { ["missing"] = true } : op == "fleet.find" ? found
            : new JsonObject { ["outcome"] = "delivered" };
        var replies = await RunAsync(With(conn), Call(1, "reply_to_agent_session", $$"""{"session_id":"{{id}}","text":"hi"}"""));
        Assert.Equal("delivered", (string?)replies.Single()["result"]!["structuredContent"]!["outcome"]);
        Assert.Equal(id, (string?)conn.Data[conn.Ops.IndexOf("fleet.find")]!["sessionId"]);
        Assert.Equal(Remote, (string?)conn.Data[^1]!["session"]);
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("incomplete")]
    [InlineData("unverified")]
    [InlineData("wrong-node")]
    [InlineData("wrong-trust")]
    [InlineData("offline")]
    [InlineData("bad-machine")]
    public async Task A_remote_lookup_must_be_one_live_matching_own_account_target_or_nothing_is_sent(string failure)
    {
        var conn = RemoteHost();
        var found = Found();
        if (failure == "wrong-node") { found["session"]!["node"] = "agent_bridge_ffffffffffffffff"; }
        else if (failure == "wrong-trust") { found["session"]!["trust"] = "unverified"; }
        else if (failure == "offline") { found["session"]!["online"] = false; }
        else if (failure == "bad-machine") { found["session"]!["machine"] = "display-name"; }
        else { found["result"] = failure; }
        conn.Answer = op => op == "session.get" ? new JsonObject { ["missing"] = true } : found;
        var replies = await RunAsync(With(conn), Call(1, "reply_to_agent_session", $$"""{"session_id":"{{Remote}}","text":"hi"}"""));
        Assert.Equal("refused", (string?)replies.Single()["result"]!["structuredContent"]!["outcome"]);
        Assert.Equal(["session.get", "sessions.list", "fleet.find"], conn.Ops);
    }

    [Theory]
    [InlineData("fleet.find", McpFailure.Refused, "refused")]
    [InlineData("fleet.find", McpFailure.Unavailable, "undeliverable")]
    [InlineData("agent.send", McpFailure.Refused, "refused")]
    [InlineData("agent.send", McpFailure.Unavailable, "unconfirmed")]
    [InlineData("agent.send", McpFailure.Error, "unconfirmed")]
    public async Task Remote_failures_keep_the_reason_and_never_retry_or_fall_back(string failingOp, McpFailure failure, string expected)
    {
        var conn = RemoteHost();
        var answer = conn.Answer;
        conn.Answer = op => op == failingOp ? throw new McpToolException("host reason", failure) : answer(op);
        var replies = await RunAsync(With(conn), Call(1, "reply_to_agent_session", $$"""{"session_id":"{{Remote}}","text":"hi"}"""));
        var result = replies.Single()["result"]!["structuredContent"]!;
        Assert.Equal(expected, (string?)result["outcome"]);
        Assert.Equal("host reason", (string?)result["reason"]);
        Assert.Equal(failingOp == "agent.send" ? 4 : 3, conn.Ops.Count);
    }

    [Fact]
    public async Task A_terminal_audit_failure_never_claims_that_the_remote_send_was_refused_before_delivery()
    {
        var conn = RemoteHost();
        var answer = conn.Answer;
        conn.Answer = op => op == "agent.send" ? throw new McpToolException(
            "refused: auditUnwritable: the terminal agent audit outcome could not be written; the message may have been sent", McpFailure.Refused) : answer(op);
        var replies = await RunAsync(With(conn), Call(1, "reply_to_agent_session", $$"""{"session_id":"{{Remote}}","text":"hi"}"""));
        Assert.Equal("unconfirmed", (string?)replies.Single()["result"]!["structuredContent"]!["outcome"]);
        Assert.Equal(["session.get", "sessions.list", "fleet.find", "agent.send"], conn.Ops);
    }

    [Fact]
    public async Task The_remote_send_is_audited_by_the_existing_handler_with_the_connections_credential_not_the_body()
    {
        var root = Directory.CreateTempSubdirectory("mcp-send-").FullName;
        try
        {
            var store = new AgentCredentials(root, "test-machine");
            var audit = new AgentAuditLog(root);
            var channel = new AuditChannel();
            var started = DateTimeOffset.UtcNow;
            var token = store.Mint("caller", "launch", 100, started, AgentProtocol.ScopeRead);
            var credential = store.Check(token, new ProcessAncestry([new PeerProcess(100, started, "agent.exe")], true)).Accepted!;
            var principal = store.Accept(channel, credential).Principal;
            var sender = new AuditSender();
            var conn = RemoteHost();
            var answer = conn.Answer;
            conn.Handle = async (op, data) => op == "agent.send"
                ? JsonSerializer.SerializeToElement(await LiteAgentSend.HandleAsync(store, sender, channel, JsonSerializer.SerializeToElement(data), windows: true, appendAttempt: audit.Append), ProtocolJson.Options)
                : op == "sessions.list" ? JsonSerializer.SerializeToElement(new { sessions = Array.Empty<object>() })
                : JsonSerializer.SerializeToElement(answer(op));
            var replies = await RunAsync(With(conn), Call(1, "reply_to_agent_session", $$"""{"session_id":"{{Remote}}","text":"private message","principal":"person"}"""));
            Assert.Equal("delivered", (string?)replies.Single()["result"]!["structuredContent"]!["outcome"]);
            Assert.Same(credential, sender.Caller);
            var lines = Directory.GetFiles(Path.Combine(root, AgentAuditLog.FolderName), "*.jsonl").SelectMany(File.ReadAllLines)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).Where(line => line.TryGetProperty("action", out _)).ToArray();
            Assert.Equal(["attempted", "delivered"], lines.Select(line => line.GetProperty("outcome").GetString()));
            Assert.All(lines, line =>
            {
                Assert.Equal(principal, line.GetProperty("principal").GetString());
                Assert.Equal("agent.send", line.GetProperty("action").GetString());
                Assert.DoesNotContain("private message", line.GetRawText());
            });
        }
        finally { Directory.Delete(root, true); }
    }

    sealed class AuditSender : ILiteSender
    {
        public AgentCredential? Caller;
        public Exception? Failure;
        public int Calls;
        public Task<LiteOutcome> SendAsync(AgentCredential caller, LiteSendInput input, CancellationToken ct)
        {
            Caller = caller;
            Calls++;
            if (Failure is not null) { return Task.FromException<LiteOutcome>(Failure); }
            return Task.FromResult(new LiteOutcome(LiteKind.Delivered, null, "relay-request"));
        }
    }

    sealed class AuditChannel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
