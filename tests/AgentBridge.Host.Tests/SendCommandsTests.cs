using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed class SendCommandsTests
{
    static readonly string[] Normal = ["send", "--machine", new string('3', 32), "--session", "agent_bridge_0123456789abcdef", "--text", "hello"];

    [Theory]
    [InlineData(false, "delivered", 0)]
    [InlineData(true, "pending", 6)]
    [InlineData(true, "queued", 6)]
    [InlineData(true, "unconfirmed", 2)]
    [InlineData(true, "refused", 1)]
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
            return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply(outcome, null, Guid.NewGuid().ToString("D")), ProtocolJson.Options));
        });
        Assert.Equal(exit, result);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
        Assert.DoesNotContain("fixture-only", output + error.ToString());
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
        Assert.Equal("", output.ToString());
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
}
