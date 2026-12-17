using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// `agent-bridge-host roster stats [--json] [--profile <name>]`: the running host's roster counters (RosterStats), read over its pipe.
public static class RosterStatsCommands
{
    public static async Task<int> RunAsync(string[] args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<IClientChannel>>? connect = null)
    {
        var profile = "default";
        if (args is [.. var rest, "--profile", var selected]) { args = rest; profile = selected; }
        var json = args.Contains("--json");
        if (args.Where(a => a != "--json").ToArray() is not ["stats"] || !Identity.IsValidProfile(profile))
        {
            error.WriteLine("usage: roster stats [--json] [--profile <name>]");
            return 2;
        }
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, profile));
            await using var channel = connect is null ? await LocalClient.ConnectAsync(endpoint) : await connect(endpoint);
            await channel.HelloAsync();
            var stats = await channel.ReadAsync<RosterStats.View>(HostOps.RosterStats, new { });
            output.WriteLine(json ? JsonSerializer.Serialize(stats, ProtocolJson.Options) : RosterStats.Line(stats));
            return 0;
        }
        catch (HostErrorException e) { error.WriteLine($"refused: {e.Message}"); return 4; }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            error.WriteLine("the host is not running, or did not answer");
            return 3;
        }
    }
}
