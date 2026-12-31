using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// The retired Home Assistant connector's start (#7684): it never starts, so Start is always null, having said so.
public sealed class HaRunning : IAsyncDisposable
{
    readonly HaConnector connector;
    readonly HttpClient http;
    readonly Mutex claim;
    HaRunning(HaConnector connector, HttpClient http, Mutex claim) { this.connector = connector; this.http = http; this.claim = claim; }


    public static HaRunning? Start(HostSettings settings, string folder, ISessionSource source, UsageMonitor? usage,
        Func<string?>? agentHaBridge, bool devBuild, string version, Action<string> log,
        IHostUpdates? updates = null, SessionDrivers? drivers = null,
        HaAuthGuard? auth = null, Func<AgentBridge.Host.Core.Load.ProcessLoadReport?>? load = null)
    {
        // Retired (#7684): the connector never starts, whatever config.json says; serve removes its section and token first (RetiredConnector).
        log("the Home Assistant connector is off: it is retired and never starts");
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await connector.DisposeAsync();
        http.Dispose();
        claim.Dispose();
    }
}
