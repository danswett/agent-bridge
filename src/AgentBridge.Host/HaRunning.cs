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
    internal AgentBridge.Host.Core.Launch.LaunchRequestStore? LaunchRequests { get; private init; }
    internal string? LaunchRequestsProblem { get; private init; }

    HaRunning(HaConnector connector, HttpClient http, Mutex claim) { this.connector = connector; this.http = http; this.claim = claim; }


    // The one name the connector's audit rows carry (launch, stop and answer): path legacy-ha, actorKind ha-component. Rows
    // written before this carried "ha-component:local" for launches; they still read as the connector's.
    internal const string Principal = "ha:connector";

    // What the connector is given for each action, composed here only (tests drive these very delegates, and a source scan keeps
    // every other call to the answer, stop and launch services out of the HA files). OWNER DECISION (b), via the chief: send anyway
    // and log the failure. Each is audited; when its audit row cannot be written the action is STILL performed and recorded as
    // audit_write_failed, which the gate counts as an unaudited HA dispatch (design/ha-gate-counters.md). Only a host with no audit log
    // at all (never so in production) takes the three plain lines below, which the source scan allows by their exact text.
    internal static Func<AgentBridge.Protocol.AnswerRequest, CancellationToken, Task<AgentBridge.Protocol.AnswerResult>>? AnswerDelegate(ISessionAnswerer? answers, AgentAuditLog? audit) =>
        answers is null or UnsupportedPlatformAnswerer ? null : audit is not null ? HaAnswerAudit.Wrap(answers, audit)
            : (request, ct) => answers.AnswerAsync(request, ct, sender: "home-assistant");

    internal static Func<AgentBridge.Protocol.StopRequest, CancellationToken, Task<AgentBridge.Protocol.StopResult>>? StopDelegate(ISessionStopper? stops, ISessionSource source, AgentAuditLog? audit) =>
        stops is null or UnsupportedPlatformStopper ? null : stops is StopService audited && audit is not null
            ? (request, ct) => StopAudit.StopAsync(audited, source, audit, request, "legacy-ha", Principal, ct)
            : stops.StopAsync;

    internal static Func<AgentBridge.Protocol.LaunchRequest, CancellationToken, Task<AgentBridge.Protocol.LaunchResult>> LaunchDelegate(
        AgentBridge.Host.Delivery.Launch.ISessionLauncher launcher, AgentAuditLog? audit,
        Func<(FleetRoleLaunchPolicy Policy, string? Problem)>? fleetRoleLaunch = null) =>
        (request, ct) =>
        {
            // Asked at admission and again at dispatch (#5612): a request waiting on discovery or another start must not outlive a
            // policy change, on any path, audited or not.
            LaunchResult? Refusal()
            {
                var (policy, problem) = fleetRoleLaunch?.Invoke() ?? (FleetRoleLaunchPolicy.Off, null);
                return policy.Enabled || problem is not null ? FleetRefusal(launcher, request, policy, problem) : null;
            }
            if (Refusal() is { } refused) { return Task.FromResult(refused); }
            Func<string?> dispatch = () => Refusal()?.Reason;
            return audit is null ? launcher.LaunchAsync(request, "home-assistant", dispatch, ct)
                : GateLaunchAudit.LaunchAsync(launcher, request, "home-assistant", audit, new("legacy-ha", "ha-component", Principal, audit.ControlWriterRun), ct, dispatch: dispatch);
        };

    // The code rides in the reason too: the connector publishes only the reason as Home Assistant's note.
    static LaunchResult? FleetRefusal(AgentBridge.Host.Delivery.Launch.ISessionLauncher launcher, LaunchRequest request,
        FleetRoleLaunchPolicy policy, string? problem)
    {
        bool FleetRole(string? role) => role is "builder" or "reviewer"
            || role is not null && policy.LeadRoles.Contains(role, StringComparer.Ordinal);
        var (why, code) = problem is null
            ? ("Home Assistant fleet launch is disabled; use the native fleet launch route", "ha-fleet-launch-disabled")
            : ("Home Assistant fleet launch is refused: its native fleet launch policy could not be read", "ha-fleet-launch-policy-unavailable");
        var fleet = FleetRole(request.Role) || FleetRole(request.CoordinatorRole) || SessionRoles.Known(request.SessionRole) is not null;
        if (!fleet && request.Resume is { } resumed)
        {
            // Fail closed: a resume whose fleet launch record cannot be read may be a fleet session's.
            try { fleet = launcher.HasFleetLaunchProvenance(resumed); }
            catch (Exception)
            {
                fleet = true;
                (why, code) = ("Home Assistant resume is refused: this session's fleet launch record could not be read", "ha-fleet-launch-provenance-unavailable");
            }
        }
        return fleet ? new LaunchResult(LaunchOutcome.Refused, $"{why} ({code}).") { Code = code } : null;
    }

    internal static (FleetRoleLaunchPolicy Policy, string? Problem) ReadRoleLaunch(string folder, Action<string> log)
    {
        var (policy, problem) = HostSettings.CurrentAgents(folder);
        if (problem is not null) { log($"config.json: {problem}"); }
        return (policy.FleetRoleLaunch, problem);
    }

    public static HaRunning? Start(HostSettings settings, string folder, ISessionSource source, UsageMonitor? usage,
        Func<string?>? agentHaBridge, bool devBuild, string version, Action<string> log, ISessionAnswerer? answers = null,
        Func<HaReply, CancellationToken, Task<AgentBridge.Protocol.ReplyResult>>? reply = null, ISessionStopper? stops = null,
        AgentBridge.Host.Delivery.Launch.ISessionLauncher? launcher = null, IHostUpdates? updates = null, SessionDrivers? drivers = null,
        HaAuthGuard? auth = null, Func<AgentBridge.Host.Core.Load.ProcessLoadReport?>? load = null, AgentAuditLog? launchAudit = null)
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
