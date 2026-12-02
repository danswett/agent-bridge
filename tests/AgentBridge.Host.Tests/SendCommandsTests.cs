using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed class SendCommandsTests
{
    static readonly string[] Send = ["send", "--machine", new string('a', 32), "--session", "agent_bridge_0123456789abcdef", "--text", "hello"];

    [Fact]
    public void Urgent_CLI_carries_the_exact_reason_and_plain_send_stays_normal()
    {
        Assert.Equal("normal", SendCommands.Parse(Send).Input.Priority);
        var parsed = SendCommands.Parse([.. Send, "--urgent", "--reason", "stop stale work", "--profile", "receiver"]);
        Assert.Equal(("receiver", "urgent", "stop stale work"), (parsed.Profile, parsed.Input.Priority, parsed.Input.Reason));
    }

    [Theory]
    [InlineData("--urgent")]
    [InlineData("--reason", "no urgent flag")]
    [InlineData("--urgent", "--reason", " ")]
    [InlineData("--urgent", "--urgent")]
    public void Invalid_urgent_flags_fail_before_opening_a_pipe(params string[] flags) =>
        Assert.Throws<ArgumentException>(() => SendCommands.Parse([.. Send, .. flags]));

    [Theory]
    [InlineData("agent.send", "refused: badSession: session is agent_bridge_ and 16 lowercase hex digits", 7)]
    [InlineData("agent.send", "refused: auditUnwritable: the terminal agent audit outcome could not be written; the message may have been sent", 7)]
    [InlineData("agent.hello", "refused: expired credential", 2)]
    public async Task Host_refusals_preserve_the_reason_exit_code_and_delivery_warning(string stage, string reason, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = (string[])Send.Clone();
        args[4] = "invalid-session";
        var input = SendCommands.Parse(args).Input;
        var calls = new List<string>();
        var code = await SendCommands.ExecuteAsync(input, "fixture-credential", output, error, (op, data) =>
        {
            calls.Add(op);
            if (op == LiteAgentSend.Op) { Assert.Equal("invalid-session", Assert.IsType<LiteSendInput>(data).Session); }
            if (op == stage) { throw new HostErrorException(reason); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(expected, code);
        Assert.Equal("", output.ToString());
        Assert.Equal($"send: {reason}; {(expected == 7 ? "delivery may have occurred; do not resend" : "nothing sent")}{Environment.NewLine}", error.ToString());
        Assert.Equal(stage == AgentProtocol.Hello ? new[] { "hello", "agent.hello" } : ["hello", "agent.hello", "agent.send"], calls);
    }

    [Fact]
    public async Task Host_diagnostics_are_scrubbed_without_losing_the_refusal_reason()
    {
        const string credential = "abat1_fixture_credential_not_real";
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(7, await SendCommands.ExecuteAsync(SendCommands.Parse(Send).Input, credential, output, error,
            (op, _) => op == LiteAgentSend.Op
                ? throw new HostErrorException($"refused: auditFailed:\u001b[31m audit unavailable\u001b[0m\n{credential}")
                : Task.FromResult(JsonSerializer.SerializeToElement(new { }))));
        Assert.Contains("refused: auditFailed: audit unavailable [redacted]", error.ToString());
        Assert.DoesNotContain(credential, error.ToString());
        Assert.DoesNotContain("\u001b", error.ToString(), StringComparison.Ordinal);
        Assert.EndsWith($"delivery may have occurred; do not resend{Environment.NewLine}", error.ToString());
    }

    [Theory]
    [InlineData("delivered", 0)]
    [InlineData("pending", 6)]
    [InlineData("queued", 6)]
    [InlineData("unconfirmed", 7)]
    [InlineData("refused", 1)]
    public async Task Send_results_keep_their_json_and_exit_codes(string outcome, int expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var reply = new LiteSendReply(outcome, null, "request");
        Assert.Equal(expected, await SendCommands.ExecuteAsync(SendCommands.Parse(Send).Input, "fixture-credential", output, error,
            (op, _) => Task.FromResult(JsonSerializer.SerializeToElement(op == LiteAgentSend.Op ? (object)reply : new { }, ProtocolJson.Options))));
        Assert.Equal(reply, JsonSerializer.Deserialize<LiteSendReply>(output.ToString(), ProtocolJson.Options));
        Assert.Equal("", error.ToString());
    }

    [Theory]
    [InlineData("agent.hello", 2, "nothing sent")]
    [InlineData("agent.send", 7, "delivery may have occurred; do not resend")]
    public async Task Transport_failures_keep_conservative_warnings_without_exposing_exception_details(string stage, int expected, string warning)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(expected, await SendCommands.ExecuteAsync(SendCommands.Parse(Send).Input, "fixture-credential", output, error,
            (op, _) => op == stage ? throw new TimeoutException("private transport detail")
                : Task.FromResult(JsonSerializer.SerializeToElement(new { }))));
        Assert.Equal($"send: TimeoutException; {warning}{Environment.NewLine}", error.ToString());
        Assert.Equal("", output.ToString());
    }
}
