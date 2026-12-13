using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public sealed record FleetStopInput(int Version, Guid Request, Guid Grant, string Session, string? Target = null, bool? ChiefOverride = null);
public sealed record FleetStopReceipt(Guid Request, Guid Grant, long Generation, string Outcome, string? Reason,
    string? SessionId = null, GrantUsage? Usage = null, GrantCaps? Caps = null);

public sealed partial class FleetStopCommands(string folder, P256KeyPair key, Func<string?> account, string device,
    AgentCredentials credentials, SessionService sessions, ISessionSource source, StopService stops,
    Func<int, GrantProcessObservation>? inspect = null, Func<string, bool>? unpushed = null, AgentAuditLog? stopAudit = null, Func<string, bool>? oneShot = null)
{
    public const string Op = "fleet.end";
    // Owner, Dec 13 (Phase 1 is grantless): an end by launch record whose --target is another host of this account is sent there (G10).
    internal Func<string?, bool>? IsRemote { get; init; }
    internal Func<AgentCredential, FleetStopInput, Task<FleetStopReceipt>>? RemoteEnd { get; init; }
    // Whether the session's latest launched request record is an agent's Home Assistant payload request (owner ruling A, Dec 13).
    internal Func<string, bool>? AgentRequested { get; init; }
    // A card press writes no record and a pipe launch's is its own; only an agent's HA payload request is left. Records keep a session 24 hours.
    internal static bool HaAgentRequest(Core.Launch.LaunchRequestStore? requests, string session)
    {
        try
        {
            return requests?.All().Where(r => r.State == Core.Launch.LaunchRequestState.Launched && string.Equals(r.Session, session, StringComparison.OrdinalIgnoreCase))
                .MaxBy(r => r.ChangedAt) is { } record && AgentPipeLaunch.LaunchIdOfRecord(record.Id) is null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }
    // N4 (#6860): a worker is standing unless its launch request record, while retained, says end-when-idle; a missing or unreadable record is standing.
    internal static bool EndsWhenIdle(Core.Launch.LaunchRequestStore? requests, string session) => EndWhenIdleRequest(requests, session) is not null;
    // The id of the session's latest launched request record when that record says end-when-idle; null otherwise or unreadable.
    internal static string? EndWhenIdleRequest(Core.Launch.LaunchRequestStore? requests, string session)
    {
        try
        {
            return requests?.All().Where(r => r.State == Core.Launch.LaunchRequestState.Launched && string.Equals(r.Session, session, StringComparison.OrdinalIgnoreCase))
                .MaxBy(r => r.ChangedAt) is { EndWhenIdle: true } record ? record.Id : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }
    // The record path's own placement rules (Placed, ByRecord), for the host's idle end (EndWhenIdleService): the session runs in an
    // approved launch workspace with a launch agent, neither excluded, and its folder holds no uncommitted or unpushed work (an
    // unreadable folder counts as pending). Null when the end may go ahead; else the refusal code fleet end would give.
    internal static string? IdleEndVeto(string folder, Session observed, Func<string, bool>? unpushed = null)
    {
        var (settings, problem) = HostSettings.Load(folder);
        if (problem is not null || settings.SectionProblems.Any()) { return "policy"; }
        var agent = observed.Agent.ToString().ToLowerInvariant();
        var approved = observed.Cwd is { } cwd && Path.IsPathFullyQualified(cwd)
            ? Folders.Launched(settings.Launch.Workspaces, cwd) ?? Worktrees.Managed(settings.Launch.Workspaces, cwd)?.Workspace : null;
        if (approved is null || !LaunchProtocol.Agents.Contains(agent) || settings.Agents.ExcludedWorkspaces.Contains(approved.Label)
            || settings.Agents.Excludes(observed.Id)) { return "scope"; }
        return (unpushed ?? UnpushedWork.Pending)(observed.Cwd!) ? "policy" : null;
    }
    // What the stop audit records of the request instead of its content: a digest of its fields, no secret.
    static string Digest(FleetStopInput i) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"fleet.end/1|{i.Request}|{i.Grant}|{i.Session}|{i.Target}")));
    readonly GrantStore store = new(folder, key, new(folder), new([], [], [], [], [], [], [], []));
    readonly AgentAuditLog audit = stopAudit ?? new(folder);
    readonly LocalApi.RefusalAudits refusals = new(TimeProvider.System);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true };

    public Task<FleetStopReceipt> HandleAsync(AgentCredential caller, JsonElement data) => HandleAsync(caller, data, null);
    internal Task<FleetStopReceipt> HandleAsync(AgentCredential caller, JsonElement data, Func<string, string, Task<FleetEndCommands.TargetRead>>? readTarget) =>
        HandleCoreAsync(new(credentials.PrincipalOf(caller), caller.Chain, "local", caller, null), data, readTarget);
    // G10 (docs/design/fleet-grants.md, "Remote targets"): a stop from another host of this account, with the subject the grant names. Same
    // grant gate, counters, audit and stopper as a local stop; the credential-liveness check belongs to the source host, which attested it.
    // A remote stop always names a grant: ending on the host's own launch record alone is local-only.
    internal Task<FleetStopReceipt> HandleRemoteAsync(GrantSubject subject, JsonElement data) =>
        HandleCoreAsync(new(AgentProtocol.Principal(subject.SourceHost, subject.Session), [], "relay", null, subject), data);
    // A refusal after the envelope verified is the peer device's own refused use: one refused audit row through the same function and hourly
    // limiter as every other refused stop; if the row cannot be written, that is the refusal (as for the launch receiver).
    internal string AuditRemoteRefusal(string device, FleetStopInput input, string reason)
    {
        try { LocalApi.AuditRefusal(AgentProtocol.Principal(device, "unmatched"), [], Ops.SessionStop, JsonSerializer.SerializeToElement(input, ProtocolJson.Options), audit, reason, refusals); }
        catch (InvalidOperationException) { return "audit-unavailable"; }
        return reason;
    }
    sealed record StopCaller(string Principal, string[] Chain, string Path, AgentCredential? Credential, GrantSubject? Remote);
    GrantSubject RemoteSubject(GrantSubject s) => account() is { Length: > 0 } mine && s.Account == mine && s.SourceHost != device
        && s.SourceHost.Length == 32 && s.SourceHost.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
        && !string.IsNullOrWhiteSpace(s.Session) && !string.IsNullOrWhiteSpace(s.Credential) && s.ProcessInstance.Pid > 0
        ? s : throw new FleetLaunchDenied("policy");
    async Task<FleetStopReceipt> HandleCoreAsync(StopCaller caller, JsonElement data,
        Func<string, string, Task<FleetEndCommands.TargetRead>>? readTarget = null, bool ownsLeases = false)
    {
        IDisposable? requestLease = null, sessionLease = null;
        FleetStopInput? input = null;
        GrantDocument? grant = null;
        StopTarget? target = null;
        WorkspaceConfig? workspace = null;
        string principal = caller.Principal;
        AgentAuditEntry? intent = null;
        Session? recoverySession = null;
        var recovery = false;
        // The Chief's standing override (#6860): denied to anyone else, used only when the final check needs it, audited once either way.
        bool chiefDenied = false, chiefOverride = false, chiefAudited = false;
        var standingBy = "chief-override";
        FleetStopReceipt Receipt(string outcome, string? reason) =>
            new(input?.Request ?? Guid.Empty, input?.Grant ?? Guid.Empty, grant?.Generation ?? 0, outcome, reason, target?.Session);
        AgentAuditEntry Entry(string phase, string outcome, string reason) =>
            new(caller.Path, input!.Request.ToString(), principal, caller.Chain, Ops.SessionStop,
                target?.Session ?? input.Request.ToString(), outcome, Gate: new(1, Guid.NewGuid(), Guid.Empty, 0,
                    phase, caller.Path, "agent", target is null ? input.Grant == Guid.Empty ? Guid.Parse(input.Session) : input.Grant
                        : StopAudit.Identity(Guid.Parse(target.Session), target.ProcessInstance.Pid, target.ProcessInstance.StartedAt),
                    reason is "none" ? "none" : outcome == "unconfirmed" ? "unconfirmed" : "refused",
                    Generation: grant?.Generation, PayloadDigest: grant is null ? null : Digest(input), Caps: grant?.Caps))
            { Grant = input.Grant.ToString() };
        FleetStopReceipt Refused(string reason)
        {
            var entry = input is not null ? Entry("terminal", "refused", reason)
                : new AgentAuditEntry(caller.Path, "", principal, caller.Chain, Ops.SessionStop, "", "refused", reason);
            if (chiefDenied && !audit.Append(new(caller.Path, input!.Request.ToString(), principal, caller.Chain, "fleet.end.chief-override",
                target?.Session ?? input.Session, "refused", reason))) { reason = "audit-unavailable"; }
            return Receipt("refused", audit.Append(entry) ? reason : "audit-unavailable");
        }
        try
        {
            if (data.ValueKind != JsonValueKind.Object || ProtocolJson.ByteCount(data) > 4096
                || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1))
            { return Refused("bad-argument"); }
            input = data.Deserialize<FleetStopInput>(Json);
            if (input is null || input.Version != 1 || input.Request == Guid.Empty
                || input.ChiefOverride is not null && (input.ChiefOverride != true || input.Grant != Guid.Empty)
                || input.Grant == Guid.Empty && !FleetSessionId.IsCanonical(input.Session)
                || !(FleetSessionId.IsCanonical(input.Session) || input.Session is { Length: 16 }
                    && input.Session.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            { input = null; return Refused("bad-argument"); }
            // It goes signed by this host, which attests its own Chief: the target cannot read this host's launch records. The target's own
            // launch record, switches and rules then decide, as for a local end.
            if (caller.Credential is { } sender && RemoteEnd is { } remoteEnd && IsRemote?.Invoke(input.Target) == true)
            {
                if (input.Grant != Guid.Empty) { return Refused("scope"); }
                var chief = Chief();
                if (input.ChiefOverride == true && !chief) { chiefDenied = true; return Refused("person-required"); }
                return await remoteEnd(sender, input with { ChiefOverride = chief ? true : null });
            }
            if (!ownsLeases)
            {
                requestLease = await FleetEndGates.RequestAsync(folder, input.Request);
                sessionLease = await FleetEndGates.SessionAsync(folder, input.Session);
            }
            // No grant: the session is ended on the host's own launch record alone (#2741), by its exact id.
            var byRecord = input.Grant == Guid.Empty;
            var subject = caller.Remote is { } remote ? RemoteSubject(remote)
                : FleetGrantLaunch.Subject(credentials, account() ?? "", device, caller.Credential!, byRecord && HostSettings.RestrictionsOff(folder));
            string? Machine()
            {
                var (settings, problem) = HostSettings.Load(folder);
                if (problem is not null || settings.SectionProblems.Any() || caller.Credential is { } live && !credentials.IsLive(live)) { return "policy"; }
                // The restrictions-off opening for a nested caller is rechecked at dispatch, so turning restrictions on refuses one already admitted.
                if (byRecord && settings.Agents.Restrictions && caller.Credential is { } c && (c.Depth != 0 || c.LaunchId == AgentCredentials.AdoptedLaunch)) { return "policy"; }
                return settings.ReadOnly || sessions.ReadOnly?.Invoke() is not null || !settings.Agents.Enabled || !settings.Launch.Enabled ? "kill-switch" : null;
            }
            var (rows, complete) = GateAuditProjection.Load(folder);
            if (!complete) { return Refused("audit-unavailable"); }
            // The request id is bound by its durable intent row, so a restart (an empty in-memory memory) never
            // dispatches it again, and a retry after the stop ended returns what was recorded instead of
            // meeting a session that is gone. A request refused before dispatch has no intent and may be sent
            // again; one bound to another grant, caller, session or payload refuses.
            // An intent voided with no key sent (a "cancelled" terminal) binds nothing, so its retry starts clean.
            var request = input.Request.ToString();
            var bound = rows.Where(r => r.Action == Ops.SessionStop && r.Request == request
                && r.Gate is { Phase: "intent" } g && !rows.Any(c => c.Request == request
                && c.Gate is { Phase: "terminal", ReasonCode: "cancelled" } t && t.Operation == g.Operation)).ToArray();
            if (bound.Length != 0)
            {
                var digest = Digest(input);
                if (bound.Any(r => r.Grant != input.Grant.ToString() || r.Principal != principal
                    || r.Target is not { Length: >= 16 } at || !(at == input.Session || at.Replace("-", "")[..16] == input.Session)
                    || r.Gate!.PayloadDigest is { } recorded && recorded != digest))
                { return Refused("duplicate-id"); }
                // A replay is still a use of the grant: its validity, the caller's standing and the kill-switch
                // are rechecked now (only the session-scope part of the full check cannot apply, the session
                // being gone), and the generation it was bound under must still be the grant's.
                string? denied = byRecord ? Machine() : null;
                var standing = byRecord ? new GrantStoreResult(GrantStoreProblem.None) : store.Transaction(state =>
                {
                    var found = store.Find(state, input.Grant, state.Grants.SingleOrDefault(g => g.Id == input.Grant)?.Generation ?? 1, checkTime: true);
                    if (!found.Usable) { denied = FleetGrantLaunch.StoreReason(found.Problem); }
                    else if (state.Counters is { } seen && seen.ObservedAt > DateTimeOffset.UtcNow) { denied = "grant-expired"; }
                    else if (!found.Grant!.Subjects.Contains(subject)) { denied = "scope"; }
                    else if (bound.Any(r => r.Gate!.Generation is { } was && was != found.Grant.Generation)) { denied = "duplicate-id"; }
                    else { denied = Machine(); }
                    return (null, new(GrantStoreProblem.None));
                }, allowNew: false);
                if (!standing.Usable || denied is not null) { return Refused(denied ?? FleetGrantLaunch.StoreReason(standing.Problem)); }
                // The outcome is the terminal row of that very operation (the intent's Gate.Operation) under the
                // same grant, caller and session; more than one distinct terminal cannot be trusted.
                var session = bound[0].Target!;
                var operations = bound.Select(r => r.Gate!.Operation).ToHashSet();
                var terminal = rows.Where(r => r.Action == Ops.SessionStop && r.Request == request
                        && r.Gate is { Phase: "terminal" } g && operations.Contains(g.Operation)
                        && r.Grant == input.Grant.ToString() && r.Principal == principal && r.Target == session)
                    .Select(r => (r.Outcome, r.Gate!.ReasonCode)).Distinct().ToArray();
                if (terminal is not [("ended", _)])
                { return new(input.Request, input.Grant, bound[0].Gate!.Generation ?? 0, "unconfirmed", "duplicate-id", session); }
                return audit.Append(new(caller.Path, request, principal, caller.Chain, "fleet.end.replay",
                    session, "ended", "none") { Grant = input.Grant.ToString() })
                    ? new(input.Request, input.Grant, bound[0].Gate!.Generation ?? 0, "ended", null, session)
                    : new(input.Request, input.Grant, bound[0].Gate!.Generation ?? 0, "unconfirmed", "audit-unavailable", session);
            }
            // Recorded requests replay above without a live target; new targets must resolve before command-side safety checks.
            var selected = input.Session;
            if (readTarget is not null)
            {
                var resolved = await readTarget(input.Session, device);
                if (resolved.Problem is { } denied) { return Refused(denied); }
                if (resolved.Session is not { } full || !FleetSessionId.IsCanonical(full)) { return Refused("scope"); }
                selected = full;
            }
            // The host's own view of where the session runs: an approved workspace and a launch agent, neither excluded.
            (string? Denied, string? Agent, WorkspaceConfig? Place) Placed(string session, bool rootExited = false)
            {
                // This read has the exclusion lists, so a problem in it refuses too, whatever the kill-switch read saw.
                var (settings, problem) = HostSettings.Load(folder);
                if (problem is not null || settings.SectionProblems.Any()) { return ("policy", null, null); }
                var observed = source.GetForStop(session) ?? (rootExited ? recoverySession : null);
                var agent = observed?.Agent.ToString().ToLowerInvariant();
                var approved = observed?.Cwd is { } cwd && Path.IsPathFullyQualified(cwd)
                    ? Folders.Launched(settings.Launch.Workspaces, cwd) ?? Worktrees.Managed(settings.Launch.Workspaces, cwd)?.Workspace : null;
                if (approved is null || agent is null || !LaunchProtocol.Agents.Contains(agent) || workspace is not null && workspace != approved
                    || settings.Agents.ExcludedWorkspaces.Contains(approved.Label)) { return ("scope", null, null); }
                workspace = approved;
                if (settings.Agents.Excludes(subject.Session) || settings.Agents.Excludes(session)) { return ("scope", null, null); }
                return (null, agent, approved);
            }
            // One git read per request: prepare and dispatch share it.
            bool? pending = null;
            // The Chief (#6860): agents.chiefRole, set by a person, names the role only a person's launch records on the caller's own session.
            bool Chief()
            {
                // A remote caller is the Chief only as its own host, which signed this request, attested (above).
                if (caller.Remote is not null) { return input?.ChiefOverride == true; }
                try
                {
                    return caller.Credential is { Kind: "session", Scope: AgentProtocol.ScopeReadReplyLaunch } c && c.LaunchId != AgentCredentials.AdoptedLaunch
                        && credentials.IsLive(c) && HostSettings.Load(folder) is ({ Agents.ChiefRole: { } chief }, null) && sessions.IsChief(c, chief);
                }
                catch (InvalidOperationException) { return false; }
            }
            // The caller's own launch started this exact process: its terminal session.launch row names the caller, the session and the process.
            bool Launcher(StopTarget found) => rows.Any(r => r.Action == "session.launch" && r.Outcome == "started" && r.Principal == principal
                && string.Equals(r.Target, found.Session, StringComparison.OrdinalIgnoreCase) && r.Gate is { Phase: "terminal", LaunchProcess: { } launched } && launched == found.ProcessInstance);
            // No grant: the launch record must show an agent started this exact process; no record, or one that cannot be read, refuses.
            string? ByRecord(bool rootExited = false)
            {
                // A held tree's recovery whose root has exited (proven on its held handle) keeps the exact target it bound.
                var found = sessions.GrantTarget(selected) ?? (rootExited && intent is not null ? target : null);
                if (found is null || target is not null && target != found || source.Held is not null
                    || string.Equals(found.Session, subject.Session, StringComparison.OrdinalIgnoreCase) || input.Target is not null && input.Target != device) { return "scope"; }
                target = found;
                if (Machine() is { } machine) { return machine; }
                if (Placed(found.Session, rootExited).Denied is { } placed) { return placed; }
                // Owner ruling A (Dec 13): a reader an agent launched through Home Assistant has no fleet record; only the Chief ends one, and
                // only one this host launched once as this very process (never resumed, no coordinator role). Other rules below still apply.
                try { if (!sessions.IsFleetWorker(found) && !(AgentRequested?.Invoke(found.Session) == true && sessions.LaunchedOnce(found) && Chief())) { return "scope"; } }
                catch (InvalidOperationException) { return "scope"; }
                // Phase 1 is grantless (owner, Dec 13): a standing worker (#6860) is ended by the agent whose launch started this very process,
                // or by the Chief, with no flag; any other agent is refused. A lead is never a fleet worker, so only a person ends one.
                if (input.ChiefOverride == true && !Chief()) { chiefDenied = true; return "person-required"; }
                // Another host's agent ends only a worker its launch started, or as that host's attested Chief, whatever the worker's standing.
                if (caller.Remote is not null && !Launcher(found) && !Chief()) { return "scope"; }
                if (chiefOverride = oneShot?.Invoke(found.Session) != true)
                {
                    if (input.ChiefOverride != true && Launcher(found)) { standingBy = "launcher"; }
                    else if (input.ChiefOverride == true || Chief()) { standingBy = "chief-override"; }
                    else { return "standing"; }
                }
                // Uncommitted or unpushed work in its folder is never ended over; an unreadable folder counts as pending.
                return (source.GetForStop(found.Session) ?? (rootExited ? recoverySession : null))?.Cwd is { } cwd
                    && !(pending ??= (unpushed ?? UnpushedWork.Pending)(cwd)) ? null : "policy";
            }
            string? Check(GrantStore.State state, bool rootExited = false)
            {
                var found = store.Find(state, input.Grant, grant?.Generation
                    ?? state.Grants.SingleOrDefault(g => g.Id == input.Grant)?.Generation ?? 1, checkTime: true);
                if (!found.Usable) { return FleetGrantLaunch.StoreReason(found.Problem); }
                if (state.Counters is { } counters && counters.ObservedAt > DateTimeOffset.UtcNow) { return "grant-expired"; }
                grant = found.Grant!;
                var own = (state.Counters?.Reservations ?? []).Where(r => r.Grant == grant.Id && r.Subject == subject
                    && r.State == GrantReservationState.Committed && r.Target is not null).Select(r => new GrantLaunch(grant.Id, subject, r.Target!)).ToArray();
                var candidates = own.Select(l => l.Target).Concat(grant.StopTargets.IsDefault ? [] : grant.StopTargets).Distinct()
                    .Where(t => t.Session == selected || t.Session.Replace("-", "")[..16] == selected).ToArray();
                if (candidates.Length != 1 || target is not null && target != candidates[0]) { return "scope"; }
                target = candidates[0];
                var currentTarget = sessions.GrantTarget(target.Session);
                if (target != currentTarget && !(rootExited && intent is not null && currentTarget is null)
                    || source.Held is not null || input.Target is not null && input.Target != device)
                { return "scope"; }
                if (Machine() is { } machine) { return machine; }
                var (denied, agent, approved) = Placed(target.Session, rootExited);
                if (denied is not null) { return denied; }
                if (recovery)
                {
                    try { if (!sessions.IsAgentLaunched(target)) { return "scope"; } }
                    catch (InvalidOperationException) { return "scope"; }
                }
                // Stop checks machine/workspace/agent; launch-only selections are inert.
                var scope = new GrantScope([device], [approved!.Label], [agent!],
                    ["default"], ["default"], ["medium"], ["default"], ["ask"]);
                var policy = new HostPolicySnapshot(account() ?? "", new(device, Path.GetFileName(folder)), subject,
                    scope, grant.Caps, false, true, Launches: [.. own], StopTargets: [target]);
                if (!GrantEvaluator.Evaluate(grant, policy, new(subject, "stop", device, approved!.Label,
                    agent!, Target: target), DateTimeOffset.UtcNow).Allowed) { return "scope"; }
                if (state.Counters?.Reservations.Any(r => r.Request == input.Request) == true) { return "duplicate-id"; }
                return null;
            }
            string? denial = null;
            var prepared = byRecord ? new GrantStoreResult(GrantStoreProblem.None) : store.Transaction(state => { denial = Check(state); return (null, new(GrantStoreProblem.None)); }, allowNew: false);
            if (byRecord) { denial = ByRecord(); }
            if (!prepared.Usable || denial is not null) { return Refused(denial ?? FleetGrantLaunch.StoreReason(prepared.Problem)); }
            recoverySession = source.GetForStop(target!.Session);
            recovery = recoverySession is { } observed && StopService.Recoverable(observed);
            // A Home Assistant reader (admitted with no fleet record) has no recovery hold: an errored or unresponding one is a person's to end.
            if (recovery && byRecord && !sessions.IsFleetWorker(target!)) { return Refused("scope"); }
            var heldBefore = false;
            bool Dispatch(int pid, DateTimeOffset at, bool rootExited)
            {
                (GrantStore.State? Next, GrantStoreResult Result) Bind(GrantStore.State? state)
                {
                    denial = byRecord ? ByRecord(rootExited) : Check(state!, rootExited);
                    if (denial is not null || target!.ProcessInstance != new ProcessInstance(pid, at)) { denial ??= "scope"; return (null, new(GrantStoreProblem.None)); }
                    if (chiefOverride && !chiefAudited && !(chiefAudited = audit.Append(new(caller.Path, input.Request.ToString(), principal, caller.Chain,
                        "fleet.end.chief-override", target.Session, "attempted", standingBy))))
                    { denial = "audit-unavailable"; return (null, new(GrantStoreProblem.None)); }
                    if (intent is null)
                    {
                        intent = Entry("intent", "attempted", "none");
                        if (!audit.Append(intent)) { intent = null; denial = "audit-unavailable"; }
                        if (intent is not null && recovery)
                        {
                            // Phase 1 (#6381): an errored or not-responding worker is ended on its launch record alone, its tree
                            // held in that record (no grant counters) until the end is proven, as a grant's recovery holds it.
                            heldBefore = byRecord ? sessions.RecoveryHeld(target!) : state!.Counters?.RecoveryTargets?.Contains(target!) == true;
                            try { if (!sessions.HoldRecoveryTree(target!, true)) { denial = "audit-unavailable"; return (null, new(GrantStoreProblem.None)); } }
                            catch (InvalidOperationException) { denial = "audit-unavailable"; return (null, new(GrantStoreProblem.None)); }
                            if (byRecord) { return (null, new(GrantStoreProblem.None)); }
                            return (GrantStore.Next(GrantCounters.HoldTree(state!, target!, true, DateTimeOffset.UtcNow), input.Grant, "grant.update"), new(GrantStoreProblem.None));
                        }
                    }
                    return (null, new(GrantStoreProblem.None));
                }
                var authorized = byRecord ? Bind(null).Item2 : store.Transaction(Bind, allowNew: false);
                if (!authorized.Usable) { denial = FleetGrantLaunch.StoreReason(authorized.Problem); }
                return authorized.Usable && denial is null;
            }
            var replayed = false;
            bool? cancelled = null;
            bool Release() => sessions.HoldRecoveryTree(target!, false) && (byRecord
                || store.Transaction(state => (GrantStore.Next(GrantCounters.HoldTree(state, target!, false, DateTimeOffset.UtcNow), input.Grant, "grant.update"),
                    new(GrantStoreProblem.None)), allowNew: false, priorEffects: true).Usable);
            // Proven to have sent no key: a hold this operation set is released (an earlier unconfirmed one's is kept), then its intent closes once.
            void Void()
            {
                if (intent is not null && (!recovery || heldBefore || Release())) { cancelled = audit.Append(intent with { Outcome = "refused", Gate = intent.Gate! with { Phase = "terminal", ReasonCode = "cancelled" } }); intent = null; }
            }
            var result = await stops.StopAuditedAsync(new() { Id = target!.Session, Request = input.Request.ToString() },
                (pid, at) => Dispatch(pid, at, false), principal: principal, onReplay: () => replayed = true,
                personConfirmation: false, fleetRecovery: recovery, beforeTreeDispatch: (pid, at) => Dispatch(pid, at, true), voidDispatch: Void);
            var uncertainRecovery = recovery && intent is not null && result.Outcome != StopOutcome.Ended;
            var reason = uncertainRecovery ? denial == "audit-unavailable" ? denial : "still-running"
                : denial ?? (result.Outcome == StopOutcome.Confirm || result.Reason == StopService.ComposerRefusal ? "person-required"
                : result.Outcome == StopOutcome.Ended ? "none" : result.Reason == "still-running" ? "still-running" : "policy");
            var outcome = result.Outcome == StopOutcome.Ended ? "ended" : uncertainRecovery || result.Outcome == StopOutcome.Failed ? "unconfirmed" : "refused";
            if (replayed)
            {
                return audit.Append(new(caller.Path, input.Request.ToString(), principal, caller.Chain, "fleet.end.replay",
                    target.Session, outcome, reason) { Grant = input.Grant.ToString() })
                    ? Receipt(outcome, reason == "none" ? null : reason) : Receipt("unconfirmed", "audit-unavailable");
            }
            if (intent is null) { return cancelled switch { true => Receipt("refused", reason), false => Receipt("unconfirmed", "audit-unavailable"), null => Refused(reason) }; }
            if (recovery && outcome == "ended" && !Release())
            { return Receipt("unconfirmed", "audit-unavailable"); }
            if (!audit.Append(intent with { Outcome = outcome, Gate = intent.Gate! with
                { Phase = "terminal", ReasonCode = reason == "none" ? "none" : outcome == "unconfirmed" ? "unconfirmed" : "refused" } }))
            { return Receipt("unconfirmed", "audit-unavailable"); }
            if (outcome == "refused" || outcome == "unconfirmed" && denial is not null) { return Receipt(outcome, reason); }
            if (byRecord)
            {
                // Frees the launch's live slot, as the grant path's reconcile does, or repeated stops would exhaust the cap.
                if (outcome == "ended") { credentials.LaunchGate.SessionEnded(target!.Session); }
                return Receipt(outcome, reason == "none" ? null : reason);
            }
            var counters = new GrantCounters(store);
            if (outcome == "ended" && !counters.Reconcile(input.Grant, _ => new(null),
                inspect ?? FleetGrantLaunch.Observe, session => credentials.LaunchGate.SessionEnded(session)).Accepted)
            { return Receipt("unconfirmed", "audit-unavailable"); }
            var usage = counters.Read(input.Grant, grant!.Generation);
            if (!usage.Accepted) { return Receipt("unconfirmed", "audit-unavailable"); }
            return Receipt(outcome, reason == "none" ? null : reason) with { Usage = usage.Usage, Caps = grant.Caps };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return intent is null ? Refused(e is FleetLaunchDenied ? e.Message : e is JsonException ? "bad-argument" : "audit-unavailable")
            : Receipt("unconfirmed", "audit-unavailable"); }
        finally { sessionLease?.Dispose(); requestLease?.Dispose(); }
    }
}
