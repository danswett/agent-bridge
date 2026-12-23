using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record FleetRoleLaunchEvidence(FleetRoleCaller Caller, FleetRoleLaunchPolicy Policy,
    FleetRoleMachine? Machine, bool HostAllowed);

internal sealed class FleetRoleLaunchAdapter : IDisposable
{
    const string Marker = "role";
    readonly ISessionLauncher launcher;
    readonly SessionService sessions;
    readonly AgentAuditLog audit;
    readonly Func<LaunchRequest, FleetRoleLaunchEvidence> capture;
    readonly Func<int, GrantProcessObservation> inspect;
    readonly FleetRoleAccounting accounting;
    readonly object admission = new();

    internal FleetRoleLaunchAdapter(ISessionLauncher launcher, SessionService sessions, AgentAuditLog audit,
        Func<LaunchRequest, FleetRoleLaunchEvidence> capture, TimeProvider? time = null,
        Func<int, GrantProcessObservation>? inspect = null)
    {
        this.launcher = launcher; this.sessions = sessions; this.audit = audit; this.capture = capture;
        this.inspect = inspect ?? FleetGrantLaunch.Observe;
        accounting = new(audit, time);
        launcher.RequestNotStarted += NotStarted;
    }

    internal static FleetRoleLaunchAdapter Local(LaunchService launcher, SessionService sessions, AgentAuditLog audit,
        AgentCredentials credentials, AgentCredential credential, Func<FleetRoleMachine?> readMachine, TimeProvider? time = null) =>
        new(launcher, sessions, audit, request =>
        {
            var machine = readMachine() ?? throw new FleetLaunchDenied("authority-unavailable");
            var caller = FleetRoleAuthorization.CaptureLocal(credentials, credential, launcher, machine.Account, machine.Receiver);
            var (settings, problem) = HostSettings.Load(audit.Profile);
            if (problem is not null || settings.LaunchProblemsBlocking.Any()) { throw new FleetLaunchDenied("settings"); }
            if (AgentLaunchRequestCheck.Check(JsonSerializer.SerializeToElement(request, ProtocolJson.Options),
                settings.Launch.Agent(request.Agent ?? "").ExtraArgs, fleet: true) is not null
                || settings.Agents.Excludes(caller.Subject.Session)
                || settings.Agents.ExcludedWorkspaces.Contains(request.Workspace ?? "")
                // #9067 (owner u74): the allowAll opt-in is enforced only while restrictions are on.
                || request.Permissions == "allowAll" && settings.Agents.Restrictions && settings.Agents.InboundLocal.Launch?.AllowAllLaunch != true)
            { throw new FleetLaunchDenied("scope"); }
            if (credentials.FleetGrant.Disk.Refusal() is not null) { throw new FleetLaunchDenied("diskLow"); }
            return new(caller, settings.Agents.FleetRoleLaunch, machine,
                !settings.ReadOnly && settings.Launch.Enabled && settings.Agents.Enabled && settings.Agents.LaunchEnabled);
        }, time);

    internal async Task<LaunchResult> LaunchAsync(LaunchRequest request)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var id) || request.DisplayRole is not ("builder" or "reviewer")
            || request.Resume is not null || request.Transfer is not null || request.CoordinatorRole is not null
            || request.AgentScope is not null || request.OneShot == true || request.SessionRole is not null)
        { return Refused("bad-argument"); }
        var asked = new FleetRoleRequest(id, LaunchProtocol.Launch, request.DisplayRole);
        FleetRoleLaunchEvidence admitted;
        lock (admission)
        {
            try
            {
                if (!audit.Bootstrap()) { return Refused("audit-unavailable"); }
                admitted = capture(request);
                var decision = Authorize(admitted, asked);
                if (!decision.Allowed) { return Refused(decision.Reason); }
                if (Reconcile() is { } problem) { return Refused(problem); }
                var reserved = accounting.Reserve(admitted.Caller, asked, LaunchService.RequestBinding(request), admitted.Policy);
                if (reserved.Problem == "duplicate") { return Recorded(reserved.Reservation!); }
                if (reserved.Problem != "none") { return Refused(reserved.Problem); }
            }
            catch (FleetLaunchDenied e) { return Refused(e.Message); }
        }

        string? Check()
        {
            try
            {
                var fresh = capture(request);
                if (fresh.Caller.Subject != admitted.Caller.Subject
                    || fresh.Caller.RecordedCoordinatorRole != admitted.Caller.RecordedCoordinatorRole
                    || !fresh.Caller.Chain.SequenceEqual(admitted.Caller.Chain))
                { return "caller"; }
                if (fresh.Policy.LivePerMachine < admitted.Policy.LivePerMachine
                    || fresh.Policy.LaunchesPerCallerPerHour < admitted.Policy.LaunchesPerCallerPerHour)
                { return "policy"; }
                var decision = Authorize(fresh, asked, look: LaunchService.WaitingLook);
                return decision.Allowed ? null : decision.Reason;
            }
            catch (FleetLaunchDenied e) { audit.Say($"fleet role dispatch refused: {e.Message}"); return e.Message; }
        }
        var principal = AgentProtocol.Principal(admitted.Caller.Subject.SourceHost, admitted.Caller.Subject.Session);
        string? settlement = null;
        void Confirm(string session)
        {
            lock (admission)
            {
                var target = GateLaunchAudit.Started(audit.Profile, request.Request, principal, Marker, session);
                settlement = target is null ? "audit-unavailable" : accounting.Confirm(id, target).Problem;
                if (settlement != "none") { audit.Say($"fleet role registration retained: {settlement}"); }
            }
        }
        var result = await sessions.LaunchAgentAsync(request, principal, audit, Check, Marker, Confirm, admitted.Caller.Chain);
        // A start turn that never came (#5551) is a proven no-start too; any other failure is not.
        if (result.Outcome is LaunchOutcome.Refused or LaunchOutcome.Busy || result is { Outcome: LaunchOutcome.Failed, Code: "queue-timeout" })
        {
            lock (admission)
            {
                if (accounting.NoStart(id).Problem != "none") { return new(LaunchOutcome.Unconfirmed, "accounting-unavailable"); }
            }
        }
        return result.Outcome == LaunchOutcome.Started && settlement != "none"
            ? new(LaunchOutcome.Unconfirmed, "accounting-unavailable") : result;
    }

    // A look while queued (LaunchService.WaitingLook) records only a refusal; admission and the slot record every decision.
    FleetRoleDecision Authorize(FleetRoleLaunchEvidence evidence, FleetRoleRequest request, bool look = false)
    {
        if (look && FleetRoleAuthorization.CheckMachine(evidence.Caller, request, evidence.Policy, evidence.Machine,
            evidence.HostAllowed, null, _ => true, replay: true) is { Allowed: true } quiet) { return quiet; }
        return FleetRoleAuthorization.CheckMachine(evidence.Caller, request, evidence.Policy, evidence.Machine,
            evidence.HostAllowed, null, entry => audit.Append(entry), replay: true);
    }

    string? Reconcile()
    {
        if (accounting.Active() is not { } rows) { return "accounting-unavailable"; }
        foreach (var row in rows)
        {
            var target = row.Target ?? GateLaunchAudit.Started(audit.Profile, row.Request.ToString("D"), row.Principal, Marker, null);
            if (target is null) { continue; }
            if (row.Target is null && accounting.Confirm(row.Request, target).Problem != "none") { return "accounting-unavailable"; }
            var seen = inspect(target.ProcessInstance.Pid);
            if ((seen.Status == GrantProcessStatus.Exited || seen.Status == GrantProcessStatus.Live
                    && seen.Instance is not null && seen.Instance != target.ProcessInstance)
                && accounting.Exited(row.Request, target).Problem != "none") { return "accounting-unavailable"; }
        }
        return null;
    }

    void NotStarted(Guid id)
    {
        lock (admission)
        {
            if (accounting.Active() is not { } rows) { audit.Say("fleet role failure accounting unavailable"); return; }
            if (rows.Any(r => r.Request == id && r.State == "pending")
                && accounting.NoStart(id).Problem != "none") { audit.Say("fleet role failure accounting unavailable"); }
        }
    }

    static LaunchResult Recorded(FleetRoleReservation row) => row.State switch
    {
        "started" or "exited" => new(LaunchOutcome.Started) { Session = row.Target!.Session },
        "no-start" => new(LaunchOutcome.Refused, "no-start"),
        _ => new(LaunchOutcome.Unconfirmed),
    };
    LaunchResult Refused(string reason)
    {
        audit.Say($"fleet role launch refused: {reason}");
        return new(LaunchOutcome.Refused, reason);
    }
    public void Dispose() => launcher.RequestNotStarted -= NotStarted;
}
