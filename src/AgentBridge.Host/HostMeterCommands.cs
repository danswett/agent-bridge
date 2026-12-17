using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// `agent-bridge-host meter [--profile <name>]`: the running host's meter (HostMeter, host.meter) as one JSON line, for quality's
// efficiency-baseline and a person measuring by hand. Read-only; numbers, owner type names and op names only.
public static class HostMeterCommands
{
    public const string Usage = "usage: agent-bridge-host meter [--profile <name>]";

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        RunAsync(args, root, output, error, null);

    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<JsonElement>>? call)
    {
        var profile = "default";
        if (args.Count is not (1 or 3) || args[0] != "meter" || args.Count == 3 && args[1] != "--profile") { error.WriteLine(Usage); return 2; }
        if (args.Count == 3) { profile = args[2]; }
        if (!Identity.IsValidProfile(profile)) { error.WriteLine(Usage); return 2; }
        call ??= async where =>
        {
            await using var channel = await LocalClient.ConnectAsync(where);
            await channel.HelloAsync();
            return await channel.CallAsync(HostMeter.Op, new { });
        };
        try
        {
            var snapshot = (await call(LocalEndpoint.For(Path.Combine(root, profile)))).Deserialize<HostMeterSnapshot>(ProtocolJson.Options)
                ?? throw new JsonException("no meter");
            if (snapshot.Schema != HostMeter.Schema) { throw new JsonException("another meter schema"); }
            output.WriteLine(JsonSerializer.Serialize(snapshot, ProtocolJson.Options));
            return 0;
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or LocalRefusedException
            or InvalidOperationException or UnauthorizedAccessException)
        { error.WriteLine($"meter unavailable: {e.GetType().Name}: {e.Message}"); return 6; }
    }
}
