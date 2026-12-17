using System.Text.Json;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// `fleet flags` (#6873, docs/design/fleet-flags.md): shows this host's fleet flags from its record (no host needed), or sets them
// through the host's person-only fleet.flags.set, which refuses agents, scripts and credentialed callers.
public static class FleetFlagsCommands
{
    public const string Usage = "agent-bridge-host fleet flags [set --messaging on|off --relay on|off] [--json] [--profile <name>]";

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error)
    {
        var folder = Path.Combine(root, Parse(args)?.Profile ?? "default");
        LocalChannel? channel = null;
        try
        {
            return await ExecuteAsync(args, folder, output, error, async (op, data) =>
            {
                channel ??= await LocalClient.ConnectAsync(LocalEndpoint.For(folder));
                return op == Ops.Hello ? JsonSerializer.SerializeToElement(await channel.HelloAsync()) : await channel.CallAsync(op, data);
            });
        }
        finally { if (channel is not null) { await channel.DisposeAsync(); } }
    }

    internal static async Task<int> ExecuteAsync(IReadOnlyList<string> args, string folder, TextWriter output, TextWriter error,
        Func<string, object?, Task<JsonElement>> request)
    {
        if (Parse(args) is not { } parsed) { error.WriteLine("usage: " + Usage); return 2; }
        if (parsed.Set is not { } set)
        {
            var record = FleetFlags.Load(folder);
            if (parsed.Json) { output.WriteLine(JsonSerializer.Serialize(record?.View() ?? new { v = 1, messaging = "off", relay = "off", unreadable = true })); }
            else if (record is null) { output.WriteLine("messaging off, relay off (the fleet flags record is unreadable)"); }
            else { output.WriteLine($"messaging {On(record.Messaging)}, relay {On(record.Relay)} (version {record.Version}{(record.Version == 0 ? ", never set" : $", set {record.SetAt:O} by {record.Origin}")})"); }
            return 0;
        }
        try
        {
            await request(Ops.Hello, null);
            var reply = await request(FleetFlags.SetOp, new { messaging = On(set.Messaging), relay = On(set.Relay) });
            output.WriteLine(parsed.Json ? reply.GetRawText() : $"messaging {On(set.Messaging)}, relay {On(set.Relay)} (version {reply.GetProperty("version").GetInt64()})");
            return 0;
        }
        catch (Exception e) when (e is LocalRefusedException || e is AgentBridge.Local.HostErrorException && e.Message.StartsWith("refused:", StringComparison.Ordinal))
        { error.WriteLine("fleet flags: refused: only the person, in the app or at this host's command line, may set them"); return 5; }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or InvalidOperationException or KeyNotFoundException or AgentBridge.Local.HostErrorException)
        { error.WriteLine("fleet flags: not set"); return 6; }
    }

    static string On(bool on) => on ? "on" : "off";

    static (string Profile, bool Json, (bool Messaging, bool Relay)? Set)? Parse(IReadOnlyList<string> args)
    {
        if (args.ElementAtOrDefault(0) != "fleet" || args.ElementAtOrDefault(1) != "flags") { return null; }
        var set = args.ElementAtOrDefault(2) == "set";
        string? profile = null, messaging = null, relay = null;
        var json = false;
        for (var i = set ? 3 : 2; i < args.Count; i++)
        {
            if (args[i] == "--json" && !json) { json = true; }
            else if (args[i] == "--profile" && profile is null && i + 1 < args.Count) { profile = args[++i]; }
            else if (set && args[i] == "--messaging" && messaging is null && i + 1 < args.Count) { messaging = args[++i]; }
            else if (set && args[i] == "--relay" && relay is null && i + 1 < args.Count) { relay = args[++i]; }
            else { return null; }
        }
        return profile is not null && !Identity.IsValidProfile(profile) || set && (messaging is not ("on" or "off") || relay is not ("on" or "off"))
            ? null : (profile ?? "default", json, set ? (messaging == "on", relay == "on") : null);
    }
}
