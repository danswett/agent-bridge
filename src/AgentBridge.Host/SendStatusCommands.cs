using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Lite;
using AgentBridge.Host.Mcp;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// #6861: what the caller's own earlier send became, read through agent.receipt (agent-lite.md "Receipt lookup"). It sends no text, and
// nothing it answers invites a resend. Exits match send: 0 delivered, 6 queued, 1 refused (only a coded receipt-refused proves it),
// 2 unknown; 3 means the lookup itself could not be asked, so a script never reads it as a refused send.
public static class SendStatusCommands
{
    public const string Usage = "agent-bridge-host send status --request <id> [--profile <name>]";

    public sealed record Status(string Outcome, string? Code, string Request);

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        RunAsync(args, root, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"), null);

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        string? token, Func<string, object?, Task<JsonElement>>? exchange)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var valid = args.Count >= 2 && args[0] == "send" && args[1] == "status";
        for (var i = 2; valid && i < args.Count; i++)
        {
            valid = args[i] is "--request" or "--profile" && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                && values.TryAdd(args[i], args[++i]);
        }
        var request = values.GetValueOrDefault("--request");
        var profile = values.GetValueOrDefault("--profile", "default");
        if (!valid || !AgentLiteSender.ValidRequest(request) || !Identity.IsValidProfile(profile))
        {
            error.WriteLine("usage: " + Usage);
            return Finish((new("error", "invalidArgument", AgentLiteSender.ValidRequest(request) ? request! : ""), 3));
        }
        if (string.IsNullOrWhiteSpace(token))
        {
            error.WriteLine("send status: agent credential required");
            return Finish((new("error", "credentialMissing", request!), 3));
        }
        try
        {
            await using var channel = exchange is null ? await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, profile))) : null;
            exchange ??= async (op, data) => op == Ops.Hello
                ? JsonSerializer.SerializeToElement(await channel!.HelloAsync(), ProtocolJson.Options) : await channel!.CallAsync(op, data);
            return Finish(await ExecuteAsync(request!, token, exchange, error));
        }
        catch (Exception e) when (SessionsFindCommands.Failure(e) || e is UnauthorizedAccessException)
        {
            error.WriteLine($"send status: not asked; {e.GetType().Name}");
            return Finish((new("error", "hostUnavailable", request!), 3));
        }

        int Finish((Status Status, int Exit) result)
        {
            output.WriteLine(JsonSerializer.Serialize(result.Status, ProtocolJson.Options));
            return result.Exit;
        }
    }

    // Both doors use this typed lookup; a null token means the exchange is already authenticated (MCP).
    internal static async Task<(Status Status, int Exit)> ExecuteAsync(string request, string? token,
        Func<string, object?, Task<JsonElement>> exchange, TextWriter error)
    {
        try
        {
            if (token is not null)
            {
                await exchange(Ops.Hello, null);
                await exchange(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            }
            // A success with no result is a default element, which Deserialize would throw on as if the host were unreachable.
            var answer = await exchange(LiteAgentReceipt.Op, new { request });
            var reply = answer.ValueKind == JsonValueKind.Object ? answer.Deserialize<LiteReceiptReply>(ProtocolJson.Options) : null;
            if (reply is null || reply.Request != request) { return (new("unknown", AgentLiteSender.LookupBadAnswer, request), 2); }
            return reply.Outcome switch
            {
                "delivered" => (new("delivered", null, request), 0),
                "pending" or "queued" => (new("queued", reply.Code, request), 6),
                "refused" when !string.IsNullOrEmpty(reply.Code) => (new("refused", reply.Code, request), 1),
                "in-flight" or "unconfirmed" => (new("unknown", reply.Code ?? reply.Outcome, request), 2),
                _ => (new("unknown", reply.Code, request), 2),
            };
        }
        catch (McpToolException e) when (e.Kind == McpFailure.Unavailable)
        {
            // MCP's Guard turns a timeout or closed pipe into this; the CLI sees the raw transport failure. Both doors answer the same.
            error.WriteLine("send status: not asked; " + McpHost.Scrub(e.Message, token));
            return (new("error", "hostUnavailable", request), 3);
        }
        catch (Exception e) when (e is HostErrorException or McpToolException)
        {
            var detail = McpHost.Scrub(e.Message, token);
            error.WriteLine("send status: " + detail);
            var code = Regex.Match(detail, @"\Arefused: ([A-Za-z]+):", RegexOptions.CultureInvariant) is { Success: true } match ? match.Groups[1].Value : "unavailable";
            // No record for this credential and id says nothing of the send: unknown, never refused.
            return code == "unknownRequest" ? (new("unknown", code, request), 2) : (new("error", code, request), 3);
        }
        catch (JsonException) { return (new("unknown", AgentLiteSender.LookupBadAnswer, request), 2); }
    }
}
