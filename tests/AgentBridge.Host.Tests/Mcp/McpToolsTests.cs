using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Mcp;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// C3 PR7a: the tools of mcp/src/tools.mjs over a host's pipe, ported with the same outputs. The server (PR7b) validates arguments and
// frames them for MCP; these only turn a host's answers into the tools' results.
public sealed class McpToolsTests
{
    sealed class FakeHost : IMcpCalls
    {
        public readonly List<(string Op, JsonNode? Data)> Calls = [];
        public readonly List<TimeSpan?> Timeouts = [];
        public Func<string, JsonNode?, JsonNode?> Answer = (op, data) => new JsonObject();
        public Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            var node = data is null ? null : JsonSerializer.SerializeToNode(data, ProtocolJson.Options);
            Calls.Add((op, node));
            Timeouts.Add(timeout);
            return Task.FromResult(JsonSerializer.SerializeToElement(Answer(op, node)));
        }
    }

    static JsonObject Session(string id = "s1", string status = "idle", int turns = 1, string response = "hi") => new()
    {
        ["id"] = id, ["agent"] = "claude", ["title"] = "T", ["repository"] = "r", ["branch"] = "b", ["model"] = "m", ["status"] = status,
        ["statusSince"] = "2026-11-23T00:00:00Z", ["startedAt"] = "2026-11-23T00:00:00Z", ["updatedAt"] = "2026-11-23T00:00:01Z",
        ["cwd"] = "C:\\secret\\path", ["activity"] = new JsonObject { ["turnCount"] = turns, ["response"] = response }, ["question"] = "Q?",
    };

    [Fact]
    public async Task The_default_list_has_status_and_metadata_but_no_working_folder_and_content_adds_it()
    {
        var host = new FakeHost { Answer = (op, d) => new JsonObject { ["sessions"] = new JsonArray(Session()) } };
        var plain = (await McpTools.ListSessionsAsync(host, false))["sessions"]![0]!.AsObject();
        Assert.Equal(["id", "agent", "title", "repository", "branch", "model", "status", "statusSince", "startedAt", "updatedAt"], plain.Select(p => p.Key));
        var content = (await McpTools.ListSessionsAsync(host, true))["sessions"]![0]!.AsObject();
        Assert.Equal("C:\\secret\\path", (string?)content["cwd"]);
        Assert.NotNull(content["activity"]);
        Assert.Equal("Q?", (string?)content["question"]);
    }

    [Fact]
    public async Task The_list_follows_the_cursor_to_the_end_and_reports_held_discovery()
    {
        var host = new FakeHost
        {
            Answer = (op, d) => d?["cursor"] is null
                ? new JsonObject { ["sessions"] = new JsonArray(Session("a")), ["next"] = "c2", ["discoveryHeld"] = new JsonObject { ["reason"] = "capacity", ["agents"] = new JsonArray("copilot") } }
                : new JsonObject { ["sessions"] = new JsonArray(Session("b")) },
        };
        var result = await McpTools.ListSessionsAsync(host, false);
        Assert.Equal(["a", "b"], result["sessions"]!.AsArray().Select(s => (string?)s!["id"]));
        Assert.Equal("capacity", (string?)result["discoveryHeld"]?["reason"]);
        Assert.Equal("copilot", (string?)result["discoveryHeld"]?["agents"]?[0]);
        Assert.Equal("c2", (string?)host.Calls[1].Data!["cursor"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_list_over_five_hundred_sessions_reads_every_remaining_page(bool content)
    {
        var host = new FakeHost
        {
            Answer = (_, data) => data?["cursor"] is null
                ? new JsonObject { ["sessions"] = new JsonArray(Enumerable.Range(0, 500).Select(i => (JsonNode)Session($"s{i}")).ToArray()), ["next"] = "remaining" }
                : new JsonObject { ["sessions"] = new JsonArray(Session("s500")) },
        };
        var result = await McpTools.ListSessionsAsync(host, content);
        Assert.Equal(501, result["sessions"]!.AsArray().Count);
        Assert.Equal("s500", (string?)result["sessions"]![500]!["id"]);
        Assert.Equal("remaining", (string?)host.Calls[1].Data!["cursor"]);
        Assert.All(host.Calls, call => Assert.Equal("sessions.list", call.Op));
        Assert.Equal(content, result["sessions"]![500]!["cwd"] is not null);
    }

    [Theory]
    [InlineData("""{"sessions":[],"next":"again"}""")]
    [InlineData("""{"sessions":[],"next":42}""")]
    [InlineData("""{"sessions":[],"next":""}""")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"sessions":[null]}""")]
    [InlineData("""{"sessions":[],"discoveryHeld":true}""")]
    public async Task A_bad_continuation_never_becomes_a_successful_partial_list(string continuation)
    {
        var hostCalls = 0;
        var host = new FakeHost
        {
            Answer = (_, data) => data?["cursor"] is null
                ? new JsonObject { ["sessions"] = new JsonArray(Session()), ["next"] = "again" }
                : hostCalls++ == 0 ? JsonNode.Parse(continuation) : throw new McpToolException("cursor replay"),
        };
        await Assert.ThrowsAsync<McpToolException>(() => McpTools.ListSessionsAsync(host, false));
        Assert.Equal(2, host.Calls.Count);
    }

    [Theory]
    [InlineData(McpFailure.Refused)]
    [InlineData(McpFailure.Unavailable)]
    public async Task A_failed_later_page_does_not_return_the_sessions_already_read(McpFailure failure)
    {
        var host = new FakeHost
        {
            Answer = (_, data) => data?["cursor"] is null
                ? new JsonObject { ["sessions"] = new JsonArray(Session()), ["next"] = "expired" }
                : throw new McpToolException("page unavailable", failure),
        };
        var error = await Assert.ThrowsAsync<McpToolException>(() => McpTools.ListSessionsAsync(host, false));
        Assert.Equal(failure, error.Kind);
        Assert.Equal(2, host.Calls.Count);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("hold")]
    public async Task Pages_with_changed_snapshot_evidence_are_not_reported_as_one_complete_list(string changed)
    {
        var host = new FakeHost
        {
            Answer = (_, data) => data?["cursor"] is null
                ? new JsonObject { ["sessions"] = new JsonArray(Session("a")), ["revision"] = 1, ["next"] = "changed", ["discoveryHeld"] = JsonNode.Parse("""{"reason":"capacity","agents":["copilot"]}""") }
                : new JsonObject { ["sessions"] = new JsonArray(Session("b")), ["revision"] = changed == "revision" ? 2 : 1,
                    ["discoveryHeld"] = JsonNode.Parse(changed == "hold" ? """{"reason":"changed","agents":["codex"]}""" : """{"reason":"capacity","agents":["copilot"]}""") },
        };
        var error = await Assert.ThrowsAsync<McpToolException>(() => McpTools.ListSessionsAsync(host, false));
        Assert.Contains("incomplete", error.Message);
        Assert.Equal(2, host.Calls.Count);
    }

    [Fact]
    public void The_turn_marker_moves_with_the_turn_count_and_response_and_is_sixteen_hex_digits()
    {
        var a = McpTools.TurnMarker(Session(turns: 1, response: "x"));
        Assert.Matches("^[0-9a-f]{16}$", a);
        Assert.NotEqual(a, McpTools.TurnMarker(Session(turns: 2, response: "x")));
        Assert.NotEqual(a, McpTools.TurnMarker(Session(turns: 1, response: "y")));
        Assert.Equal(McpTools.TurnMarker(new JsonObject()), McpTools.TurnMarker(new JsonObject { ["activity"] = new JsonObject() }));
    }

    [Fact]
    public async Task A_read_without_since_is_done_when_not_working_and_a_missing_session_is_not_found()
    {
        var host = new FakeHost { Answer = (op, d) => Session() };
        var read = await McpTools.ReadSessionAsync(host, "s1", null, 0);
        Assert.True((bool?)read["done"]);
        Assert.Equal("hi", (string?)read["response"]);
        Assert.Equal(McpTools.TurnMarker(Session()), (string?)read["since"]);
        host.Answer = (op, d) => new JsonObject { ["missing"] = true };
        var gone = await McpTools.ReadSessionAsync(host, "s1", null, 0);
        Assert.False((bool?)gone["found"]);
        Assert.False((bool?)gone["done"]);
    }

    [Fact]
    public async Task A_read_with_the_since_of_the_unchanged_turn_never_hands_back_a_stale_answer()
    {
        var host = new FakeHost { Answer = (op, d) => Session() };
        var stale = await McpTools.ReadSessionAsync(host, "s1", McpTools.TurnMarker(Session()), 0);
        Assert.False((bool?)stale["done"]);
        Assert.Equal("", (string?)stale["response"]);
    }

    [Fact]
    public async Task A_read_that_waits_polls_until_the_turn_moves_and_stops_working()
    {
        var polls = 0;
        var since = McpTools.TurnMarker(Session(turns: 1));
        var host = new FakeHost { Answer = (op, d) => ++polls < 3 ? Session(status: "working", turns: 1) : Session(status: "idle", turns: 2, response: "new") };
        var read = await McpTools.ReadSessionAsync(host, "s1", since, 60, _ => Task.CompletedTask);
        Assert.True((bool?)read["done"]);
        Assert.Equal("new", (string?)read["response"]);
        Assert.Equal(3, polls);
    }

    [Fact]
    public async Task A_native_launch_maps_permissions_and_remembers_its_result()
    {
        var host = new FakeHost { Answer = (op, d) => JsonSerializer.SerializeToNode(new FleetLaunchReceipt(
            Guid.Parse((string)d!["request"]!), Guid.Empty, 0, new(LaunchOutcome.Started) { Session = "s9" },
            "allowAll", true, null, null), ProtocolJson.Options) };
        var ledger = new McpTools.LaunchLedger();
        var answer = await McpTools.LaunchAsync(host, ledger, new JsonObject { ["prompt"] = "go", ["permissions"] = "Allow all", ["agent"] = "claude", ["workspace"] = "App" });
        var data = host.Calls.Single().Data!;
        Assert.Equal(Guid.Empty.ToString("D"), (string?)data["grant"]);
        Assert.Equal("allowAll", (string?)data["permissions"]);
        Assert.Equal("go", (string?)data["prompt"]);
        Assert.Equal("s9", (string?)answer["session"]);
        Assert.Equal("started", (string?)ledger.Read((string)answer["request"]!)["outcome"]);
        Assert.Equal("unknown", (string?)ledger.Read("never-made")["status"]);
    }

    [Fact]
    public async Task A_launch_the_host_refuses_is_a_refused_outcome_and_an_explicit_request_key_is_kept()
    {
        var host = new FakeHost { Answer = (op, d) => throw new McpToolException("not allowed", McpFailure.Refused) };
        var options = new JsonObject { ["request"] = "my-key", ["agent"] = "claude", ["workspace"] = "App" };
        var answer = await McpTools.LaunchAsync(host, new McpTools.LaunchLedger(), options);
        Assert.Equal("refused", (string?)answer["outcome"]);
        Assert.Equal("my-key", (string?)answer["request"]);
        var repeated = await McpTools.LaunchAsync(host, new McpTools.LaunchLedger(), options);
        Assert.Equal((string?)answer["launch_request"], (string?)repeated["launch_request"]);
        Assert.All(host.Calls, call => Assert.Equal("session.launch", call.Op));
    }

    // #9088: a Copilot account refusal tells an MCP caller its validated cause beside the code; a token-shaped one is dropped.
    [Theory]
    [InlineData("COPILOT_GITHUB_TOKEN on Lab was rejected by GitHub (401): it is expired or revoked", true)]
    [InlineData("COPILOT_GITHUB_TOKEN ghp_abc on Lab was rejected by GitHub (401)", false)]
    public async Task A_copilot_account_refusal_shows_its_cause_as_detail(string cause, bool shown)
    {
        var host = new FakeHost { Answer = (op, d) => JsonSerializer.SerializeToNode(new FleetLaunchReceipt(
            Guid.Parse((string)d!["request"]!), Guid.Empty, 0, new(LaunchOutcome.Refused, cause), null, false, null, null, "copilot-account"),
            ProtocolJson.Options) };
        var answer = await McpTools.LaunchAsync(host, new McpTools.LaunchLedger(), new JsonObject { ["agent"] = "copilot", ["workspace"] = "App" });
        Assert.Equal(("refused", "copilot-account"), ((string?)answer["outcome"], (string?)answer["reason"]));
        Assert.Equal(shown ? cause : null, (string?)answer["detail"]);
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("empty")]
    [InlineData("missing-outcome")]
    public async Task A_lost_or_malformed_native_launch_receipt_is_unconfirmed_and_never_retried(string fault)
    {
        var host = new FakeHost { Answer = (_, data) => fault switch
        {
            "lost" => throw new McpToolException("lost", McpFailure.Unavailable),
            "missing-outcome" => new JsonObject { ["request"] = data!["request"]!.DeepClone(),
                ["grant"] = Guid.Empty.ToString("D"), ["result"] = new JsonObject(), ["registered"] = true },
            _ => new JsonObject()
        } };
        var answer = await McpTools.LaunchAsync(host, new McpTools.LaunchLedger(),
            new JsonObject { ["agent"] = "claude", ["workspace"] = "App" });
        Assert.Equal("unconfirmed", (string?)answer["outcome"]);
        Assert.False((bool?)answer["registered"]);
        // Never launched again: one launch, then one watch by its request id (a watch never launches) that settled nothing.
        Assert.Equal(["session.launch", "fleet.launch.watch"], host.Calls.Select(c => c.Op));
        Assert.Equal((string?)host.Calls[0].Data!["request"], (string?)host.Calls[1].Data!["request"]);
        Assert.NotNull(host.Calls[1].Data!["watchUntil"]);
    }

    // Chief (Dec 15): a launch held past the pipe default, or answered unconfirmed, is followed by its request id; a late registration
    // reports started. The watch's own refusal (a reason code) leaves it unconfirmed; the launch's recorded refusal (none) is refused.
    [Theory]
    [InlineData("started")]
    [InlineData("watch-refused")]
    [InlineData("recorded-refusal")]
    public async Task An_unconfirmed_launch_is_followed_by_its_request_id_and_a_late_start_is_reported_started(string watched)
    {
        var host = new FakeHost();
        host.Answer = (op, d) =>
        {
            if (op == "session.launch") { throw new McpToolException("The host did not answer session.launch in time.", McpFailure.Unavailable); }
            var request = Guid.Parse((string)d!["request"]!);
            return JsonSerializer.SerializeToNode(watched switch
            {
                "started" => new FleetLaunchReceipt(request, Guid.Empty, 0, new(LaunchOutcome.Started) { Session = "35ad5a6b" }, "ask", true, null, null),
                "watch-refused" => new FleetLaunchReceipt(request, Guid.Empty, 0, new(LaunchOutcome.Refused), null, false, null, null, "scope"),
                _ => new FleetLaunchReceipt(request, Guid.Empty, 0, new(LaunchOutcome.Refused, "this request was refused already"), null, false, null, null),
            }, ProtocolJson.Options);
        };
        var answer = await McpTools.LaunchAsync(host, new McpTools.LaunchLedger(),
            new JsonObject { ["request"] = "shimcheck", ["agent"] = "copilot", ["workspace"] = "App", ["headless"] = true });
        Assert.Equal(["session.launch", "fleet.launch.watch"], host.Calls.Select(c => c.Op));
        Assert.Equal(AgentBridge.Host.Lite.FleetRemoteLaunchSender.CallerWait, host.Timeouts[0]);
        Assert.Equal(watched switch { "started" => "started", "watch-refused" => "unconfirmed", _ => "refused" }, (string?)answer["outcome"]);
        Assert.Equal(watched == "started", (bool?)answer["registered"]);
        Assert.Equal(watched == "started" ? "35ad5a6b" : null, (string?)answer["session"]);
        if (watched == "watch-refused") { Assert.Contains("did not answer", (string?)answer["reason"]); }
    }

    // Owner (Dec 15): end_agent_session ends any session, here or on another of the account's machines (the host's remote route), and a
    // working one only with force; the host decides, the tool passes the pin and the flag through.
    [Theory]
    [InlineData(null, false)]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    public async Task An_end_passes_the_machine_pin_and_force_through_to_the_hosts_fleet_end(string? machine, bool force)
    {
        var host = new FakeHost { Answer = (_, d) => new JsonObject { ["request"] = d!["request"]!.DeepClone(), ["grant"] = Guid.Empty.ToString("D"),
            ["generation"] = 0, ["outcome"] = "refused", ["reason"] = "working" } };
        var answer = await McpTools.EndAsync(host, "11111111-1111-4111-8111-111111111111", null, default, machine, force);
        var (op, data) = host.Calls.Single();
        Assert.Equal(("fleet.end", machine, force ? true : null), (op, (string?)data!["target"], (bool?)data["force"]));
        Assert.Equal(("refused", "working", machine), ((string?)answer["outcome"], (string?)answer["reason"], (string?)answer["machine"]));
        Assert.Equal(machine is null ? null : TimeSpan.FromSeconds(45), host.Timeouts[0]);
        Assert.Null(answer["next"]);
        // #9129: a refusal with a known cause says what to check next.
        host.Answer = (_, d) => new JsonObject { ["request"] = d!["request"]!.DeepClone(), ["grant"] = Guid.Empty.ToString("D"), ["generation"] = 0, ["outcome"] = "refused", ["reason"] = "scope" };
        Assert.Equal(FleetEndCommands.Hint("scope"), (string?)(await McpTools.EndAsync(host, "11111111-1111-4111-8111-111111111111", null, default, machine, force))["next"]);
        // A remote end that timed out is unconfirmed at the host: the tool says unknown, to resend the same request.
        host.Answer = (_, d) => new JsonObject { ["request"] = d!["request"]!.DeepClone(), ["grant"] = Guid.Empty.ToString("D"), ["generation"] = 0, ["outcome"] = "unconfirmed", ["reason"] = "unavailable" };
        Assert.Equal("unknown", (string?)(await McpTools.EndAsync(host, "11111111-1111-4111-8111-111111111111", "22222222-2222-4222-8222-222222222222", default, machine, force))["outcome"]);
    }

    // Owner (Dec 15): launch_agent_session resumes a stored session by its id, with no workspace, as fleet launch --resume.
    [Fact]
    public async Task A_launch_resumes_a_stored_session_with_no_workspace()
    {
        var host = new FakeHost { Answer = (op, d) => JsonSerializer.SerializeToNode(new FleetLaunchReceipt(
            Guid.Parse((string)d!["request"]!), Guid.Empty, 0, new(LaunchOutcome.Started) { Session = "s9" }, "ask", true, null, null), ProtocolJson.Options) };
        var answer = await McpTools.LaunchAsync(host, new McpTools.LaunchLedger(), new JsonObject { ["agent"] = "copilot", ["resume"] = "s9" });
        var data = host.Calls.Single().Data!;
        Assert.Equal(("s9", "", "started"), ((string?)data["resume"], (string?)data["workspace"], (string?)answer["outcome"]));
    }

    [Fact]
    public async Task The_launch_ledger_keeps_the_last_two_hundred()
    {
        var ledger = new McpTools.LaunchLedger();
        for (var i = 0; i < 201; i++) { ledger.Remember($"r{i}", new JsonObject { ["outcome"] = "x" }); }
        Assert.Equal("unknown", (string?)ledger.Read("r0")["status"]);
        Assert.Equal("x", (string?)ledger.Read("r200")["outcome"]);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Options_and_usage_are_the_hosts_answers_unchanged()
    {
        var host = new FakeHost { Answer = (op, d) => new JsonObject { ["op"] = op } };
        Assert.Equal("launch.options", (string?)(await McpTools.LaunchOptionsAsync(host))["op"]);
        Assert.Equal("usage.get", (string?)(await McpTools.UsageAsync(host))["op"]);
    }

    const string Machine = "0123456789abcdef0123456789abcdef", Node = "agent_bridge_0123456789abcdef";

    // R2 (#6866): send_to_agent_session by role resolves the seat holder through fleet.find { role }, as CLI send --role.
    [Fact]
    public async Task A_send_by_role_finds_the_holder_by_role_and_sends_to_its_node()
    {
        var finds = new List<JsonNode?>();
        var host = new FakeHost
        {
            Answer = (op, d) =>
            {
                if (op == "fleet.find")
                {
                    finds.Add(d);
                    return JsonNode.Parse($$$"""{"result":"found","fleetScope":"account","session":{"node":"{{{Node}}}","sessionId":"01234567-89ab-cdef-0123-456789abcdef","machine":"{{{Machine}}}","state":"idle","online":true,"trust":"own-account"}}""")!.AsObject();
                }
                return new JsonObject { ["outcome"] = "delivered", ["code"] = null, ["request"] = Guid.NewGuid().ToString("D") };
            },
        };
        var sent = await McpTools.SendAsync(host, null, null, "hello", role: "chief");
        Assert.Equal(2, finds.Count);
        Assert.All(finds, f => Assert.Equal("chief", (string?)f!["role"]));
        Assert.Equal(Node, (string?)host.Calls.Single(c => c.Op == "agent.send").Data!["session"]);
        Assert.Equal("chief", (string?)sent["role"]);
        Assert.Equal(0, (int?)sent["exit_code"]);
    }
    [Fact]
    public async Task A_send_asks_the_local_host_for_agent_send_once_and_returns_its_outcome_and_request()
    {
        var request = Guid.NewGuid().ToString("D");
        var host = new FakeHost { Answer = (op, d) => new JsonObject { ["outcome"] = "delivered", ["code"] = null, ["request"] = request } };
        var sent = await McpTools.SendAsync(host, Machine, Node, "hello");
        var call = host.Calls.Single();
        Assert.Equal("agent.send", call.Op);
        Assert.Equal(Machine, (string?)call.Data!["machine"]);
        Assert.Equal(Node, (string?)call.Data!["session"]);
        Assert.Equal("hello", (string?)call.Data!["text"]);
        Assert.Equal("delivered", (string?)sent["outcome"]);
        Assert.Equal(request, (string?)sent["request"]);
        Assert.Null(sent["code"]);
    }

    [Theory]
    [InlineData("refused", "tooLargeToVerify")]
    [InlineData("refused", "notSameAccount")]
    [InlineData("refused", "notPeer")]
    [InlineData("undeliverable", "that machine is offline; nothing was queued")]
    [InlineData("off", null)]
    [InlineData("queued", null)]
    [InlineData("pending", null)]
    public async Task A_send_hands_the_caller_the_outcome_and_code_the_host_verb_returned(string outcome, string? code)
    {
        var host = new FakeHost { Answer = (op, d) => new JsonObject { ["outcome"] = outcome, ["code"] = code, ["request"] = outcome == "off" ? "" : Guid.NewGuid().ToString("D") } };
        var sent = await McpTools.SendAsync(host, Machine, Node, "x");
        Assert.Equal(outcome, (string?)sent["outcome"]);
        Assert.Equal(code, (string?)sent["code"]);
        Assert.Single(host.Calls);
    }

    [Theory]
    [InlineData(true, "refused", 1)]
    [InlineData(false, "unconfirmed", 2)]
    public async Task A_busy_MCP_send_returns_after_one_attempt_and_requires_evidence_to_claim_refused(bool nothingSent, string outcome, int exit)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var host = new FakeHost { Answer = (op, d) => new JsonObject { ["outcome"] = "refused", ["code"] = "busy",
            ["request"] = Guid.NewGuid().ToString("D"), ["nothingSent"] = nothingSent ? true : null } };
        var sent = await McpTools.SendAsync(host, Machine, Node, "hello", cancel.Token);
        Assert.Equal(outcome, (string?)sent["outcome"]);
        Assert.Equal("busy", (string?)sent["code"]);
        Assert.Equal(exit, (int?)sent["exit_code"]);
        Assert.Single(host.Calls);
    }

    [Fact]
    public async Task A_send_the_host_refuses_carries_its_code_and_a_lost_answer_is_unconfirmed_and_never_resent()
    {
        var refusing = new FakeHost { Answer = (op, d) => throw new McpToolException("refused: textTooLong: text is over 4096 characters", McpFailure.Refused) };
        var refused = await McpTools.SendAsync(refusing, Machine, Node, "x");
        Assert.Equal("unconfirmed", (string?)refused["outcome"]);
        Assert.Equal("textTooLong", (string?)refused["code"]);
        Assert.Equal(2, (int?)refused["exit_code"]);
        var unavailable = new FakeHost { Answer = (op, d) => throw new McpToolException("refused: agent.send isn't available on this host", McpFailure.Refused) };
        Assert.Equal("unconfirmed", (string?)(await McpTools.SendAsync(unavailable, Machine, Node, "x"))["code"]);
        var lost = new FakeHost { Answer = (op, d) => throw new McpToolException("did not answer", McpFailure.Unavailable) };
        var unconfirmed = await McpTools.SendAsync(lost, Machine, Node, "x");
        Assert.Equal("unconfirmed", (string?)unconfirmed["outcome"]);
        Assert.Single(lost.Calls);
        var unaudited = new FakeHost { Answer = (op, d) => throw new McpToolException("refused: auditUnwritable: the terminal agent audit outcome could not be written; the message may have been sent", McpFailure.Refused) };
        var maybeSent = await McpTools.SendAsync(unaudited, Machine, Node, "x");
        Assert.Equal("unconfirmed", (string?)maybeSent["outcome"]);
        Assert.Equal("auditUnwritable", (string?)maybeSent["code"]);
    }

    [Fact]
    public async Task A_bad_machine_is_refused_before_any_host_call_even_if_it_contains_uncertainty_words()
    {
        // The refusal quotes the caller's machine value, so those words alone cannot mean the message left.
        var echo = AgentBridge.Host.Lite.AgentLiteSender.MachineRefusal("may have been sent", "badMachine", "must be an exact device ID; names never route");
        var host = new FakeHost { Answer = (op, d) => throw new McpToolException(echo, McpFailure.Refused) };
        var sent = await McpTools.SendAsync(host, "may have been sent", Node, "x");
        Assert.Equal("refused", (string?)sent["outcome"]);
        Assert.Equal("invalidArgument", (string?)sent["code"]);
        Assert.Equal(2, (int?)sent["exit_code"]);
        Assert.Empty(host.Calls);
    }

    const string Session1 = "11111111-1111-4111-8111-111111111111";

    [Fact]
    public async Task End_sends_fleet_end_with_no_grant_and_a_fresh_request_and_returns_the_outcome()
    {
        var host = new FakeHost { Answer = (op, d) => new JsonObject { ["outcome"] = "ended" } };
        var end = await McpTools.EndAsync(host, Session1, null);
        Assert.Equal("ended", (string?)end["outcome"]);
        var sent = host.Calls.Single().Data!;
        Assert.Equal("fleet.end", host.Calls.Single().Op);
        Assert.Equal(1, (int?)sent["version"]);
        Assert.Equal("00000000-0000-0000-0000-000000000000", (string?)sent["grant"]);
        Assert.Equal(Session1, (string?)sent["session"]);
        Assert.True(Guid.TryParse((string?)sent["request"], out _));
        Assert.Equal((string?)sent["request"], (string?)end["request"]);
    }

    [Fact]
    public async Task End_keeps_the_callers_request_a_host_refusal_carries_its_reason_and_a_lost_answer_is_unknown()
    {
        var refused = new FakeHost { Answer = (op, d) => new JsonObject { ["outcome"] = "refused", ["reason"] = "scope" } };
        var r = await McpTools.EndAsync(refused, Session1, "22222222-2222-4222-8222-222222222222");
        Assert.Equal("refused", (string?)r["outcome"]);
        Assert.Equal("scope", (string?)r["reason"]);
        Assert.Equal("22222222-2222-4222-8222-222222222222", (string?)r["request"]);
        var lost = new FakeHost { Answer = (op, d) => throw new McpToolException("did not answer", McpFailure.Unavailable) };
        var u = await McpTools.EndAsync(lost, Session1, "22222222-2222-4222-8222-222222222222");
        Assert.Equal("unknown", (string?)u["outcome"]);
        Assert.Equal("22222222-2222-4222-8222-222222222222", (string?)u["request"]);
        var denied = new FakeHost { Answer = (op, d) => throw new McpToolException("not allowed", McpFailure.Refused) };
        Assert.Equal("refused", (string?)(await McpTools.EndAsync(denied, Session1, null))["outcome"]);
    }

    sealed class ConnHost(params string[] caps) : IMcpConnection
    {
        public string? Principal => "p";
        public bool IsOpen => true;
        public bool Has(string capability) => caps.Contains(capability);
        public Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new JsonObject { ["outcome"] = "refused", ["reason"] = "policy" }));
    }

    // #10155/#10240/#10503: a caller below read+reply+launch is pointed at the Chief, never at adoption, which a launched session cannot use.
    [Fact]
    public async Task End_refused_for_policy_points_a_lower_scope_caller_at_the_chief_not_at_adoption()
    {
        var low = await McpTools.EndAsync(new ConnHost("sessions.read", "sessions.reply"), Session1, null);
        Assert.Equal("policy", (string?)low["reason"]);
        Assert.DoesNotContain("adopt", (string?)low["next"]);
        Assert.Contains("read+reply+launch", (string?)low["next"]);
        Assert.Contains("Chief", (string?)low["next"]);
        Assert.Null((await McpTools.EndAsync(new ConnHost("sessions.launch"), Session1, null))["next"]);
        var plain = new FakeHost { Answer = (op, d) => new JsonObject { ["outcome"] = "refused", ["reason"] = "policy" } };
        Assert.Null((await McpTools.EndAsync(plain, Session1, null))["next"]);
    }
}
