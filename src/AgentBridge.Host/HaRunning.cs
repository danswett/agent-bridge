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
            // The resume's fleet record is read at admission and again, once, by the first dispatch fence (a person's resume may record a
            // fleet role while this waits): later fences run after this launch writes its own unbound record, which the lookup cannot read
            // past (a failed read stays failed, so it stays closed).
            Lazy<bool>? Provenance() => request.Resume is { } resumed ? new(() => launcher.HasFleetLaunchProvenance(resumed)) : null;
            var resumeIsFleet = Provenance();
            LaunchResult? Refusal()
            {
                var (policy, problem) = fleetRoleLaunch?.Invoke() ?? (FleetRoleLaunchPolicy.Off, null);
                return policy.Enabled || problem is not null ? FleetRefusal(resumeIsFleet, request, policy, problem) : null;
            }
            if (Refusal() is { } refused) { return Task.FromResult(refused); }
            resumeIsFleet = Provenance();
            Func<string?> dispatch = () =>
            {
                try { _ = resumeIsFleet?.Value; } catch (Exception) { }   // kept by the Lazy for FleetRefusal to refuse on
                return Refusal()?.Reason;
            };
            return audit is null ? launcher.LaunchAsync(request, "home-assistant", dispatch, ct)
                : GateLaunchAudit.LaunchAsync(launcher, request, "home-assistant", audit, new("legacy-ha", "ha-component", Principal, audit.ControlWriterRun), ct, dispatch: dispatch);
        };

    // The code rides in the reason too: the connector publishes only the reason as Home Assistant's note.
    static LaunchResult? FleetRefusal(Lazy<bool>? resumeIsFleet, LaunchRequest request, FleetRoleLaunchPolicy policy, string? problem)
    {
        bool FleetRole(string? role) => role is "builder" or "reviewer"
            || role is not null && policy.LeadRoles.Contains(role, StringComparer.Ordinal);
        var (why, code) = problem is null
            ? ("Home Assistant fleet launch is disabled; use the native fleet launch route", "ha-fleet-launch-disabled")
            : ("Home Assistant fleet launch is refused: its native fleet launch policy could not be read", "ha-fleet-launch-policy-unavailable");
        var fleet = FleetRole(request.Role) || FleetRole(request.CoordinatorRole) || SessionRoles.Known(request.SessionRole) is not null;
        if (!fleet && resumeIsFleet is not null)
        {
            // Fail closed: a resume whose fleet launch record cannot be read may be a fleet session's.
            try { fleet = resumeIsFleet.Value; }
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
        // Answers from the cards go through the host's own delivery, as an app's do; a host that
        // cannot type into sessions here serves no answer controls rather than dead ones.
        var answer = AnswerDelegate(answers, launchAudit);
        var stop = StopDelegate(stops, source, launchAudit);
        // Launches from the card go through the host's own launcher, as an app's do (its checks,
        // its one-at-a-time start, its following to registration); whether it offers launching
        // here is its own Available, asked when the connector starts.
        // Agents' launch requests by id, on a record in the profile folder that survives restarts
        // (#2743): each id launches once, and its outcome is readable for 15 minutes.
        var (requests, requestsProblem) = launcher is null ? (null, null) : AgentBridge.Host.Core.Launch.LaunchRequestStore.Open(folder, TimeProvider.System);
        if (requestsProblem is not null) { log($"Home Assistant launch requests with an id are refused: {requestsProblem}"); }
        (FleetRoleLaunchPolicy Policy, string? Problem) CurrentRoleLaunch() => ReadRoleLaunch(folder, log);
        var launch = launcher is null ? null : new HaLauncher(() => launcher.Available, launcher.OptionsAsync, LaunchDelegate(launcher, launchAudit, CurrentRoleLaunch))
        { Requests = requests, RequestsProblem = requestsProblem, PublishStatus = (id, request, result) => launcher.PublishAlias("home-assistant", id, request, result) };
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
        }, new HomeAssistantClient(ha.BaseUrl!, token, http, auth: auth ?? new HaAuthGuard(HaAuthGuard.FileFor(folder), log: log)), source, agentHaBridge!, usage is null ? null : () => usage.Current, log, answer: answer, reply: reply, stop: stop, launch: launch,
            updates: updates, load: load);
        connector.Start();
        log($"the Home Assistant connector is on: {ha.BaseUrl} as agent_bridge_{slug}{(ha.Disposable ? " (disposable)" : "")}; " +
            (answer is null ? "status only" : "status, answers" + (reply is null ? "" : ", replies") + (stop is null ? "" : ", End session")) +
            (launch is null ? "" : ", the launch card when the host launches here") +
            (updates is null || !ha.CheckForUpdates ? "" : ", the update buttons when this copy was installed by its updater") +
            (ha.Notify.Enabled ? $", notifications via {ha.Notify.Service}" : "") +
            (answer is not null && ha.Notify.ButtonsOn ? $", answer buttons to {ha.Notify.AnswerButtonServices.Count} phone(s)" : ""));
        return new HaRunning(connector, http, claim) { LaunchRequests = requests, LaunchRequestsProblem = requestsProblem };
    }

    public async ValueTask DisposeAsync()
    {
        await connector.DisposeAsync();
        http.Dispose();
        claim.Dispose();
    }
}
