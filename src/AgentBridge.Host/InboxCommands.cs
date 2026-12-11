using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// A person's inbox commands (docs/design/doorbell-mailbox-delivery.md, section 6). The host owns the journal, so these
// go over the pipe, whose person gate refuses an agent, script or credentialed caller; `inbox read` is the agent's verb.
internal static class InboxCommands
{
    internal const string Usage = "agent-bridge-host inbox show|spill|purge|ring|resume --session-id <id> [--sender <id>] [--through m<N>] [--text m<N>] [--profile <name>]";

    internal static Task<int> RunAsync(IReadOnlyList<string> args, string root, Func<bool> refused, TextWriter output, TextWriter error) =>
        RunAsync(args, root, refused, output, error, async (endpoint, data) =>
        {
            await using var channel = await LocalClient.ConnectAsync(endpoint);
            await channel.HelloAsync();
            return data is InboxPersonRequest { Verb: "resume" } request
                ? await channel.CallAsync(QueueRecovery.Op, new { id = request.Session })
                : await channel.CallAsync(MailboxPersonCommands.Op, data);
        });

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, Func<bool> refused, TextWriter output, TextWriter error,
        Func<LocalEndpoint, object, Task<JsonElement>> call)
    {
        if (refused()) { return 4; }
        int Invalid() { error.WriteLine("usage: " + Usage); return 2; }
        if (args.Count < 2 || args[0] != "inbox" || args[1] is not ("show" or "spill" or "purge" or "ring" or "resume")) { return Invalid(); }
        var verb = args[1];
        var options = new Dictionary<string, string>();
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] is not ("--session-id" or "--sender" or "--through" or "--text" or "--profile") || i + 1 >= args.Count
                || !options.TryAdd(args[i], args[++i])) { return Invalid(); }
        }
        var profile = options.GetValueOrDefault("--profile", "default");
        if (!options.TryGetValue("--session-id", out var session) || !Identity.IsValidProfile(profile)
            || verb is "ring" or "resume" && options.Keys.Any(k => k is "--sender" or "--through") || verb != "show" && options.ContainsKey("--text"))
        { return Invalid(); }
        try
        {
            var reply = (await call(LocalEndpoint.For(Path.Combine(root, profile)), new InboxPersonRequest(verb, session,
                options.GetValueOrDefault("--sender"), options.GetValueOrDefault("--through"), options.GetValueOrDefault("--text"))))
                .Deserialize<InboxPersonReply>(ProtocolJson.Options);
            if (reply?.Text is { } text) { output.Write(text); return 0; }
            error.WriteLine($"refused: {reply?.Refused ?? "refused"}");
            return 4;
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or LocalRefusedException
            or InvalidOperationException)
        { error.WriteLine($"inbox unavailable: {e.GetType().Name}: {e.Message}"); return 6; }
    }
}
