using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed class SendCommandsTests
{
    static readonly string[] Normal = ["send", "--machine", new string('3', 32), "--session", "agent_bridge_0123456789abcdef", "--text", "hello"];
    static readonly string[] ById = ["send", "--session-id", "0123456789abcdef", "--text-file", "-"];

    static JsonElement Found(string node = "agent_bridge_0123456789abcdef", string? sessionId = null, string? machine = null) =>
        JsonSerializer.SerializeToElement(new { result = "found", fleetScope = "fixture-account",
            session = new { node, sessionId, machine = machine ?? new string('3', 32), machineName = "display label",
                state = "idle", online = true, trust = "own-account" } });

    [Theory]
    [InlineData("delivered", 0)]
    [InlineData("refused", 1)]
    [InlineData("off", 1)]
    [InlineData("undeliverable", 1)]
    [InlineData("unconfirmed", 2)]
    [InlineData("queued", 6)]
    [InlineData("pending", 6)]
    public async Task Session_id_resolves_once_and_preserves_closed_delivery_outcomes(string outcome, int exit)
    {
        var calls = new List<string>();
        const string text = "  --literal\nsecond\tline\r\n";
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(exit, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, data) =>
        {
            calls.Add(op);
            var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
            if (op == "fleet.find") { Assert.Equal("0123456789abcdef", json.GetProperty("sessionId").GetString()); return Task.FromResult(Found()); }
            if (op == LiteAgentSend.Op)
            {
                Assert.Equal(new string('3', 32), json.GetProperty("machine").GetString());
                Assert.Equal("agent_bridge_0123456789abcdef", json.GetProperty("session").GetString());
                Assert.Equal(text, json.GetProperty("text").GetString());
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome, null,
                outcome == "off" ? "" : Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }, new StringReader(text)));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, "fleet.find", LiteAgentSend.Op }, calls);
        Assert.Equal(outcome, SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("notFound")]
    [InlineData("incomplete")]
    [InlineData("unverified")]
    public async Task Nonunique_or_unknown_ids_refuse_without_sending(string result)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            Assert.NotEqual(LiteAgentSend.Op, op);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { result }));
        }, new StringReader("hello")));
        var reply = SingleReply(output);
        Assert.Equal("refused", reply.GetProperty("outcome").GetString());
        Assert.Equal(result, reply.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("saved")]
    [InlineData("new-outcome")]
    [InlineData(null)]
    public async Task Lost_or_unknown_send_results_are_uncertain_never_outbox_saved_or_retried(string? outcome)
    {
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            if (op == "fleet.find") { return Task.FromResult(Found()); }
            if (op == LiteAgentSend.Op)
            {
                sends++;
                if (outcome is null) { throw new IOException("private detail"); }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome!, null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }, new StringReader("hello")));
        Assert.Equal(1, sends);
        Assert.Equal("unconfirmed", SingleReply(output).GetProperty("outcome").GetString());
        Assert.DoesNotContain("private detail", output + error.ToString());
    }

    [Theory]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef", "agent_bridge_0123456789abcdef", "01234567-89ab-cdef-0123-456789abcdef", 0)]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef", "agent_bridge_0123456789abcdef", null, 1)]
    [InlineData("0123456789abcdef", "agent_bridge_fedcba9876543210", null, 1)]
    [InlineData("0123456789abcdef", "agent_bridge_0123456789abcdef", null, 0)]
    public async Task Routing_requires_the_exact_published_id_and_device_pin(string id, string node, string? full, int exit)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = new[] { "send", "--session-id", id, "--machine", new string('3', 32), "--text", "hello" };
        Assert.Equal(exit, await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == "fleet.find") { return Task.FromResult(Found(node, full)); }
            if (op == LiteAgentSend.Op) { Assert.Equal(0, exit); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }));
        SingleReply(output);
    }

    [Theory]
    [InlineData("machine", "display name", true)]
    [InlineData("machine", "display name", false)]
    [InlineData("machine", "44444444444444444444444444444444", true)]
    [InlineData("trust", "unverified", true)]
    [InlineData("state", "dead", true)]
    [InlineData("online", false, true)]
    public async Task Malformed_untrusted_or_unpinned_matches_never_send(string field, object value, bool pinned)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var found = Found().Deserialize<Dictionary<string, JsonElement>>()!;
        var row = found["session"].Deserialize<Dictionary<string, JsonElement>>()!;
        row[field] = JsonSerializer.SerializeToElement(value);
        found["session"] = JsonSerializer.SerializeToElement(row);
        var args = pinned ? ById.Concat(["--machine", new string('3', 32)]).ToArray() : ById;
        Assert.Equal(1, await SendCommands.RunAsync(args,
            "unused", output, error, "fixture-only", (op, _) =>
            {
                Assert.NotEqual(LiteAgentSend.Op, op);
                return Task.FromResult(JsonSerializer.SerializeToElement(found));
            }, new StringReader("hello")));
        Assert.Equal("refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("agent.hello")]
    [InlineData("fleet.find")]
    public async Task Pre_send_failures_are_refused_not_uncertain(string failed)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, _) =>
        {
            Assert.NotEqual(LiteAgentSend.Op, op);
            return op == failed ? throw new IOException("private detail") : Task.FromResult(Found());
        }, new StringReader("hello")));
        Assert.Equal("refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData("fixture-only", 0)]
    [InlineData("fixture-only", 4097)]
    public async Task Missing_credentials_or_invalid_stdin_refuse_before_connecting(string? token, int length)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(ById, "unused", output, error, token,
            (_, _) => throw new Xunit.Sdk.XunitException("must not connect"), new StringReader(new string('x', length))));
        Assert.Equal("refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stdin_and_files_preserve_text_at_the_existing_limit(bool stdin)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        var text = new string('x', 4094) + "\r\n";
        try
        {
            if (!stdin) { await File.WriteAllTextAsync(path, text); }
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, await SendCommands.RunAsync([.. ById[..^1], stdin ? "-" : path], "unused", output, error,
                "fixture-only", (op, data) =>
                {
                    if (op == "fleet.find") { return Task.FromResult(Found()); }
                    if (op == LiteAgentSend.Op) { Assert.Equal(text, JsonSerializer.SerializeToElement(data).GetProperty("text").GetString()); }
                    return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
                }, new StringReader(text)));
            SingleReply(output);
        }
        finally { if (File.Exists(path)) { File.Delete(path); } }
    }

    [Fact]
    public async Task Piped_bytes_are_decoded_as_utf8_not_the_windows_console_code_page()
    {
        const string text = "\u00e9 \u6f22\u5b57 \ud83d\ude80\r\n";
        using var bytes = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await SendCommands.RunAsync(ById, "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == "fleet.find") { return Task.FromResult(Found()); }
            if (op == LiteAgentSend.Op) { Assert.Equal(text, JsonSerializer.SerializeToElement(data).GetProperty("text").GetString()); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }, standardInput: () => bytes));
        SingleReply(output);
    }

    [Theory]
    [InlineData("--session-id", "display name", "--text", "hello")]
    [InlineData("--session-id", "0123456789abcdef", "--text", "hello", "--text-file", "-")]
    [InlineData("--session-id", "0123456789abcdef", "--session", "agent_bridge_0123456789abcdef", "--text", "hello")]
    [InlineData("--session-id", "0123456789abcdef", "--session-id", "0123456789abcdef", "--text", "hello")]
    public async Task Conflicting_or_invalid_selectors_and_sources_never_connect(params string[] options)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await SendCommands.RunAsync(new[] { "send" }.Concat(options).ToArray(), "unused", output, error,
            "fixture-only", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
        Assert.Equal("refused", SingleReply(output).GetProperty("outcome").GetString());
    }

    static JsonElement SingleReply(StringWriter output)
    {
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        return JsonDocument.Parse(lines[0]).RootElement.Clone();
    }

    [Theory]
    [InlineData(false, "delivered", 0)]
    [InlineData(true, "pending", 6)]
    [InlineData(true, "queued", 6)]
    [InlineData(true, "unconfirmed", 2)]
    [InlineData(true, "refused", 1)]
    [InlineData(false, "off", 1)]
    [InlineData(false, "undeliverable", 1)]
    public async Task Send_authenticates_then_forwards_priority_without_claiming_delivery(bool urgent, string outcome, int exit)
    {
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = urgent ? Normal.Concat(["--urgent", "--reason", "release blocked"]).ToArray() : Normal;
        var result = await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, data) =>
        {
            calls.Add(op);
            if (op == LiteAgentSend.Op)
            {
                var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                Assert.Equal("hello", json.GetProperty("text").GetString());
                Assert.Equal(urgent ? "urgent" : "normal", json.GetProperty("priority").GetString());
                if (urgent) { Assert.Equal("release blocked", json.GetProperty("reason").GetString()); }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome, "public-code-fixture", Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        });
        Assert.Equal(exit, result);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
        Assert.DoesNotContain("fixture-only", output + error.ToString());
        using var reply = JsonDocument.Parse(output.ToString());
        Assert.Equal(outcome, reply.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("public-code-fixture", reply.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "private-discard-reason-fixture")]
    [InlineData(true, "private-discard-reason-fixture")]
    public async Task Discarded_is_terminal_json_without_private_code_or_another_send(bool urgent, string? code)
    {
        var request = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = urgent ? Normal.Concat(["--urgent", "--reason", "release blocked"]).ToArray() : Normal;
        var result = await SendCommands.RunAsync(args, "unused", output, error, "fixture-only", (op, data) =>
        {
            calls.Add(op);
            if (op == Ops.Hello) { Assert.Null(data); }
            if (op == AgentProtocol.Hello)
            {
                Assert.Equal("fixture-only", Assert.IsType<AgentHelloRequest>(data).Token);
            }
            if (op == LiteAgentSend.Op)
            {
                var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                Assert.Equal(new string('3', 32), json.GetProperty("machine").GetString());
                Assert.Equal("agent_bridge_0123456789abcdef", json.GetProperty("session").GetString());
                Assert.Equal("hello", json.GetProperty("text").GetString());
                Assert.Equal(urgent ? "urgent" : "normal", json.GetProperty("priority").GetString());
                Assert.Equal(urgent ? "release blocked" : null,
                    json.TryGetProperty("reason", out var reason) ? reason.GetString() : null);
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("discarded", code, request), ProtocolJson.Options));
        });
        Assert.Equal(2, result);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
        Assert.NotEmpty(output.ToString());
        using var reply = JsonDocument.Parse(output.ToString());
        Assert.Equal("discarded", reply.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(request, reply.RootElement.GetProperty("request").GetString());
        Assert.True(!reply.RootElement.TryGetProperty("code", out var emittedCode) || emittedCode.ValueKind == JsonValueKind.Null);
        Assert.Equal("", error.ToString());
        Assert.DoesNotContain("fixture-only", output + error.ToString());
        if (code is not null) { Assert.DoesNotContain(code, output + error.ToString()); }
    }

    [Theory]
    [InlineData("future-outcome", "12345678-1234-1234-1234-123456789abc")]
    [InlineData("discarded", "not-a-uuid")]
    [InlineData("discarded", null)]
    [InlineData("discarded", "")]
    [InlineData("discarded", "00000000-0000-0000-0000-000000000000")]
    public async Task Unknown_outcomes_and_invalid_discarded_requests_stay_uncertain_without_discarded_json_or_retry(string outcome, string? request)
    {
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only", (op, _) =>
        {
            calls.Add(op);
            var reply = new Dictionary<string, string> { ["outcome"] = outcome, ["code"] = "private-discard-reason-fixture" };
            if (request is not null) { reply["request"] = request; }
            return Task.FromResult(JsonSerializer.SerializeToElement(reply, ProtocolJson.Options));
        }));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
        using var failure = JsonDocument.Parse(output.ToString());
        Assert.Equal("unconfirmed", failure.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("unconfirmed", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal("", failure.RootElement.GetProperty("request").GetString());
        Assert.Contains("unconfirmed; do not resend; JsonException", error.ToString());
        Assert.DoesNotContain("fixture-only", output + error.ToString());
        Assert.DoesNotContain("private-discard-reason-fixture", output + error.ToString());
    }

    [Theory]
    [InlineData("--urgent")]
    [InlineData("--reason", "alone")]
    [InlineData("--urgent", "--urgent", "--reason", "duplicate")]
    [InlineData("--urgent", "--reason", " ")]
    [InlineData("--unknown", "value")]
    public async Task Invalid_options_never_connect(params string[] tail)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal.Concat(tail).ToArray(), "unused", output, error,
            "fixture-only", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
    }

    [Theory]
    [InlineData("--force is the flag to use", null)]
    [InlineData("--urgent=a=b", "--reason=why")]
    [InlineData("  text=a=b  ", "  reason=a=b  ")]
    public async Task Literal_text_and_reason_are_forwarded_verbatim(string text, string? reason)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var sends = 0;
        var args = Normal[..^2].Concat(["--text=" + text]);
        if (reason is not null) { args = args.Concat(["--urgent", "--reason=" + reason]); }
        Assert.Equal(0, await SendCommands.RunAsync(args.ToArray(), "unused", output, error, "fixture-only", (op, data) =>
        {
            if (op == LiteAgentSend.Op)
            {
                sends++;
                var json = JsonSerializer.SerializeToElement(data, ProtocolJson.Options);
                Assert.Equal(text, json.GetProperty("text").GetString());
                Assert.Equal(reason, json.TryGetProperty("reason", out var value) ? value.GetString() : null);
                Assert.Equal(reason is null ? "normal" : "urgent", json.GetProperty("priority").GetString());
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        }));
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData("--text")]
    [InlineData("--text", "--urgent", "--reason", "why")]
    [InlineData("--text=")]
    [InlineData("--text=hello", "--urgent", "--reason=")]
    [InlineData("--text=hello", "--urgent", "--reason")]
    [InlineData("--text=hello", "--urgent", "--reason", "--profile", "other")]
    [InlineData("--text=hello", "--text", "again")]
    [InlineData("--text", "hello", "--text=again")]
    [InlineData("--text=hello", "--urgent", "--reason=why", "--reason", "again")]
    [InlineData("--text=hello", "--urgent", "--reason", "why", "--reason=again")]
    [InlineData("--text=hello", "--reason=why")]
    public async Task Literal_forms_preserve_missing_value_validation_and_reject_duplicates(params string[] options)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal[..^2].Concat(options).ToArray(), "unused", output, error,
            "fixture-only", (_, _) => throw new Xunit.Sdk.XunitException("must not connect")));
    }

    [Fact]
    public async Task A_delivered_reply_without_a_request_id_stays_uncertain()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only",
            (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(new { outcome = "delivered" }))));
        Assert.Equal("unconfirmed", SingleReply(output).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(256, 0)]
    [InlineData(257, 2)]
    public async Task Urgent_reason_obeys_the_journal_bound(int length, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(expected, await SendCommands.RunAsync(Normal.Concat(["--urgent", "--reason", new string('x', length)]).ToArray(),
            "unused", output, error, "fixture-only", (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(
                new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options))));
    }

    [Fact]
    public async Task Losing_the_send_reply_is_uncertain_and_never_retried()
    {
        var sends = 0;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-only", (op, _) =>
        {
            if (op == LiteAgentSend.Op) { sends++; throw new IOException("private detail"); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        }));
        Assert.Equal(1, sends);
        Assert.Contains("unconfirmed", error.ToString());
        Assert.DoesNotContain("private detail", error.ToString());
    }

    [Theory]
    [InlineData("agent.send", "refused: badSession: session is agent_bridge_ and 16 lowercase hex digits", 2)]
    [InlineData("agent.send", "refused: auditUnwritable: the terminal agent audit outcome could not be written; the message may have been sent", 2)]
    [InlineData("agent.hello", "refused: expired credential", 1)]
    public async Task Host_refusals_preserve_the_reason_exit_code_and_delivery_warning(string stage, string reason, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var calls = new List<string>();
        var code = await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-credential", (op, _) =>
        {
            calls.Add(op);
            if (op == stage) { throw new HostErrorException(reason); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(expected, code);
        Assert.Equal(expected == 2 ? "unconfirmed" : "refused", SingleReply(output).GetProperty("outcome").GetString());
        Assert.Equal($"send: {(expected == 2 ? "unconfirmed; do not resend" : "not sent")}; {reason}{Environment.NewLine}", error.ToString());
        Assert.Equal(stage == AgentProtocol.Hello ? new[] { "hello", "agent.hello" } : ["hello", "agent.hello", "agent.send"], calls);
    }

    [Fact]
    public async Task Host_diagnostics_are_scrubbed_without_losing_the_refusal_reason()
    {
        const string credential = "abat1_fixture_credential_not_real";
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, await SendCommands.RunAsync(Normal, "unused", output, error, credential,
            (op, _) => op == LiteAgentSend.Op
                ? throw new HostErrorException($"refused: auditFailed:\u001b[31m audit unavailable\u001b[0m\n{credential}")
                : Task.FromResult(JsonSerializer.SerializeToElement(new { }))));
        Assert.Contains("refused: auditFailed: audit unavailable [redacted]", error.ToString());
        Assert.DoesNotContain(credential, error.ToString());
        Assert.DoesNotContain("\u001b", error.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("send: unconfirmed; do not resend; ", error.ToString());
    }

    [Theory]
    [InlineData("agent.hello", 1, "not sent")]
    [InlineData("agent.send", 2, "unconfirmed; do not resend")]
    public async Task Transport_failures_keep_conservative_warnings_without_exposing_exception_details(string stage, int expected, string warning)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(expected, await SendCommands.RunAsync(Normal, "unused", output, error, "fixture-credential",
            (op, _) => op == stage ? throw new TimeoutException("private transport detail")
                : Task.FromResult(JsonSerializer.SerializeToElement(new { }))));
        Assert.Equal($"send: {warning}; TimeoutException{Environment.NewLine}", error.ToString());
        Assert.Equal(expected == 2 ? "unconfirmed" : "refused", SingleReply(output).GetProperty("outcome").GetString());
    }
}
