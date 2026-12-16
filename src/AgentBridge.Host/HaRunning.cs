using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Starting the Home Assistant connector with serve, when this machine's config.json turns it on
// and everything it needs is there (HaGate). Null, having said why, otherwise.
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
        foreach (var p in settings.HomeAssistantProblems) { log($"config.json: {p}"); }
        var ha = settings.HomeAssistant;
        if (HaGate.WhyNot(ha, devBuild, HaTokenStore.Exists(folder), agentHaBridge is not null) is { } why)
        {
            log($"the Home Assistant connector is {why}");
            return null;
        }
        var machine = ha.MachineName ?? Environment.MachineName;
        var slug = HaContract.MachineSlug(machine);
        // One connector per machine and user. Two (two profiles, say) would publish the same
        // machine's entities over each other.
        var claim = new Mutex(false, @"Local\AgentBridgeHaConnector_" + slug, out var first);
        if (!first)
        {
            claim.Dispose();
            log($"the Home Assistant connector is off: another {Product.Name} host already publishes agent_bridge_{slug} for this user");
            return null;
        }
        string? token;
        try { token = HaTokenStore.Load(folder); }
        catch (System.Security.Cryptography.CryptographicException e)
        {
            claim.Dispose();
            log($"the Home Assistant connector is off: its token could not be unprotected ({e.Message}); give it again with agent-bridge-host ha token set");
            return null;
        }
        if (string.IsNullOrEmpty(token))
        {
            claim.Dispose();
            log("the Home Assistant connector is off: no Home Assistant token; give it one with agent-bridge-host ha token set");
            return null;
        }
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        // HA retirement H3 (#7686): status only. Answers, replies, ends and launches go through the native app, PWA, MCP and fleet paths.
        var connector = new HaConnector(new HaConnectorOptions
        {
            MachineName = machine,
            Version = version,
            Dev = devBuild,
            DetailedActivityFallback = ha.DetailedActivity,
            DashboardUrlPath = ha.DashboardUrlPath,
            StateFile = Path.Combine(folder, "ha-connector.json"),
            AgentUserIds = ha.AgentUserIds,
            Drivers = drivers,
            Notify = ha.Notify,
            UsageAccountSensors = usage is null ? [] : HaContract.UsageAccountSensors(settings.Usage.CopilotAccounts.Select(a => a.Slot)),
            CheckForUpdates = ha.CheckForUpdates,
            UpdateCheck = TimeSpan.FromHours(ha.CheckHours),
            // Machine load totals leave the machine (the owner cleared that for totals only, 17:39 PT
            // Nov 9, #1150); per-session rows do not.
            PublishLoad = true,
            PublishSessionLoad = false,
        }, new HomeAssistantClient(ha.BaseUrl!, token, http, auth: auth ?? new HaAuthGuard(HaAuthGuard.FileFor(folder), log: log)), source, agentHaBridge!, usage is null ? null : () => usage.Current, log,
            updates: updates, load: load);
        connector.Start();
        log($"the Home Assistant connector is on: {ha.BaseUrl} as agent_bridge_{slug}{(ha.Disposable ? " (disposable)" : "")}; " +
            "status only" +
            (updates is null || !ha.CheckForUpdates ? "" : ", the update buttons when this copy was installed by its updater") +
            (ha.Notify.Enabled ? $", notifications via {ha.Notify.Service}" : ""));
        return new HaRunning(connector, http, claim);
    }

    public async ValueTask DisposeAsync()
    {
        await connector.DisposeAsync();
        http.Dispose();
        claim.Dispose();
    }
}
