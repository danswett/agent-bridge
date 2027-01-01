using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Force (owner, Dec 15): end a working (mid-turn) session too; only an end by the host's record (no grant) takes it.
public sealed record FleetStopInput(int Version, Guid Request, Guid Grant, string Session, string? Target = null, bool? ChiefOverride = null, bool? Force = null);
public sealed record FleetStopReceipt(Guid Request, Guid Grant, long Generation, string Outcome, string? Reason,
    string? SessionId = null, GrantUsage? Usage = null, GrantCaps? Caps = null);

public sealed partial class FleetStopCommands(string folder, P256KeyPair key, Func<string?> account, string device,
    AgentCredentials credentials, SessionService sessions, ISessionSource source, StopService stops,
    Func<int, GrantProcessObservation>? inspect = null, AgentAuditLog? stopAudit = null, Action<string>? log = null)
{
    public const string Op = "fleet.end";
    // Owner, Dec 13 (Phase 1 is grantless): an end by launch record whose --target is another host of this account is sent there (G10).
    internal Func<string?, bool>? IsRemote { get; init; }
    internal Func<AgentCredential, FleetStopInput, Task<FleetStopReceipt>>? RemoteEnd { get; init; }
    // #10503: the Chief is a live session credential that holds the Chief seat for the role this host's agents.chiefRole names, as the
    // incarnation seated (S2: a person's Make Chief press, or its predecessor's handoff), or, while no seat exists, whose own session a person's launch
    // recorded in that role. One holder: once there is a seat, only the seat counts. Only a person sets chiefRole or seats a Chief, and an
    // agent's launch records no role, so no agent grants it to itself. An unreadable setting, record or seat is no Chief.
    internal bool Chief(AgentCredential caller)
    {
        try
        {
            if (caller.Kind != "session" || !credentials.IsLive(caller)) { return false; }
            var (settings, problem) = HostSettings.Load(folder);
            if (problem is not null || settings.SectionProblems.Any() || settings.Agents.ChiefRole is not { Length: > 0 } role) { return false; }
            var (seat, readable) = ChiefSeat.Read(folder);
            if (!readable) { return false; }
            return seat is { } s && s.Role == role
                ? string.Equals(s.Session, caller.Session, StringComparison.OrdinalIgnoreCase) && sessions.HoldsSeat(caller, s.Pid, s.Started)
                : sessions.IsChief(caller, role);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return false; }
    }
    // #10503 (Jz-5u): this machine's own off-switches, read for an end sent to another host too; null while they are on.
    internal string? MachineOff()
    {
        try
        {
            var (settings, problem) = HostSettings.Load(folder);
            return problem is not null || settings.SectionProblems.Any() ? "settings" : SwitchedOff(settings) ? "kill-switch" : null;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return "settings"; }
    }
    bool SwitchedOff(HostSettings settings) => settings.ReadOnly || sessions.ReadOnly?.Invoke() is not null || !settings.Agents.Enabled || !settings.Launch.Enabled;
    // N4 (#6860): a worker is standing unless its launch request record, while retained, says end-when-idle; a missing or unreadable record is standing.
    internal static bool EndsWhenIdle(Core.Launch.LaunchRequestStore? requests, string session, Func<Guid, string, bool>? launchedBy = null) =>
        EndWhenIdleRequest(requests, session, launchedBy) is not null;
    // The id of the session's latest launched request record when that record says end-when-idle (or, below, display role reviewer);
    // null otherwise or unreadable.
    internal static string? EndWhenIdleRequest(Core.Launch.LaunchRequestStore? requests, string session, Func<Guid, string, bool>? launchedBy = null) =>
        Latest(requests, session, launchedBy) is { EndWhenIdle: true } r ? r.Id : null;
    // A reviewer launched with endWhenIdle stated false is kept (Chief S55, Dec 19): the reviewer idle end is only for one left unsaid or true.
    internal static string? ReviewerRequest(Core.Launch.LaunchRequestStore? requests, string session, Func<Guid, string, bool>? launchedBy = null) =>
        Latest(requests, session, launchedBy) is { DisplayRole: "reviewer", EndWhenIdle: not false } r ? r.Id : null;
    // The session's record: one launched under it, or (reaper, Dec 15) one whose launch answered unconfirmed and so recorded no session, when
    // launchedBy proves that very launch started this session (its launch record binds the session's process, as the host's idle end checks).
    static Core.Launch.LaunchRequestRecord? Latest(Core.Launch.LaunchRequestStore? requests, string session, Func<Guid, string, bool>? launchedBy)
    {
        try
        {
            return requests?.All().Where(r => r.State == Core.Launch.LaunchRequestState.Launched && string.Equals(r.Session, session, StringComparison.OrdinalIgnoreCase)
                    || r.Session is null && launchedBy is not null && AgentPipeLaunch.LaunchIdOfRecord(r.Id) is { } launch && launchedBy(launch, session))
                .MaxBy(r => r.ChangedAt);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }
    // The record path's own placement rules (Placed, ByRecord), for the host's idle end (EndWhenIdleService): the session runs in an
    // approved launch workspace with a launch agent, neither excluded, and its folder holds no uncommitted or unpushed work (an
    // unreadable folder counts as pending). Null when the end may go ahead; else the refusal code fleet end would give.
    // The code is followed by the check that refused, for the host log: "policy: uncommitted", "policy: settings", "scope".
    internal static string? IdleEndVeto(string folder, Session observed, Func<string, string?>? unpushed = null)
    {
        var (settings, problem) = HostSettings.Load(folder);
        if (problem is not null || settings.SectionProblems.Any()) { return "policy: settings"; }
        var agent = observed.Agent.ToString().ToLowerInvariant();
        var approved = observed.Cwd is { } cwd && Path.IsPathFullyQualified(cwd)
            ? Folders.Launched(settings.Launch.Workspaces, cwd) ?? Worktrees.Managed(settings.Launch.Workspaces, cwd)?.Workspace : null;
        if (approved is null || !LaunchProtocol.Agents.Contains(agent) || settings.Agents.ExcludedWorkspaces.Contains(approved.Label)
            || settings.Agents.Excludes(observed.Id)) { return "scope"; }
        return (unpushed ?? UnpushedWork.Why)(observed.Cwd!) is { } work ? $"policy: {work}" : null;
    }
    // What the stop audit records of the request instead of its content: a digest of its fields, no secret.
    static string Short(string? id) => id is null ? "-" : id.Length > 8 ? id[..8] : id;
    static string Digest(FleetStopInput i) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"fleet.end/1|{i.Request}|{i.Grant}|{i.Session}|{i.Target}")));
    readonly GrantStore store = new(folder, key, new(folder) { LockTiming = stopAudit?.LockTiming }, new([], [], [], [], [], [], [], []));
    readonly AgentAuditLog audit = stopAudit ?? new(folder);
    readonly LocalApi.RefusalAudits refusals = new(TimeProvider.System);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true };

    public Task<FleetStopReceipt> HandleAsync(AgentCredential caller, JsonElement data) => HandleAsync(caller, data, null);
    internal Task<FleetStopReceipt> HandleAsync(AgentCredential caller, JsonElement data, Func<string, string, Task<FleetEndCommands.TargetRead>>? readTarget) =>
        HandleCoreAsync(new(credentials.PrincipalOf(caller), caller.Chain, "local", caller, null), data, readTarget);
    // G10 (docs/design/fleet-grants.md, "Remote targets"): a stop from another host of this account, with the subject the grant names. Same
    // grant gate, counters, audit and stopper as a local stop; the credential-liveness check belongs to the source host, which attested it.
    // Phase 1 (owner, Dec 15): a remote stop with no grant ends by this host's record under the same rule as a local agent's end.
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
        // #10751: the session's process was proven gone before anything was dispatched (ByRecord's Gone), and the one it was bound to.
        var alreadyGone = false;
        SessionProcess? goneProcess = null;
        // The Chief's standing (#6860, #10503): the Chief ends by record at any scope; the flag from anyone else is refused; audited once either way.
        bool chiefDenied = false, chiefOverride = false, chiefAudited = false;
        var standingBy = "chief";
        // The check behind a "policy" refusal, a fixed word for the host log: the wire keeps the one code older clients know.
        string? why = null;
        string Policy(string check) { why = check; return "policy"; }
        // #9129: the same for "scope", which a peer that does not know the finer codes must still receive.
        string Scope(string check) { why = check; return "scope"; }
        FleetStopReceipt Noted(FleetStopReceipt receipt, string? session)
        {
            if (receipt.Outcome != "ended")
            {
                log?.Invoke($"fleet end {Short(session)}: {receipt.Outcome} {receipt.Reason ?? "none"}{(receipt.Reason is "policy" or "scope" && why is not null ? $" ({why})" : "")}");
            }
            return receipt;
        }
        FleetStopReceipt Receipt(string outcome, string? reason) => Noted(new(input?.Request ?? Guid.Empty, input?.Grant ?? Guid.Empty,
            grant?.Generation ?? 0, outcome, reason, target?.Session), target?.Session ?? input?.Session);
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
                || input.Force is not null && (input.Force != true || input.Grant != Guid.Empty)
                || input.Grant == Guid.Empty && !FleetSessionId.IsCanonical(input.Session)
                || !(FleetSessionId.IsCanonical(input.Session) || input.Session is { Length: 16 }
                    && input.Session.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                // The stop journal reads a refusal naming its own request as its target as unbound (SessionReaperStopIntents).
                || input.Request.ToString("N").StartsWith(input.Session.Replace("-", ""), StringComparison.OrdinalIgnoreCase))
            { input = null; return Refused("bad-argument"); }
            // #10503: the Chief (the person's launch recorded it in agents.chiefRole, and it is a live lead) ends by record at whatever scope
            // its launch gave it, restrictions on or off; it is rechecked at dispatch (Machine). The flag asserts it: from anyone else, refused.
            if (input.Grant == Guid.Empty && caller.Credential is { } asked && Chief(asked)) { chiefOverride = true; }
            else if (input.ChiefOverride == true) { chiefDenied = true; return Refused(Policy("chief-override")); }
            // #10240: ending another session by record needs read+reply+launch whether restrictions are on or off, here or sent on.
            if (caller.Credential is { } cc && input.Grant == Guid.Empty && cc.Scope != AgentProtocol.ScopeReadReplyLaunch && !chiefOverride)
            { return Refused(Policy("caller-scope")); }
            // Owner (Dec 15): another host of this account is sent the end, signed by this host for its caller; the target's own rule (the
            // same as here: any session, only a working one needs force), switches and audit then decide.
            if (caller.Credential is { } sender && RemoteEnd is { } remoteEnd && IsRemote?.Invoke(input.Target) == true)
            {
                if (input.Grant != Guid.Empty) { return Refused("scope"); }
                if (MachineOff() is { } off) { return Refused(off == "settings" ? Policy("settings") : off); }
                // The Chief's use is recorded here before it is sent; the sender re-reads the role before and after signing.
                if (chiefOverride && !audit.Append(new(caller.Path, input.Request.ToString(), principal, caller.Chain, "fleet.end.chief-override",
                    input.Session, "attempted", standingBy)))
                { return Refused("audit-unavailable"); }
                // The Chief's admission goes with it, so the sender refuses rather than sends it as an ordinary end once the role is gone.
                return await remoteEnd(sender, input with { ChiefOverride = chiefOverride ? true : null });
            }
            if (!ownsLeases)
            {
                requestLease = await FleetEndGates.RequestAsync(folder, input.Request);
                sessionLease = await FleetEndGates.SessionAsync(folder, input.Session);
            }
            // No grant: the session is ended on the host's own launch record alone (#2741), by its exact id.
            var byRecord = input.Grant == Guid.Empty;
            GrantSubject subject;
            try
            {
                subject = caller.Remote is { } remote ? RemoteSubject(remote)
                    : FleetGrantLaunch.Subject(credentials, account() ?? "", device, caller.Credential!, byRecord && (chiefOverride || HostSettings.RestrictionsOff(folder)));
            }
            catch (FleetLaunchDenied)
            {
                why = caller.Remote is not null ? "remote-caller" : caller.Credential is { } dead && !credentials.IsLive(dead) ? "caller-credential" : "caller-scope";
                throw;
            }
            string? Machine()
            {
                var (settings, problem) = HostSettings.Load(folder);
                if (problem is not null || settings.SectionProblems.Any()) { return Policy("settings"); }
                if (caller.Credential is { } live && !credentials.IsLive(live)) { return Policy("caller-credential"); }
                // Clearing agents.chiefRole (or the Chief's record or lead process changing) refuses an end the Chief had admitted.
                if (chiefOverride && !Chief(caller.Credential!)) { return Policy("chief-revoked"); }
                // The restrictions-off opening for a nested caller is rechecked at dispatch, so turning restrictions on refuses one already admitted.
                if (byRecord && !chiefOverride && settings.Agents.Restrictions && caller.Credential is { } c && (c.Depth != 0 || c.LaunchId == AgentCredentials.AdoptedLaunch && c.Scope != AgentProtocol.ScopeReadReplyLaunch)) { return Policy("restrictions-caller"); }
                return SwitchedOff(settings) ? "kill-switch" : null;
            }
            var (rows, complete) = GateAuditProjection.Load(folder, lockTiming: audit.LockTiming);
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
                { return Noted(new(input.Request, input.Grant, bound[0].Gate!.Generation ?? 0, "unconfirmed", "duplicate-id", session), session); }
                return audit.Append(new(caller.Path, request, principal, caller.Chain, "fleet.end.replay",
                    session, "ended", "none") { Grant = input.Grant.ToString() })
                    ? new(input.Request, input.Grant, bound[0].Gate!.Generation ?? 0, "ended", null, session)
                    : Noted(new(input.Request, input.Grant, bound[0].Gate!.Generation ?? 0, "unconfirmed", "audit-unavailable", session), session);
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
                if (problem is not null || settings.SectionProblems.Any()) { return (Policy("settings"), null, null); }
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
            // No grant (owner, Dec 15, Phase 1): any agent of this account ends any session here whose process the host knows; no launch
            // record, role, workspace, standing or provenance is asked for. Only a working (mid-turn) session is refused, unless forced; a hung or
            // errored one (StopService.Recoverable) is not mid-turn, and is recovered as before.
            // A process proven exited, or whose pid is now another process's (its start read and different).
            bool Ended(SessionProcess p) => (inspect ?? FleetGrantLaunch.Observe)(p.Id) is var seen && (seen.Status == GrantProcessStatus.Exited
                || p.StartedAt is { } at && seen is { Status: GrantProcessStatus.Live, Instance: { } now } && !SessionProcess.SameStart(at.UtcTicks, now.StartedAt.UtcTicks));
            // Every process a launch here recorded for the session is proven exited by pid and start; unreadable, unfinished or recovery-held is not.
            bool RecordedGone(IReadOnlyList<SessionProcess>? recorded) => recorded is not null && recorded.All(p => p.StartedAt is not null && Ended(p));
            string? ByRecord(bool rootExited = false)
            {
                // A held tree's recovery whose root has exited (proven on its held handle) keeps the exact target it bound.
                var found = sessions.GrantTarget(selected) ?? (rootExited && intent is not null ? target : null);
                // #10751: once discovery is whole, a session this host knows but runs no process for is ended as already gone (only
                // before a live process was bound: one that exits under the stop is the stop's to prove). #10752 review: so is one whose
                // bound process (pid and start) has exited before the next pass, unless a recovery holds its tree (the stop recovers that).
                if (target is null && source.Held is null && (found is null
                    || Ended(new(found.ProcessInstance.Pid, found.ProcessInstance.StartedAt)) && sessions.Recorded(selected) is not null))
                { return Gone(); }
                // #9129: a discovery hold (an unrecognised process somewhere on this machine) refuses only a target the host cannot place;
                // one whose process the host knows is ended as a person's end is, StopService checking its process again before dispatch.
                if (found is null) { return Scope(source.Held is not null ? "discovery-held" : "no-process"); }
                if (target is not null && target != found) { return Scope("process-changed"); }
                if (string.Equals(found.Session, subject.Session, StringComparison.OrdinalIgnoreCase)) { return Scope("self"); }
                if (!FleetGrantLaunch.Local(input.Target, device)) { return Scope("not-local"); }
                target = found;
                if (Machine() is { } machine) { return machine; }
                return input.Force != true && (source.GetForStop(found.Session) ?? (rootExited ? recoverySession : null)) is { Status: SessionStatus.Working } busy && !StopService.Recoverable(busy)
                    ? "working" : null;
            }
            // #10751 (owner, Dec 31): a session this host lists, or a launch here bound, whose process is gone is ended as already gone, so a
            // dead row can be cleared by any agent; an id the host never knew is still refused. The process it was bound to must be proven
            // exited: a listed row's by its pid (and start, when read), and every process a launch here recorded for it by pid and start (a
            // running -p one-shot is bound but never listed, review of #10752), and no recovery may hold its tree. Placed() is not asked:
            // nothing is typed or terminated here, and the owner wants no extra restriction on ending.
            string? Gone()
            {
                if (string.Equals(selected, subject.Session, StringComparison.OrdinalIgnoreCase)) { return Scope("self"); }
                if (!FleetGrantLaunch.Local(input.Target, device)) { return Scope("not-local"); }
                var bound = source.ProcessOf(selected);
                var recorded = sessions.Recorded(selected);
                var listed = source.Get(selected) is not null;
                if (!listed && recorded is { Count: 0 }) { return "target-not-found"; }
                if (listed && bound is not null && !Ended(bound) || !RecordedGone(recorded)) { return Scope("no-process"); }
                // #10752 review: one already ended this incarnation (the gate audit counts a second success of it as invalidating the window):
                // it is not found again, and nothing more is written.
                var incarnation = StopAudit.Identity(Guid.Parse(selected), bound?.Id ?? 0, bound?.StartedAt ?? DateTimeOffset.UnixEpoch);
                if (rows.Any(r => r.Action == Ops.SessionStop && r.Target == selected && r.Outcome == "ended"
                    && r.Gate is { Phase: "terminal" } g && g.Incarnation == incarnation)) { return "target-not-found"; }
                if (Machine() is { } machine) { return machine; }
                (alreadyGone, goneProcess) = (true, bound);
                target = new(selected, new(bound?.Id ?? 0, bound?.StartedAt ?? DateTimeOffset.UnixEpoch));
                return null;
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
                    || source.Held is not null || !FleetGrantLaunch.Local(input.Target, device))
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
            // Audited as any end: an intent, then its terminal. Nothing is typed or terminated. The source runs a fresh discovery pass; then, under
            // the launch records' lock (so no launch or resume of it can be prepared or bound meanwhile, #10752 review), every recorded process is
            // checked again, and only then is the row dropped from this host's list (and its roster publication) and its launch slot freed.
            async Task<FleetStopReceipt> GoneAsync()
            {
                if (chiefOverride && !audit.Append(new(caller.Path, input.Request.ToString(), principal, caller.Chain, "fleet.end.chief-override",
                    target!.Session, "attempted", standingBy))) { return Refused("audit-unavailable"); }
                var row = Entry("intent", "attempted", "none");
                intent = row;
                if (!audit.Append(row)) { intent = null; return Refused("audit-unavailable"); }
                var session = target!.Session;
                // #10752 review: the switches and the caller's standing are read again right before the removal, as a live stop's dispatch does.
                string? refused = null;
                if (!await source.ForgetGoneAsync(session, goneProcess, remove => sessions.WhileRecorded(session, recorded =>
                {
                    // The bound process too: a pid reused by a resume during the discovery wait is alive, so not gone (start unread or not).
                    if (goneProcess is not null && !Ended(goneProcess) || !RecordedGone(recorded) || (refused = Machine()) is not null) { return false; }
                    remove();
                    credentials.LaunchGate.SessionEnded(session);
                    return true;
                })))
                {
                    var voided = audit.Append(row with { Outcome = "refused", Gate = row.Gate! with { Phase = "terminal", ReasonCode = "cancelled" } });
                    intent = null;
                    return voided ? Receipt("refused", refused ?? Scope(source.Held is not null ? "discovery-held" : "process-changed")) : Receipt("unconfirmed", "audit-unavailable");
                }
                if (!audit.Append(row with { Outcome = "ended", Gate = row.Gate! with { Phase = "terminal", ReasonCode = "none" } }))
                { return Receipt("unconfirmed", "audit-unavailable"); }
                // The wire keeps "ended" with no reason, which every client knows; the host log says it was already gone.
                log?.Invoke($"fleet end {Short(session)}: ended already-gone");
                return Receipt("ended", null);
            }
            string? denial = null;
            var prepared = byRecord ? new GrantStoreResult(GrantStoreProblem.None) : store.Transaction(state => { denial = Check(state); return (null, new(GrantStoreProblem.None)); }, allowNew: false);
            if (byRecord) { denial = ByRecord(); }
            if (!prepared.Usable || denial is not null) { return Refused(denial ?? FleetGrantLaunch.StoreReason(prepared.Problem)); }
            if (alreadyGone) { return await GoneAsync(); }
            recoverySession = source.GetForStop(target!.Session);
            recovery = recoverySession is { } observed && StopService.Recoverable(observed);
            // A recovery holds the tree in the session's own launch record; a session with none (a person's, or an unrecorded launch) is
            // ended by the record path as a forced end instead (terminated, nothing typed).
            if (recovery && byRecord)
            {
                try { recovery = sessions.IsAgentLaunched(target!); }
                catch (InvalidOperationException) { recovery = false; }
            }
            // Past the rule above, an agent's end by the record (agentEnd) is held only while the session is working, and not even then when the
            // caller said force; nothing is typed into a session that is not idle. A recovery keeps its own path.
            var forced = byRecord && !recovery && input.Force == true;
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
                personConfirmation: false, fleetRecovery: recovery, beforeTreeDispatch: (pid, at) => Dispatch(pid, at, true), voidDispatch: Void, force: forced, agentEnd: byRecord && !recovery, byRecord: byRecord);
            var uncertainRecovery = recovery && intent is not null && result.Outcome != StopOutcome.Ended;
            var reason = uncertainRecovery ? denial == "audit-unavailable" ? denial : "still-running"
                : denial ?? (result.Outcome == StopOutcome.Confirm || result.Reason == StopService.ComposerRefusal ? "person-required"
                : result.Outcome == StopOutcome.Ended ? "none" : result.Reason == "still-running" ? "still-running" : Policy("stop-refused"));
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
