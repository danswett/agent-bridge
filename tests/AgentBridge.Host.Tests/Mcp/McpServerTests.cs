using AgentBridge.Blueprint.Briefs;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Mcp;
using AgentBridge.Local;
using AgentBridge.Protocol;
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
        public readonly List<TimeSpan?> Timeouts = [];
        public bool Open = true;
        public Func<string, JsonNode?> Answer = op => op == "session.get" ? new JsonObject { ["status"] = "idle", ["activity"] = new JsonObject { ["response"] = "r" } } : new JsonObject { ["sessions"] = new JsonArray(), ["outcome"] = "delivered", ["session"] = "s9" };
        public string? Principal => principal;
        public string? Reason;
        public string? UnattributedReason => Reason;
        public bool IsOpen => Open;
        public bool Has(string capability) => caps.Contains(capability);
        public Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Ops.Add(op);
            Data.Add(JsonSerializer.SerializeToNode(data, ProtocolJson.Options));
            Timeouts.Add(timeout);
            return Task.FromResult(JsonSerializer.SerializeToElement(Answer(op)));
        }
    }

    static async Task<List<JsonNode>> RunAsync(Func<Task<IMcpConnection?>> ensure, params string[] lines) => await RunInAsync(ensure, null, lines);
    static async Task<List<JsonNode>> RunInAsync(Func<Task<IMcpConnection?>> ensure, string? folder, params string[] lines)
    {
        var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        var output = new MemoryStream();
        await new McpServer(ensure, folder).RunAsync(input, output);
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
        Assert.True((bool?)result["capabilities"]!["tools"]!["listChanged"]);
        Assert.Equal("slipgates", (string?)result["serverInfo"]!["name"]);
        Assert.Contains("refused", (string?)result["instructions"]);
    }

    // #7427: a tokenless hello the host answered pending. The server lists the unattributed tools, asks again as told, and once the
    // host attributes the session tells the client its tools changed.
    sealed class Pending : IMcpConnection
    {
        public int Retries;
        public string? Principal { get; private set; }
        public bool IsOpen => true;
        public bool Has(string capability) => capability == "sessions.read";
        public TimeSpan? RetryAttributionAfter { get; private set; } = TimeSpan.FromMilliseconds(20);
        public Task<bool> RetryAttributionAsync(CancellationToken ct = default)
        {
            if (++Retries < 2) { return Task.FromResult(false); }
            (Principal, RetryAttributionAfter) = ("agent:m/s", null);
            return Task.FromResult(true);
        }
        public Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new JsonObject()));
    }

    [Fact]
    public async Task A_pending_attribution_is_asked_again_and_the_client_is_told_when_its_tools_change()
    {
        var conn = new Pending();
        var input = new Pipe();
        var output = new Pipe();
        var server = new McpServer(() => Task.FromResult<IMcpConnection?>(conn)).RunAsync(input.Reader.AsStream(), output.Writer.AsStream());
        using var reader = new StreamReader(output.Reader.AsStream());
        await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(List + "\n"));
        var lines = new[] { await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)), await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) }
            .Select(l => JsonNode.Parse(l!)!).ToArray();
        Assert.Equal(["list_agent_sessions", "read_agent_session", "read_attribution_status"], Names(lines.Single(l => l["id"] is not null)));
        var notice = lines.Single(l => l["id"] is null);
        Assert.Equal("notifications/tools/list_changed", (string?)notice["method"]);
        Assert.Equal(2, conn.Retries);
        await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(List.Replace("\"id\":1", "\"id\":2") + "\n"));
        var attributed = Names(JsonNode.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!)!);
        Assert.Contains("send_to_agent_session", attributed);
        Assert.Contains("read_attribution_status", attributed);
        await input.Writer.CompleteAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // #7429 (Eng ruling, comment 8080451703): always listed; one fixed code while unattributed, only attributed:true once attributed.
    [Theory]
    [InlineData("outside-session", null, "outside-session")]
    [InlineData(null, null, "unknown")]
    [InlineData("revoked", "agent:m/s", null)]
    public async Task Attribution_status_returns_only_a_fixed_code_or_that_the_session_is_attributed(string? reason, string? principal, string? expected)
    {
        var conn = new Conn(principal, "sessions.read") { Reason = reason };
        var shown = JsonNode.Parse((string)(await RunAsync(With(conn), Call(1, "read_attribution_status")))[0]["result"]!["content"]![0]!["text"]!)!.AsObject();
        Assert.Empty(conn.Ops);
        if (expected is null) { Assert.Equal(["attributed"], shown.Select(p => p.Key)); Assert.True((bool)shown["attributed"]!); return; }
        Assert.Equal(["attributed", "reason"], shown.Select(p => p.Key));
        Assert.Equal((false, expected), ((bool)shown["attributed"]!, (string?)shown["reason"]));
    }

    [Fact]
    public async Task With_no_host_it_lists_only_the_attribution_status_which_says_host_unavailable_and_other_calls_say_the_product_is_not_running()
    {
        var replies = await RunAsync(With(null), List, Call(2, "list_agent_sessions"), Call(3, "read_attribution_status"));
        Assert.Equal(["read_attribution_status"], Names(replies[0]));
        Assert.True((bool?)replies[1]["result"]!["isError"]);
        Assert.Equal("""{"attributed":false,"reason":"host-unavailable"}""", JsonNode.Parse((string)replies[2]["result"]!["content"]![0]!["text"]!)!.ToJsonString());
    }

    [Fact]
    public async Task Tools_are_listed_by_the_capabilities_the_host_names_and_the_acting_ones_need_an_accepted_principal()
    {
        var unattributed = await RunAsync(With(new Conn(null, "sessions.read", "sessions.reply", "sessions.launch", "launch.options", "usage")), List);
        Assert.Equal(["list_agent_sessions", "read_agent_session", "read_attribution_status"], Names(unattributed[0]));
        var agent = await RunAsync(With(new Conn("agent:m/s", "sessions.read", "sessions.reply", "sessions.launch", "launch.options", "usage")), List);
        Assert.Equal(["list_agent_sessions", "read_agent_session", "read_attribution_status", "send_to_agent_session", "read_send_receipt", "launch_agent_session", "read_launch_result", "get_launch_options", "read_agent_usage", "read_machine_load", "list_fleet_roles", "end_agent_session", "resume_agent_session", "wait_for_launch", "cancel_turn"], Names(agent[0]));
        // agent.send needs no capability, only the accepted principal: a real agent's hello offers sessions.read and usage alone.
        var readOnly = await RunAsync(With(new Conn("agent:m/s", "sessions.read")), List);
        Assert.Equal(["list_agent_sessions", "read_agent_session", "read_attribution_status", "send_to_agent_session", "read_send_receipt", "read_machine_load", "list_fleet_roles", "cancel_turn"], Names(readOnly[0]));
    }

    // #6401 (F05): agents message through one path, send_to_agent_session (agent.send). The legacy reply tool typed straight into a
    // session past that path, so it is gone even where the host still offers sessions.reply for a person's own replies.
    [Fact]
    public async Task The_legacy_reply_tool_is_not_listed_even_with_sessions_reply_and_a_call_to_it_is_an_unknown_tool_that_reaches_nothing()
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.reply");
        var replies = await RunAsync(With(conn), List, Call(2, "reply_to_agent_session", """{"session_id":"s","text":"hi"}"""));
        Assert.DoesNotContain("reply_to_agent_session", Names(replies[0]));
        Assert.Equal("Unknown tool reply_to_agent_session.", (string?)replies[1]["result"]!["content"]![0]!["text"]);
        Assert.Empty(conn.Ops);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "agent:test/1")]
    public async Task Every_shared_contract_legacy_reply_call_is_unknown_without_contacting_the_host(bool connected, string? principal)
    {
        var path = Path.Combine(AgentPipeLaunchTests.RepositoryRoot(), "mcp", "test", "contract", "cases.json");
        var cases = JsonNode.Parse(File.ReadAllText(path))!["cases"]!.AsArray();
        var calls = cases.SelectMany(c => c!["steps"]?.AsArray() ?? [])
            .Where(s => (string?)s!["tool"] == "reply_to_agent_session")
            .Select((s, i) => Call(i + 1, "reply_to_agent_session",
                s!["args"]!.ToJsonString().Replace("\"$long\"", JsonSerializer.Serialize(new string('x', 17000)))))
            .ToArray();
        Assert.NotEmpty(calls);
        var conn = new Conn(principal, "sessions.read", "sessions.reply");
        var connections = 0;
        var replies = await RunAsync(() =>
        {
            connections++;
            return Task.FromResult<IMcpConnection?>(connected ? conn : null);
        }, calls);
        Assert.Equal(calls.Length, replies.Count);
        Assert.All(replies, reply =>
        {
            var result = reply["result"]!;
            Assert.True((bool?)result["isError"]);
            Assert.Equal("Unknown tool reply_to_agent_session.", (string?)result["content"]![0]!["text"]);
            Assert.Null(result["structuredContent"]);
        });
        Assert.Equal(0, connections);
        Assert.Empty(conn.Ops);
    }

    [Fact]
    public async Task A_call_returns_the_result_as_text_and_structured_content_and_a_launch_is_readable_afterwards()
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.launch");
        conn.Answer = op => op == "session.launch" ? JsonSerializer.SerializeToNode(new FleetLaunchReceipt(
            Guid.Parse((string)conn.Data.Last()!["request"]!), Guid.Empty, 0,
            new(LaunchOutcome.Started) { Session = "s9" }, "ask", true, null, null), ProtocolJson.Options)
            : new JsonObject { ["sessions"] = new JsonArray() };
        var replies = await RunAsync(With(conn), Call(1, "list_agent_sessions"), Call(2, "launch_agent_session", """{"prompt":"go","request":"k1","agent":"claude","workspace":"App"}"""), Call(3, "read_launch_result", """{"request":"k1"}"""));
        Assert.True(replies[0]["result"]?["structuredContent"]?["sessions"] is not null, replies[0].ToJsonString());
        Assert.Contains("sessions", (string?)replies[0]["result"]!["content"]![0]!["text"]);
        Assert.Equal("s9", (string?)replies[2]["result"]!["structuredContent"]!["session"]);
    }

    const string OtherHost = "0123456789abcdef0123456789abcdef";

    // Chief P0 (Dec 13): a machine pin sends the launch to that device through the same grantless route as fleet launch --target;
    // read_launch_result honours the pin; without one the launch stays on this machine. Either is held as long as the CLI holds a launch (Dec 15).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_machine_pin_launches_on_that_device_and_read_launch_result_answers_only_for_that_machine(bool pinned)
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.launch");
        conn.Answer = op => JsonSerializer.SerializeToNode(new FleetLaunchReceipt(Guid.Parse((string)conn.Data.Last()!["request"]!), Guid.Empty, 0,
            new(LaunchOutcome.Started) { Session = "s9" }, "ask", true, null, null), ProtocolJson.Options);
        var pin = pinned ? $",\"machine\":\"{OtherHost}\"" : "";
        var replies = await RunAsync(With(conn), Call(1, "launch_agent_session", $$"""{"request":"k1","agent":"copilot","workspace":"repos"{{pin}}}"""),
            Call(2, "read_launch_result", $$"""{"request":"k1"{{pin}}}"""), Call(3, "read_launch_result", """{"request":"k1","machine":"fedcba9876543210fedcba9876543210"}"""));
        Assert.Equal(["session.launch"], conn.Ops);
        Assert.Equal(pinned ? OtherHost : null, (string?)conn.Data[0]!["target"]);
        Assert.Equal(Lite.FleetRemoteLaunchSender.CallerWait, conn.Timeouts[0]);
        var launched = replies[0]["result"]!["structuredContent"]!;
        Assert.Equal("started", (string?)launched["outcome"]);
        Assert.Equal(pinned ? OtherHost : null, (string?)launched["machine"]);
        Assert.Equal("s9", (string?)replies[1]["result"]!["structuredContent"]!["session"]);
        Assert.Equal("unknown", (string?)replies[2]["result"]!["structuredContent"]!["status"]);
    }

    // Owner (Dec 14): launch_agent_session can start a headless Copilot session, as fleet launch --headless: the native launch carries
    // headless, and the host applies its own rules (copilot, a plain workspace, agents.headless.copilot). A non-boolean is refused before any
    // call, and an effort or context goes with headless (#8288 headless parity: the keeper's runtime applies them).
    [Fact]
    public async Task A_headless_launch_carries_headless_and_bad_headless_arguments_are_refused_before_any_call()
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.launch");
        conn.Answer = op => JsonSerializer.SerializeToNode(new FleetLaunchReceipt(Guid.Parse((string)conn.Data.Last()!["request"]!), Guid.Empty, 0,
            new(LaunchOutcome.Started) { Session = "s9" }, "allowAll", true, null, null), ProtocolJson.Options);
        var replies = await RunAsync(With(conn),
            Call(1, "launch_agent_session", """{"agent":"copilot","workspace":"repos","headless":true,"permissions":"Allow all","prompt":"Say PILOT UP."}"""),
            Call(2, "launch_agent_session", """{"agent":"copilot","workspace":"repos","headless":"yes"}"""),
            Call(3, "launch_agent_session", """{"agent":"copilot","workspace":"repos","headless":true,"effort":"high","context":"long_context"}"""),
            Call(4, "launch_agent_session", """{"agent":"copilot","workspace":"repos","headless":false,"effort":"high"}"""),
            Call(5, "launch_agent_session", """{"agent":"copilot","workspace":"repos"}"""));
        Assert.Equal(["session.launch", "session.launch", "session.launch", "session.launch"], conn.Ops);
        Assert.True((bool?)conn.Data[0]!["headless"]);
        Assert.Equal((true, "high", "long_context"), ((bool?)conn.Data[1]!["headless"], (string?)conn.Data[1]!["effort"], (string?)conn.Data[1]!["context"]));
        // Owner (Dec 15): false is typed (as --typed, effort kept); left out, the host decides (headless by default where it can take it).
        Assert.False((bool?)conn.Data[2]!["headless"]);
        Assert.Null(conn.Data[3]!["headless"]);
        Assert.Equal("started", (string?)replies[0]["result"]!["structuredContent"]!["outcome"]);
        Assert.Contains("headless must be a boolean", replies[1].ToJsonString());
        Assert.Equal("started", (string?)replies[2]["result"]!["structuredContent"]!["outcome"]);
    }

    // #8971: end_when_idle and display_role map to the native launch's endWhenIdle and displayRole, as fleet launch --end-when-idle and
    // --display-role; false is the flag left out. A bad value is refused before any call, as the CLI refuses it (never a lead, never a resume).
    [Fact]
    public async Task End_when_idle_and_display_role_reach_the_launch_and_bad_values_are_refused_before_any_call()
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.launch");
        conn.Answer = op => JsonSerializer.SerializeToNode(new FleetLaunchReceipt(Guid.Parse((string)conn.Data.Last()!["request"]!), Guid.Empty, 0,
            new(LaunchOutcome.Started) { Session = "s9" }, "ask", true, null, null), ProtocolJson.Options);
        var replies = await RunAsync(With(conn),
            Call(1, "launch_agent_session", """{"agent":"copilot","workspace":"repos","end_when_idle":true,"display_role":"builder"}"""),
            Call(2, "launch_agent_session", """{"agent":"copilot","workspace":"repos","end_when_idle":false}"""),
            Call(3, "launch_agent_session", """{"agent":"copilot","workspace":"repos","end_when_idle":"yes"}"""),
            Call(4, "launch_agent_session", """{"agent":"copilot","workspace":"repos","display_role":"chief"}"""),
            Call(5, "launch_agent_session", """{"agent":"copilot","workspace":"repos","end_when_idle":true,"display_role":"lead"}"""),
            Call(6, "launch_agent_session", """{"agent":"copilot","resume":"old-session","end_when_idle":true}"""),
            Call(7, "launch_agent_session", """{"agent":"copilot","resume":"old-session","display_role":"helper"}"""));
        Assert.Equal(["session.launch", "session.launch"], conn.Ops);
        Assert.Equal((true, "builder"), ((bool?)conn.Data[0]!["endWhenIdle"], (string?)conn.Data[0]!["displayRole"]));
        Assert.Null(conn.Data[1]!["endWhenIdle"]);
        Assert.Equal("started", (string?)replies[0]["result"]!["structuredContent"]!["outcome"]);
        Assert.Contains("end_when_idle must be a boolean", replies[2].ToJsonString());
        Assert.Contains("display_role must be lead, builder, reviewer or helper", replies[3].ToJsonString());
        Assert.Contains("end_when_idle is refused for a lead", replies[4].ToJsonString());
        Assert.Contains("end_when_idle is only for a new session", replies[5].ToJsonString());
        Assert.Contains("display_role is only for a new session", replies[6].ToJsonString());
    }

    // Chief P0 (Dec 13): find_fleet_session by an exact name reads every fleet.list page, as sessions find --name does; never fleet.find.
    [Theory]
    [InlineData("SG Lead", null, "ambiguous")]
    [InlineData("SG Lead", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "found")]
    [InlineData("sg lead", null, "notFound")]
    public async Task Find_by_exact_name_reads_the_fleet_list_and_answers_found_ambiguous_or_notFound(string name, string? machine, string result)
    {
        const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var conn = new Conn("agent:m/s", "sessions.read", "fleet.list");
        conn.Answer = _ => JsonSerializer.SerializeToNode(new
        {
            machines = new[] { new { machine = A, state = "online", machineName = "VM", complete = true }, new { machine = B, state = "online", machineName = "VM", complete = true } },
            sessions = new[]
            {
                new { machine = A, node = "agent_bridge_1234567890abcdef", name = "SG Lead", state = "idle", machineOnline = true, stale = false },
                new { machine = B, node = "agent_bridge_fedcba0987654321", name = "SG Lead", state = "working", machineOnline = true, stale = false },
                new { machine = B, node = "agent_bridge_0000000000000001", name = "SG Lead", state = "dead", machineOnline = true, stale = false },
            },
        });
        var pin = machine is null ? "" : $",\"machine\":\"{machine}\"";
        var replies = await RunAsync(With(conn), Call(1, "find_fleet_session", $$"""{"name":"{{name}}"{{pin}}}"""));
        Assert.Equal(["fleet.list"], conn.Ops);
        var answer = replies[0]["result"]!["structuredContent"]!;
        Assert.Equal(result, (string?)answer["result"]);
        if (result == "found") { Assert.Equal("agent_bridge_fedcba0987654321", (string?)answer["session"]!["node"]); }
        if (result == "ambiguous") { Assert.Equal(2, answer["candidates"]!.AsArray().Count); }
    }

    // #9108 (door parity with #7216): roleClass and subject take the CLI's --role-class/--subject spec and send fleet.find the typed subject.
    [Theory]
    [InlineData("pr:github:o/r:6865", null, """{"kind":"pr","provider":"github","repository":"o/r","number":6865}""")]
    [InlineData("lane:roster:seats", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", """{"kind":"lane","namespace":"roster","key":"seats"}""")]
    public async Task Find_by_role_class_and_subject_sends_fleet_find_the_typed_subject(string spec, string? machine, string subject)
    {
        var conn = new Conn("agent:m/s", "sessions.read", "fleet.list");
        var pin = machine is null ? "" : $",\"machine\":\"{machine}\"";
        await RunAsync(With(conn), Call(1, "find_fleet_session", $$"""{"roleClass":"builder","subject":"{{spec}}"{{pin}}}"""));
        Assert.Equal(["fleet.find"], conn.Ops);
        Assert.Equal("builder", (string?)conn.Data[0]!["roleClass"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(subject), conn.Data[0]!["subject"]), conn.Data[0]!.ToJsonString());
        Assert.Equal(machine, (string?)conn.Data[0]!["machine"]);
    }

    // #6862 N8c: role names a catalog class whose launch settings fill the request; a conflict or unknown class reaches nothing.
    [Fact]
    public async Task A_role_takes_the_catalogs_launch_settings_and_a_conflict_is_refused_before_anything_is_sent()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mcp-role-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{ "fleet": { "roles": { "reviewer": { "kind": "reviewer", "agent": "claude", "models": [ { "model": "gpt-6.1-sol", "effort": "high" } ] }, "sre": { "kind": "lead", "models": [ { "model": "gpt-6.1-sol" } ] } } } }""");
            var conn = new Conn("agent:m/s", "sessions.read", "sessions.launch");
            var connects = 0;
            var replies = await RunInAsync(() => { connects++; return With(conn)(); }, folder,
                Call(1, "launch_agent_session", """{"agent":"claude","workspace":"App","role":"reviewer","effort":"low"}"""),
                Call(2, "launch_agent_session", """{"agent":"claude","workspace":"App","role":"tester"}"""),
                Call(3, "launch_agent_session", """{"agent":"claude","workspace":"App","role":"reviewer","context":"long_context"}"""),
                Call(4, "launch_agent_session", """{"agent":"claude","workspace":"App","role":"sre"}"""),
                Call(5, "launch_agent_session", """{"agent":"claude","workspace":"App","role":"sre","machine":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}"""));
            Assert.Contains("role reviewer launches with effort high, not low", (string?)replies[0]["result"]!["content"]![0]!["text"]);
            Assert.Contains("not in the role catalog", (string?)replies[1]["result"]!["content"]![0]!["text"]);
            var launches = conn.Ops.Select((op, i) => (op, i)).Where(x => x.op == "session.launch").Select(x => conn.Data[x.i]).ToList();
            Assert.Equal(3, launches.Count);
            var sent = launches[0]!;
            Assert.Equal(("gpt-6.1-sol", "high", "long_context", "reviewer"),
                ((string?)sent["model"], (string?)sent["effort"], (string?)sent["context"], (string?)sent["displayRole"]));
            Assert.Null(sent["role"]);
            // Owner S54: only a lead class takes its role seat.
            Assert.Null(sent["seatRole"]);
            Assert.Equal(("sre", "lead"), ((string?)launches[1]!["seatRole"], (string?)launches[1]!["displayRole"]));
            // On this host only: a pinned machine may predate seatRole.
            Assert.Equal(("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null), ((string?)launches[2]!["target"], (string?)launches[2]!["seatRole"]));
            // A refused role never connects: opening the connection itself sends hello and registers the inbox reader.
            Assert.Equal(3, connects);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #6071 (N9): the class's brief goes ahead of the prompt; a brief and prompt over the limit together never connect.
    [Fact]
    public async Task A_role_brief_goes_ahead_of_the_prompt_and_too_long_together_reaches_nothing()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mcp-role-brief-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{ "fleet": { "roles": { "reviewer": { "kind": "reviewer", "models": [ { "model": "gpt-6.1-sol" } ], "brief": "Read it whole." } } } }""");
            var conn = new Conn("agent:m/s", "sessions.read", "sessions.launch");
            var connects = 0;
            var tooLong = new string('a', LaunchProtocol.MaxPrompt - 4);
            var replies = await RunInAsync(() => { connects++; return With(conn)(); }, folder,
                Call(1, "launch_agent_session", $$"""{"agent":"claude","workspace":"App","role":"reviewer","prompt":"{{tooLong}}"}"""),
                Call(2, "launch_agent_session", """{"agent":"claude","workspace":"App","role":"reviewer","prompt":"PR 42"}"""));
            Assert.Contains("role brief and prompt together are over", (string?)replies[0]["result"]!["content"]![0]!["text"]);
            Assert.Single(conn.Ops, op => op == "session.launch");
            Assert.Equal("Read it whole.\n\nPR 42", (string?)conn.Data[conn.Ops.IndexOf("session.launch")]!["prompt"]);
            Assert.Equal(1, connects);
        }
        finally { Directory.Delete(folder, true); }
    }

    // shared-launch-brief.md T2, as fleet launch: brief_role or the class's briefRole composes the brief with the stated provider;
    // without a provider it is refused and never launched without its brief.
    [Fact]
    public async Task A_brief_role_launches_with_its_brief_and_provider_and_without_a_provider_reaches_nothing()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mcp-role-brief-role-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{ "fleet": { "roles": { "lane": { "kind": "builder", "models": [ { "model": "m" } ], "briefRole": "builder" } } } }""");
            var conn = new Conn("agent:m/s", "sessions.read", "sessions.launch");
            var replies = await RunInAsync(With(conn), folder,
                Call(1, "launch_agent_session", """{"agent":"claude","workspace":"App","role":"lane","prompt":"PR 42"}"""),
                Call(2, "launch_agent_session", """{"agent":"claude","workspace":"App","role":"lane","brief_role":"reviewer","provider":"github","prompt":"PR 42"}"""),
                Call(3, "launch_agent_session", """{"agent":"claude","workspace":"App","role":"lane","provider":"ado","prompt":"PR 42"}"""));
            Assert.Contains("a launch brief needs provider github or ado", (string?)replies[0]["result"]!["content"]![0]!["text"]);
            Assert.Contains("role lane launches with brief role builder, not reviewer", (string?)replies[1]["result"]!["content"]![0]!["text"]);
            Assert.Single(conn.Ops, op => op == "session.launch");
            var sent = conn.Data[conn.Ops.IndexOf("session.launch")]!;
            var (brief, _) = LaunchBrief.Compose("builder", "ado", "PR 42");
            Assert.Equal((brief!.Prompt, "builder", "ado", brief.Digest),
                ((string?)sent["prompt"], (string?)sent["brief"]!["role"], (string?)sent["brief"]!["provider"], (string?)sent["brief"]!["digest"]));
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8969: an agent reads the role catalog it may launch or send by, with no host op; the brief stays in the catalog.
    [Fact]
    public async Task List_fleet_roles_reads_the_catalog_without_the_brief_and_an_unreadable_one_is_unavailable()
    {
        var folder = Directory.CreateTempSubdirectory("mcp-roles-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{ "fleet": { "roles": { "reviewer": { "kind": "reviewer", "agent": "claude", "models": [ { "model": "gpt-6.1-sol", "effort": "high" } ], "brief": "Read it whole." } } } }""");
            var conn = new Conn("agent:m/s", "sessions.read");
            var replies = await RunInAsync(With(conn), folder, List, Call(2, "list_fleet_roles"));
            Assert.Contains("list_fleet_roles", Names(replies[0]));
            var role = replies[1]["result"]!["structuredContent"]!["roles"]!.AsArray().Single()!;
            Assert.Equal(("reviewer", "reviewer", "claude", "gpt-6.1-sol", "high"),
                ((string?)role["name"], (string?)role["kind"], (string?)role["agent"], (string?)role["models"]![0]!["model"], (string?)role["models"]![0]!["effort"]));
            Assert.Null(role["brief"]);
            Assert.Empty(conn.Ops);
            File.WriteAllText(Path.Combine(folder, HostSettings.FileName), "{ not json");
            var broken = await RunInAsync(With(conn), folder, Call(3, "list_fleet_roles"));
            Assert.True((bool?)broken[0]["result"]!["isError"]);
            Assert.Contains("role catalog unavailable", (string?)broken[0]["result"]!["content"]![0]!["text"]);
            // No profile folder (an explicit pipe with an invalid profile): refused as launch role is, never the working folder's config.json.
            var none = await RunInAsync(With(conn), "", Call(4, "list_fleet_roles"));
            Assert.Equal("role catalog unavailable: no host profile folder", (string?)none[0]["result"]!["content"]![0]!["text"]);
            // fleet roles has no script door: a script principal neither lists nor calls it.
            var script = await RunInAsync(With(new Conn("script:m/s", "sessions.read")), folder, List, Call(5, "list_fleet_roles"));
            Assert.DoesNotContain("list_fleet_roles", Names(script[0]));
            Assert.Contains("not available on this connection", (string?)script[1]["result"]!["content"]![0]!["text"]);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("list_agent_sessions", """{"include":"all"}""")]
    [InlineData("read_agent_session", "{}")]
    [InlineData("read_agent_session", """{"session_id":"s","wait_seconds":"soon"}""")]
    [InlineData("launch_agent_session", """{"role":"  "}""")]
    [InlineData("launch_agent_session", """{"request":"has space"}""")]
    [InlineData("launch_agent_session", """{"agent":"claude","workspace":"App","role":"builder"}""")]
    [InlineData("launch_agent_session", """{"agent":"claude","workspace":"App","resume":"old-session"}""")]
    [InlineData("read_launch_result", "{}")]
    [InlineData("read_agent_usage", """{"x":1}""")]
    [InlineData("list_fleet_roles", """{"x":1}""")]
    [InlineData("launch_agent_session", """{"agent":"claude"}""")]
    [InlineData("end_agent_session", "{}")]
    [InlineData("end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111","force":"yes"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111","machine":"EXAMPLE-HOST-2"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111","grant":"x"}""")]
    [InlineData("end_agent_session", """{"session_id":"0123456789abcdef"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111","request":"not-a-uuid"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111 "}""")]
    [InlineData("end_agent_session", """{"session_id":"0x111111-1111-4111-8111-111111111111"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-+111-4111-8111-111111111111"}""")]
    [InlineData("end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111","request":" 11111111-1111-4111-8111-111111111111"}""")]
    [InlineData("launch_agent_session", """{"request":"k1\n"}""")]
    [InlineData("launch_agent_session", """{"role":"\ufeff"}""")]
    [InlineData("list_agent_sessions", "null")]
    [InlineData("send_to_agent_session", """{"machine":null,"session_id":"agent_bridge_0123456789abcdef","text":"x"}""")]
    [InlineData("send_to_agent_session", """{"session_id":"agent_bridge_0123456789abcdef","text":"x","expects_reply":"true"}""")]
    [InlineData("send_to_agent_session", """{"session_id":"agent_bridge_0123456789abcdef","text":"x","priority":"urgent"}""")]
    [InlineData("send_to_agent_session", """{"session_id":"agent_bridge_0123456789abcdef","text":"x","priority":"normal","reason":"unused"}""")]
    [InlineData("send_to_agent_session", """{"machine":"0123456789abcdef0123456789abcdef","session_id":"agent_bridge_0123456789abcdef","text":""}""")]
    [InlineData("launch_agent_session", """{"agent":"claude","workspace":"App","machine":"EXAMPLE-HOST-2"}""")]
    [InlineData("launch_agent_session", """{"agent":"claude","workspace":"App","machine":"0123456789ABCDEF0123456789ABCDEF"}""")]
    [InlineData("read_launch_result", """{"request":"k1","machine":"agent_bridge_0123456789abcdef"}""")]
    [InlineData("find_fleet_session", """{"name":"SG Lead","sessionId":"0123456789abcdef"}""")]
    [InlineData("find_fleet_session", """{"name":"SG Lead","fresh":true}""")]
    [InlineData("find_fleet_session", """{"name":"SG Lead","machine":"HOST2"}""")]
    [InlineData("find_fleet_session", """{"name":""}""")]
    [InlineData("find_fleet_session", """{"roleClass":"builder"}""")]
    [InlineData("find_fleet_session", """{"subject":"lane:roster:seats"}""")]
    [InlineData("find_fleet_session", """{"roleClass":"builder","subject":"pr:github:o/r:0"}""")]
    [InlineData("find_fleet_session", """{"roleClass":"builder","subject":"lane:roster"}""")]
    [InlineData("find_fleet_session", """{"roleClass":"-builder","subject":"lane:roster:seats"}""")]
    [InlineData("find_fleet_session", """{"roleClass":"builder","subject":"lane:roster:seats","sessionId":"0123456789abcdef"}""")]
    [InlineData("find_fleet_session", """{"roleClass":"builder","subject":"lane:roster:seats","displayRole":"builder"}""")]
    [InlineData("find_fleet_session", """{"roleClass":"builder","subject":"lane:roster:seats","machine":"HOST2"}""")]
    [InlineData("find_fleet_session", """{"roleId":"0F3C2A1B-4D5E-4F60-8A7B-9C8D7E6F5A4B"}""")]
    [InlineData("find_fleet_session", """{"roleId":5}""")]
    [InlineData("find_fleet_session", """{"roleId":"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b","fresh":true}""")]
    [InlineData("find_fleet_session", """{"roleId":"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b","machine":"HOST2"}""")]
    [InlineData("send_to_agent_session", """{"role_id":"0F3C2A1B-4D5E-4F60-8A7B-9C8D7E6F5A4B","text":"x"}""")]
    [InlineData("send_to_agent_session", """{"role_id":"0f3c2a1b-4d5e-1f60-8a7b-9c8d7e6f5a4b","text":"x"}""")]
    [InlineData("send_to_agent_session", """{"role_id":5,"text":"x"}""")]
    [InlineData("send_to_agent_session", """{"role_class":"builder","text":"x"}""")]
    [InlineData("send_to_agent_session", """{"subject":"pr:github:x/y:1","text":"x"}""")]
    [InlineData("send_to_agent_session", """{"role_class":"builder","subject":"pr:github:x/y:1","role":"chief","text":"x"}""")]
    [InlineData("send_to_agent_session", """{"role_class":"builder","subject":"pr:github:x/y:1","role_id":"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b","text":"x"}""")]
    [InlineData("send_to_agent_session", """{"role_id":"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b","role":"chief","text":"x"}""")]
    [InlineData("send_to_agent_session", """{"role_id":"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b","session_id":"agent_bridge_0123456789abcdef","text":"x"}""")]
    public async Task Bad_arguments_are_refused_before_anything_is_sent_to_the_host(string tool, string args)
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.reply", "sessions.launch", "usage", "fleet.list");
        var replies = await RunAsync(With(conn), Call(1, tool, args));
        Assert.True((bool?)replies[0]["result"]!["isError"]);
        Assert.Empty(conn.Ops);
    }

    [Fact]
    public async Task A_value_over_its_size_cap_is_refused_for_its_size_before_anything_is_sent()
    {
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.reply", "sessions.launch");
        var big = new string('x', 16 * 1024 + 1);
        var replies = await RunAsync(With(conn), Call(2, "launch_agent_session", $$"""{"prompt":"{{big}}"}"""), Call(3, "read_agent_session", $$"""{"session_id":"{{new string('s', 513)}}"}"""));
        Assert.All(replies, r => Assert.Contains("is too large", (string?)r["result"]!["content"]![0]!["text"]));
        Assert.Empty(conn.Ops);
    }

    // #5875/#5876: an oversize message is refused when it is sent, with the host verb's own code, never queued to wait.
    [Fact]
    public async Task A_send_over_the_host_verbs_text_cap_is_refused_as_textTooLong_at_send_time_and_one_at_the_cap_goes_to_agent_send()
    {
        var conn = new Conn("agent:m/s", "sessions.read");
        string Send(int id, int length) => Call(id, "send_to_agent_session", $$"""{"machine":"0123456789abcdef0123456789abcdef","session_id":"agent_bridge_0123456789abcdef","text":"{{new string('x', length)}}"}""");
        var over = await RunAsync(With(conn), Send(1, 4097));
        Assert.True((bool?)over[0]["result"]!["isError"]);
        Assert.StartsWith("refused: textTooLong:", (string?)over[0]["result"]!["content"]![0]!["text"]);
        Assert.Empty(conn.Ops);
        var at = await RunAsync(With(conn), Send(2, 4096));
        Assert.Null(at[0]["result"]!["isError"]);
        Assert.Equal(["agent.send"], conn.Ops);
    }

    // The CLI caps an urgent reason at 256 characters, not bytes; 256 CJK characters are 768 UTF-8 bytes and must reach the host.
    [Fact]
    public async Task An_urgent_reason_at_the_shared_character_limit_is_sent_whatever_its_UTF8_size()
    {
        var conn = new Conn("agent:m/s", "sessions.read");
        string Send(int id, int length) => Call(id, "send_to_agent_session", $$"""{"machine":"0123456789abcdef0123456789abcdef","session_id":"agent_bridge_0123456789abcdef","text":"x","priority":"urgent","reason":"{{new string('界', length)}}"}""");
        var over = await RunAsync(With(conn), Send(1, 257));
        Assert.True((bool?)over[0]["result"]!["isError"]);
        Assert.Empty(conn.Ops);
        var at = await RunAsync(With(conn), Send(2, 256));
        Assert.Null(at[0]["result"]!["isError"]);
        Assert.Equal(["agent.send"], conn.Ops);
        Assert.Equal(new string('界', 256), (string?)conn.Data[0]!["reason"]);
    }

    // #8970: request_id (the retry key) and reply_to (the thread) reach agent.send as CLI send --request-id/--reply-to send them.
    [Fact]
    public async Task A_send_passes_request_id_and_reply_to_through_to_agent_send()
    {
        var request = Guid.NewGuid().ToString("D");
        var replyTo = Guid.NewGuid().ToString("D");
        var conn = new Conn("agent:m/s") { Answer = _ => new JsonObject { ["outcome"] = "delivered", ["code"] = null, ["request"] = request, ["replyTo"] = replyTo } };
        var replies = await RunAsync(With(conn), Call(1, "send_to_agent_session",
            $$"""{"machine":"0123456789abcdef0123456789abcdef","session_id":"agent_bridge_0123456789abcdef","text":"x","request_id":"{{request}}","reply_to":"{{replyTo}}"}"""));
        Assert.Equal(["agent.send"], conn.Ops);
        Assert.Equal(request, (string?)conn.Data[0]!["request"]);
        Assert.Equal(replyTo, (string?)conn.Data[0]!["replyTo"]);
        var sent = JsonNode.Parse((string)replies[0]["result"]!["content"]![0]!["text"]!)!;
        Assert.Equal("delivered", (string?)sent["outcome"]);
        Assert.Equal(request, (string?)sent["request"]);
    }

    // The CLI's rule for both: a nonzero UUID in its canonical lowercase form; anything else is refused invalidArgument with nothing sent.
    [Theory]
    [InlineData("request_id", "not-a-uuid")]
    [InlineData("request_id", "00000000-0000-0000-0000-000000000000")]
    [InlineData("request_id", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("reply_to", "not-a-uuid")]
    [InlineData("reply_to", "00000000-0000-0000-0000-000000000000")]
    [InlineData("reply_to", "{01234567-89ab-cdef-0123-456789abcdef}")]
    [InlineData("request_id", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("reply_to", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task A_send_with_a_request_id_or_reply_to_the_CLI_refuses_is_refused_invalidArgument_with_nothing_sent(string key, string value)
    {
        var conn = new Conn("agent:m/s");
        var replies = await RunAsync(With(conn), Call(1, "send_to_agent_session",
            $$"""{"machine":"0123456789abcdef0123456789abcdef","session_id":"agent_bridge_0123456789abcdef","text":"x","{{key}}":"{{value}}"}"""));
        var sent = JsonNode.Parse((string)replies[0]["result"]!["content"]![0]!["text"]!)!;
        Assert.Equal("refused", (string?)sent["outcome"]);
        Assert.Equal("invalidArgument", (string?)sent["code"]);
        Assert.Empty(conn.Ops);
    }

    [Fact]
    public async Task A_send_without_an_accepted_principal_is_not_listed_and_is_refused_before_anything_is_sent()
    {
        var conn = new Conn(null, "sessions.read", "sessions.reply");
        var replies = await RunAsync(With(conn), List, Call(2, "send_to_agent_session", """{"machine":"0123456789abcdef0123456789abcdef","session_id":"agent_bridge_0123456789abcdef","text":"x"}"""));
        Assert.DoesNotContain("send_to_agent_session", Names(replies[0]));
        Assert.True((bool?)replies[1]["result"]!["isError"]);
        Assert.Empty(conn.Ops);
    }

    [Theory]
    [InlineData("delivered", null, false, "delivered", 0, true)]
    [InlineData("delivered", null, false, "unconfirmed", 2, false)]
    [InlineData("refused", "credential", true, "refused", 1, true)]
    [InlineData("refused", "deliveryFailed", false, "unconfirmed", 2, true)]
    [InlineData("queued", null, false, "queued", 6, true)]
    [InlineData("discarded", "private-detail", false, "discarded", 2, true)]
    public async Task Send_fields_and_outcome_evidence_match_the_CLI(string outcome, string? code, bool nothingSent, string expected, int exit, bool marked)
    {
        const string full = "01234567-89ab-cdef-0123-456789abcdef";
        const string machine = "0123456789abcdef0123456789abcdef";
        const string node = "agent_bridge_0123456789abcdef";
        var request = Guid.NewGuid().ToString("D");
        var correlation = nothingSent || !marked ? (Guid?)null : Guid.NewGuid();
        var conn = new Conn("agent:m/s")
        {
            Answer = op => op == "fleet.find"
                ? JsonSerializer.SerializeToNode(new { result = "found", fleetScope = "fixture-account", session = new { node, sessionId = full, machine, state = "idle", online = true, trust = "own-account" } })
                : JsonSerializer.SerializeToNode(new { outcome, code, request, correlation, nothingSent = nothingSent ? (bool?)true : null }),
        };
        var replies = await RunAsync(With(conn), Call(1, "send_to_agent_session",
            $$"""{"machine":"{{machine}}","session_id":"{{full}}","text":"hello","priority":"urgent","reason":"release blocked","expects_reply":true}"""));
        Assert.Contains("agent.send", conn.Ops);
        var sent = conn.Data[conn.Ops.IndexOf("agent.send")]!;
        Assert.Equal(node, (string?)sent["session"]);
        Assert.Equal(full, (string?)sent["sessionId"]);
        Assert.Equal("urgent", (string?)sent["priority"]);
        Assert.Equal("release blocked", (string?)sent["reason"]);
        Assert.True((bool?)sent["expectsReply"]);
        var reply = replies.Single()["result"]!["structuredContent"]!;
        Assert.Equal(expected, (string?)reply["outcome"]);
        Assert.Equal(exit, (int?)reply["exit_code"]);
        Assert.Equal(marked ? request : "", (string?)reply["request"]);
        Assert.Equal(correlation?.ToString("D"), (string?)reply["correlation"]);
        Assert.Equal(nothingSent ? true : (bool?)null, (bool?)reply["nothingSent"]);
        Assert.Equal(!marked ? "unconfirmed" : outcome == "discarded" ? null : code, (string?)reply["code"]);
        Assert.Equal(1, conn.Ops.Count(op => op == "agent.send"));
    }

    // #6866: role_id is CLI send --role-id, and role_class with subject is send --role-class --subject: every look asks
    // fleet.find for that selector, and the put carries the seat it answered.
    [Theory]
    [InlineData(""" "role_id":"0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b" """)]
    [InlineData(""" "role_class":"builder","subject":"pr:github:danswett/agent-bridge:6866" """)]
    public async Task A_send_by_role_id_finds_that_seats_holder_and_sends_with_the_seat(string selector)
    {
        const string seat = "0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b", full = "01234567-89ab-cdef-0123-456789abcdef";
        var byClass = selector.Contains("role_class");
        var conn = new Conn("agent:m/s")
        {
            Answer = op => op == "fleet.find"
                ? JsonSerializer.SerializeToNode(new { result = "found", fleetScope = "fixture-account", seat = new { roleId = seat, epoch = 2 },
                    session = new { node = "agent_bridge_0123456789abcdef", sessionId = full, machine = "0123456789abcdef0123456789abcdef", state = "idle", online = true, trust = "own-account" } })
                : new JsonObject { ["outcome"] = "delivered", ["request"] = Guid.NewGuid().ToString("D") },
        };
        var replies = await RunAsync(With(conn), Call(1, "send_to_agent_session", $$"""{{{selector}},"text":"hello"}"""));
        var finds = conn.Ops.Select((op, i) => (op, i)).Where(x => x.op == "fleet.find").Select(x => conn.Data[x.i]!).ToList();
        Assert.Equal(2, finds.Count);
        Assert.All(finds, f => Assert.Equal(byClass ? null : seat, (string?)f["roleId"]));
        Assert.All(finds, f => Assert.Equal(byClass ? 6866 : null, (int?)f["subject"]?["number"]));
        var sent = conn.Data[conn.Ops.IndexOf("agent.send")]!;
        Assert.Equal((seat, 2, full), ((string?)sent["roleId"], (int?)sent["epoch"], (string?)sent["sessionId"]));
        var reply = replies.Single()["result"]!["structuredContent"]!;
        Assert.Equal(("delivered", byClass ? "builder" : seat, 0), ((string?)reply["outcome"], (string?)reply[byClass ? "role_class" : "role_id"], (int?)reply["exit_code"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unpinned_short_ID_sends_apply_the_same_lookup_retry_and_fresh_refusal_fence(bool failFresh)
    {
        const string id = "0123456789abcdef";
        var lookups = 0;
        var conn = new Conn("agent:m/s")
        {
            Answer = op =>
            {
                if (op != "fleet.find") { return new JsonObject { ["outcome"] = "delivered", ["request"] = Guid.NewGuid().ToString("D") }; }
                if (++lookups == (failFresh ? 2 : 1))
                { throw new McpToolException($"refused: fleet.find sessionId \"{id}\" is unknown, stale or offline", McpFailure.Refused); }
                return JsonSerializer.SerializeToNode(new { result = "found", fleetScope = "fixture-account",
                    session = new { node = "agent_bridge_" + id, machine = "0123456789abcdef0123456789abcdef", state = "idle", online = true, trust = "own-account" } });
            },
        };
        var replies = await RunAsync(With(conn), Call(1, "send_to_agent_session", $$"""{"session_id":"{{id}}","text":"hello"}"""));
        var reply = replies.Single()["result"]!["structuredContent"]!;
        Assert.Equal(failFresh ? "refused" : "delivered", (string?)reply["outcome"]);
        Assert.Equal(failFresh ? "targetChanged" : null, (string?)reply["code"]);
        Assert.Equal(failFresh ? 1 : 0, (int?)reply["exit_code"]);
        Assert.Equal(failFresh ? 2 : 3, lookups);
        Assert.Equal(failFresh ? 0 : 1, conn.Ops.Count(op => op == "agent.send"));
    }

    [Fact]
    public async Task An_unknown_or_unlisted_tool_is_an_error_not_a_call()
    {
        var conn = new Conn(null, "sessions.read", "sessions.reply");
        var replies = await RunAsync(With(conn), Call(2, "reply_to_agent_session", """{"session_id":"s","text":"hi"}"""), Call(3, "end_the_world"), Call(4, "read_agent_usage"));
        Assert.All(replies, r => Assert.True((bool?)r["result"]!["isError"]));
        Assert.Empty(conn.Ops);
    }

    // #8972: cancel_turn is turn.cancel {request, session} unchanged; the host's lead gate is the only gate (LocalApi), so a non-lead's
    // call is the host's refusal, word for word. A caller's request UUID is kept for a retry; with none the tool makes one.
    [Fact]
    public async Task Cancel_turn_sends_turn_cancel_and_a_non_lead_gets_the_host_refusal()
    {
        const string Target = "11111111-1111-4111-8111-111111111111", Key = "22222222-2222-4222-8222-222222222222";
        var lead = new Conn("agent:m/s", "sessions.read") { Answer = _ => new JsonObject { ["outcome"] = "queued", ["code"] = "inbox:cancel-requested" } };
        var replies = await RunAsync(With(lead), Call(1, "cancel_turn", "{\"session_id\":\"" + Target + "\",\"request_id\":\"" + Key + "\"}"),
            Call(2, "cancel_turn", "{\"session_id\":\"" + Target + "\"}"), Call(3, "cancel_turn", "{\"session_id\":\"0123456789abcdef\"}"),
            Call(4, "cancel_turn", "{\"session_id\":\"" + Target + "\",\"request_id\":\"k1\"}"), Call(5, "cancel_turn", "{\"session_id\":\"" + Target + "\",\"turn\":\"t\"}"));
        Assert.Equal("queued", (string?)replies[0]["result"]!["structuredContent"]!["outcome"]);
        Assert.Equal(["turn.cancel", "turn.cancel"], lead.Ops);
        Assert.Equal(Key, (string?)lead.Data[0]!["request"]);
        Assert.Equal([Target, Target], lead.Data.Select(d => (string?)d!["session"]));
        Assert.True(Guid.TryParseExact((string?)lead.Data[1]!["request"], "D", out var made) && made != Guid.Empty);
        Assert.Equal(Key, (string?)replies[0]["result"]!["structuredContent"]!["request"]);
        Assert.Equal((string?)lead.Data[1]!["request"], (string?)replies[1]["result"]!["structuredContent"]!["request"]);
        Assert.All(replies.Skip(2), r => Assert.True((bool?)r["result"]!["isError"]));

        // A lost answer with no request_id: unconfirmed, and it names the key the tool made, which a retry resends.
        var lost = new Conn("agent:m/s", "sessions.read") { Answer = _ => throw new McpToolException("pipe gone", McpFailure.Unavailable) };
        var unconfirmed = (await RunAsync(With(lost), Call(1, "cancel_turn", "{\"session_id\":\"" + Target + "\"}")))[0]["result"]!;
        Assert.NotEqual(true, (bool?)unconfirmed["isError"]);
        Assert.Equal("unconfirmed", (string?)unconfirmed["structuredContent"]!["outcome"]);
        Assert.Equal((string?)lost.Data[0]!["request"], (string?)unconfirmed["structuredContent"]!["request"]);

        // A missing or non-object answer is no proof either way: unconfirmed, still naming the key the tool made.
        foreach (var bad in new JsonNode?[] { null, JsonValue.Create("ok"), new JsonArray() })
        {
            var odd = new Conn("agent:m/s", "sessions.read") { Answer = _ => bad?.DeepClone() };
            var answer = (await RunAsync(With(odd), Call(1, "cancel_turn", "{\"session_id\":\"" + Target + "\"}")))[0]["result"]!;
            Assert.NotEqual(true, (bool?)answer["isError"]);
            Assert.Equal("unconfirmed", (string?)answer["structuredContent"]!["outcome"]);
            Assert.Equal("invalid-answer", (string?)answer["structuredContent"]!["reason"]);
            Assert.Equal((string?)odd.Data[0]!["request"], (string?)answer["structuredContent"]!["request"]);
        }

        var worker = new Conn("agent:m/w", "sessions.read") { Answer = _ => throw new McpToolException("refused: cancelling another session's turn is for the person or a lead", McpFailure.Refused) };
        var refused = await RunAsync(With(worker), Call(1, "cancel_turn", "{\"session_id\":\"" + Target + "\"}"));
        Assert.True((bool?)refused[0]["result"]!["isError"]);
        Assert.Contains("for the person or a lead", (string?)refused[0]["result"]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task A_host_that_fails_a_call_gives_an_error_result_with_its_words_and_the_server_goes_on()
    {
        var conn = new Conn("agent:m/s", "sessions.read") { Answer = op => throw new McpToolException("the host said no", McpFailure.Refused) };
        var replies = await RunAsync(With(conn), Call(1, "list_agent_sessions"), """{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        Assert.Equal("the host said no", (string?)replies[0]["result"]!["content"]![0]!["text"]);
        Assert.NotNull(replies[1]["result"]);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("unavailable")]
    [InlineData("malformed")]
    public async Task A_list_with_a_failing_page_after_five_hundred_rows_is_an_error_without_partial_content(string failure)
    {
        var pages = 0;
        var conn = new Conn(null, "sessions.read")
        {
            Answer = _ => ++pages == 1
                ? new JsonObject { ["sessions"] = new JsonArray(Enumerable.Range(0, 500).Select(i => (JsonNode)new JsonObject { ["id"] = $"s{i}" }).ToArray()), ["next"] = "remaining" }
                : failure == "malformed" ? new JsonObject()
                : throw new McpToolException("page failed", failure == "refused" ? McpFailure.Refused : McpFailure.Unavailable),
        };
        var replies = await RunAsync(With(conn), Call(1, "list_agent_sessions"), """{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        var result = replies[0]["result"]!;
        Assert.True((bool?)result["isError"]);
        Assert.Null(result["structuredContent"]);
        Assert.DoesNotContain("s499", (string?)result["content"]![0]!["text"]);
        Assert.Equal(2, pages);
        Assert.NotNull(replies[1]["result"]);
    }

    [Fact]
    public async Task A_fake_pipe_returns_all_five_hundred_and_one_sessions_and_the_hosts_discovery_hold()
    {
        var root = Directory.CreateTempSubdirectory("mcp-list-").FullName;
        try
        {
            var endpoint = LocalEndpoint.For(root);
            var cursors = new List<string?>();
            await using var server = LocalServer.Start(endpoint, (_, op, data) =>
            {
                if (op == "hello") { return Task.FromResult<object?>(new { protocol = 1, machine = new { id = "00000000000000000000000000000001", name = "test", os = "windows", hostVersion = "0" }, capabilities = new[] { "sessions.read" } }); }
                Assert.Equal("sessions.list", op);
                var cursor = data.TryGetProperty("cursor", out var c) ? c.GetString() : null;
                cursors.Add(cursor);
                return Task.FromResult<object?>(cursor is null
                    ? new { sessions = Enumerable.Range(0, 500).Select(i => new { id = $"s{i}" }), revision = 1, next = "500", discoveryHeld = new { reason = "capacity", agents = new[] { "copilot" } } }
                    : (object)new { sessions = new[] { new { id = "s500" } }, revision = 1 });
            });
            await using var host = await McpHost.OpenAsync(endpoint, null);
            var replies = await RunAsync(() => Task.FromResult<IMcpConnection?>(host), Call(1, "list_agent_sessions"));
            var result = replies.Single()["result"]!["structuredContent"]!;
            Assert.Equal(501, result["sessions"]!.AsArray().Count);
            Assert.Equal("s500", (string?)result["sessions"]![500]!["id"]);
            Assert.Equal("capacity", (string?)result["discoveryHeld"]?["reason"]);
            Assert.Equal("copilot", (string?)result["discoveryHeld"]?["agents"]?[0]);
            Assert.Equal([null, "500"], cursors);
        }
        finally { Directory.Delete(root, true); }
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
        Assert.Equal(["read_attribution_status"], await Listed());
        await using (Serve()) { Assert.Equal(["read_attribution_status", "send_to_agent_session", "read_send_receipt", "read_machine_load", "list_fleet_roles", "cancel_turn"], await Listed()); }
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
        var conn = new Conn("agent:m/s", "sessions.read", "sessions.reply", "sessions.launch", "launch.options", "usage");
        await RunAsync(With(conn), Call(1, "list_agent_sessions"), Call(2, "read_agent_session", """{"session_id":"s"}"""),
            Call(4, "launch_agent_session", "{}"), Call(5, "get_launch_options"), Call(6, "read_agent_usage"), Call(7, "host.stop"), Call(8, "session.stop"), Call(9, "read_agent_session", """{"session_id":"host.stop"}""")            , Call(10, "end_agent_session", """{"session_id":"11111111-1111-4111-8111-111111111111"}"""),
                        Call(11, "send_to_agent_session", """{"machine":"0123456789abcdef0123456789abcdef","session_id":"agent_bridge_0123456789abcdef","text":"x"}"""));
                    string[] allowed = ["sessions.list", "session.get", "session.launch", "launch.options", "usage.get", "fleet.end", "agent.send"];
        Assert.All(conn.Ops, op => Assert.Contains(op, allowed));
    }

    // #6861 S2: read_send_receipt asks agent.receipt on the already-authenticated connection, with the request alone, and answers
    // what CLI send status prints, with its exit code. Nothing it answers is a resend, and an own-send miss is unknown, never refused.
    const string Sent = "0f8fad5b-d9cb-469f-a165-70867728950e";

    [Theory]
    [InlineData("delivered", null, "delivered", null, 0)]
    [InlineData("queued", "Mailbox: queued.", "queued", "Mailbox: queued.", 6)]
    [InlineData("refused", "noSuchSession", "refused", "noSuchSession", 1)]
    [InlineData("unconfirmed", null, "unknown", "unconfirmed", 2)]
    [InlineData("unknown", "lookup:timeout", "unknown", "lookup:timeout", 2)]
    public async Task Read_send_receipt_asks_agent_receipt_alone_and_answers_as_cli_send_status(string outcome, string? code, string shown, string? shownCode, int exit)
    {
        var receipt = new JsonObject { ["outcome"] = outcome, ["code"] = code, ["request"] = Sent };
        var conn = new Conn("agent:m/s", "sessions.read") { Answer = _ => receipt.DeepClone() };
        var replies = await RunAsync(With(conn), Call(2, "read_send_receipt", $$"""{"request":"{{Sent}}"}"""));
        var result = replies[0]["result"]!;
        Assert.NotEqual(true, (bool?)result["isError"]);
        Assert.Equal(["agent.receipt"], conn.Ops);
        Assert.Equal(new JsonObject { ["request"] = Sent }.ToJsonString(), conn.Data[0]!.ToJsonString());
        var answer = result["structuredContent"]!;
        Assert.Equal((shown, shownCode, Sent, exit), ((string?)answer["outcome"], (string?)answer["code"], (string?)answer["request"], (int?)answer["exit_code"]));

        var output = new StringWriter();
        var cli = await SendStatusCommands.RunAsync(["send", "status", "--request", Sent], "", output, TextWriter.Null, "token",
            (op, _) => Task.FromResult(op == "agent.receipt" ? JsonSerializer.SerializeToElement(receipt) : JsonSerializer.SerializeToElement(new { })));
        var printed = JsonNode.Parse(output.ToString())!;
        Assert.Equal((exit, (string?)answer["outcome"], (string?)answer["code"]), (cli, (string?)printed["outcome"], (string?)printed["code"]));
    }

    [Theory]
    [InlineData("refused: unknownRequest: no retained send", "unknown", "unknownRequest", 2)]
    [InlineData("refused: auditUnwritable: audit failed", "error", "auditUnwritable", 3)]
    [InlineData("agent.receipt isn't available on this host", "error", "unavailable", 3)]
    public async Task Read_send_receipt_reports_a_host_refusal_as_cli_send_status_does(string message, string shown, string code, int exit)
    {
        var conn = new Conn("agent:m/s", "sessions.read") { Answer = _ => throw new McpToolException(message, McpFailure.Refused) };
        var answer = (await RunAsync(With(conn), Call(2, "read_send_receipt", $$"""{"request":"{{Sent}}"}""")))[0]["result"]!["structuredContent"]!;
        Assert.Equal((shown, code, exit), ((string?)answer["outcome"], (string?)answer["code"], (int?)answer["exit_code"]));
    }

    // A timeout or closed pipe reaches MCP as McpHost.Guard's Unavailable failure and the CLI as the raw transport exception;
    // both doors answer the same machine-readable hostUnavailable.
    [Theory]
    [InlineData("timeout")]
    [InlineData("closed")]
    public async Task Read_send_receipt_reports_a_transport_failure_as_cli_send_status_does(string how)
    {
        var conn = new Conn("agent:m/s", "sessions.read") { Answer = _ => throw new McpToolException(how, McpFailure.Unavailable) };
        var answer = (await RunAsync(With(conn), Call(2, "read_send_receipt", $$"""{"request":"{{Sent}}"}""")))[0]["result"]!["structuredContent"]!;

        var output = new StringWriter();
        var cli = await SendStatusCommands.RunAsync(["send", "status", "--request", Sent], "", output, TextWriter.Null, "token", (op, _) =>
            op != "agent.receipt" ? Task.FromResult(JsonSerializer.SerializeToElement(new { }))
            : how == "timeout" ? throw new TimeoutException() : throw new IOException("pipe closed"));
        var printed = JsonNode.Parse(output.ToString())!;
        Assert.Equal((3, "error", "hostUnavailable"), (cli, (string?)printed["outcome"], (string?)printed["code"]));
        Assert.Equal((cli, (string?)printed["outcome"], (string?)printed["code"]), ((int?)answer["exit_code"], (string?)answer["outcome"], (string?)answer["code"]));
    }

    // A stopped host is a lost cancel_turn answer too: unconfirmed, naming the caller's key or the one the tool made, to resend.
    [Fact]
    public async Task Cancel_turn_to_a_stopped_host_is_unconfirmed_and_names_its_key()
    {
        const string Target = "11111111-1111-4111-8111-111111111111", Key = "22222222-2222-4222-8222-222222222222";
        var conn = new Conn("agent:m/s", "sessions.read");
        var calls = 0;
        var replies = await RunAsync(() => Task.FromResult<IMcpConnection?>(calls++ == 0 ? conn : null),
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
            Call(2, "cancel_turn", "{\"session_id\":\"" + Target + "\",\"request_id\":\"" + Key + "\"}"), Call(3, "cancel_turn", "{\"session_id\":\"" + Target + "\"}"));
        foreach (var (reply, key) in new[] { (replies[1], (string?)Key), (replies[2], null) })
        {
            var result = reply["result"]!;
            Assert.NotEqual(true, (bool?)result["isError"]);
            var answer = result["structuredContent"]!;
            Assert.Equal(("unconfirmed", "unavailable"), ((string?)answer["outcome"], (string?)answer["reason"]));
            if (key is null) { Assert.True(Guid.TryParse((string?)answer["request"], out _)); } else { Assert.Equal(key, (string?)answer["request"]); }
        }
        Assert.Empty(conn.Ops);
    }

    // The host stopping after tool discovery leaves no connection to ask: the same hostUnavailable, not an isError text.
    [Fact]
    public async Task Read_send_receipt_reports_a_stopped_host_as_cli_send_status_does()
    {
        var conn = new Conn("agent:m/s", "sessions.read");
        var calls = 0;
        var replies = await RunAsync(() => Task.FromResult<IMcpConnection?>(calls++ == 0 ? conn : null),
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Call(2, "read_send_receipt", $$"""{"request":"{{Sent}}"}"""));
        var result = replies[1]["result"]!;
        Assert.NotEqual(true, (bool?)result["isError"]);
        var answer = result["structuredContent"]!;
        Assert.Equal(("error", "hostUnavailable", Sent, 3), ((string?)answer["outcome"], (string?)answer["code"], (string?)answer["request"], (int?)answer["exit_code"]));
        Assert.Empty(conn.Ops);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"request":"0F8FAD5B-D9CB-469F-A165-70867728950E"}""")]
    [InlineData("""{"request":"not-a-uuid"}""")]
    [InlineData("""{"request":"0f8fad5b-d9cb-469f-a165-70867728950e","session_id":"s"}""")]
    public async Task Read_send_receipt_refuses_a_bad_request_before_asking_the_host(string args)
    {
        var conn = new Conn("agent:m/s", "sessions.read");
        var replies = await RunAsync(With(conn), Call(2, "read_send_receipt", args));
        Assert.True((bool?)replies[0]["result"]!["isError"]);
        Assert.Empty(conn.Ops);
    }
}