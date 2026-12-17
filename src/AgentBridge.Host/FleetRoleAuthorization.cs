using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Host;

// Host-only evidence, never deserialized from a launch payload. The authority adapter must read
// current account policy/membership and reserve caps and successor seats atomically around Check.
internal sealed record FleetRoleCaller(GrantSubject Subject, string[] Chain, string RecordedCoordinatorRole, string Seat);
internal sealed record FleetRoleSeat(string Id, string Role, GrantSubject Holder, string State = "active",
    bool Fenced = false, bool PendingSuccessor = false);
internal sealed record FleetRoleTarget(string Session, string Role);
internal sealed record FleetRoleSnapshot(string Account, string Receiver, string ChiefRole, IReadOnlySet<string> Devices,
    FleetRoleLaunchPolicy Policy, IReadOnlyList<FleetRoleSeat> Seats, int LiveReservations, int CallerLaunchesLastHour);
internal sealed record FleetRoleRequest(Guid Request, string Action, string Role,
    string? Session = null, string? Seat = null, string? Predecessor = null);
internal sealed record FleetRoleDecision(bool Allowed, string Reason);
internal sealed record FleetRoleMachine(string Account, string Receiver, IReadOnlySet<string> Devices,
    int LiveReservations, int CallerLaunchesLastHour);

internal static class FleetRoleAuthorization
{
    internal static FleetRoleDecision CheckMachine(FleetRoleCaller caller, FleetRoleRequest request,
        FleetRoleLaunchPolicy local, FleetRoleMachine? machine, bool hostAllowed,
        FleetRoleTarget? endTarget, Func<AgentAuditEntry, bool> append, bool replay = false)
    {
        string? EvaluateMachine()
        {
            if (request.Request == Guid.Empty || request.Action is not (LaunchProtocol.Launch or FleetStopCommands.Op)
                || !LaunchProtocol.IsRole(request.Role)) { return "bad-argument"; }
            if (machine is null) { return "authority-unavailable"; }
            if (!local.Enabled || !hostAllowed) { return "kill-switch"; }
            if (!Valid(local) || machine.LiveReservations < 0 || machine.CallerLaunchesLastHour < 0) { return "policy"; }
            var subject = caller.Subject;
            if (!FleetSessionId.IsCanonical(subject.Session) || string.IsNullOrWhiteSpace(subject.Credential)
                || subject.ProcessInstance.Pid <= 0 || subject.ProcessInstance.StartedAt == default) { return "caller"; }
            if (string.IsNullOrWhiteSpace(machine.Account) || subject.Account != machine.Account
                || !machine.Devices.Contains(subject.SourceHost) || !machine.Devices.Contains(machine.Receiver)) { return "peer-not-trusted"; }
            if (!local.LeadRoles.Contains(caller.RecordedCoordinatorRole, StringComparer.Ordinal)) { return "caller-role"; }
            if (!Worker(request.Role) || request.Seat is not null || request.Predecessor is not null) { return "scope"; }
            if (request.Action == FleetStopCommands.Op)
            {
                return request.Session is { } session && FleetSessionId.IsCanonical(session)
                    && endTarget is not null && endTarget.Session == session && endTarget.Role == request.Role ? null : "scope";
            }
            if (request.Session is not null) { return "bad-argument"; }
            return !replay && (machine.LiveReservations >= local.LivePerMachine
                || machine.CallerLaunchesLastHour >= local.LaunchesPerCallerPerHour) ? "cap" : null;
        }
        return Record(caller, request, EvaluateMachine(), append);
    }

    internal static FleetRoleCaller CaptureLocal(AgentCredentials credentials, AgentCredential caller,
        LaunchService launcher, string account, string device, string seat = "")
    {
        if (!credentials.IsLive(caller) || caller.Kind != "session" || caller.Scope != AgentProtocol.ScopeReadReplyLaunch
            || caller.LaunchId == AgentCredentials.AdoptedLaunch)
        { throw new FleetLaunchDenied("caller"); }
        var role = launcher.LaunchRole(caller.Session);
        if (role is null || launcher.SessionRoleOf(caller.Session, new(caller.RootPid, caller.RootStartUtc)) != SessionRoles.Lead)
        { throw new FleetLaunchDenied("caller-role"); }
        return new(new(account, device, caller.Session, caller.Id, new(caller.RootPid, caller.RootStartUtc)),
            caller.Chain, role, seat);
    }

    internal static FleetRoleDecision Check(FleetRoleCaller caller, FleetRoleRequest request,
        FleetRoleLaunchPolicy local, FleetRoleSnapshot? account, bool hostAllowed,
        FleetRoleTarget? endTarget, Func<AgentAuditEntry, bool> append)
    {
        var reason = Evaluate(caller, request, local, account, hostAllowed, endTarget);
        var entry = new AgentAuditEntry("local", request.Request.ToString("D"),
            AgentProtocol.Principal(caller.Subject.SourceHost, caller.Subject.Session), caller.Chain,
            "fleet.role.authorize", request.Request.ToString("D"), reason is null ? "allowed" : "refused",
            reason ?? "none")
        { RoleAuthorization = new(request.Action is LaunchProtocol.Launch or FleetStopCommands.Op ? request.Action : "unknown",
            Word(caller.RecordedCoordinatorRole), Word(caller.Seat), Word(request.Role),
            Session(request.Session), request.Seat is null ? null : Word(request.Seat), Session(request.Predecessor)) };
        return append(entry) ? new(reason is null, reason ?? "none") : new(false, "audit-unavailable");
    }

    internal static FleetRoleDecision Record(FleetRoleCaller caller, FleetRoleRequest request, string? reason,
        Func<AgentAuditEntry, bool> append, string action = "fleet.role.authorize", long? policyVersion = null)
    {
        var entry = new AgentAuditEntry("local", request.Request.ToString("D"),
            AgentProtocol.Principal(caller.Subject.SourceHost, caller.Subject.Session), caller.Chain,
            action, request.Request.ToString("D"), reason is null ? "allowed" : "refused",
            reason ?? "none")
        { RoleAuthorization = new(request.Action is LaunchProtocol.Launch or FleetStopCommands.Op ? request.Action : "unknown",
            Word(caller.RecordedCoordinatorRole), Word(caller.Seat), Word(request.Role),
            Session(request.Session), request.Seat is null ? null : Word(request.Seat), Session(request.Predecessor), policyVersion) };
        return append(entry) ? new(reason is null, reason ?? "none") : new(false, "audit-unavailable");
    }

    internal static readonly TimeSpan MaxAccountReadAge = TimeSpan.FromSeconds(30);

    // Admission and dispatch both take the account policy through here. An offline, stale or unsigned read refuses
    // (fleet-launch-by-role.md, "Fleet-wide state"); there is no fallback to the receiver-local setting.
    internal static string? ReadAccount(FleetRoleAccountRead? read, RosterVerifier? roster, FleetRoleAccountFence fence,
        DateTimeOffset now, out FleetRoleAccountPolicy? verified)
    {
        verified = null;
        if (read?.Policy is not { } p || roster is null || read.ConfirmedAt > now || now - read.ConfirmedAt > MaxAccountReadAge)
        { return "authority-unavailable"; }
        // A deserialized record can carry nulls anywhere; each one refuses rather than throwing past the audit.
        if (p.Account != roster.Account || p.Version <= 0 || p.Policy?.LeadRoles is not { } leads
            || leads.Any(r => r is null) || p.ChiefRole is null || !Valid(p.Policy)
            || !p.Policy.LeadRoles.Contains(p.ChiefRole, StringComparer.Ordinal)
            || p.IssuedAt > read.ConfirmedAt.AddSeconds(PersonCommand.SkewSeconds)) { return "policy"; }
        // The same signer rules as a person command: a host, a device on probation or held, or one whose sign key
        // collides with a host key is never person authority.
        if (p.By is null || p.Sig is null || p.Uv is { AuthenticatorData: null } or { ClientDataJson: null } or { Signature: null })
        { return "person-proof"; }
        var signed = p.Signed();
        if (roster.State.ActiveAdd(p.By) is not { } add
            || roster.Graph[add].Body.Device is not { IsPerson: true, Sign: { } key } device
            || roster.OnProbation(add) || roster.Held.Contains(p.By) || roster.SignerKeyCollides(add)
            || P256.ReadDer(p.Sig) is not { } der || !P256.IsLowS(der.S) || !P256.Verify(key, signed, p.Sig)
            || PresenceProof.Check(signed, device, Presence.RoleCommand, p.Uv) is not null) { return "person-proof"; }
        if (!fence.Observe(p.Version, signed)) { return "policy-version"; }
        verified = p;
        return null;
    }

    // The effect fence: the adapter calls this after any queue, just before the process starts or the end is signalled,
    // with freshly reread local/host switches, never their admission snapshots, and the version admission read.
    // A kill or any other person change takes a new version, so a request queued under
    // the old one refuses rather than outliving the decision it was admitted under.
    internal static FleetRoleDecision Dispatch(FleetRoleCaller caller, FleetRoleRequest request, long admitted,
        FleetRoleLaunchPolicy local, bool hostAllowed, Func<FleetRoleAccountRead?> read, RosterVerifier? roster,
        FleetRoleAccountFence fence, Func<DateTimeOffset> clock, Func<AgentAuditEntry, bool> append)
    {
        FleetRoleAccountPolicy? current = null;
        string? Evaluate()
        {
            if (!local.Enabled || !hostAllowed) { return "kill-switch"; }
            if (!Valid(local)) { return "policy"; }
            FleetRoleAccountRead? fresh;
            try { fresh = read(); }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException
                or TimeoutException or UnauthorizedAccessException or OperationCanceledException
                or JsonException or HttpRequestException or WebSocketException)
            { return "authority-unavailable"; }
            // The clock is read after the store answers, so a read confirmed during this call is never "from the future".
            if (ReadAccount(fresh, roster, fence, clock(), out current) is { } problem) { return problem; }
            if (!current!.Policy.Enabled) { return "kill-switch"; }
            if (current.Version != admitted) { return "policy-version"; }
            if (caller.Subject.Account != current.Account) { return "peer-not-trusted"; }
            if (!local.LeadRoles.Contains(caller.RecordedCoordinatorRole, StringComparer.Ordinal)
                || !current.Policy.LeadRoles.Contains(caller.RecordedCoordinatorRole, StringComparer.Ordinal)) { return "caller-role"; }
            if (request.Action == LaunchProtocol.Launch && !Worker(request.Role)
                && (!local.LeadRoles.Contains(request.Role, StringComparer.Ordinal)
                    || !current.Policy.LeadRoles.Contains(request.Role, StringComparer.Ordinal))) { return "successor"; }
            return null;
        }
        var reason = Evaluate();
        return Record(caller, request, reason, append, "fleet.role.dispatch", current?.Version);
    }

    static string? Evaluate(FleetRoleCaller caller, FleetRoleRequest request, FleetRoleLaunchPolicy local,
        FleetRoleSnapshot? account, bool hostAllowed, FleetRoleTarget? endTarget)
    {
        if (request.Request == Guid.Empty || request.Action is not (LaunchProtocol.Launch or FleetStopCommands.Op)
            || !LaunchProtocol.IsRole(request.Role)) { return "bad-argument"; }
        if (account is null) { return "authority-unavailable"; }
        if (!local.Enabled || !account.Policy.Enabled || !hostAllowed) { return "kill-switch"; }
        if (!Valid(local) || !Valid(account.Policy) || account.LiveReservations < 0 || account.CallerLaunchesLastHour < 0)
        { return "policy"; }
        if (!account.Policy.LeadRoles.Contains(account.ChiefRole, StringComparer.Ordinal)) { return "policy"; }
        var subject = caller.Subject;
        if (!FleetSessionId.IsCanonical(subject.Session) || string.IsNullOrWhiteSpace(subject.Credential)
            || subject.ProcessInstance.Pid <= 0 || subject.ProcessInstance.StartedAt == default)
        { return "caller"; }
        if (string.IsNullOrWhiteSpace(account.Account) || subject.Account != account.Account
            || !account.Devices.Contains(subject.SourceHost) || !account.Devices.Contains(account.Receiver))
        { return "peer-not-trusted"; }
        if (!local.LeadRoles.Contains(caller.RecordedCoordinatorRole, StringComparer.Ordinal)
            || !account.Policy.LeadRoles.Contains(caller.RecordedCoordinatorRole, StringComparer.Ordinal))
        { return "caller-role"; }
        if (account.Seats.Any(s => !LaunchProtocol.IsRole(s.Id))
            || account.Seats.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != account.Seats.Count)
        { return "seat"; }
        if (!LaunchProtocol.IsRole(caller.Seat)) { return "caller-seat"; }
        var holder = account.Seats.SingleOrDefault(s => s.Id == caller.Seat);
        if (holder is null || holder.Holder != subject || holder.Role != caller.RecordedCoordinatorRole
            || holder.State != "active" || holder.Fenced || holder.PendingSuccessor)
        { return "caller-seat"; }
        if (request.Action == FleetStopCommands.Op)
        {
            return request.Seat is null && request.Predecessor is null
                && request.Session is { } session && FleetSessionId.IsCanonical(session)
                && endTarget is not null && endTarget.Session == session && endTarget.Role == request.Role
                && Worker(endTarget.Role) ? null : "scope";
        }
        if (request.Session is not null) { return "bad-argument"; }
        if (account.LiveReservations >= Math.Min(local.LivePerMachine, account.Policy.LivePerMachine)
            || account.CallerLaunchesLastHour >= Math.Min(local.LaunchesPerCallerPerHour, account.Policy.LaunchesPerCallerPerHour))
        { return "cap"; }
        if (Worker(request.Role))
        { return request.Seat is null && request.Predecessor is null ? null : "scope"; }
        if (!local.LeadRoles.Contains(request.Role, StringComparer.Ordinal)
            || !account.Policy.LeadRoles.Contains(request.Role, StringComparer.Ordinal)
            || request.Seat is null || request.Predecessor is null || !FleetSessionId.IsCanonical(request.Predecessor))
        { return "successor"; }
        var seat = account.Seats.SingleOrDefault(s => s.Id == request.Seat);
        if (seat is null || seat.Role != request.Role || seat.Holder.Session != request.Predecessor
            || seat.Holder.Account != account.Account || !seat.Fenced || seat.PendingSuccessor
            || seat.State is not ("ended" or "unreachable"))
        { return "successor-seat"; }
        return request.Role == account.ChiefRole || caller.RecordedCoordinatorRole == account.ChiefRole ? null : "successor-caller";
    }

    static bool Worker(string role) => role is "builder" or "reviewer";
    static string Word(string value) => LaunchProtocol.IsRole(value) ? value : "unknown";
    static string? Session(string? value) => value is not null && FleetSessionId.IsCanonical(value) ? value : null;
    internal static bool Valid(FleetRoleLaunchPolicy policy) => policy.LivePerMachine is >= 1 and <= 60
        && policy.LaunchesPerCallerPerHour is >= 1 and <= 60 && policy.LeadRoles.Count is > 0 and <= 16
        && policy.LeadRoles.All(LaunchProtocol.IsRole)
        && policy.LeadRoles.Distinct(StringComparer.Ordinal).Count() == policy.LeadRoles.Count;
}

public sealed record FleetRoleAuthorizationAudit(string Action, string CallerRole, string CallerSeat,
    string TargetRole, string? TargetSession, string? Seat, string? Predecessor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PolicyVersion = null);
