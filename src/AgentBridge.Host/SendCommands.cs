using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Lite;
using AgentBridge.Host.Mcp;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class SendCommands
{
    internal static (string Profile, LiteSendInput Input) Parse(IReadOnlyList<string> args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Count; i++)
        {
            var flag = args[i];
            if (flag is not ("--machine" or "--session" or "--text" or "--urgent" or "--reason" or "--profile") ||
                !values.TryAdd(flag, flag == "--urgent" ? "true" : ++i < args.Count ? args[i] : throw new ArgumentException("missing value")))
            { throw new ArgumentException("unknown or duplicate option"); }
        }
        var profile = values.GetValueOrDefault("--profile", "default");
        var priority = values.ContainsKey("--urgent") ? "urgent" : "normal";
        var reason = values.GetValueOrDefault("--reason");
        if (!Identity.IsValidProfile(profile) || !values.ContainsKey("--machine") || !values.ContainsKey("--session") ||
            !values.ContainsKey("--text") || priority == "normal" && reason is not null)
        { throw new ArgumentException("send --machine <id> --session <node> --text <text> [--urgent --reason <text>] [--profile <name>]"); }
        DeliveryPriorityRequest.Validate(priority, reason);
        return (profile, new(values["--machine"], values["--session"], values["--text"], Priority: priority, Reason: reason));
    }

    public static async Task<int> RunAsync(string[] args, string root, TextWriter output, TextWriter error)
    {
        var token = Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN");
        try
        {
            var (profile, input) = Parse(args);
            if (string.IsNullOrWhiteSpace(token)) { error.WriteLine("refused: an agent session credential is required"); return 4; }
            await using var local = await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, profile)));
            return await ExecuteAsync(input, token, output, error,
                async (op, data) => op == Ops.Hello ? JsonSerializer.SerializeToElement(await local.HelloAsync())
                    : await local.CallAsync(op, data));
        }
        catch (Exception e) when (Failure(e)) { return Report(e, false, token, error); }
    }

    internal static async Task<int> ExecuteAsync(LiteSendInput input, string token, TextWriter output, TextWriter error,
        Func<string, object?, Task<JsonElement>> request)
    {
        var sent = false;
        try
        {
            await request(Ops.Hello, null);
            await request(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            sent = true;
            var reply = (await request(LiteAgentSend.Op, input)).Deserialize<LiteSendReply>(ProtocolJson.Options)
                ?? throw new HostErrorException($"{LiteAgentSend.Op} returned nothing");
            output.WriteLine(JsonSerializer.Serialize(reply, ProtocolJson.Options));
            return reply.Outcome switch { "delivered" => 0, "pending" or "queued" => 6, "unconfirmed" => 7, _ => 1 };
        }
        catch (Exception e) when (Failure(e)) { return Report(e, sent, token, error); }
    }

    static bool Failure(Exception e) => e is ArgumentException or IOException or HostErrorException or TimeoutException or JsonException;

    static int Report(Exception e, bool sent, string? token, TextWriter error)
    {
        var reason = e switch
        {
            HostErrorException => McpHost.Scrub(e.Message, token),
            ArgumentException => e.Message,
            _ => e.GetType().Name
        };
        error.WriteLine($"send: {reason}; {(sent ? "delivery may have occurred; do not resend" : "nothing sent")}");
        return sent ? 7 : 2;
    }

    internal static async Task<int> PriorityAsync(string[] args, string folder, Func<bool> refused, TextWriter output, TextWriter error)
    {
        object input;
        var op = args.ElementAtOrDefault(2);
        if (args is ["grants", "priority", "issue", var principal, var hour, var minutes] &&
            int.TryParse(hour, out var hourly) && hourly is > 0 and <= 3 &&
            int.TryParse(minutes, out var lifetime) && lifetime is > 0 and <= 1440)
        { input = new { principal, hourly, minutes = lifetime }; }
        else if (args is ["grants", "priority", "revoke", var id] && Guid.TryParseExact(id, "D", out var uuid) && uuid != Guid.Empty)
        { input = new { id = uuid }; }
        else { error.WriteLine("grants priority issue <principal> <hourly:1-3> <minutes:1-1440> | grants priority revoke <id>"); return 2; }
        var json = JsonSerializer.Serialize(input, ProtocolJson.Options);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        output.WriteLine($"{op}: {json}\nConfirm this exact priority capability digest: {digest}");
        output.Flush();
        if (refused() || Console.ReadLine() != digest || refused()) { error.WriteLine("refused: exact person confirmation required"); return 4; }
        try
        {
            await using var local = await LocalClient.ConnectAsync(LocalEndpoint.For(folder));
            await local.HelloAsync();
            var result = await local.CallAsync("priority." + op, input);
            output.WriteLine(result.GetRawText());
            return 0;
        }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException)
        { error.WriteLine($"refused: priority capability unavailable ({e.GetType().Name})"); return 4; }
    }
}
