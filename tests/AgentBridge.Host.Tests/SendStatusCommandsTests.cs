using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// #6861: send status reads agent.receipt for the caller's own send and never sends text; only a proved refusal reads as refused.
public sealed class SendStatusCommandsTests
{
    const string Request = "0f8fad5b-d9cb-469f-a165-70867728950e";

    static async Task<(int Exit, JsonElement Reply, string Error, List<string> Calls)> Run(string[] args, Func<string, object?, JsonElement> answer, string? token = "fixture-only")
    {
        var calls = new List<string>();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await SendStatusCommands.RunAsync(args, "unused", output, error, token, (op, data) =>
        {
            calls.Add(op);
            return Task.FromResult(answer(op, data));
        });
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return (exit, JsonDocument.Parse(Assert.Single(lines)).RootElement.Clone(), error.ToString(), calls);
    }

    static string? Code(JsonElement reply) => reply.TryGetProperty("code", out var code) ? code.GetString() : null;

    [Theory]
    [InlineData("delivered", null, "delivered", null, 0)]
    [InlineData("pending", null, "queued", null, 6)]
    [InlineData("queued", null, "queued", null, 6)]
    [InlineData("refused", "notPeer", "refused", "notPeer", 1)]
    // A refusal with no code is not the receiver's proof that nothing was typed.
    [InlineData("refused", null, "unknown", null, 2)]
    [InlineData("unknown", "lookup:timeout", "unknown", "lookup:timeout", 2)]
    [InlineData("unknown", null, "unknown", null, 2)]
    [InlineData("in-flight", null, "unknown", "in-flight", 2)]
    [InlineData("unconfirmed", null, "unknown", "unconfirmed", 2)]
    public async Task Send_status_reports_the_receipt_with_the_send_exit_codes(string host, string? hostCode, string outcome, string? code, int exit)
    {
        object? asked = null;
        var run = await Run(["send", "status", "--request", Request], (op, data) =>
        {
            if (op == LiteAgentReceipt.Op) { asked = data; }
            return JsonSerializer.SerializeToElement(new LiteReceiptReply(host, hostCode, Request), ProtocolJson.Options);
        });
        Assert.Equal((exit, outcome, code, Request), (run.Exit, run.Reply.GetProperty("outcome").GetString(), Code(run.Reply), run.Reply.GetProperty("request").GetString()));
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentReceipt.Op }, run.Calls);
        Assert.Equal(Request, JsonSerializer.SerializeToElement(asked).GetProperty("request").GetString());
    }

    [Theory]
    [InlineData("refused: unknownRequest: this credential has no unconfirmed send with that request id", "unknown", "unknownRequest", 2)]
    [InlineData("refused: auditUnwritable: the agent audit log could not be written; nothing was asked", "error", "auditUnwritable", 3)]
    [InlineData("refused: agent.receipt isn't available on this host", "error", "unavailable", 3)]
    [InlineData(null, "error", "hostUnavailable", 3)]
    public async Task A_lookup_the_host_refuses_is_never_read_as_a_refused_send(string? refusal, string outcome, string code, int exit)
    {
        var run = await Run(["send", "status", "--request", Request], (op, _) => op != LiteAgentReceipt.Op ? default
            : refusal is null ? throw new IOException("pipe closed") : throw new HostErrorException(refusal));
        Assert.Equal((exit, outcome, code, Request), (run.Exit, run.Reply.GetProperty("outcome").GetString(), Code(run.Reply), run.Reply.GetProperty("request").GetString()));
    }

    // An answer for another request, or none the host could have meant (a success with no result, or a non-object), is unreadable: unknown.
    [Theory]
    [InlineData("another")]
    [InlineData("missing")]
    [InlineData("array")]
    public async Task An_unreadable_answer_is_unknown(string answer)
    {
        var run = await Run(["send", "status", "--request", Request], (op, _) => op != LiteAgentReceipt.Op ? default : answer switch
        {
            "another" => JsonSerializer.SerializeToElement(new LiteReceiptReply("delivered", null, Guid.NewGuid().ToString("D")), ProtocolJson.Options),
            "missing" => default,
            _ => JsonSerializer.SerializeToElement(new[] { "delivered" }),
        });
        Assert.Equal((2, "unknown", AgentLiteSender.LookupBadAnswer), (run.Exit, run.Reply.GetProperty("outcome").GetString(), Code(run.Reply)));
    }

    [Theory]
    [InlineData("--request", "not-a-uuid")]
    [InlineData("--request", "0F8FAD5B-D9CB-469F-A165-70867728950E")]
    [InlineData("--request", Request, "--request", Request)]
    [InlineData("--request", Request, "--text", "hello")]
    [InlineData("--profile", "default")]
    [InlineData("--request")]
    public async Task Bad_arguments_ask_nothing(params string[] flags)
    {
        var run = await Run(["send", "status", .. flags], (_, _) => throw new Xunit.Sdk.XunitException("must not ask"));
        Assert.Equal((3, "error", "invalidArgument"), (run.Exit, run.Reply.GetProperty("outcome").GetString(), Code(run.Reply)));
        Assert.Contains(SendStatusCommands.Usage, run.Error);
        Assert.Empty(run.Calls);
    }

    [Fact]
    public async Task No_credential_asks_nothing()
    {
        var run = await Run(["send", "status", "--request", Request], (_, _) => throw new Xunit.Sdk.XunitException("must not ask"), token: " ");
        Assert.Equal((3, "error", "credentialMissing"), (run.Exit, run.Reply.GetProperty("outcome").GetString(), Code(run.Reply)));
        Assert.Empty(run.Calls);
    }
}
