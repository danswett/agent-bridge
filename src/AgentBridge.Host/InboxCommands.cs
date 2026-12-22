using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// A person's inbox commands (docs/design/doorbell-mailbox-delivery.md, section 6). The host owns the journal, so these
// go over the pipe, whose person gate refuses an agent, script or credentialed caller; `inbox read` is the agent's verb.
internal static class InboxCommands
{
    internal const string Usage = "agent-bridge-host inbox show|spill|purge|ring --session-id <id> [--sender <id>] [--through m<N>] [--text m<N>] [--profile <name>]";

    internal static Task<int> RunAsync(IReadOnlyList<string> args, string root, Func<bool> refused, TextWriter output, TextWriter error) =>
        RunAsync(args, root, refused, output, error, async (endpoint, data) =>
        {
            await using var channel = await LocalClient.ConnectAsync(endpoint);
            await channel.HelloAsync();
            return await channel.CallAsync(MailboxPersonCommands.Op, data);
        });

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, Func<bool> refused, TextWriter output, TextWriter error,
        Func<LocalEndpoint, object, Task<JsonElement>> call)
    {
        if (refused()) { return 4; }
        int Invalid() { error.WriteLine("usage: " + Usage); return 2; }
        if (args.Count < 2 || args[0] != "inbox" || args[1] is not ("show" or "spill" or "purge" or "ring")) { return Invalid(); }
        var verb = args[1];
        var options = new Dictionary<string, string>();
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] is not ("--session-id" or "--sender" or "--through" or "--text" or "--profile") || i + 1 >= args.Count
                || !options.TryAdd(args[i], args[++i])) { return Invalid(); }
        }
        var profile = options.GetValueOrDefault("--profile", "default");
        if (!options.TryGetValue("--session-id", out var session) || !Identity.IsValidProfile(profile)
            || verb == "ring" && options.Keys.Any(k => k is "--sender" or "--through") || verb != "show" && options.ContainsKey("--text"))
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

    internal const string ClearEndedUsage = "agent-bridge-host inbox clear-ended [--profile <name>]";

    // #8568 item 4: the person, at their own terminal, deletes the inbox rows of every session that has ended. Shows what it would clear,
    // then clears only on a typed "yes" (input is null when stdin is redirected: refused, so a script or agent cannot pipe the yes in).
    internal static async Task<int> ClearEndedAsync(IReadOnlyList<string> args, string root, Func<bool> refused, TextReader? input, TextWriter output,
        TextWriter error, Func<LocalEndpoint, object, Task<JsonElement>>? call = null)
    {
        if (refused()) { return 4; }
        if (args.Count is not (2 or 4) || args[0] != "inbox" || args[1] != "clear-ended" || args.Count == 4 && (args[2] != "--profile" || !Identity.IsValidProfile(args[3])))
        { error.WriteLine("usage: " + ClearEndedUsage); return 2; }
        if (input is null) { error.WriteLine("refused: clear-ended needs the person at an interactive terminal to type yes"); return 4; }
        var endpoint = LocalEndpoint.For(Path.Combine(root, args.Count == 4 ? args[3] : "default"));
        call ??= async (at, data) =>
        {
            await using var channel = await LocalClient.ConnectAsync(at);
            await channel.HelloAsync();
            return await channel.CallAsync(HostInbox.ClearEndedOp, data);
        };
        try
        {
            var preview = await call(endpoint, new { });
            var ops = preview.GetProperty("ops").GetInt32();
            var sessions = preview.GetProperty("sessions").EnumerateArray().ToList();
            if (sessions.Count == 0) { output.WriteLine("No ended session has inbox rows; nothing to clear."); return 0; }
            output.WriteLine($"{sessions.Count} ended session(s) hold {ops} inbox operation(s):");
            foreach (var s in sessions) { output.WriteLine($"  {s.GetProperty("session").GetString()}  {s.GetProperty("ops").GetInt32()}"); }
            output.Write("Their mail will never be delivered. Type yes to delete it: ");
            if (input.ReadLine()?.Trim() != "yes") { output.WriteLine("Nothing cleared."); return 0; }
            var done = await call(endpoint, new { apply = true, expect = preview.GetProperty("expect").GetString() });
            var cleared = done.GetProperty("cleared").GetInt32();
            output.WriteLine(cleared == ops ? $"Cleared {cleared} operation(s)." : $"Cleared {cleared} of {ops} operation(s); the store was busy, run it again.");
            return 0;
        }
        catch (LocalRefusedException e) { error.WriteLine($"refused: {e.Message}"); return 4; }
        // The host's refusals (a set changed since the preview, no account, not the person) cross the pipe as its error text.
        catch (HostErrorException e) when (e.Message.StartsWith("refused: ", StringComparison.Ordinal)) { error.WriteLine(e.Message); return 4; }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or InvalidOperationException or KeyNotFoundException)
        { error.WriteLine($"inbox unavailable: {e.GetType().Name}: {e.Message}"); return 6; }
    }
}
