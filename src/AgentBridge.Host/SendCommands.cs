using System.Text.Json;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class SendCommands
{
    public const string Usage = "agent-bridge-host send --machine <device-id> --session <session-node> --text <text> [--urgent --reason <text>] [--profile <name>]";

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        RunAsync(args, root, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"), null);

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        string? token, Func<string, object?, Task<JsonElement>>? exchange)
    {
        var sent = false;
        try
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var urgent = false;
            if (args.Count == 0 || args[0] != "send") { throw new ArgumentException(); }
            for (var i = 1; i < args.Count; i++)
            {
                var flag = args[i];
                if (flag == "--urgent" && !urgent) { urgent = true; continue; }
                if (flag.StartsWith("--text=", StringComparison.Ordinal) || flag.StartsWith("--reason=", StringComparison.Ordinal))
                {
                    var equals = flag.IndexOf('=');
                    if (!values.TryAdd(flag[..equals], flag[(equals + 1)..])) { throw new ArgumentException(); }
                    continue;
                }
                if (flag is not ("--machine" or "--session" or "--text" or "--reason" or "--profile") ||
                    i + 1 == args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                    !values.TryAdd(flag, args[++i])) { throw new ArgumentException(); }
            }
            var profile = values.GetValueOrDefault("--profile", "default");
            var machine = values.GetValueOrDefault("--machine");
            var session = values.GetValueOrDefault("--session");
            var text = values.GetValueOrDefault("--text");
            var reason = values.GetValueOrDefault("--reason");
            var priority = urgent ? "urgent" : "normal";
            DeliveryPriorityRequest.Validate(priority, reason);
            if (!Identity.IsValidProfile(profile) || machine is null || !Wire.IsDeviceId(machine) ||
                session is not { Length: 29 } || !session.StartsWith("agent_bridge_", StringComparison.Ordinal) ||
                !session[13..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
                string.IsNullOrWhiteSpace(text) || text.Length > LiteAgentSend.MaxText ||
                text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) { throw new ArgumentException(); }
            if (string.IsNullOrWhiteSpace(token)) { error.WriteLine("send: agent credential required"); return 1; }
            await using var channel = exchange is null ? await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(root, profile))) : null;
            exchange ??= async (op, data) => op == Ops.Hello
                ? JsonSerializer.SerializeToElement(await channel!.HelloAsync(), ProtocolJson.Options) : await channel!.CallAsync(op, data);
            await exchange(Ops.Hello, null);
            await exchange(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            sent = true;
            var reply = (await exchange(LiteAgentSend.Op, new { machine, session, text, priority, reason })).Deserialize<LiteSendReply>(ProtocolJson.Options)
                ?? throw new JsonException();
            if ((reply.Outcome != "off" || reply.Request != "") &&
                (!Guid.TryParseExact(reply.Request, "D", out var request) || request == Guid.Empty)) { throw new JsonException(); }
            var exit = reply.Outcome switch
            {
                "delivered" => 0, "pending" or "queued" => 6, "unconfirmed" => 2,
                "refused" or "off" or "undeliverable" => 1, _ => throw new JsonException(),
            };
            output.WriteLine(JsonSerializer.Serialize(reply, ProtocolJson.Options));
            return exit;
        }
        catch (ArgumentException) when (!sent) { error.WriteLine("usage: " + Usage); return 2; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HostErrorException or TimeoutException or JsonException or InvalidOperationException)
        {
            error.WriteLine($"send: {(sent ? "unconfirmed; do not resend" : "not sent")}; {e.GetType().Name}");
            return sent ? 2 : 1;
        }
    }
}
