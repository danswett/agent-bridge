using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using Xunit;

public sealed class SessionsFindCommandTests
{
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_pending_form_remains_findable_by_id_or_exact_name(bool byName)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var row = Session.Replace("idle", "awaitingAnswer", StringComparison.Ordinal);
        var snapshot = JsonSerializer.SerializeToElement(new
        {
            sessions = new[] { new { node = Node, machine = Device, state = "awaitingAnswer", name = "Builder", machineOnline = true } },
            machines = new[] { new { machine = Device, state = "online", complete = true } },
        });
        var code = await SessionsFindCommands.ExecuteAsync(
            ["sessions", "find", byName ? "--name" : "--session-id", byName ? "Builder" : Node, "--json"],
            output, error, "fixture-token", (op, _) => Task.FromResult(op == "fleet.list" ? snapshot
                : Json(op == "fleet.find" ? "{\"result\":\"found\",\"fleetScope\":\"account\",\"session\":" + row + "}" : "{}")));
        Assert.Equal(0, code);
        Assert.Contains("awaitingAnswer", output.ToString());
        Assert.Equal("", error.ToString());
    }

    // R2 (#6866): find by catalog role asks fleet.find { role } and matches the holder's published ID.
    [Fact]
    public async Task A_role_finds_its_seat_holder_and_a_bad_role_never_connects()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var row = Session.Replace("\"state\"", $"\"sessionId\":\"{Uuid}\",\"state\"", StringComparison.Ordinal);
        var code = await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--role", "chief", "--json"], output, error, "fixture-token", (op, data) =>
        {
            if (op != "fleet.find") { return Task.FromResult(Json("{}")); }
            var sent = JsonSerializer.SerializeToElement(data);
            Assert.Equal("chief", sent.GetProperty("role").GetString());
            Assert.False(sent.TryGetProperty("sessionId", out _));
            return Task.FromResult(Json("{\"result\":\"found\",\"fleetScope\":\"account\",\"session\":" + row + "}"));
        });
        Assert.Equal(0, code);
        Assert.Contains(Node, output.ToString());

        var other = row.Replace("1234567890abcdef\",\"machine\":\"aaaaaaaa", "1234567890abcdef\",\"machine\":\"bbbbbbbb", StringComparison.Ordinal).Replace("aaaaaaaaaaaaaaaaaaaaaaaa\"", "bbbbbbbbbbbbbbbbbbbbbbbb\"", StringComparison.Ordinal);
        Assert.Equal(4, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--role", "chief", "--json"], output, error, "fixture-token", (op, _) =>
            Task.FromResult(op != "fleet.find" ? Json("{}") : Json("{\"result\":\"ambiguous\",\"fleetScope\":\"account\",\"candidates\":[" + row + "," + other + "]}"))));

        foreach (var args in new[] { new[] { "sessions", "find", "--role", "not a role" }, ["sessions", "find", "--role", "chief", "--session-id", Node] })
        {
            Assert.Equal(2, await SessionsFindCommands.ExecuteAsync(args, output, error, "fixture-token", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
        }
    }
    // #6866: --role-id names the seat itself; a non-canonical ID or a second selector never connects.
    [Fact]
    public async Task A_role_id_finds_that_seats_holder_and_a_bad_one_never_connects()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var seat = RoleSeatId.For("chief");
        var row = Session.Replace("\"state\"", $"\"sessionId\":\"{Uuid}\",\"state\"", StringComparison.Ordinal);
        Assert.Equal(0, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--role-id", seat, "--json"], output, error, "fixture-token", (op, data) =>
        {
            if (op != "fleet.find") { return Task.FromResult(Json("{}")); }
            var sent = JsonSerializer.SerializeToElement(data);
            Assert.Equal(seat, sent.GetProperty("roleId").GetString());
            Assert.False(sent.TryGetProperty("role", out _));
            return Task.FromResult(Json("{\"result\":\"found\",\"fleetScope\":\"account\",\"session\":" + row + "}"));
        }));
        Assert.Contains(Node, output.ToString());
        foreach (var args in new[] { new[] { "sessions", "find", "--role-id", seat.ToUpperInvariant() }, ["sessions", "find", "--role-id", seat, "--role", "chief"], ["sessions", "find", "--role-id", seat, "--session-id", Node] })
        {
            Assert.Equal(2, await SessionsFindCommands.ExecuteAsync(args, output, error, "fixture-token", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
        }
    }
    static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);
    const string Node = "agent_bridge_1234567890abcdef";
    const string Device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Uuid = "12345678-90ab-cdef-1111-111111111111";
    const string Session = """{"node":"agent_bridge_1234567890abcdef","machine":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","machineName":"VM-A","state":"idle","online":true,"trust":"own-account"}""";

    [Fact]
    public async Task Name_index_assembles_all_pages_and_keeps_every_duplicate_candidate()
    {
        var row = Json($$"""{"node":"{{Node}}","machine":"{{Device}}","name":"Shared","state":"idle","machineOnline":true}""");
        var other = Json(row.GetRawText().Replace(Node, "agent_bridge_fedcba0987654321", StringComparison.Ordinal));
        var calls = 0;
        var snapshot = await FleetListCommands.ReadAsync((op, data) =>
        {
            Assert.Equal(FleetList.Op, op);
            var index = calls++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                machines = new[] { new { machine = Device, state = "online", complete = true } },
                sessions = new[] { index == 0 ? row : other },
                page = new { snapshot = "snapshot", index, count = 2, rows = 2, next = index == 0 ? "next" : null },
            }));
        });
        Assert.Equal(2, calls);
        Assert.Equal(2, snapshot.Names.Find("Shared").Count());
        Assert.Empty(snapshot.Names.Find("shared"));
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(4, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--name", "Shared", "--json"],
            output, error, "fixture-token", (op, _) => Task.FromResult(op == FleetList.Op
                ? JsonSerializer.SerializeToElement(new { machines = snapshot.Machines, sessions = snapshot.Sessions }) : Json("{}"))));
        var result = Json(output.ToString());
        Assert.Equal("ambiguous", result.GetProperty("result").GetString());
        Assert.Equal(new[] { Node, "agent_bridge_fedcba0987654321" },
            result.GetProperty("candidates").EnumerateArray().Select(candidate => candidate.GetProperty("node").GetString()));
        Assert.Contains("ambiguous", error.ToString());
    }

    [Theory]
    [InlineData("missing", false, 3), InlineData("missing", true, 3)]
    [InlineData("local", false, 0), InlineData("local", true, 0)]
    [InlineData("relay", false, 0), InlineData("relay", true, 0)]
    [InlineData("both", false, 4), InlineData("both", true, 4)]
    public async Task Exact_names_return_one_none_or_all_ambiguous_local_and_relay_candidates(string scope, bool json, int expected)
    {
        const string name = "SG Lead", peer = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string peerNode = "agent_bridge_fedcba0987654321", peerId = "fedcba09-8765-4321-2222-222222222222";
        var local = new
        {
            node = Node,
            sessionId = Uuid,
            machine = Device,
            state = "idle",
            displayRole = "lead",
            name = scope is "local" or "both" ? name : "Other",
            machineOnline = true
        };
        var relay = new
        {
            node = peerNode,
            sessionId = peerId,
            machine = peer,
            state = "working",
            displayRole = "lead",
            name = scope is "relay" or "both" ? name : "Other",
            machineOnline = true
        };
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = new List<string> { "sessions", "find", "--name", name };
        if (json) { args.Add("--json"); }
        var code = await SessionsFindCommands.ExecuteAsync(args, output, error, "fixture-token", (op, data) =>
        {
            calls.Add(op);
            Assert.Contains(op, new[] { "hello", "agent.hello", "fleet.list" });
            if (op != "fleet.list") { return Task.FromResult(Json("{}")); }
            var request = JsonSerializer.SerializeToElement(data);
            Assert.Equal("content", request.GetProperty("include").GetString());
            Assert.Empty(request.GetProperty("page").EnumerateObject());
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                machines = new[] { new { machine = Device, state = "online", complete = true },
                    new { machine = peer, state = "online", complete = true } },
                sessions = new[] { local, relay }
            }));
        });
        Assert.Equal(expected, code);
        Assert.Equal(new[] { "hello", "agent.hello", "fleet.list" }, calls);
        if (json)
        {
            var result = Json(output.ToString());
            Assert.Equal(expected switch { 0 => "found", 3 => "notFound", _ => "ambiguous" }, result.GetProperty("result").GetString());
            var candidates = expected switch
            {
                0 => new[] { result.GetProperty("session") },
                4 => result.GetProperty("candidates").EnumerateArray().ToArray(),
                _ => []
            };
            Assert.Equal(scope == "both" ? 2 : expected == 0 ? 1 : 0, candidates.Length);
            Assert.Equal(expected switch { 0 => new[] { "result", "session" }, 4 => ["candidates", "result"], _ => ["result"] },
                result.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            foreach (var candidate in candidates)
            {
                var isLocal = candidate.GetProperty("machine").GetString() == Device;
                Assert.Equal(isLocal ? Node : peerNode, candidate.GetProperty("node").GetString());
                Assert.Equal(isLocal ? Uuid : peerId, candidate.GetProperty("sessionId").GetString());
                Assert.Equal(isLocal ? "idle" : "working", candidate.GetProperty("state").GetString());
                Assert.Equal("lead", candidate.GetProperty("displayRole").GetString());
                Assert.Equal(name, candidate.GetProperty("name").GetString());
            }
            if (scope == "both")
            { Assert.Equal(new[] { Device, peer }, candidates.Select(c => c.GetProperty("machine").GetString())); }
        }
        else
        {
            var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(scope == "both" ? 2 : expected == 0 ? 1 : 0, lines.Length);
            if (scope is "local" or "both") { Assert.Contains(Node, output.ToString()); Assert.Contains(Device, output.ToString()); }
            if (scope is "relay" or "both") { Assert.Contains(peerNode, output.ToString()); Assert.Contains(peer, output.ToString()); }
        }
        if (expected == 0) { Assert.Empty(error.ToString()); }
        else { Assert.Contains(expected == 3 ? "notFound" : "ambiguous", error.ToString()); }
    }

    [Theory, InlineData(""), InlineData("SG\nLead"), InlineData("SG|Lead")]
    public async Task Invalid_name_selectors_are_refused_without_contacting_the_host(string name)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var calls = 0;
        var code = await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--name", name], output, error,
            "fixture-token", (op, _) => { calls++; return Task.FromResult(Json(op == "fleet.find"
                ? "{\"result\":\"found\",\"fleetScope\":\"account\",\"session\":" + Session + "}" : "{}")); });
        Assert.Equal(2, code);
        Assert.Equal(0, calls);
        Assert.Contains("refused:", error.ToString());
        Assert.Contains(JsonSerializer.Serialize(name), error.ToString());
    }

    [Theory, InlineData("unknown"), InlineData("stale")]
    public async Task Id_refusals_name_the_id_and_never_retry_or_resolve_a_name(string reason)
    {
        const string id = "agent_bridge_fedcba0987654321";
        using var output = new StringWriter();
        using var error = new StringWriter();
        var finds = 0;
        var code = await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", id], output, error,
            "fixture-token", (op, _) => { if (op == "fleet.find") { finds++; throw new HostErrorException($"refused: sessionId {id} is {reason}"); }
                return Task.FromResult(Json("{}")); });
        Assert.Equal(5, code);
        Assert.Equal(1, finds);
        Assert.Contains(id, error.ToString());
        Assert.Contains("refused:", error.ToString());
        Assert.Equal("", output.ToString());
    }

    [Theory]
    [InlineData("""{"result":"found","fleetScope":"account","session":SESSION}""", 0)]
    [InlineData("""{"result":"ambiguous","fleetScope":"account","candidates":[SESSION,SESSION]}""", 4)]
    [InlineData("""{"result":"notFound","fleetScope":"account"}""", 5)]
    [InlineData("""{"result":"offline","fleetScope":"account"}""", 5)]
    [InlineData("""{"result":"found","session":{}}""", 6)]
    [InlineData("""{"result":"found","fleetScope":"account","session":{}}""", 6)]
    [InlineData("""{"result":"unknown","fleetScope":"account"}""", 6)]
    [InlineData("""{"result":"ambiguous","fleetScope":"account","candidates":[SESSION]}""", 6)]
    [InlineData("""{"result":"found","fleetScope":"account","session":SESSION_BAD_TRUST}""", 5)]
    [InlineData("""{"result":"found","fleetScope":"account","session":SESSION_DEAD}""", 6)]
    [InlineData("""{"result":"found","fleetScope":"account","session":SESSION_WRONG_MACHINE}""", 6)]
    public async Task Results_have_explicit_exit_codes_and_json_matches(string response, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var calls = new List<string>();
        var code = await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", Node, "--machine", Device, "--json"],
            output, error, "fixture-token", (op, data) =>
            {
                calls.Add(op);
                if (op == "fleet.find")
                {
                    var request = JsonSerializer.SerializeToElement(data);
                    Assert.Equal(Node, request.GetProperty("sessionId").GetString());
                    Assert.Equal(Device, request.GetProperty("machine").GetString());
                    Assert.False(request.TryGetProperty("name", out _));
                    Assert.False(request.TryGetProperty("machineName", out _));
                }
                return Task.FromResult(op == "fleet.find" ? Json(response
                    .Replace("SESSION_WRONG_MACHINE", Session.Replace(Device, new string('b', 32), StringComparison.Ordinal), StringComparison.Ordinal)
                    .Replace("SESSION_BAD_TRUST", Session.Replace("own-account", "verified", StringComparison.Ordinal), StringComparison.Ordinal)
                    .Replace("SESSION_DEAD", Session.Replace("idle", "dead", StringComparison.Ordinal), StringComparison.Ordinal)
                    .Replace("SESSION", Session, StringComparison.Ordinal))
                    : Json("""{"machine":"local","protocol":1}"""));
            });
        Assert.Equal(expected, code);
        Assert.Equal(new[] { "hello", "agent.hello", "fleet.find" }, calls);
        var result = Json(output.ToString());
        if (expected is 0 or 4)
        {
            var matches = result.GetProperty("matches");
            Assert.Equal(expected == 0 ? 1 : 2, matches.GetArrayLength());
            Assert.Equal("VM-A", matches[0].GetProperty("machine").GetString());
            Assert.Equal(new[] { "machine", "node", "state" }, matches[0].EnumerateObject().Select(p => p.Name).Order());
        }
        if (expected == 6) { Assert.Contains("fleet.find response", error.ToString()); }
    }

    [Theory]
    [InlineData("fleet.find", "refused: off: killed", 5)]
    [InlineData("fleet.find", "refused: off: disabled", 5)]
    [InlineData("fleet.find", "refused: notSameAccount: other account", 5)]
    [InlineData("fleet.find", "registry-get: HTTP 503 unavailable", 6)]
    [InlineData("agent.hello", "refused: credential outside its session", 5)]
    [InlineData("hello", "HTTP 502", 6)]
    public async Task Refusals_and_transient_host_errors_keep_the_stage_and_reason(string stage, string reason, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", Node],
            output, error, "fixture-token", (op, _) => op == stage ? throw new HostErrorException(reason)
                : Task.FromResult(Json("{}")));
        Assert.Equal(expected, code);
        Assert.Contains(stage, error.ToString());
        Assert.Contains(reason, error.ToString());
        Assert.DoesNotContain("notFound", error.ToString());
    }

    [Fact]
    public async Task Ambiguous_plain_output_names_every_candidate_machine()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var response = "{\"result\":\"ambiguous\",\"fleetScope\":\"account\",\"candidates\":[" + Session + ","
            + Session.Replace("VM-A", "VM-B", StringComparison.Ordinal) + "]}";
        Assert.Equal(4, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", Node], output, error,
            "fixture-token", (op, _) => Task.FromResult(Json(op == "fleet.find" ? response : "{}"))));
        Assert.Contains("VM-A", output.ToString());
        Assert.Contains("VM-B", output.ToString());
        Assert.Contains("ambiguous", error.ToString());
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public async Task A_profile_option_used_as_a_name_is_not_a_profile_flag(int arrangement)
    {
        var args = new[]
        {
            new[] { "sessions", "find", "--name", "--profile" },
            ["sessions", "find", "--name", "--profile", "--profile", "work"],
            ["sessions", "find", "--profile", "work", "--name", "--profile"]
        }[arrangement];
        using var output = new StringWriter(); using var error = new StringWriter();
        LocalEndpoint? endpoint = null;
        var root = Path.Combine(Path.GetTempPath(), "find-profile-fixture");
        var code = await SessionsFindCommands.RunAsync(args, root, output, error, value =>
        {
            endpoint = value;
            throw new HostNotRunningException("fixture connect");
        });
        Assert.Equal(6, code);
        Assert.Equal(LocalEndpoint.For(Path.Combine(root, args.Length == 4 ? "default" : "work")), endpoint);
        Assert.Contains("fixture connect", error.ToString());
    }

    [Theory]
    [InlineData("--profile"), InlineData("--profile", "work", "--profile", "other")]
    [InlineData("--profile", "../invalid")]
    public async Task Invalid_profile_options_are_refused_before_connecting(params string[] options)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(2, await SessionsFindCommands.RunAsync(["sessions", "find", "--name", "--profile", .. options],
            Path.GetTempPath(), output, error, _ => throw new Exception("must not connect")));
        Assert.Contains("usage:", error.ToString());
    }

    [Theory]
    [InlineData(false, "--name", "--json")]
    [InlineData(true, "--name", "--json", "--json")]
    [InlineData(false, "--session-id", Node, "--profile", "--json")]
    [InlineData(true, "--session-id", Node, "--profile", "--json", "--json")]
    [InlineData(true, "--session-id", Node, "--json")]
    public async Task An_unreachable_pipe_uses_the_parsed_output_mode_and_reports_the_underlying_reason(bool json, params string[] options)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await SessionsFindCommands.RunAsync(["sessions", "find", .. options],
            Path.GetTempPath(), output, error, _ => throw new HostNotRunningException("host unavailable", new TimeoutException("pipe deadline")));
        Assert.Equal(6, code);
        Assert.Contains("connect", error.ToString());
        Assert.Contains("pipe deadline", error.ToString());
        if (json)
        {
            var result = Json(output.ToString());
            Assert.Equal("error", result.GetProperty("result").GetString());
            Assert.Equal("connect", result.GetProperty("stage").GetString());
            Assert.Contains("pipe deadline", result.GetProperty("reason").GetString());
        }
        else { Assert.Equal("", output.ToString()); }
    }

    [Theory, InlineData("Old name", null), InlineData("12345678", null), InlineData(" Copilot: 1234567890abcdef Status ", null), InlineData(Node, "VM-A")]
    public async Task Invalid_id_or_named_machine_selectors_never_open_a_pipe(string id, string? machine)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = new List<string> { "sessions", "find", "--session-id", id };
        if (machine is not null) { args.AddRange(["--machine", machine]); }
        Assert.Equal(2, await SessionsFindCommands.RunAsync(args, Path.GetTempPath(), output, error,
            _ => throw new Exception("must not connect")));
        Assert.Contains("refused:", error.ToString());
        Assert.Contains(id, error.ToString());
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    public async Task Returned_successors_and_unpublished_uuids_cannot_retarget(bool ambiguous, bool full)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var id = full ? Uuid : Node;
        var wrong = full ? Session : Session.Replace(Node, "agent_bridge_fedcba0987654321", StringComparison.Ordinal);
        var response = ambiguous ? "{\"result\":\"ambiguous\",\"fleetScope\":\"account\",\"candidates\":[" + Session + "," + wrong + "]}"
            : "{\"result\":\"found\",\"fleetScope\":\"account\",\"session\":" + wrong + "}";
        Assert.Equal(5, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", id], output, error,
            "fixture-token", (op, _) => Task.FromResult(Json(op == "fleet.find" ? response : "{}"))));
        Assert.Equal("", output.ToString());
        Assert.Contains(id, error.ToString());
    }

    [Fact]
    public async Task A_device_pin_survives_a_display_rename_and_uuid_is_explicitly_bound()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var row = Session.Replace("VM-A", "Renamed", StringComparison.Ordinal).Replace("\"node\":", $"\"sessionId\":\"{Uuid}\",\"node\":", StringComparison.Ordinal);
        Assert.Equal(0, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", Uuid, "--machine", Device], output, error,
            "fixture-token", (op, _) => Task.FromResult(Json(op == "fleet.find" ? "{\"result\":\"found\",\"fleetScope\":\"account\",\"session\":" + row + "}" : "{}"))));
        Assert.Contains(Node, output.ToString());
        Assert.Contains("Renamed", output.ToString());
    }
}
