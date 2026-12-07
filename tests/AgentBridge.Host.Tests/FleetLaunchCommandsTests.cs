using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetLaunchCommandsTests
{
    static readonly Guid Request = Guid.Parse("3f1c0a52-8d0e-4b8a-9a63-0c1e5f7a2b10");
    static readonly Guid Grant = Guid.Parse("b7e5a0de-4f3c-4a52-8e1f-2d9c6a1b7c33");
    static readonly Guid Session = Guid.Parse("e3d83a44-3d03-4e72-9f61-17d6b1cc897a");
    static FleetLaunchInput Input => new(1, Request, Grant, "SG Builder 266", "repo", "claude");
    static string[] Flags => ["fleet", "launch", "--request", Request.ToString(), "--grant", Grant.ToString(),
        "--name", Input.Name, "--workspace", "repo", "--agent", "claude"];
    static FleetLaunchReceipt Receipt(bool registered) => new(Request, Grant, 1,
        new(LaunchOutcome.Started) { Session = Session.ToString() }, "ask", registered, new(1, 2, 1), new(3, 10, 6));
    static MemoryStream PromptStream(string prompt, bool bom = false) =>
        new([.. bom ? Encoding.UTF8.GetPreamble() : [], .. Encoding.UTF8.GetBytes(prompt)]);
    static async Task<(int Exit, JsonElement Json, string Error)> Run(string[] args,
        Func<string, object?, Task<JsonElement>> call, string? token = "fixture", string input = "",
        Func<string, Stream>? openPromptFile = null, Func<Stream>? standardInput = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await FleetLaunchCommands.RunAsync(args, "unused", output, error, token, call, new StringReader(input),
            openPromptFile, standardInput);
        using var parsed = JsonDocument.Parse(output.ToString());
        return (exit, parsed.RootElement.Clone(), error.ToString());
    }

    [Theory]
    [InlineData("launched", 0)]
    [InlineData("queued", 7)]
    [InlineData("waiting-on-person", 8)]
    [InlineData("failed", 9)]
    public async Task Wait_returns_the_recorded_outcome_from_one_watch_without_resubmitting(string state, int exit)
    {
        var operations = new List<string>();
        var before = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var result = await Run([.. Flags, "--wait", "2"], (op, data) =>
        {
            operations.Add(op);
            if (op == LaunchWatch.Op)
            {
                var (request, deadline) = LaunchWatch.Read(JsonSerializer.SerializeToElement(data, ProtocolJson.Options));
                Assert.Equal(Request.ToString("D"), request);
                Assert.InRange(deadline, before.AddSeconds(2), DateTimeOffset.UtcNow.AddSeconds(2));
                return Task.FromResult(JsonSerializer.SerializeToElement(new AgentLaunchStatus(request, state,
                    state is "launched" or "waiting-on-person" ? Session.ToString("D") : null,
                    state == "failed" ? "process-exited" : null, before, before, null), ProtocolJson.Options));
            }
            var pending = Receipt(false) with { Result = new(LaunchOutcome.Unconfirmed), Permissions = null, Usage = null };
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)pending : new { }, ProtocolJson.Options));
        });
        Assert.Equal(exit, result.Exit);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LaunchProtocol.Launch, LaunchWatch.Op }, operations);
        Assert.Equal(state == "launched" ? "started" : state == "queued" ? "pending" : state,
            result.Json.GetProperty("outcome").GetString());
        Assert.Equal(state == "queued", result.Json.GetProperty("uncertain").GetBoolean());
        Assert.Equal(state == "launched", result.Json.GetProperty("registered").GetBoolean());
        Assert.Equal(state, result.Json.GetProperty("state").GetString());
        if (state is "launched" or "waiting-on-person")
        { Assert.Equal(Session.ToString("D"), result.Json.GetProperty("sessionId").GetString()); }
    }

    [Fact]
    public async Task Wait_has_a_ten_minute_default_and_works_with_json_input()
    {
        var before = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var result = await Run(["fleet", "launch", "--wait", "--json", "-"], (op, data) =>
        {
            if (op == LaunchWatch.Op)
            {
                var (request, deadline) = LaunchWatch.Read(JsonSerializer.SerializeToElement(data, ProtocolJson.Options));
                Assert.InRange(deadline, before.AddMinutes(10), DateTimeOffset.UtcNow.AddMinutes(10));
                return Task.FromResult(JsonSerializer.SerializeToElement(new AgentLaunchStatus(request, "queued",
                    null, null, before, before, null), ProtocolJson.Options));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(false) : new { }, ProtocolJson.Options));
        }, input: JsonSerializer.Serialize(Input, ProtocolJson.Options));
        Assert.Equal(7, result.Exit);
    }

    [Fact]
    public async Task Wait_stops_at_its_deadline_even_when_the_status_source_never_answers()
    {
        var watches = 0;
        var launches = 0;
        var never = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Run([.. Flags, "--wait", "1"], (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { launches++; }
            if (op == LaunchWatch.Op) { watches++; return never.Task; }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(false) : new { }, ProtocolJson.Options));
        });
        try
        {
            var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(7, result.Exit);
            Assert.Equal("pending", result.Json.GetProperty("outcome").GetString());
            Assert.True(result.Json.GetProperty("uncertain").GetBoolean());
            Assert.Equal(1, launches);
            Assert.Equal(1, watches);
        }
        finally { never.TrySetResult(JsonSerializer.SerializeToElement(new { })); }
    }

    [Theory]
    [InlineData("policy", 5)]
    [InlineData("bad-argument", 2)]
    [InlineData("unavailable", 6)]
    public async Task Wait_preserves_admission_refusals_without_watching(string reason, int exit)
    {
        var result = await Run([.. Flags, "--wait"], (op, _) =>
        {
            Assert.NotEqual(LaunchWatch.Op, op);
            var refused = new FleetLaunchReceipt(Request, Grant, 0, new(LaunchOutcome.Refused),
                null, false, null, null, reason);
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)refused : new { }, ProtocolJson.Options));
        });
        Assert.Equal(exit, result.Exit);
        Assert.Equal("refused", result.Json.GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("wrong-request")]
    [InlineData("missing-state")]
    [InlineData("invalid-session")]
    [InlineData("unknown-state")]
    public async Task Wait_keeps_invalid_watch_responses_pending_and_does_not_leak_peer_errors(string damage)
    {
        var now = DateTimeOffset.UtcNow;
        var result = await Run([.. Flags, "--wait"], (op, _) =>
        {
            if (op != LaunchWatch.Op)
            { return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch ? (object)Receipt(false) : new { }, ProtocolJson.Options)); }
            var status = JsonSerializer.SerializeToNode(new AgentLaunchStatus(Request.ToString("D"), "launched",
                Session.ToString("D"), null, now, now, null), ProtocolJson.Options)!.AsObject();
            if (damage == "wrong-request") { status["request"] = Guid.NewGuid().ToString("D"); }
            else if (damage == "missing-state") { status.Remove("state"); }
            else if (damage == "invalid-session") { status["session"] = "fixture-secret-do-not-print"; }
            else { status["state"] = "fixture-secret-do-not-print"; }
            return Task.FromResult(JsonSerializer.SerializeToElement(status));
        });
        Assert.Equal(7, result.Exit);
        Assert.Equal("pending", result.Json.GetProperty("outcome").GetString());
        Assert.False(result.Json.GetProperty("registered").GetBoolean());
        Assert.DoesNotContain("fixture-secret-do-not-print", result.Error);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("--wait")]
    public async Task Wait_rejects_invalid_durations_and_duplicate_switches_before_connecting(string value)
    {
        var result = await Run([.. Flags, "--wait", value], (_, _) => throw new Exception("must not connect"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false, 9)]
    [InlineData(true, 0)]
    public async Task Wait_returns_an_already_terminal_admission_without_an_extra_watch(bool started, int exit)
    {
        var result = await Run([.. Flags, "--wait"], (op, _) =>
        {
            Assert.NotEqual(LaunchWatch.Op, op);
            var receipt = started ? Receipt(true) : Receipt(false) with
            { Result = new(LaunchOutcome.Failed), Reason = "policy" };
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options));
        });
        Assert.Equal(exit, result.Exit);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Prompt_file_or_stdin_sends_the_whole_text_at_the_utf8_limit(bool file, bool multibyte, bool bom)
    {
        var prompt = multibyte ? new string('\u00e9', 8192) : new string('a', 16384);
        Assert.Equal(16384, Encoding.UTF8.GetByteCount(prompt));
        var opened = 0;
        var launches = 0;
        var result = await Run([.. Flags, "--prompt-file", file ? "fixture.txt" : "-"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal(Input with { Prompt = prompt }, Assert.IsType<FleetLaunchInput>(data));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        }, input: "must not use console decoding", openPromptFile: path =>
        {
            opened++;
            Assert.Equal("fixture.txt", path);
            return PromptStream(prompt, bom);
        }, standardInput: () => PromptStream(prompt, bom));
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
        Assert.Equal(file ? 1 : 0, opened);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Prompt_input_one_utf8_byte_over_the_limit_refuses_before_any_host_call(bool file, bool multibyte, bool bom)
    {
        var prompt = (multibyte ? new string('\u00e9', 8192) : new string('a', 16384)) + "b";
        Assert.Equal(16385, Encoding.UTF8.GetByteCount(prompt));
        var result = await Run([.. Flags, "--prompt-file", file ? "fixture.txt" : "-"],
            (_, _) => throw new Exception("must not connect"), input: "must not use console decoding",
            openPromptFile: _ => PromptStream(prompt, bom),
            standardInput: () => PromptStream(prompt, bom));
        Assert.Equal(2, result.Exit);
        Assert.Equal("refused", result.Json.GetProperty("outcome").GetString());
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
        Assert.Contains("stage=arguments reason=bad-argument", result.Error);
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
    }

    [Theory]
    [InlineData("--prompt", "inline")]
    [InlineData("--json", "-")]
    [InlineData("--prompt-file", "-")]
    public async Task Conflicting_prompt_sources_refuse_before_reading_or_connecting(string flag, string value)
    {
        string[] args = [.. flag == "--json" ? ["fleet", "launch"] : Flags, "--prompt-file", "fixture.txt", flag, value];
        var result = await Run(args,
            (_, _) => throw new Exception("must not connect"),
            openPromptFile: _ => throw new Exception("must not open"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0")]
    public async Task Invalid_prompt_paths_refuse_without_opening_the_file(string path)
    {
        var result = await Run([.. Flags, "--prompt-file", path],
            (_, _) => throw new Exception("must not connect"),
            openPromptFile: _ => throw new Exception("must not open"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prompt_file_or_stdin_preserves_line_breaks_and_supplementary_characters(bool file)
    {
        const string prompt = "first line\r\nsecond line\t\U0001f600";
        var launches = 0;
        var result = await Run([.. Flags, "--prompt-file", file ? "fixture.txt" : "-"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal(prompt, Assert.IsType<FleetLaunchInput>(data).Prompt);
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        }, input: "must not use console decoding", openPromptFile: _ => PromptStream(prompt),
            standardInput: () => PromptStream(prompt));
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("builder")]
    public async Task The_end_when_idle_switch_is_sent_as_true_in_the_launch_input(string? role)
    {
        FleetLaunchInput? sent = null;
        var result = await Run([.. Flags, .. role is null ? [] : new[] { "--display-role", role }, "--end-when-idle"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch) { sent = Assert.IsType<FleetLaunchInput>(data); }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal(Input with { DisplayRole = role, EndWhenIdle = true }, sent);
    }

    [Theory]
    [InlineData("--display-role lead")]
    [InlineData("--end-when-idle")]
    public async Task End_when_idle_for_a_lead_or_given_twice_refuses_without_contacting_the_host(string extra)
    {
        var result = await Run([.. Flags, "--end-when-idle", .. extra.Split(' ')], (_, _) => throw new Exception("must not connect"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Invalid_utf8_prompt_input_refuses_without_contacting_the_host(bool file, bool bom)
    {
        byte[] bytes = [.. bom ? Encoding.UTF8.GetPreamble() : [], 0xff];
        var result = await Run([.. Flags, "--prompt-file", file ? "fixture.txt" : "-"],
            (_, _) => throw new Exception("must not connect"),
            openPromptFile: _ => new MemoryStream(bytes), standardInput: () => new MemoryStream(bytes));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
    }

    [Theory]
    [InlineData("--request", "duplicate")]
    [InlineData("--unknown", "ignored")]
    public async Task Bad_flags_emit_one_object_without_contacting_the_host(string flag, string value)
    {
        var result = await Run([.. Flags, flag, value], (_, _) => throw new Exception("must not connect"));
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0")]
    public async Task Invalid_json_paths_emit_one_refusal_without_contacting_the_host(string path)
    {
        var calls = 0;
        var result = await Run(["fleet", "launch", "--json", path], (_, _) =>
        {
            calls++;
            throw new Exception("must not connect");
        });
        Assert.Equal(2, result.Exit);
        Assert.Equal("refused", result.Json.GetProperty("outcome").GetString());
        Assert.Equal("bad-argument", result.Json.GetProperty("reason").GetString());
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Valid_json_from_stdin_or_file_submits_once(bool file)
    {
        using var fixture = new Fixture();
        var json = JsonSerializer.Serialize(Input, ProtocolJson.Options);
        var path = Path.Combine(fixture.Root, "launch.json");
        if (file) { File.WriteAllText(path, json); }
        var launches = 0;
        var result = await Run(["fleet", "launch", "--json", file ? path : "-"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal(Input, Assert.IsType<FleetLaunchInput>(data));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)Receipt(true) : new { }, ProtocolJson.Options));
        }, input: json);
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("permissions")]
    [InlineData("resume")]
    [InlineData("displayRole")]
    [InlineData("request")]
    public async Task Strict_json_refuses_quoted_versions_unknown_modes_fields_and_missing_uuid(string field)
    {
        var json = JsonSerializer.SerializeToNode(Input, ProtocolJson.Options)!.AsObject();
        if (field == "request") { json.Remove(field); }
        else { json[field] = field == "version" ? "1" : field == "permissions" ? "bogus" : "unsupported"; }
        var result = await Run(["fleet", "launch", "--json", "-"], (_, _) => throw new Exception("must not connect"),
            input: json.ToJsonString());
        Assert.Equal(2, result.Exit);
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
    }

    [Theory]
    [InlineData(false, 7)]
    [InlineData(true, 0)]
    [InlineData(true, 0, true)]
    public async Task Only_started_and_registered_confirms_with_full_short_ids_and_durable_remaining(
        bool registered, int exit, bool zeroUsage = false)
    {
        var receipt = zeroUsage ? Receipt(registered) with { Usage = new(0, 0, 0) } : Receipt(registered);
        var result = await Run(Flags, (op, _) => Task.FromResult(JsonSerializer.SerializeToElement(
            op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options)));
        Assert.Equal(exit, result.Exit);
        Assert.Equal(Session.ToString(), result.Json.GetProperty("sessionId").GetString());
        Assert.Equal(Session.ToString("N")[..16], result.Json.GetProperty("session").GetString());
        Assert.Equal(registered ? "started" : "unconfirmed", result.Json.GetProperty("outcome").GetString());
        Assert.Equal(zeroUsage ? 3 : 2, result.Json.GetProperty("remaining").GetProperty("hour").GetInt32());
    }

    [Theory]
    [InlineData(null, "result")]
    [InlineData("result", "outcome")]
    [InlineData(null, "usage")]
    [InlineData("usage", "hourly")]
    [InlineData("usage", "daily")]
    [InlineData("usage", "live")]
    public async Task Receipt_fields_keep_protocol_case_insensitivity(string? parent, string field)
    {
        var receipt = JsonSerializer.SerializeToNode(Receipt(true), ProtocolJson.Options)!.AsObject();
        var fields = parent is null ? receipt : receipt[parent]!.AsObject();
        Assert.True(fields.Remove(field, out var value));
        fields.Add(field.ToUpperInvariant(), value);
        var launches = 0;
        var result = await Run(Flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { launches++; }
            return Task.FromResult(op == LaunchProtocol.Launch
                ? JsonSerializer.SerializeToElement(receipt) : JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal("started", result.Json.GetProperty("outcome").GetString());
        Assert.True(result.Json.GetProperty("registered").GetBoolean());
        Assert.Equal(2, result.Json.GetProperty("remaining").GetProperty("hour").GetInt32());
        Assert.Equal(1, launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lost_or_malformed_launch_response_is_uncertain_sanitized_and_never_retried(bool malformed)
    {
        var launches = 0;
        var result = await Run(Flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                if (!malformed) { throw new IOException("fixture-secret-do-not-print"); }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(7, result.Exit);
        Assert.Equal(1, launches);
        Assert.True(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.DoesNotContain("fixture-secret-do-not-print", result.Error);
    }

    [Theory]
    [InlineData("outcome")]
    [InlineData("usage")]
    [InlineData("empty-usage")]
    [InlineData("hourly")]
    [InlineData("daily")]
    [InlineData("live")]
    [InlineData("duplicate-outcome")]
    [InlineData("duplicate-usage")]
    public async Task Incomplete_receipts_after_submission_are_uncertain_without_invented_capacity(string missing)
    {
        var receipt = JsonNode.Parse(JsonSerializer.Serialize(Receipt(true), ProtocolJson.Options))!.AsObject();
        if (missing == "outcome") { receipt["result"]!.AsObject().Remove("outcome"); }
        else if (missing == "usage") { receipt.Remove("usage"); }
        else if (missing == "empty-usage") { receipt["usage"] = new JsonObject(); }
        else if (missing == "duplicate-outcome")
        {
            receipt["result"]!["outcome"] = "refused";
            receipt["result"]!["Outcome"] = "started";
        }
        else if (missing == "duplicate-usage") { receipt["usage"]!["Hourly"] = 0; }
        else { receipt["usage"]!.AsObject().Remove(missing); }
        var launches = 0;
        var result = await Run(Flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { launches++; }
            return Task.FromResult(op == LaunchProtocol.Launch
                ? JsonSerializer.SerializeToElement(receipt) : JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(1, launches);
        Assert.Equal(7, result.Exit);
        Assert.Equal("unconfirmed", result.Json.GetProperty("outcome").GetString());
        Assert.True(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.GetProperty("registered").GetBoolean());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
    }

    [Theory]
    [InlineData("policy", 5)]
    [InlineData("bad-argument", 2)]
    [InlineData("unavailable", 6)]
    public async Task Explicit_host_refusals_without_usage_keep_their_exit_mapping(string reason, int exit)
    {
        var receipt = new FleetLaunchReceipt(Request, Grant, 0, new(LaunchOutcome.Refused),
            null, false, null, null, reason);
        var launches = 0;
        var result = await Run(Flags, (op, _) =>
        {
            if (op == LaunchProtocol.Launch) { launches++; }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                op == LaunchProtocol.Launch ? (object)receipt : new { }, ProtocolJson.Options));
        });
        Assert.Equal(1, launches);
        Assert.Equal(exit, result.Exit);
        Assert.Equal("refused", result.Json.GetProperty("outcome").GetString());
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
    }

    [Fact]
    public async Task Auto_target_returns_the_chosen_machine_and_placement_reason()
    {
        var target = new string('a', 32);
        var launches = 0;
        var result = await Run([.. Flags, "--target", "auto"], (op, data) =>
        {
            if (op == LaunchProtocol.Launch)
            {
                launches++;
                Assert.Equal("auto", Assert.IsType<FleetLaunchInput>(data).Target);
            }
            var receipt = JsonSerializer.SerializeToNode(Receipt(true), ProtocolJson.Options)!.AsObject();
            receipt["target"] = target;
            receipt["placementReason"] = "Recommendation only; eligibility and load must be rechecked before an effect.";
            return Task.FromResult(op == LaunchProtocol.Launch
                ? JsonSerializer.SerializeToElement(receipt) : JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal(1, launches);
        Assert.Equal(target, result.Json.GetProperty("target").GetString());
        Assert.Contains("Recommendation", result.Json.GetProperty("placementReason").GetString());
    }

    [Fact]
    public async Task Host_and_launch_profiles_stay_distinct_and_prompt_is_sent_whole()
    {
        const string prompt = "first line\nsecond line";
        var result = await Run([.. Flags, "--profile", "receiver", "--launch-profile", "default", "--prompt", prompt, "--display-role", "builder"],
            (op, data) =>
            {
                if (op == LaunchProtocol.Launch)
                {
                    var sent = Assert.IsType<FleetLaunchInput>(data);
                    Assert.Equal("default", sent.LaunchProfile);
                    Assert.Equal(prompt, sent.Prompt);
                    Assert.Equal("builder", sent.DisplayRole);
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(op == LaunchProtocol.Launch
                    ? (object)Receipt(true) : new { }, ProtocolJson.Options));
            });
        Assert.Equal(0, result.Exit);
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData("fixture", 6)]
    public async Task Missing_caller_or_unavailable_pipe_emits_one_object_without_claiming_uncertainty(string? token, int exit)
    {
        var result = await Run(Flags, (_, _) => throw new IOException("fixture-secret-do-not-print"), token);
        Assert.Equal(exit, result.Exit);
        Assert.False(result.Json.GetProperty("uncertain").GetBoolean());
        Assert.False(result.Json.TryGetProperty("remaining", out _));
        Assert.DoesNotContain("fixture-secret-do-not-print", result.Error);
    }
}
