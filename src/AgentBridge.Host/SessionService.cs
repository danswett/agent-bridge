using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Protocol v1's sessions ops, served on every channel a client opens to this host. Reads,
// and the three ops that reach the machine, each only through its own service:
// session.answer (the answerer types an answer to a pending question), session.reply (the
// replier types a prompt into a session's input, with any files sent first by attachment.*,
// which go to the AttachmentStore) and session.stop (the stopper ends a session). The
// push.* ops, which register a device for notifications, go to the
// PushNotifier, usage.* to the UsageService, and launch.options and session.launch to the
// launcher (docs/protocol/v1-launch.md).
public sealed partial class SessionService
{
    readonly ISessionSource source;
    readonly MachineInfo machine;
    readonly Action<string> log;
    readonly ISessionAnswerer? answers;
    readonly ISessionReplier? replies;
    readonly PushNotifier? push;
    readonly AttachmentStore? attachments;
    readonly AnswerFiles? answerFiles;
    readonly ISessionStopper? stops;
    readonly UsageService? usage;
    readonly ISessionLauncher? launcher;
    readonly SessionTransfers? transfers;
    readonly ConcurrentDictionary<IProtocolChannel, Subscriber> subscribers = new();

    // What a device asking this machine for notifications hears when it sends none.
    public const string NoNotifications = "this machine doesn't send notifications (push.enabled is off in its config)";

    // Why this machine is read-only for other devices now (agent-ha-bridge running for the user,
    // design G5), or null: said in hello, beside the capabilities it takes away.
    public Func<string?>? ReadOnly { get; init; }
    // The same, looked at live rather than as last offered (ServeReadOnly): what an answer the host settles itself, a Claude permission prompt
    // it holds, is refused by, as AnswerService refuses one it would type. Unset falls back to ReadOnly.
    internal Func<string?>? ReadOnlyNow { get; init; }
    // The owner's agents.fleetLaunch.enabled, read fresh (#2770); unset means off, so every fleet launch is refused.
    internal Func<bool>? FleetLaunchSwitch { get; init; }
    // Phase 1 (#6382): true when agents.restrictions is off; null (tests, no profile) keeps every restriction.
    internal Func<bool>? RestrictionsOff { get; init; }

    // The host's shared G5 check, held for each hello so its readOnly and every capability G5 takes
    // away come from one look (SharedAgentHaBridgeProbe.Hold); null where nothing shares it.
    public SharedAgentHaBridgeProbe? G5 { get; init; }

    // Who drives each session (Session.Driver). Every device that reaches this service is a
    // person's (agents on the pipe are refused before it, design §5.5), so an answer or reply that
    // may have arrived takes the session back from an agent at once, as one typed at the machine.
    public SessionDrivers? Drivers { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public Fleet.FleetNames? FleetNames { get; init; }
    public Fleet.SessionTitles? SessionTitles { get; init; }
    // session.pause and session.paused (Pauses): null where this host does not pause sessions.
    public PausedSessions? Paused { get; init; }
    internal Func<string, string?, string?, SessionQueue>? PendingQueue { get; init; }
    // #4891: discards one queued message (session, request UUID) from the host lane; null where no lane runs.
    internal Func<string, string, string, QueueActionResult>? QueueAction { get; init; }
    // #8288 row 16: a headless session's history, read from its keeper's transcript; null for a session no keeper owns.
    internal Func<string, string?, int, HistoryResult?>? HeadlessHistory { get; init; }
    internal OwnerReplyQueue? OwnerReplies { get; init; }
    internal Func<IProtocolChannel, ReplyIntent, OwnerReplyAuthority?>? OwnerAuthority { get; init; }
    // Shared by hello and the relay load handlers; only the composition reads host settings.
    public Func<bool> LoadEnabled { get; init; } = () => true;
    public LoadService? Load { get; init; }
    internal FleetAutoLaunch? FleetAutoLaunch { get; set; }
    internal void PublishLaunchAlias(string principal, string request, LaunchRequest source, LaunchResult result) => launcher?.PublishAlias(principal, request, source, result);
    internal void ObserveAgentLaunches(AgentPipeLaunch launches, AgentLaunchGate gate)
    {
        if (launcher is null) { return; }
        launcher.RequestRegistered += (id, session) =>
        {
            try { launches.Registered(id, session); }
            finally { ReleaseRemoved(session); }
        };
        launcher.RequestFailed += launches.Failed;
        launcher.RequestFollowingEnded += (id, observed) =>
        {
            try { launches.FollowingEnded(id, observed); }
            finally { if (observed is not null) { ReleaseRemoved(observed); } }
        };
        source.Changed += (_, change) =>
        {
            if (change.Kind == SessionChangeKind.Removed) { gate.SessionEnded(change.Id); }
        };
        void ReleaseRemoved(string session)
        {
            // Removal can precede binding, before the reservation has a session to release.
            if (source.Held is null && source.Get(session) is null) { gate.SessionEnded(session); }
        }
    }

    internal object LaunchStatus(JsonElement data, bool list)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)
            || data.EnumerateObject().Any(p => p.Name != (list ? "since" : "request")))
        { throw new ArgumentException("invalid launch status request"); }
        var request = list ? null : data.GetProperty("request").GetString();
        if (!list && !Guid.TryParseExact(request, "D", out _)) { throw new ArgumentException("request must be a UUID"); }
        var since = list && data.TryGetProperty("since", out var minutes) ? minutes.GetInt32() : 15;
        if (since is < 0 or > 43200) { throw new ArgumentException("since must be 0 to 43200 minutes"); }
        var live = source.Snapshot().Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        LaunchStatus Project(LaunchStatus r) => r with { SourceRequest = null, Principal = null, Registered = r.Session is not null && live.Contains(r.Session),
            Session = r.Session is not null ? Guid.Parse(r.Session).ToString("N")[..16] : null };
        var rows = launcher?.LaunchStatuses() ?? [];
        var matching = list ? [] : rows.Where(r => Guid.Parse(r.Request) == Guid.Parse(request!)).Take(2).ToArray();
        return list ? rows.Where(r => r.Time >= Time.GetUtcNow().AddMinutes(-since)).Select(Project).ToArray()
            : Project(matching.Length == 1 ? matching[0] : new LaunchStatus(Guid.Parse(request!).ToString("D"), "unknown", null, null, false, Time.GetUtcNow()));
    }

    internal Task<object> RenameFleetSessionAsync(JsonElement data, Fleet.IScopedFleetRoster? roster, Task closed) =>
        new Fleet.FleetNameEnrollment(source,
            FleetNames ?? throw new InvalidOperationException("refused: fleet-name storage is not available on this host"),
            machine.Id, roster, Time, log).RenameAsync(data, closed);

    // The live Copilot sessions and their processes, for agent.hello by ancestry (#7427).
    internal IReadOnlyList<(string Session, SessionProcess Process)> CopilotProcesses() =>
        [.. source.Snapshot().Where(s => s.Agent == AgentKind.Copilot).Select(s => (s.Id, Process: source.ProcessOf(s.Id))).Where(s => s.Process is not null).Select(s => (s.Id, s.Process!))];

    internal SessionProcess? ProcessOf(string session) => source.ProcessOf(session);

    internal SessionProcess? ProcessForAdoption(string session)
    {
        var process = source.ProcessOf(session);
        if (launcher?.LaunchedSession(session, process) == true)
        {
            throw new InvalidOperationException("refused: a session the host launched cannot be adopted");
        }
        return process;
    }

    internal Task<LaunchResult>? ReplayAgentLaunch(JsonElement data, string principal)
    {
        if (launcher is null || data.ValueKind != JsonValueKind.Object
            || System.Text.Encoding.UTF8.GetByteCount(data.GetRawText()) > LaunchProtocol.MaxRequest) { return null; }
        try
        {
            return data.Deserialize<LaunchRequest>(ProtocolJson.Options) is { } request
                ? launcher.ReplayAsync(request, principal) : null;
        }
        catch (JsonException) { return null; } // An invalid request still meets the existing refusal path.
    }

    internal async Task<LaunchResult> LaunchFleetAsync(LaunchRequest request, string principal, AgentAuditLog? audit,
        Func<string?> refusal, Func<LaunchConfig, string?> dispatchCheck)
    {
        if (launcher is null || audit is null) { return new(LaunchOutcome.Refused, "fleet launch service or audit is unavailable"); }
        if (ReadOnly?.Invoke() is { } readOnly) { return new(LaunchOutcome.Refused, readOnly); }
        if (FleetLaunchSwitch?.Invoke() != true)
        { return new(LaunchOutcome.Refused, "fleet launch is off until the owner enables it (agents.fleetLaunch.enabled in config.json); the hourly and live admission controls apply once it is on"); }
        // The route is a config switch, off by default (FleetLaunchGrant.CheckLaunch); the hourly and live admission is atomic and durable in LaunchService (#2770).
        string? Check() => refusal() ?? (launcher.FleetConfig is { } actual ? dispatchCheck(actual) : "fleet dispatch settings are unavailable");
        if (Check() is { } problem) { return new(LaunchOutcome.Refused, problem); }
        var result = await GateLaunchAudit.LaunchAsync(launcher, request, principal, audit, new("local", "agent", principal, null),
            fleet: true, refusal: Check);
        // A refusal for a cap names the cap and the limits in force, on a row of its own (the launch intent row only says "reserved"); best effort, the refusal stands.
        if (result is { Outcome: LaunchOutcome.Refused, Reason: { } why } && why.StartsWith("fleet launch limit:", StringComparison.Ordinal))
        { audit.Append(new AgentAuditEntry("local", request.Request ?? "", principal, [], "fleet.launch.cap", request.Request ?? "", "refused", why) { Grant = "fleet" }); }
        return result with { Trust = null, Launched = result.Launched is { } launched ? launched with { Cwd = null, Profile = null, McpProfiles = null } : null };
    }

    // An agent's own session.launch (#3237 S3), after AgentPipeLaunch's checks: the card's launch
    // service, with the attributed agent principal as provenance and peer.
    // Whether the host's own launch record shows an agent started this session's current process through the fleet route (#2741).
    // Throws, so the caller refuses, when the record is unfinished or unreadable.
    internal bool IsFleetWorker(string session) => launcher?.IsFleetWorker(session, source.ProcessOf(session)) == true;
    // That request's own fleet launch started the session's current process (not a resume of it).
    internal bool LaunchedBy(Guid request, string session) => launcher?.LaunchedBy(request, session, source.ProcessOf(session)) == true;
    // The exact process a stop bound, still provable after its root has left discovery (a held tree's recovery).
    internal bool IsFleetWorker(Fleet.Grants.StopTarget target) => launcher?.IsFleetWorker(target.Session,
        new(target.ProcessInstance.Pid, target.ProcessInstance.StartedAt)) == true;
    internal Func<int, AgentBridge.Local.ProcessAncestry> Ancestry { get; init; } = AgentBridge.Local.ProcessChain.Read;
    // #10503 (Jz-6U): a headless session's credential is rooted at its keeper, while its launch recorded the copilot --acp runtime the keeper
    // started; that runtime is the session's process only when its own ancestry proves the keeper (#7509), else the credential's root.
    SessionProcess Incarnation(AgentCredential caller) => Lite.ReplyMarkers.ProvenIncarnation(caller, source.ProcessOf, Ancestry);
    // The Chief (#6860): a person's launch recorded the role agents.chiefRole names on this credential's own session, whose live process is a lead.
    internal bool IsChief(AgentCredential caller, string chiefRole) => launcher is { } l && l.LaunchRole(caller.Session) == chiefRole && RunsAsLead(caller);
    // This credential's own live process is a lead, by its proven incarnation (Jz-6U).
    internal bool RunsAsLead(AgentCredential caller) => launcher is { } l
        && l.SessionRoleOf(caller.Session, Incarnation(caller)) == SessionRoles.Lead;
    // #10503 S2 (r5080630975, Q37): the Chief seat's holder is this credential only as the incarnation the seat was given, proven (Jz-6U) and
    // still its session's launch record; never a one-shot launch, and a person-launched holder (a recorded role) still runs as a lead. An
    // agent's --role chief launch records neither role nor session role, so the seat, not a lead check, is what makes it the Chief.
    internal bool HoldsSeat(AgentCredential caller, int pid, DateTimeOffset started)
    {
        if (launcher is not { } l) { return false; }
        var incarnation = Incarnation(caller);
        // S59: a seat on the incarnation this host's own resume of the session replaced holds as the one its launch record now follows,
        // also when a failed seat write or a stop left the seat behind (SuccessorOf).
        return (incarnation.Is(pid, started.UtcTicks) || Followed(l, caller.Session, incarnation).Any(p => p.Is(pid, started.UtcTicks))
                || l.SuccessorOf(caller.Session, new(pid, started)) is { } next && incarnation.Is(next.Id, next.StartedAt?.UtcTicks))
            && Seatable(l, caller.Session, incarnation);
    }
    // S59 chiefWake: the seated session is live here as the incarnation it was seated (or the one this host's launch record follows it
    // to), and could hold the seat by HoldsSeat's rule; the host's own check, with no credential.
    internal bool SeatLive(string session, int pid, DateTimeOffset started)
    {
        try
        {
            if (launcher is not { } l || source.Get(session) is not { Status: not SessionStatus.Ending }
                || source.ProcessOf(session) is not { Id: > 0, StartedAt: not null } live) { return false; }
            return (live.Is(pid, started.UtcTicks) || Followed(l, session, live).Any(p => p.Is(pid, started.UtcTicks))
                    || l.SuccessorOf(session, new(pid, started)) is { } next && live.Is(next.Id, next.StartedAt?.UtcTicks))
                && Seatable(l, session, live);
        }
        catch (InvalidOperationException) { return false; }
    }
    static IReadOnlyList<SessionProcess> Followed(ISessionLauncher l, string session, SessionProcess process)
    {
        try { return l.Follow(session, process); }
        catch (InvalidOperationException) { return []; }
    }
    static bool Seatable(ISessionLauncher l, string session, SessionProcess incarnation)
    {
        if (!l.LaunchedSession(session, incarnation)) { return false; }
        var word = l.SessionRoleOf(session, incarnation);
        // Role evidence from this incarnation's own records, so another launch still naming its session cannot drop the seat (r5082045160).
        return word != SessionRoles.OneShot && (l.LaunchRoleOf(session, incarnation) is null || word == SessionRoles.Lead);
    }
    // The incarnation a Make Chief press or a handoff seats: the session's live process, only while it could then hold the seat by
    // HoldsSeat's own rule (r5081523497), so no press evicts the holder for a session that could not be the Chief; else none.
    internal SessionProcess? SeatableProcess(string session)
    {
        try
        {
            if (launcher is not { } l || source.ProcessOf(session) is not { Id: > 0, StartedAt: not null } process) { return null; }
            Followed(l, session, process);
            return Seatable(l, session, process) ? process : null;
        }
        catch (InvalidOperationException) { return null; }
    }
    // S59 (owner, Dec 31, 2026 22:05 PT: the person pressing Make Chief is the authority): a person's press also seats a live session whose
    // launch records here do not name its current process (lost, pruned or stale), in a workspace approved here, when no record of it says
    // one-shot or a non-lead role; RecordSeat then records that incarnation. Never an agent's handoff, which keeps SeatableProcess.
    internal SessionProcess? PersonSeatableProcess(string session)
    {
        if (SeatableProcess(session) is { } launched) { return launched; }
        try
        {
            return launcher is { } l && source.Get(session) is { } live && source.ProcessOf(session) is { Id: > 0, StartedAt: not null } process
                && !l.LaunchedSession(session, process) && l.PersonSeatable(session, live.Cwd) ? process : null;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return null; }
    }
    internal bool RecordSeat(string session, SessionProcess process)
    {
        try { return launcher is { } l && (l.LaunchedSession(session, process) || l.RecordSeated(session, process)); }
        catch (InvalidOperationException) { return false; }
    }
    // No launch record here names this process, so a seat on it would not hold until RecordSeat restores one.
    internal bool Unrecorded(string session, SessionProcess process)
    {
        try { return launcher is { } l && !l.LaunchedSession(session, process); }
        catch (InvalidOperationException) { return false; }
    }
    // A lead (FABLE-TURNS-REVIEW owner decision 2): a launch recorded a role on this credential's own session, whose live process is a lead.
    internal bool IsLead(AgentCredential caller) => launcher is { } l && l.LaunchRole(caller.Session) is not null
        && l.SessionRoleOf(caller.Session, Incarnation(caller)) == SessionRoles.Lead;
    internal bool IsAgentLaunched(string session) => launcher?.IsAgentLaunched(session, source.ProcessOf(session)) == true;
    internal bool IsAgentLaunched(Fleet.Grants.StopTarget target) => launcher?.IsAgentLaunched(target.Session,
        new(target.ProcessInstance.Pid, target.ProcessInstance.StartedAt)) == true;
    internal bool HoldRecoveryTree(Fleet.Grants.StopTarget target, bool pending) => launcher?.HoldRecoveryTree(target.Session,
        new(target.ProcessInstance.Pid, target.ProcessInstance.StartedAt), pending) == true;
    internal bool RecoveryHeld(Fleet.Grants.StopTarget target) => launcher?.RecoveryHeld(target.Session,
        new(target.ProcessInstance.Pid, target.ProcessInstance.StartedAt)) == true;
    internal Fleet.Grants.StopTarget? GrantTarget(string session) => source.Get(session) is not null
        && source.ProcessOf(session) is { Id: > 0, StartedAt: { } started } process ? new(session, new(process.Id, started)) : null;
    // #10751: the processes launches here bound the session to, running or not; none with no launcher, null when unreadable.
    internal IReadOnlyList<SessionProcess>? Recorded(string session) => launcher is null ? [] : launcher.RecordedProcesses(session);
    internal bool WhileRecorded(string session, Func<IReadOnlyList<SessionProcess>?, bool> act) => launcher is null ? act([]) : launcher.WhileRecorded(session, act);
    internal async Task<LaunchResult> LaunchAgentAsync(LaunchRequest request, string principal, AgentAuditLog audit, Func<string?> authorized, string? grant = null, Action<string>? confirmed = null, string[]? chain = null,
        Func<Func<string?>, CancellationToken, Task<SlotProof>>? slotProof = null)
    {
        if (launcher is null) { return new(LaunchOutcome.Refused, "the launch service is unavailable"); }
        if (ReadOnly?.Invoke() is { } readOnly) { return new(LaunchOutcome.Refused, readOnly); }
        // Again at dispatch: the caller still authorized, and the running launcher's own settings, not
        // config.json's: extra arguments could still bypass ask.
        string? Dispatch() => authorized() ?? (launcher.FleetConfig is not { } running ? "the launch settings are unavailable"
            : running.Agent(request.Agent ?? "").ExtraArgs.Count > 0 ? "extraArgs: this agent starts with extra arguments on this machine; agents may not launch it"
            // An ungranted fleet worker may also use an approved plain workspace (Phase 1, owner Dec 13 16:24).
            // A resume (owner, Dec 15) names no workspace: the launch service holds its own folder to an approved one when it settles it.
            // So may an existing folder by full path (#9067, owner u74 C1); the launch service settles it.
            : (request.Resume is not null || Folders.IsExistingPath(request.Workspace)) && grant == GateLaunchAudit.Ungranted || running.Workspaces.Any(w => (w.Isolate || grant == GateLaunchAudit.Ungranted) && w.Label == request.Workspace) ? null
            : "the workspace is not an isolated launch workspace on this machine");
        if (Dispatch() is { } problem) { return new(LaunchOutcome.Refused, problem); }
        // S3 row 3b: a remote launch's signed source revalidation, run once just before the process starts; on `live` the target's
        // own dispatch checks run again right there. A launcher that cannot run a slot proof refuses rather than launching without it.
        var slot = slotProof is null || !Guid.TryParseExact(request.Request, "D", out var proofKey) ? (Guid?)null : proofKey;
        if (slotProof is not null && (slot is not { } key || !launcher.RequireSlotProof(key, ct => slotProof(Dispatch, ct))))
        { return new(LaunchOutcome.Refused, "unavailable"); }
        try
        {
            var result = await GateLaunchAudit.LaunchAsync(launcher, request, principal, audit, new("local", "agent", principal, null, grant),
                refusal: Dispatch, confirmed: confirmed, registeredTarget: grant is null ? null : GrantTarget, dispatch: Dispatch, chain: chain);
            return result with { Trust = null, Launched = result.Launched is { } launched ? launched with { Cwd = null, Profile = null, McpProfiles = null } : null };
        }
        finally { if (slot is { } registered) { launcher.ForgetSlotProof(registered); } }
    }

    // #9431: a restarted request's audited start read back, with nothing dispatched or launched.
    internal Task<LaunchResult> RecoverAgentLaunchAsync(LaunchRequest request, string principal, AgentAuditLog audit, string? grant) =>
        launcher is null ? Task.FromResult(new LaunchResult(LaunchOutcome.Unconfirmed))
            : GateLaunchAudit.LaunchAsync(launcher, request, principal, audit, new("local", "agent", principal, null, grant), recoverOnly: true);

    // hello's machine.restore (#780): what went with the machine or the host when it last stopped, or
    // null. Set, it offers sessions.restore.
    public Func<RestoreNotice?>? Restore { get; init; }
    // What each answer or reply request may take back, fixed when the request is first seen: the
    // session it named and the driver's generation then. Keyed by the request as the deliveries
    // remember it (its UUID, however it is spelt), so a resend, which they answer from the first
    // outcome with nothing typed, takes nothing back of its own, even one still waiting beside the
    // first. And taken back once: whichever of them finishes first, with the first one's generation,
    // so an agent's input while the delivery was under way, which came after the person's, stands.
    sealed class TakeBackEntry(string session, long generation, DateTimeOffset at)
    {
        public string Session { get; } = session;
        public long Generation { get; } = generation;
        public DateTimeOffset At { get; } = at;
        public int Done;
    }

    readonly ConcurrentDictionary<string, TakeBackEntry> takeBacks = new(StringComparer.Ordinal);
    static readonly TimeSpan TakeBackKept = TimeSpan.FromHours(1);

    TakeBackEntry? BeginTakeBack(string sessionId, string request)
    {
        if (Drivers is null) { return null; }
        var now = Time.GetUtcNow();
        if (takeBacks.Count > 1024)
        {
            foreach (var (k, e) in takeBacks) { if (now - e.At > TakeBackKept) { takeBacks.TryRemove(k, out _); } }
        }
        var key = Guid.TryParse(request, out var g) ? g.ToString("N") : request;
        return takeBacks.GetOrAdd(key, _ => new TakeBackEntry(sessionId, Drivers.GenerationOf(sessionId), now));
    }

    void TakeBack(TakeBackEntry? entry, bool answer)
    {
        if (entry is null || Interlocked.Exchange(ref entry.Done, 1) == 1) { return; }
        Drivers!.TakeBack(entry.Session, Time.GetUtcNow(), entry.Generation, answer);
    }

    // launch.trust.answer, through the relay only (FolderTrustAnswers).
    public FolderTrustAnswers? TrustAnswers { get; init; }

    // Approve on an approval the host escaped anything in, confirmed from a person's device through
    // the relay only (EscapedApprovals, #803).
    public EscapedApprovals? EscapedApprovals { get; init; }

    // permissions.claudeApproval (#1003 C1): the Claude permission prompts the host holds, answered here and never typed. Null: off.
    internal ClaudeApprovalBroker? ClaudeApprovals { get; init; }
    // Clear and send (#804): offered in hello to a person's approved device while replies.clearAndSend is confirm. Nothing acts on a clear yet (3b).
    public ReplyClearConfirmations? ReplyClear { get; init; }

    // update.*, through the relay only, and never on a read-only machine (UpdateService).
    public UpdateService? Updates { get; init; }

    // manage.*, through the relay only, from a person's device (ManageService, #801). Given one,
    // this binds its restart's eligibility to the #800 sign-in below: a restart would cancel a
    // sign-in flow (Connection, Q-C8 on #886), so none commits while one is running (#1454).
    public ManageService? Manage
    {
        get => manage;
        init
        {
            manage = value;
            value?.Eligibility?.BindSignIn(() => SignIn is not null && SignInEntrypointApproved && SignIn.FlowRunning);
        }
    }
    readonly ManageService? manage;

    // sessions.signin (#972): set only where the machine's permissions.phoneSignIn is on and an
    // adapter exists for the agent (PhoneSignInSetup). Off by default: nothing is offered.
    internal SignIn.AgentSignInService? SignIn { get; init; }
    internal bool SignInEntrypointApproved { get; init; }
    // signin.devices (#972 slice 2): who can sign an agent in here, read-only, through the relay, from
    // the machine's person-device roster, given the asking device's id. Offered with sign-in itself.
    internal Func<string?, SignInDevices>? SignInDevices { get; init; }

    // diagnostics.get, through the relay only, to a device pinned as a person's (RemoteDiagnostics).
    public RemoteDiagnostics? Diagnostics { get; init; }
    // session.attachment.thumbnail, served with history to the same readers; null where no codec runs.
    public AttachmentThumbnails? Thumbnails { get; init; }
    // The client the host's verified roster says a relay channel's device is, for the audit rows; unset or null, a row carries none.
    internal Func<SecureChannel, ClientIdentity?>? ClientOf { get; init; }
    public Lite.LiteReceiver? LiteReceiver { get; init; }
    public Lite.LiteKill? LiteKill { get; init; }
    // Agent attachments S2: another host of this account staging its agent's files here before the message that names them.
    public Lite.LiteAttachments.Receiver? LiteAttach { get; init; }
    // #5551 S3 row 2: answers a target host's start-slot revalidation for a launch this host forwarded; set where the credential store exists.
    public Lite.LaunchSlotResponder? LaunchSlotResponder { get; set; }
    public Lite.FleetFlags? FleetFlags { get; init; } // fleet.flags.set (#6873), LocalApi admits only the person; agent.fleet.flags from peers
    public Func<SessionProcess, Task<ShowWindowResult>>? ShowSessionWindow { get; init; }
    // Owner P0 (Dec 14): a person's remote clear of a Copilot input box (SessionInputClear); null where the host cannot type.
    public Func<ClearInputRequest, Task<ClearInputResult>>? ClearInput { get; init; }
    // Convert to headless (inbox-contract §7.6): null once the session's keeper loaded it, otherwise why not; null where this host
    // cannot convert (not Windows).
    public Func<string, Task<string?>>? ToHeadless { get; init; }
    // The person's inbox verbs (#5868) for a relay device a current person pin names (#5970, RemoteAuthorization);
    // null until the mailbox is activated (#5865), as on the pipe.
    internal Func<JsonElement, object>? Inbox { get; init; }
    // #5874: a person's reply as owner mail where the lane would not type it; null, every reply is typed. Not set in
    // production until owner reads are authorized without a Lite grant (#5865).
    internal PersonReplyMailbox? PersonMailbox { get; init; }
    // G9: fleet.launch from another host of this account, through the relay only (never this machine's pipe).
    // Set once by FleetRemoteLaunch.Wire after the launch pipeline exists (the service is built before it).
    public FleetRemoteLaunch? FleetRemoteLaunch { get; internal set; }
    public FleetRemoteEnd? FleetRemoteEnd { get; internal set; }

    public SessionService(ISessionSource source, MachineInfo machine, Action<string>? log = null, ISessionAnswerer? answers = null,
        ISessionReplier? replies = null, PushNotifier? push = null, AttachmentStore? attachments = null, ISessionStopper? stops = null,
        UsageService? usage = null, ISessionLauncher? launcher = null, SessionTransfers? transfers = null)
    {
        this.source = source;
        this.machine = machine;
        this.log = log ?? (_ => { });
        this.answers = answers;
        this.replies = replies;
        this.push = push;
        this.attachments = attachments;
        answerFiles = attachments is null ? null : new AnswerFiles(attachments);
        this.stops = stops;
        this.usage = usage;
        this.launcher = launcher;
        this.transfers = transfers;
        if (launcher is not null) { launcher.OptionsChanged += TellOptions; }
        if (push is not null)
        {
            push.Watching = Watching;
            push.Presences = Presences;
            if (launcher is not null) { push.TrustQuestions = launcher.TrustQuestions; }
        }
    }

    // How often live changes to the sessions a client does not show go to it, once it has said
    // which it shows (sessions.focus): each change woke a phone's radio, every 250 ms to 4 s while
    // a session worked, ~50–100 mAh an hour with the app open (#610).
    public TimeSpan QuietInterval { get; init; } = TimeSpan.FromSeconds(12);

    // Channels with a subscription running; tests and the host's log read it.
    public int Subscribers => subscribers.Values.Count(s => s.Feed is not null);

    // Each feed as it is made, so tests can check a replaced one is let go.
    internal event Action<object>? FeedCreated;

    public Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data) => HandleAsync(channel, op, data, null);

    // shape: what the caller's role (RemoteAuthorization) or kind (LocalApi) lets this channel's
    // hello say. hello.changed compares what was shaped, so a channel hears only of a change it
    // can see; compared unshaped, a Service peer heard of update coming and going (#651).
    public Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data, Func<HelloResult, HelloResult>? shape) =>
        HandleAsync(channel, op, data, shape, null);

    internal async Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data, Func<HelloResult, HelloResult>? shape,
        AgentAuditLog? actionAudit, GateLaunchIngress? launchIngress = null, Func<ReplyIntent>? replyIntent = null, bool person = false, Func<bool>? personNow = null, Func<bool>? untracedAnswer = null)
    {
        // Asked when it is used, never kept: a pipe that takes a credential (agent.hello) is no longer the person's.
        bool Person() => personNow?.Invoke() ?? person;
        switch (op)
        {
            case DisplayTitles.Op:
                return await (SessionTitles ?? throw new InvalidOperationException("refused: display-title storage is unavailable")).SetAsync(source, data, Time);
            case Ops.Hello:
                {
                    // Computed for each hello, so it says what is true now: agent-ha-bridge
                    // starting for this user takes sessions.answer and sessions.reply away until
                    // it stops.
                    var hello = HelloFor(channel);
                    if (shape is not null) { hello = shape(hello); }
                    if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.True)
                    {
                        WatchHello(channel, hello, shape);
                    }
                    return hello;
                }
            case Ops.SessionAnswer:
                return await AnswerAsync(channel, data, actionAudit, untracedAnswer, Person);
            case Ops.SessionReply:
                return await ReplyAsync(channel, data, replyIntent);
            case Ops.AttachmentStart or Ops.AttachmentChunk or Ops.AttachmentDiscard when attachments is not null:
                return Attach(channel, op, data);
            case Ops.SessionStop:
                return await StopAsync(channel, data, actionAudit);
            case Pauses.Op:
                return await PauseAsync(channel, data, actionAudit);
            case Pauses.ListOp:
                return Paused?.List() ?? new PausedList([]);
            case SessionWindows.Show:
                if (data.ValueKind != JsonValueKind.Object
                    || data.Deserialize<ShowWindowRequest>(ProtocolJson.Options) is not { Id: { Length: > 0 and <= 256 } } windowRequest)
                { throw new ArgumentException("session.window.show needs a session id"); }
                if (ShowSessionWindow is null) { return new ShowWindowResult(ShowWindowOutcome.Refused, "this host cannot show session windows"); }
                return source.Get(windowRequest.Id) is not null && source.ProcessOf(windowRequest.Id) is { Id: > 0, StartedAt: not null } windowProcess
                    ? await ShowSessionWindow(windowProcess) : new ShowWindowResult(ShowWindowOutcome.Refused, "the session has no current console process");
            case SessionQueueActions.Op:
                return ActOnQueue(channel, data, actionAudit);
            case SessionInput.Clear:
                if (data.ValueKind != JsonValueKind.Object || data.Deserialize<ClearInputRequest>(ProtocolJson.Options) is not { Id: { Length: > 0 and <= 256 } } clearRequest
                    || clearRequest.Confirm is { Length: > 64 })
                { throw new ArgumentException("session.input.clear needs a session id"); }
                if (ClearInput is null) { return new ClearInputResult(ClearInputOutcome.Refused, "this host cannot clear input boxes"); }
                return source.Get(clearRequest.Id) is null ? new ClearInputResult(ClearInputOutcome.Refused, "no such session") : await ClearInput(clearRequest);
            case SessionHeadless.Op:
                if (data.ValueKind != JsonValueKind.Object || data.Deserialize<ToHeadlessRequest>(ProtocolJson.Options) is not { Id: { Length: > 0 and <= 256 } } headlessRequest)
                { throw new ArgumentException("session.to-headless needs a session id"); }
                if (ToHeadless is null) { return new ToHeadlessResult(ToHeadlessOutcome.Refused, "this host cannot convert sessions to headless"); }
                if (source.Get(headlessRequest.Id) is null) { return new ToHeadlessResult(ToHeadlessOutcome.Refused, "no such session"); }
                return await ToHeadless(headlessRequest.Id) is { } notConverted
                    ? new ToHeadlessResult(ToHeadlessOutcome.Refused, notConverted) : new ToHeadlessResult(ToHeadlessOutcome.Converted);
            case AgentSignIn.Start:
                return SignInEntrypointApproved && SignIn is not null ? SignIn.Start(channel, data)
                    : new { outcome = "refused", reason = "agent sign-in is not enabled" };
            case AgentSignIn.Cancel:
                return SignInEntrypointApproved && SignIn is not null ? await SignIn.CancelAsync(channel, data)
                    : new { outcome = "refused", reason = "agent sign-in is not enabled" };
            case AgentSignIn.Devices when DevicesOffered(channel):
                return SignInDevices!(((SecureChannel)channel).PeerStatic is { } peer ? Wire.DeviceId(peer) : null);
            case Ops.PushSubscribe or Ops.PushUnsubscribe or Ops.PushList when push is not null:
                return await push.HandleAsync(channel, op, data);
            // Notifications turned off on this machine (push.enabled), or never set up: a device
            // that asks anyway hears so, rather than an unknown op it might take for a fault.
            case Ops.PushSubscribe:
                throw new InvalidOperationException(NoNotifications);
            case Ops.PushUnsubscribe:
                return new PushUnsubscribeResult(false);
            case Ops.PushList:
                return new PushListResult([]);
            case LaunchProtocol.Options when launcher is not null:
                // #7697 H2: ifVersion only as a whole JSON number, and only the version last sent on this link: a restarted host numbers
                // its answers from 1 again, so the same number from another link (or from before a restart) may name other content.
                // Copilot r5090092446: what this link is offered (Bypass, which questions it may answer) follows the relay's presence too,
                // which no version tracks, so the answer is unchanged only while that reading is also the one last sent here.
                var sent = optionsSent.GetOrCreateValue(channel);
                var bypass = BypassOffered(channel);
                var who = NotAPerson(channel);
                var link = $"{bypass}|{who}";
                int? since = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ifVersion", out var held) && held.ValueKind == JsonValueKind.Number
                    && held.TryGetInt32(out var v) && sent.Value == new OptionsSent(v, link) ? v : null;
                var options = since is { } ifVersion ? await launcher.OptionsSinceAsync(ifVersion) : await launcher.OptionsAsync();
                if (options is null) { return new LaunchOptionsUnchanged { Version = since!.Value }; }
                options = options with { Bypass = bypass ? true : null };
                options = options.Trust is null ? options : options with { Trust = [.. options.Trust.Select(q => ForPeer(channel, q, who))] };
                if (options.Version is not { } version) { return options; }
                // #10595: the relay sends each reply after its handler returns, so whole answers on one link may go out in either order. The
                // version is remembered once its answer is sent, and not at all if whole answers overlapped: the next ask is answered whole.
                if (channel is not SecureChannel) { sent.Sent(new(version, link), shaped: false); return options; }
                sent.Shaping();
                return new ChannelReply(options, _ => { sent.Sent(new(version, link), shaped: true); return Task.CompletedTask; });
            case LaunchProtocol.Launch when launcher is not null:
                return await LaunchAsync(channel, data, actionAudit, launchIngress);
            // Host to host, through the relay only: another machine of the account asking for a
            // session with a command a person's device signed.
            case TransferProtocol.Op when transfers is not null && channel is SecureChannel secure:
                return await transfers.ServeAsync(secure, data);
            case Lite.LiteReceiver.Op when LiteReceiver is not null && channel is SecureChannel secure:
                return await LiteReceiver.ServeAsync(secure, data, CancellationToken.None);
            case FleetRemoteLaunch.Op when FleetRemoteLaunch is not null && channel is SecureChannel secure:
                return await FleetRemoteLaunch.ReceiveAsync(Lite.LiteChannel.Of(secure), data, secure.Closed);
            case FleetRemoteEnd.Op when FleetRemoteEnd is not null && channel is SecureChannel secure:
                return await FleetRemoteEnd.ReceiveAsync(Lite.LiteChannel.Of(secure), data);
            case FleetAutoLaunch.Op when FleetAutoLaunch is not null && channel is SecureChannel secure:
                return await FleetAutoLaunch.ProbeAsync(Lite.LiteChannel.Of(secure), data);
            case Lite.LiteAttachments.Op when LiteAttach is not null && channel is SecureChannel secure:
                return LiteAttach.Serve(Lite.LiteChannel.Of(secure), data);
            case Lite.LiteKill.Op when LiteKill is not null && channel is SecureChannel secure:
                return LiteKill.HandleKill(Lite.LiteChannel.Of(secure), data);
            case Lite.LaunchSlotResponder.Op when LaunchSlotResponder is not null && channel is SecureChannel secure:
                return LaunchSlotResponder.Answer(Lite.LiteChannel.Of(secure), data);
            case Lite.FleetFlags.PeerOp when FleetFlags is not null && channel is SecureChannel secure:
                return FleetFlags.HandlePeer(Lite.LiteChannel.Of(secure), data);
            // A person's device through the relay, with a command it signed. Never this machine's
            // pipe, which agents and the MCP server reach, nor the Home Assistant connector.
            case TrustProtocol.Answer when TrustAnswers is not null && channel is SecureChannel secure:
                return await TrustAnswers.AnswerAsync(secure.PeerId, data);
            case TrustProtocol.Answer:
                return new TrustAnswerResult(TrustAnswerOutcome.Refused,
                    "a folder-trust question is answered by a person, at the machine or from their phone, browser or Windows app through the relay");
            case UsageProtocol.Get or UsageProtocol.Subscribe when usage is not null:
                return await usage.HandleAsync(channel, op, data);
            case UpdateProtocol.Get or UpdateProtocol.Subscribe or UpdateProtocol.Check or UpdateProtocol.Install when Updates is not null:
                return await Updates.HandleAsync(channel, op, data);
            case var manage when ManageProtocol.Ops.Contains(manage) && Manage is not null:
                return await Manage.HandleAsync(channel, op, data);
            // Never this machine's pipe: a LocalChannel falls through to an unknown op.
            case DiagnosticsProtocol.Get when Diagnostics is not null && channel is SecureChannel:
                return await Diagnostics.HandleAsync(channel, data);
            case "load.get" when LoadEnabled() && Load is not null && Direct(channel):
                return Load.Figures();                                  // only the figures launch admission reads, never the relay's full record (#2982)
            case "load.get" or "load.subscribe" or "load.unsubscribe" when LoadEnabled() && Load is not null && channel is SecureChannel:
                return await Load.HandleAsync(channel, op);
            // [Sensitive] fields (question.input) only to the person's own surfaces (SensitiveFields).
            case Ops.SessionsList:
                return Person() ? source.List(String(data, "cursor")) : SensitiveFields.ForOthers(source.List(String(data, "cursor")));
            case Ops.SessionGet:
                {
                    var id = String(data, "id") ?? throw new ArgumentException("session.get needs an id");
                    if (String(data, "agent") is { } agent) { return (object?)await source.GetAgentAsync(id, agent) ?? new { missing = true }; }
                    var session = source.Get(id);
                    if (session is null) { return new { missing = true }; }
                    if (!Person()) { session = SensitiveFields.ForOthers(session); }
                    if (String(data, "include") != "queue") { return session; }
                    string? Option(string name)
                    {
                        if (!data.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) { return null; }
                        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 256 } text)
                        { throw new ArgumentException(name + " must be a nonempty string of at most 256 characters"); }
                        return text;
                    }
                    var cursor = Option("queueCursor"); var request = Option("queueRequest");
                    if (cursor is not null && request is not null || request is not null && !Guid.TryParseExact(request, "D", out _))
                    { throw new ArgumentException("queueRequest must be a UUID and cannot accompany queueCursor"); }
                    var queue = PendingQueue?.Invoke(id, cursor, request) ?? SessionQueue.Unavailable;
                    return SessionBudget.Fit(session, SessionBudget.MaxSessionBytes - ProtocolJson.ByteCount(queue) - 16)
                        with { Queue = queue };
                }
            case Ops.SessionsSubscribe:
                return await SubscribeAsync(channel, data, Person);
            case Ops.SessionsFocus:
                return Focus(channel, data);
            case HistoryProtocol.Op when source.ServesHistory:
                return await HistoryAsync(data, Person);
            case ThumbnailProtocol.Op when source.ServesHistory && Thumbnails is not null:
                return await ThumbnailAsync(data);
            case QuestionProtocol.Op when answers?.Available == true:
                return WholeQuestion(data, Person());
            default:
                return null;
        }
    }

    // session.history (docs/protocol/v1-history.md), read strictly as every request a client sends:
    // a request with a field missing, of the wrong type or out of range fails as a request.
    // person is asked after the read, so a reader that stopped being the person while it was pending gets the redacted page.
    async Task<HistoryResult> HistoryAsync(JsonElement data, Func<bool> person)
    {
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("session.history needs a session id"); }
        var request = data.Deserialize<HistoryRequest>(ProtocolJson.Options) ?? throw new ArgumentException("session.history needs a session id");
        if (HistoryProtocol.Check(request) is { } problem) { throw new ArgumentException(problem); }
        var limit = request.Limit ?? HistoryLimits.DefaultTurns;
        // A headless session's page is its keeper's, redacted for another reader as any other's is (#8316 review).
        var headless = HeadlessHistory is { } keeper ? await source.KeptHistoryAsync(request.Id, () => keeper(request.Id, request.Before, limit)) : null;
        if (headless is not null && request.Before is null) { headless = Live(headless, source.GetUnbudgeted(request.Id)?.Activity); }
        var result = headless ?? await source.HistoryAsync(request.Id, request.Before, limit);
        // Only a reader that asked sees the new fields (#9100): a stricter one never meets them.
        if (headless is null && request.Replies == true && request.Before is null && source.ServesReplies) { result = source.WithReplies(request.Id, result); }
        return person() || result.Turns is not { Count: > 0 } turns ? result : result with { Turns = [.. turns.Select(SensitiveFields.ForOthers)] };
    }

    // A headless session's turns are named by its keeper, not as activity.turn names the latest (#10386): the newest page's last
    // turn, when its prompt is activity's (its line endings and ends aside, or the start of it where either was cut to its limit),
    // says the id activity gives it, so a client holds it once. None does when a turn on the page already has that id. Activity's
    // prompt is the start of the keeper's only when the host cut it: a whole one is not a longer prompt it begins (Q35, #10719).
    // Activity's whole words can outgrow the page the keeper fitted: it then holds as many of its newest turns as fit (#10719 review).
    internal static HistoryResult Live(HistoryResult page, Activity? activity)
    {
        if (page.Turns is not { Count: > 0 } turns || Named(turns, activity) is not { } named || ReferenceEquals(named, turns)) { return page; }
        var fit = HistoryBudget.FitsInPage([.. named.Reverse()]);
        // A reply cut to fit its turn makes the page partial, as the keeper's own cuts do (Q35, #10719).
        page = page with { Partial = page.Partial == true || named.Any(t => t.Truncated == true) ? true : null };
        return fit == named.Count ? page with { Turns = named }
            : page with { Turns = [.. named.Skip(named.Count - fit)], Before = named[^fit].Id, Start = null };
    }

    static IReadOnlyList<HistoryTurn> Named(IReadOnlyList<HistoryTurn> turns, Activity? activity)
    {
        static string Plain(string text) => text.ReplaceLineEndings("\n").Trim();
        if (activity is not { Turn: { } live, UserMessage: { } said } || turns[^1].Prompt is not { } prompt || turns.Any(t => t.Id == live)) { return turns; }
        var (kept, now) = (Plain(prompt.Text), Plain(said));
        // Copilot's record of a prompt adds a line for each file sent with it, which the keeper's words never hold. One the host cut partway
        // through such a line (the last, unclosed) drops that line too; what is left must still be the keeper's words exactly.
        var lines = now;
        if (activity.UserMessageCut && now.LastIndexOf('\n') is var at and >= 0 && now[(at + 1)..] is { Length: > 0 } tail && !tail.Contains(']')
            && (tail.StartsWith(FileLine, StringComparison.Ordinal) || FileLine.StartsWith(tail, StringComparison.Ordinal))) { lines = now[..at]; }
        var bare = Plain(FileLines().Replace(lines, ""));
        var same = kept == now || kept == bare || (prompt.Truncated == true && now.StartsWith(kept, StringComparison.Ordinal))
            || (activity.UserMessageCut && Plain(Limits.KeepStart(prompt.Text, Limits.UserMessage)!) == now);
        if (!(kept.Length > 0 && same)) { return turns; }
        var named = turns[^1] with { LiveId = live };
        // Its replies, numbered by place, are activity's in order (Q35, #10719): each named as activity names it, so a client holds each
        // reply once, and the latest with activity's whole words, which the keeper may have only begun. Not when the keeper dropped any.
        // Replies the keeper joins into one have one unnamed place (SessionState.Replied): that one keeps the keeper's name (Q35, #10719).
        if (activity.ReplyIds is { } ids && activity.ResponseTurn == live && named.PartsMore is null or 0
            && Places(named.Parts.Where(p => p.Kind == HistoryPartKind.Response).ToList(), ids, activity.ReplyPrints) is var (places, printed) && places is not null)
        {
            // As the card's main voice: the main agent's own words when the host skimmed them; a reply it lacks whole is not the live one finished.
            // One found by its words is that reply as the keeper kept it, cut or not: it is named, its words and cut kept (#10793 review).
            var (n, (whole, cut)) = (0, activity.Source?.Response is null && activity.Response is not null ? (activity.Response, activity.ResponseTruncated) : (activity.Own?.Response, activity.Own?.ResponseTruncated));
            named = HistoryBudget.Fit(named with { Parts = [.. named.Parts.Select(p => p.Kind != HistoryPartKind.Response || places[n++] is not (>= 0 and var k) || ids[k] is not { } id ? p
                : printed || id != activity.ResponseId ? p with { Id = id } : whole is not null && cut != true ? p with { Id = id, Text = whole, Truncated = null } : p)] });
        }
        return [.. turns.Take(turns.Count - 1), named];

        // Which of the main agent's replies each keeper reply is (-1: none), or null when that is not known, and whether they were found by
        // their words. By place; but a keeper turn can also hold a delegate's words, as the runtime streams them as the session's (S59): then
        // only a reply of exactly the main agent's words as the keeper keeps them (their length and SHA-256), never one that merely ends as
        // they do (Q42 on #10793), in order, as many as can be, and of two with the same words the later (#10793 review): a delegate's words
        // that match a main reply are most often its report of it, so that reply's own, later, takes the name. A place the keeper joined
        // keeps the keeper's name anyway, so it is not looked for; one not found (the keeper cut the turn to its budget) is passed over.
        static (int[]? Places, bool Printed) Places(List<HistoryPart> replies, IReadOnlyList<string?> ids, IReadOnlyList<string?>? prints)
        {
            if (replies.Count <= ids.Count) { return ([.. Enumerable.Range(0, replies.Count)], false); }
            if (prints is null || prints.Count != ids.Count) { return (null, true); }
            var said = replies.Select(p => AgentBridge.Host.Core.Parsing.SessionState.PrintOf(p.Text)).ToArray();
            bool Same(int r, int m) => said[r] is not null && said[r] == prints[m];
            // most[r, m]: the most matches of replies from r on with main replies from m on.
            var most = new int[replies.Count + 1, ids.Count + 1];
            for (var r = replies.Count - 1; r >= 0; r--)
            {
                for (var m = ids.Count - 1; m >= 0; m--) { most[r, m] = Math.Max(Math.Max(most[r + 1, m], most[r, m + 1]), Same(r, m) ? most[r + 1, m + 1] + 1 : 0); }
            }
            var places = Enumerable.Repeat(-1, replies.Count).ToArray();
            for (int r = 0, m = 0; r < replies.Count && m < ids.Count;)
            {
                if (most[r + 1, m] == most[r, m]) { r++; }
                else if (most[r, m + 1] == most[r, m]) { m++; }
                else { places[r++] = m++; }
            }
            return (places, true);
        }
    }

    const string FileLine = "[Resource link: ";
    [System.Text.RegularExpressions.GeneratedRegex(@"(?:\n\[Resource link: [^\]\n]+\])+$")] private static partial System.Text.RegularExpressions.Regex FileLines();

    async Task<ThumbnailResult> ThumbnailAsync(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("session.attachment.thumbnail needs a session and a ref"); }
        var request = data.Deserialize<ThumbnailRequest>(ProtocolJson.Options) ?? throw new ArgumentException("session.attachment.thumbnail needs a session and a ref");
        if (ThumbnailProtocol.Check(request) is { } problem) { throw new ArgumentException(problem); }
        return await Thumbnails!.GetAsync(request, before => source.HistoryAsync(request.Session, before, HistoryLimits.MaxTurns));
    }

    // session.question (#1010): the question as the host holds it, before the listing's budget cut it.
    // Another reader gets it without Input ([Sensitive]), as session.get sends it, and then with no digest: an answer is
    // checked against the question as held, Input included, so a digest of the stripped one could never match it.
    QuestionResult WholeQuestion(JsonElement data, bool person)
    {
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("session.question needs a session id and a question id"); }
        var request = data.Deserialize<QuestionRequest>(ProtocolJson.Options) ?? throw new ArgumentException("session.question needs a session id and a question id");
        if (QuestionProtocol.Check(request) is { } problem) { throw new ArgumentException(problem); }
        if (source.GetUnbudgeted(request.Id)?.Question is not { } whole || whole.Id != request.Question) { return new() { Outcome = QuestionProtocol.NotAsking }; }
        if (whole.Truncated == true) { return new() { Outcome = QuestionProtocol.Cut }; }
        var result = person || whole.Input is null ? new QuestionResult { Question = whole, Digest = QuestionProtocol.Digest(whole) }
            : new QuestionResult { Question = whole with { Input = null } };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, ProtocolJson.Options).Length;
        return bytes <= QuestionProtocol.MaxBytes ? result : new() { Outcome = QuestionProtocol.TooLarge, Bytes = bytes, MaxBytes = QuestionProtocol.MaxBytes };
    }

    // A channel has one subscription. A second subscribe (a client recovering from a gap)
    // stops the first before answering, so nothing from the old one can follow the new
    // response, and the new snapshot covers whatever the old one never sent.
    async Task<object> SubscribeAsync(IProtocolChannel channel, JsonElement data, Func<bool> person)
    {
        // Read strictly, as every request a client sends, but only an object is a request: clients
        // before patches send {} or nothing at all.
        var request = data.ValueKind == JsonValueKind.Object ? data.Deserialize<SubscribeRequest>(ProtocolJson.Options) ?? new() : new();
        // Revisions start again from 0 in each run of the host, so one from another run says nothing
        // about what the client holds.
        var since = request.Since is { } s && machine.Instance is { } instance && s.Instance == instance ? s.Revision : (long?)null;
        var state = StateOf(channel);
        // ChannelHub serves each request as it arrives, so two subscribes on one channel can
        // run at once; the lock keeps the old feed's stop and the new feed's start in order.
        await state.Gate.WaitAsync();
        try
        {
            if (state.Feed is { } old)
            {
                state.Feed = null;
                await old.StopAsync();
            }
            if (!channel.IsOpen) { throw new IOException("the channel is closed"); }
            var feed = new Feed(source.Subscribe(since), request.Patch == true, state, Time, QuietInterval, request.Handles == true, person);
            state.Feed = feed;
            FeedCreated?.Invoke(feed);
            // The snapshot waits until the response has gone (ChannelReply), so the client
            // has {revision, count} before the first upsert.
            return new ChannelReply(feed.Subscription.Result, ch => feed.RunAsync(ch, log));
        }
        finally { state.Gate.Release(); }
    }

    Subscriber StateOf(IProtocolChannel channel)
    {
        var state = subscribers.GetOrAdd(channel, _ => new Subscriber());
        // Cleanup is registered once per channel and finds whatever feed is current then.
        // One registration per subscribe would keep every replaced feed (and anything still
        // queued in it) reachable from the channel until it closes, so a client that keeps
        // recovering on one long-lived channel would grow the host without bound. Tied to the
        // channel rather than to the feed's run: when the response cannot be sent, ChannelHub
        // never starts the run, and the subscription would stay with the source forever.
        if (Interlocked.Exchange(ref state.Registered, 1) == 0)
        {
            _ = channel.Closed.ContinueWith(_ => EndAsync(channel, state), TaskScheduler.Default);
        }
        return state;
    }

    const int FocusesPerWindow = 20;
    static readonly TimeSpan FocusWindow = TimeSpan.FromSeconds(10);

    // sessions.focus: kept for the channel, across subscribes on it, until it says again or closes.
    // A session it now shows whose change is being held goes at once.
    object Focus(IProtocolChannel channel, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("sessions.focus needs visible"); }
        FocusRequest focus;
        try { focus = data.Deserialize<FocusRequest>(ProtocolJson.Options) ?? throw new ArgumentException("sessions.focus needs visible"); }
        catch (JsonException) { throw new ArgumentException("sessions.focus needs visible, open and openQuestion only as strings, and idleMs only as a whole number"); }
        var state = StateOf(channel);
        // Each one puts a marker in the feed's queue; a client says it on a page or session change,
        // so more than this in a window is a client gone wrong (#697).
        lock (state)
        {
            var now = Time.GetUtcNow();
            if (now - state.FocusWindow >= FocusWindow)
            {
                state.FocusWindow = now;
                state.FocusCount = 0;
            }
            if (++state.FocusCount > FocusesPerWindow) { throw new InvalidOperationException($"sessions.focus is said at most {FocusesPerWindow} times in {FocusWindow.TotalSeconds:0} s"); }
        }
        Volatile.Write(ref state.Focus, focus);
        Volatile.Write(ref state.Presence, new FocusSaid(focus, LastInput(focus, Time.GetUtcNow())));
        state.Feed?.Refocus();
        return new { };
    }

    // When the person last gave input on the device, from idleMs, an age (#1190): the host's own
    // clock minus it, so the two clocks need not agree. Unknown without it, or past a day, which
    // is stale anyway and would only risk an overflow.
    static DateTimeOffset? LastInput(FocusRequest focus, DateTimeOffset received) =>
        focus.IdleMs is { } idle and >= 0 and <= 86_400_000 ? received - TimeSpan.FromMilliseconds(idle) : null;

    // What each of the account's devices with a subscription open says it shows (sessions.focus),
    // one entry per channel: PushNotifier holds back pushes from a device in use (#1190).
    public IReadOnlyList<DevicePresence> Presences()
    {
        var all = new List<DevicePresence>();
        foreach (var (channel, state) in subscribers)
        {
            if (!channel.IsOpen || state.Feed is null || Volatile.Read(ref state.Presence) is not { } said) { continue; }
            var f = said.Focus;
            all.Add(new DevicePresence(channel.PeerId, f.Visible, f.Open, f.Open is null ? null : f.OpenQuestion, said.LastInput));
        }
        return all;
    }

    // A device of the account that has a subscription open on a channel that says it is on screen
    // now: it sees a turn finish, and needs no notification of it (PushNotifier).
    public bool Watching(string device)
    {
        foreach (var (channel, state) in subscribers)
        {
            if (channel.PeerId == device && channel.IsOpen && state.Feed is not null && Volatile.Read(ref state.Focus) is { Visible: true }) { return true; }
        }
        return false;
    }

    async Task EndAsync(IProtocolChannel channel, Subscriber state)
    {
        subscribers.TryRemove(new KeyValuePair<IProtocolChannel, Subscriber>(channel, state));
        // Under the lock, so a subscribe already running finishes first and its feed is the
        // one stopped here. The lock itself is left for the GC rather than disposed: a
        // subscribe still waiting on it would otherwise throw instead of finding the channel
        // closed.
        await state.Gate.WaitAsync();
        try
        {
            if (state.Feed is { } feed)
            {
                state.Feed = null;
                await feed.StopAsync();
            }
        }
        finally { state.Gate.Release(); }
    }

    internal sealed record FocusSaid(FocusRequest Focus, DateTimeOffset? LastInput);

    internal sealed class Subscriber
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public Feed? Feed;
        public int Registered;
        // Null until the channel says (sessions.focus): every live change then goes at once, as before.
        public FocusRequest? Focus;
        // The same, with when the person last gave input (#1190), for PushNotifier.
        public FocusSaid? Presence;
        // sessions.focus said in the window that started at FocusWindow, under lock (this).
        public DateTimeOffset FocusWindow = DateTimeOffset.MinValue;
        public int FocusCount;
    }

    // untraced: whether the local caller is one the host could not trace to a person (CallerKind.Other). Its answer goes under a sender
    // that says so (AnswerService.Untraced), which an approval to a headless session refuses; anything else it may answer as before.
    async Task<AnswerResult> AnswerAsync(IProtocolChannel channel, JsonElement data, AgentAuditLog? audit, Func<bool>? untraced = null, Func<bool>? byPerson = null)
    {
        // A request without an id, question or request UUID fails as a request; anything
        // that can be read gets an outcome.
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("session.answer needs an id, a question and a request"); }
        var request = data.Deserialize<AnswerRequest>(ProtocolJson.Options) ?? throw new ArgumentException("session.answer needs an id, a question and a request");
        var (watch, progress) = Watch(request.Progress);
        if (answers is null) { return new AnswerResult(AnswerOutcome.Refused, "this host does not take answers; answer at the machine"); }
        var withFiles = request.Attachments is { Count: > 0 };
        if (withFiles && answerFiles is null) { return new AnswerResult(AnswerOutcome.Refused, "this host does not take files with an answer; send them with a reply"); }
        Action<AnswerOutcome>? Prepare(Guid operation, Session session, Question question)
        {
            if (AnswerGate(session, question, operation, "person-client") is not { } gate) { return null; }
            gate = gate with { Path = channel is SecureChannel ? "relay" : "local" };
            if (request.CardTarget is { } card && GateAuditMetadata.CardTargetShape(card)) { gate = gate with { ClientReportedCardTarget = card }; }
            if (channel is SecureChannel viaRelay && ClientOf?.Invoke(viaRelay) is { } client) { gate = gate with { ClientKind = client.Kind, ClientPlatform = client.Platform }; }
            var principal = channel is SecureChannel relay ? $"person:{relay.PeerId}" : "person:local";
            var intent = new AgentAuditEntry(gate.Path, gate.Operation.ToString(), principal, [], Ops.SessionAnswer,
                gate.Incarnation.ToString(), "attempted", Gate: gate);
            if (audit is not { } writer || !writer.Append(intent)) { return null; }
            return outcome => writer.Append(intent with { Outcome = outcome == AnswerOutcome.Delivered ? "delivered" : "refused",
                Gate = gate with { Phase = "terminal", ReasonCode = outcome == AnswerOutcome.Delivered ? "none" : "refused" } });
        }
        var takeBack = BeginTakeBack(request.Id, request.Request);
        // A confirmation is checked as coming from the device on the other end of a channel through
        // the relay, and from nowhere else: on this machine's pipe it is none, and refused as such.
        var confirmed = channel is SecureChannel secure && EscapedApprovals is { } escaped ? escaped.For(secure.PeerId, request) : null;
        if (ClaudeApprovals is { } broker && broker.Listed(request.Question) is { } listed)
        {
            if (withFiles) { return new AnswerResult(AnswerOutcome.Refused, AnswerFiles.NoText); }
            if (channel is SecureChannel && byPerson?.Invoke() != true) { return new AnswerResult(AnswerOutcome.Refused, "a Claude permission prompt is answered only by a person"); }
            var principal = channel is SecureChannel person ? $"person:{person.PeerId}" : "person:local";
            var asked = source.Get(request.Id);
            // G5 as every typed answer takes it: the machine read-only as it is now (ServeReadOnly), again just before the verdict.
            string? readOnlyNow() => ReadOnlyNow is { } now ? now() : ReadOnly?.Invoke() ?? G5?.Active();
            // Under the answerer's request memory (#9077 review): a resend, listed still or not, or after a restart, is given its request's
            // outcome, a refusal included; a request that is not a canonical UUID is refused, never given one made up here.
            var held = await answers.HeldAsync(request, channel.PeerId, key => HeldAnswer(broker, listed, asked?.Question, request, principal, confirmed, readOnlyNow,
                audit is null || asked is null ? null : question => Prepare(key, asked, question), () => source.Get(request.Id)?.Question, source.GetUnbudgeted(request.Id)?.Question), watch);
            if (held.Outcome == AnswerOutcome.Delivered) { TakeBack(takeBack, answer: true); }
            return held;
        }
        var sender = untraced?.Invoke() == true ? AnswerService.Untraced(channel.PeerId) : channel.PeerId;
        Task<AnswerResult> Answer(AnswerRequest r) => audit is null ? answers.AnswerAsync(r, watch: watch, confirmed: confirmed, sender: sender)
            : answers.AnswerAuditedAsync(r, Prepare, watch: watch, confirmed: confirmed, sender: sender);
        var listedNow = withFiles ? source.Get(request.Id)?.Question : null;
        // Files are checked against the whole question a digest names, not the listing's cut one, as AnswerService checks the answer.
        var wholeAsked = listedNow is null ? null : AnswerFiles.Whole(listedNow, source.GetUnbudgeted(request.Id)?.Question, request.Whole);
        if (listedNow is not null && wholeAsked is null) { return new AnswerResult(AnswerOutcome.Refused, AnswerService.WholeChanged); }
        var result = withFiles ? await answerFiles!.SendAsync(channel.PeerId, request, wholeAsked, Answer) : await Answer(request);
        // Typed from this device: it needs no notification that the question was answered.
        if (result.Outcome is AnswerOutcome.Delivered or AnswerOutcome.Unconfirmed)
        {
            push?.Answered(channel.PeerId, request.Id, request.Question);
            TakeBack(takeBack, answer: true);
        }
        return progress ? result with { Timings = watch.Timings } : result;
    }

    // An answer to a Claude permission prompt the host holds (#1003 C1): only to the one listed for that session now, checked as any
    // approval is (Answers.Check, and #803's confirmation for Approve of an escaped one), then given to the broker, which takes it only
    // from a person through the relay, for the text that person was shown, once. Nothing is typed.
    internal static AnswerResult HeldAnswer(ClaudeApprovalBroker broker, (string Session, string Request, string Digest, HeldApproval Listing) listed,
        Question? asked, AnswerRequest request, string principal, IEscapedConfirmation? confirmed,
        Func<string?>? readOnly = null, Func<Question, Action<AnswerOutcome>?>? prepare = null, Func<Question?>? now = null, Question? whole = null)
    {
        if (!string.Equals(listed.Session, request.Id, StringComparison.OrdinalIgnoreCase) || asked is not { Kind: QuestionKind.Approval } question || question.Id != listed.Listing.Id)
        {
            return new(AnswerOutcome.Stale, "the session is no longer asking that question");
        }
        if (Answers.Check(question, request) is { } invalid) { return new(AnswerOutcome.Refused, invalid); }
        // A whole digest is checked as AnswerService.Whole checks it: one naming any other question than the whole one held now settles nothing.
        if (request.Whole is { } digest && (whole is not { Truncated: not true } all || all.Id != question.Id || QuestionProtocol.Digest(all) != digest)) { return new(AnswerOutcome.Refused, AnswerService.WholeChanged); }
        if (AnswerService.EscapedRefusal(question, request, confirmed) is { } unconfirmed) { return new(AnswerOutcome.Refused, unconfirmed); }
        // Read-only or agent-ha-bridge active: refused, and the prompt stays held with no verdict, as a typed answer types nothing.
        if (readOnly?.Invoke() is { } off) { return new(AnswerOutcome.Refused, off); }
        Action<AnswerOutcome>? terminal = null;
        if (prepare is not null && (terminal = prepare(question)) is null) { return new(AnswerOutcome.Refused, "auditUnwritable: the approval audit could not be written; nothing was sent"); }
        // G5, the confirmation and the session's question again just before the verdict (#9517 review): any can lapse during the durable
        // audit write; a question that took the prompt's place leaves it stale.
        var result = readOnly?.Invoke() is { } nowOff ? new AnswerResult(AnswerOutcome.Refused, nowOff)
            : AnswerService.EscapedRefusal(question, request, confirmed) is { } lapsed ? new AnswerResult(AnswerOutcome.Refused, lapsed)
            : now is not null && now()?.Id != question.Id ? new AnswerResult(AnswerOutcome.Stale, "the session is no longer asking that question") : Settle();
        terminal?.Invoke(result.Outcome);
        return result;

        AnswerResult Settle()
        {
            var verdict = request.Fields is { } fields && fields.TryGetValue("decision", out var d) && d.ValueKind == JsonValueKind.String && d.GetString() == "approve" ? "allow" : "deny";
            return broker.Resolve(principal, listed.Session, listed.Request, listed.Digest, verdict, listed.Listing.Id) switch
            {
                ClaudeApprovalBroker.Result.Accepted => new(AnswerOutcome.Delivered),
                ClaudeApprovalBroker.Result.Principal => new(AnswerOutcome.Refused, "a Claude permission prompt is answered only from a person's phone, browser or Windows app through the relay, or at the machine"),
                ClaudeApprovalBroker.Result.Shown => new(AnswerOutcome.Stale, AnswerService.Changed),
                ClaudeApprovalBroker.Result.Truncated => new(AnswerOutcome.Refused, "part of this approval didn't fit in the message from the machine, so it can only be approved at the machine"),
                _ => new(AnswerOutcome.Stale, "the session is no longer asking that question"),
            };
        }
    }

    internal static GateAuditMetadata? AnswerGate(Session session, Question question, Guid operation, string actor)
    {
        if (!Guid.TryParse(session.Id, out var incarnation) || incarnation == Guid.Empty) { return null; }
        var native = session.Agent switch
        {
            AgentKind.Codex => CodexApprovalId.Parse(question.Id)?.DecisionId,
            AgentKind.Copilot when question.Kind == QuestionKind.Approval => CopilotPermissionPrompt.ParseQuestionId(question.Id)?.RequestId,
            _ => question.Id,
        };
        if (string.IsNullOrEmpty(native)) { return null; }
        var identity = JsonSerializer.SerializeToUtf8Bytes(new[] { "ha-gate-question-v1", session.Agent.ToString().ToLowerInvariant(), incarnation.ToString(), native });
        var id = new Guid(System.Security.Cryptography.SHA256.HashData(identity).AsSpan(0, 16));
        return new GateAuditMetadata(1, operation, Guid.Empty, 0, "intent", "local", actor, incarnation, "none", id);
    }

    internal GateAuditMetadata? RefusedAnswerGate(string target, JsonElement data) =>
        source?.GetForDelivery(target) is { Question: { } question } session && data.ValueKind == JsonValueKind.Object
        && data.TryGetProperty("question", out var requested) && requested.ValueKind == JsonValueKind.String && requested.ValueEquals(question.Id)
        && AnswerGate(session, question, Guid.NewGuid(), "agent") is { } gate
            ? gate with { Phase = "terminal", ReasonCode = "refused" } : null;

    // What a caller of session.reply or session.answer hears as the delivery goes. With progress
    // asked for (and a channel that can carry it), received at once, before any check, and typed
    // once the keys have gone (v1-sessions.md, Channel framing); without, nothing on the wire
    // changes. Either way the host's timing line learns when the result went.
    static (DeliveryWatch Watch, bool Progress) Watch(bool? asked)
    {
        var served = ServedRequest.Current;
        var progress = asked == true && served is not null;
        if (progress) { served!.Progress(new DeliveryProgress(DeliveryProgress.Received)); }
        var watch = new DeliveryWatch(
            progress ? working => served!.Progress(new DeliveryProgress(DeliveryProgress.Typed, working)) : null,
            sendsResult: served is not null);
        served?.OnResponded(watch.ResultSent);
        return (watch, progress);
    }

    // Now is at most SharedAgentHaBridgeProbe.Keep old: what acts on it looks again first.
    HelloResult HelloFor(IProtocolChannel channel)
    {
        using (G5?.Hold())
        {
            var offered = Offered(channel);
            return new(1, machine with
            {
                Sessions = source.Snapshot().Count, ReadOnly = ReadOnly?.Invoke(), Restore = Restore?.Invoke(),
                DiagnosticsReason = DiagnosticsReason(offered), FleetFlags = FleetFlags?.Reading(),
            }, offered);
        }
    }

    string? DiagnosticsReason(IReadOnlyCollection<string> offered) =>
        Diagnostics is not null && !offered.Contains(DiagnosticsProtocol.Capability) ? DiagnosticsProtocol.NotOffered : null;

    // ---- hello.changed: what hello would say, told to the channels that asked, when it changes ----
    //
    // Apps asked hello again every 10 s on every connection, to see agent-ha-bridge start or stop
    // (G5) or an update be offered: ~36 hellos a minute at a host from other machines' apps (#640).
    // Now one host timer looks for them, and a channel hears only of a change.

    // How often the channels that asked are looked at again. As often as apps asked before, so a
    // change is heard as soon as it was, and a look costs no more than one of their hellos did.
    public TimeSpan HelloCheck { get; init; } = TimeSpan.FromSeconds(10);

    // What each channel that asked was last told: its readOnly and capabilities, as shaped for it.
    readonly ConcurrentDictionary<IProtocolChannel, HelloWatch> helloWatches = new();
    readonly Lock helloGate = new();
    ITimer? helloTimer;
    int checkingHellos;

    sealed class HelloWatch
    {
        public string Said = "";
        public Func<HelloResult, HelloResult>? Shape;
        // Its hello, as last shaped for it, offered launch: only then is it told launch.options changed (#7698 S2).
        public bool Launch;
    }

    // Only what a client acts on; machine.sessions changes all the time and is not a change here.
    // machine.restore is: a session judged after its agent's discovery was held is offered later. So is machine.fleetFlags (#6873).
    static string Said(string? readOnly, RestoreNotice? restore, string? diagnosticsReason, IEnumerable<string> offered, FleetFlagsRead? flags) =>
        (readOnly ?? "") + "\n" + Said(restore) + "\n" + (diagnosticsReason ?? "") + "\n" + flags + "\n" + string.Join("\n", offered);

    // The whole notice as shaped for the channel: its cause, its time and what each offer says change
    // too, with the counts the same (an uncertain session found live, the rest rebuilt; Copilot on
    // #813).
    static string Said(RestoreNotice? n) => n is null ? "" : JsonSerializer.Serialize(n, ProtocolJson.Options);

    void WatchHello(IProtocolChannel channel, HelloResult hello, Func<HelloResult, HelloResult>? shape)
    {
        var watch = helloWatches.GetOrAdd(channel, c =>
        {
            _ = c.Closed.ContinueWith(closed => { helloWatches.TryRemove(c, out _); Watchers(); }, TaskScheduler.Default);
            return new HelloWatch();
        });
        Watchers();
        lock (watch)
        {
            watch.Said = Said(hello.Machine.ReadOnly, hello.Machine.Restore, hello.Machine.DiagnosticsReason, hello.Capabilities, hello.Machine.FleetFlags);
            watch.Shape = shape;
            watch.Launch = hello.Capabilities.Contains(LaunchProtocol.Capability);
        }
        lock (helloGate) { helloTimer ??= Time.CreateTimer(_ => CheckHellos(), null, HelloCheck, HelloCheck); }
    }

    // #7698 S2b: the launcher rechecks launch.options only while a channel watches. Told under a lock after each change, so the last word is the count then.
    readonly Lock watchersGate = new();
    void Watchers() { lock (watchersGate) { launcher?.Watched(helloWatches.Count); } }

    void CheckHellos()
    {
        // A slow look is not run again over itself.
        if (Interlocked.Exchange(ref checkingHellos, 1) == 1) { return; }
        try
        {
            // One G5 look for every channel at this tick, not one each.
            using var once = G5?.Hold();
            // One fleet flags read for every channel at this tick, too.
            var flags = helloWatches.IsEmpty ? null : FleetFlags?.Reading();
            foreach (var (channel, watch) in helloWatches)
            {
                if (channel.Closed.IsCompleted)
                {
                    helloWatches.TryRemove(channel, out _);
                    Watchers();
                    continue;
                }
                // Not open yet: a hello answered in an IK handshake (#603) watches the channel a
                // moment before it opens. Looked at from the next tick, rather than told a change
                // now that could not be sent.
                if (!channel.IsOpen) { continue; }
                // Not HelloFor: a look needs no copy of the session list, only what Said compares.
                // Shaped afresh at each look, so a peer whose role changed is compared as it is now.
                Func<HelloResult, HelloResult>? shape;
                lock (watch) { shape = watch.Shape; }
                var readOnly = ReadOnly?.Invoke();
                var restore = Restore?.Invoke();
                var offered = Offered(channel);
                var diagnosticsReason = DiagnosticsReason(offered);
                string said;
                IReadOnlyList<string> capabilities = offered;
                if (shape is null) { said = Said(readOnly, restore, diagnosticsReason, offered, flags); }
                else
                {
                    var shaped = shape(new HelloResult(1, machine with
                    {
                        ReadOnly = readOnly, Restore = restore, DiagnosticsReason = diagnosticsReason, FleetFlags = flags,
                    }, offered));
                    capabilities = shaped.Capabilities;
                    said = Said(shaped.Machine.ReadOnly, shaped.Machine.Restore, shaped.Machine.DiagnosticsReason, shaped.Capabilities, shaped.Machine.FleetFlags);
                }
                lock (watch)
                {
                    watch.Launch = capabilities.Contains(LaunchProtocol.Capability);
                    if (said == watch.Said) { continue; }
                    watch.Said = said;
                }
                _ = TellAsync(channel);
            }
            // Nobody left to tell: the timer goes until a hello asks again.
            lock (helloGate)
            {
                if (helloWatches.IsEmpty && helloTimer is { } timer)
                {
                    timer.Dispose();
                    helloTimer = null;
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"could not look at what hello says: {e.Message}"); }
        finally { Volatile.Write(ref checkingHellos, 0); }
    }

    // Only that it changed: the client asks hello again. The shaped result is not sent either:
    // hello itself is checked afresh by the caller's role or kind, and says it.
    async Task TellAsync(IProtocolChannel channel)
    {
        try { await channel.SendEventAsync(Events.HelloChanged, new { }); }
        // The channel has gone: Closed removes its watch.
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
    }

    // #7698 S2: launch.options changed, told to each open channel whose hello offered launch. Announced in hello (LaunchProtocol.Notice)
    // only once the launcher says so (#7698 S3); a client that does not look for it ignores it.
    void TellOptions(int version)
    {
        foreach (var (channel, watch) in helloWatches)
        {
            bool launch;
            lock (watch) { launch = watch.Launch; }
            if (launch && channel.IsOpen && !channel.Closed.IsCompleted) { _ = TellOptionsAsync(channel, version); }
        }
    }

    static async Task TellOptionsAsync(IProtocolChannel channel, int version)
    {
        try { await channel.SendEventAsync(LaunchProtocol.OptionsChanged, new LaunchOptionsChanged { Version = version }); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
    }

    bool DevicesOffered(IProtocolChannel channel) => SignInEntrypointApproved && SignIn is not null && SignInDevices is not null && channel is SecureChannel;

    // A relay device's inbox.person (#5970): one host-log row per call, ok or refused with a fixed reason.
    // The row names the device, the verb and a valid session id; never a body, sender, filter or text.
    internal object InboxFromDevice(SecureChannel channel, JsonElement data, bool person)
    {
        // Read as MailboxPersonCommands reads it, so the row names what runs; unreadable is "invalid", still audited.
        InboxPersonRequest? asked = null;
        try { asked = data.Deserialize<InboxPersonRequest>(ProtocolJson.Options); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException) { }
        var verb = asked?.Verb is { } named and ("show" or "spill" or "purge" or "ring") ? named : "invalid";
        var session = asked?.Session is { } id && MailboxStore.ValidSession(id) ? id : "invalid";
        void Audit(string outcome) => log($"relay inbox.person: device={channel.PeerId} verb={verb} session={session} {outcome}");
        if (!person || Inbox is null)
        {
            Audit(person ? "refused reason=not-active" : "refused reason=no-person-pin");
            throw new InvalidOperationException(person ? "the inbox is not active on this machine" : "the inbox requires a current person pin");
        }
        object reply;
        try { reply = Inbox(data); }
        catch { Audit("refused reason=failed"); throw; }
        Audit(reply is InboxPersonReply { Refused: { } why } ? $"refused reason={why}" : "ok");
        return reply;
    }

    List<string> Offered(IProtocolChannel channel)
    {
        List<string> offered = [Capabilities.SessionsRead, Capabilities.SessionsPatch, Capabilities.SessionsHandles, Capabilities.HelloChanged, Capabilities.SessionsFocus];
        if (SignInEntrypointApproved && SignIn?.Offered(channel) == true) { offered.Add(AgentSignIn.Capability); }
        if (DevicesOffered(channel)) { offered.Add(AgentSignIn.DevicesCapability); }
        // Who may read history is narrowed by the channel's caller (LocalApi, RemoteAuthorization).
        if (source.ServesHistory) { offered.Add(HistoryProtocol.Capability); }
        if (source.ServesHistory && source.ServesReplies) { offered.Add(HistoryProtocol.RepliesCapability); }
        if (source.ServesHistory && Thumbnails is not null) { offered.Add(ThumbnailProtocol.Capability); }
        if (answers?.Available == true) { offered.Add(Capabilities.SessionsAnswer); offered.Add(QuestionProtocol.Capability); }
        if (answers?.ApprovesPermissions == true) { offered.Add(Capabilities.SessionsApprove); offered.Add(QuestionInputs.Capability); }
        if (replies?.Available == true) { offered.Add(Capabilities.SessionsReply); }
        if (offered.Contains(Capabilities.SessionsAnswer) || offered.Contains(Capabilities.SessionsReply)) { offered.Add(Capabilities.SessionsProgress); }
        if (attachments is not null && replies?.TakesAttachments == true) { offered.Add(Capabilities.SessionsAttach); }
        if (attachments is not null && offered.Contains(Capabilities.SessionsAnswer)) { offered.Add(Capabilities.SessionsAnswerAttach); }
        // Large files come through the blob store of the relay this channel came through; an app on
        // this machine has no use for it, and sends them in chunks over its own pipe instead.
        if (attachments is not null && replies?.TakesAttachments == true && channel is SecureChannel && attachments.BlobBytes > 0) { offered.Add(Capabilities.SessionsAttachBlob); }
        if (attachments is not null && replies?.TakesAttachments == true && Direct(channel)) { offered.Add(Capabilities.SessionsAttachDirect); }
        if (stops?.Available == true) { offered.Add(Capabilities.SessionsStop); }
        if (stops?.Available == true && Paused is not null) { offered.Add(Pauses.Capability); }
        if (ShowSessionWindow is not null) { offered.Add(SessionWindows.Capability); }
        if (ClearInput is not null) { offered.Add(SessionInput.Capability); }
        if (QueueAction is not null) { offered.Add(SessionQueueActions.DiscardCapability); offered.Add(SessionQueueActions.PromoteCapability); offered.Add(SessionQueueActions.DeliverCapability); }
        if (ToHeadless is not null) { offered.Add(SessionHeadless.Capability); }
        // Web Push is for devices through the relay; an app on this machine has its own toasts.
        if (push is not null && channel is SecureChannel) { offered.Add(Capabilities.Push); }
        if (usage is not null) { offered.Add(UsageProtocol.Capability); }
        if (usage?.Shares == true) { offered.Add(UsageProtocol.SharedCapability); }
        if (launcher?.Available == true) { offered.Add(LaunchProtocol.Capability); }
        if (launcher is { Available: true, Notices: true }) { offered.Add(LaunchProtocol.Notice); }
        if (TrustAnswers?.Available == true && channel is SecureChannel) { offered.Add(TrustProtocol.Capability); }
        if (answers?.Available == true && channel is SecureChannel peer && EscapedApprovals?.Offers(peer.PeerId) == true) { offered.Add(EscapedApproval.Capability); }
        if (replies is not null && channel is SecureChannel clearer && ReplyClear?.Offers(clearer.PeerId) == true) { offered.Add(AgentBridge.Protocol.ReplyClear.Capability); }
        if (Updates?.Offered(channel) == true) { offered.Add(UpdateProtocol.Capability); }
        if (Restore is not null) { offered.Add(RestoreProtocol.Capability); }
        if (Manage is not null) { offered.AddRange(Manage.Offered(channel)); }
        if (Diagnostics?.Offered(channel) == true) { offered.Add(DiagnosticsProtocol.Capability); }
        // RemoteAuthorization takes it away from all but a current person pin; the pipe offers its own.
        if (Inbox is not null && channel is SecureChannel) { offered.Add(MailboxPersonCommands.Op); }
        // Transfers are signed by a device through the relay, and go through its blob store.
        if (transfers is not null && channel is SecureChannel)
        {
            if (launcher?.Available == true && transfers.Receives) { offered.Add(TransferProtocol.Capability); }
            if (transfers.Serves) { offered.Add(TransferProtocol.ServeCapability); }
        }
        if (LoadEnabled() && channel is SecureChannel) { offered.Add(Capabilities.Load); }
        return offered;
    }

    async Task<ReplyResult> ReplyAsync(IProtocolChannel channel, JsonElement data, Func<ReplyIntent>? intent)
    {
        // As for answers: a request without an id or request UUID fails as a request, and
        // anything that can be read gets an outcome.
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("session.reply needs an id, a request and text"); }
        var request = data.Deserialize<ReplyRequest>(ProtocolJson.Options) ?? throw new ArgumentException("session.reply needs an id, a request and text");
        request = request with { IntentSource = intent };
        var (watch, progress) = Watch(request.Progress);
        if (replies is null) { return new ReplyResult(AnswerOutcome.Refused, "this host does not take replies; reply at the machine"); }
        var takeBack = BeginTakeBack(request.Id, request.Request);
        // Clear and send (#804): only a relay device's clear is acted on, with the screen as its draft source; everyone else loses it.
        var relayPeer = channel is SecureChannel relayed ? relayed.PeerId : null;
        // The mailbox sees the clear as asked, so it never files a reply whose clear this wiring would drop (#6476).
        var (asked, repeat) = (request, false);
        request = ReplyClearWiring.Apply(request, relayPeer, ReplyClear);
        ReplyResult result;
        if (PersonMailbox?.Offer(asked, channel.PeerId, out repeat, () => !channel.IsOpen) is { } mailed) { result = mailed; }
        else
        {
            var authority = OwnerAuthority?.Invoke(channel, request.Intent);
            var queued = OwnerReplies is not null && authority is not null
                ? await OwnerReplies.OfferAsync(request, authority, () => OwnerAuthority?.Invoke(channel, request.Intent) == authority) : null;
            result = ReplyClearWiring.Offer(queued ?? await replies.ReplyAsync(request, channel.PeerId, watch: watch), relayPeer, ReplyClear);
        }
        // A mailbox answer from history (a retry, even after a restart) sent nothing: it takes nothing back from a later agent.
        if (!repeat && result.Outcome is AnswerOutcome.Delivered or AnswerOutcome.Unconfirmed or AnswerOutcome.Queued)
        {
            push?.Replied(channel.PeerId, request.Id);
            TakeBack(takeBack, answer: false);
        }
        return progress ? result with { Timings = watch.Timings } : result;
    }

    // Only this machine's own pipe is direct: anything through the relay keeps the 256 KiB cap
    // in chunks, which keeps the relay's bulk lane cheap (design §4.6).
    static bool Direct(IProtocolChannel channel) => channel is AgentBridge.Local.LocalChannel;

    // attachment.*: the files a reply will carry, held for the device that sends them. A check
    // that fails fails the request, with the reason.
    object Attach(IProtocolChannel channel, string op, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException($"{op} needs an attachment"); }
        return op switch
        {
            Ops.AttachmentStart => attachments!.Start(channel.PeerId, data.Deserialize<AttachmentStart>(ProtocolJson.Options)!, Direct(channel)),
            Ops.AttachmentChunk => attachments!.Chunk(channel.PeerId, data.Deserialize<AttachmentChunk>(ProtocolJson.Options)!),
            _ => new AttachmentDiscarded(attachments!.Discard(channel.PeerId, data.Deserialize<AttachmentDiscard>(ProtocolJson.Options)!.Attachment)),
        };
    }

    // #4891: a person's discard, promotion or deliver-now, audited before the lane sees it; an unwritable audit refuses it. The reason stays in the audit.
    QueueActionResult ActOnQueue(IProtocolChannel channel, JsonElement data, AgentAuditLog? audit)
    {
        if (data.ValueKind != JsonValueKind.Object || data.Deserialize<QueueActionRequest>(ProtocolJson.Options) is not
            { Id: { Length: > 0 and <= 256 } id, Request: { } request, Action: SessionQueueActions.Discard or SessionQueueActions.Promote or SessionQueueActions.Deliver, Reason: var reason } parsed
            || !Guid.TryParseExact(request, "D", out var key) || reason?.Length > AgentAuditLog.MaxReason
            || parsed.Action == SessionQueueActions.Discard && string.IsNullOrWhiteSpace(reason))
        { throw new ArgumentException("session.queue.action needs a session id, a request UUID and action \"discard\" with a reason, \"promote\" or \"deliver\""); }
        var action = parsed.Action;
        if (QueueAction is null) { return new(QueueActionOutcome.Refused, "this host cannot act on queued messages"); }
        if (source.Get(id) is null) { return new(QueueActionOutcome.Refused, "no such session"); }
        AgentAuditEntry Row(string outcome) => new(channel is SecureChannel ? "in" : "local", key.ToString("D"),
            channel is SecureChannel relay ? $"person:{relay.PeerId}" : "person:local", [], SessionQueueActions.Op, id, outcome,
            string.IsNullOrWhiteSpace(reason) ? action : $"{action}: {reason.Trim()}");
        if (audit?.Append(Row("attempted")) != true) { return new(QueueActionOutcome.Refused, $"the {action} cannot be audited; check at the machine"); }
        var result = QueueAction(id, key.ToString("D"), action);
        audit.Append(Row(result.Outcome.ToString().ToLowerInvariant()));
        return result;
    }

    async Task<StopResult> StopAsync(IProtocolChannel channel, JsonElement data, AgentAuditLog? audit)
    {
        // As for answers: a request without an id or request UUID fails as a request, and
        // anything that can be read gets an outcome.
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("session.stop needs an id and a request"); }
        var request = data.Deserialize<StopRequest>(ProtocolJson.Options) ?? throw new ArgumentException("session.stop needs an id and a request");
        if (stops is null) { return new StopResult(StopOutcome.Refused, "this host does not end sessions; end it at the machine"); }
        return stops is StopService audited && audit is not null
            ? await StopAudit.StopAsync(audited, source, audit, request, Direct(channel) ? "local" : "relay",
                Direct(channel) ? "person:local" : $"person:{channel.PeerId}", client: channel is SecureChannel relayed ? ClientOf?.Invoke(relayed) : null)
            : await stops.StopAsync(request);
    }

    // Whether session.pause would be taken for this session: an agent this host can resume with --resume, a folder to resume
    // it in, and a host that ends sessions. Whether it can be ended now is the stop path's, as for session.stop.
    public bool Pausable(string id) => Paused is not null && stops?.Available == true
        && source.Get(id) is { Agent: not AgentKind.Unknown, Cwd.Length: > 0 } && source.ProcessOf(id) is not null;

    // session.pause: session.stop's path, press for press and audited as a stop, then marked paused once it has ended.
    async Task<StopResult> PauseAsync(IProtocolChannel channel, JsonElement data, AgentAuditLog? audit)
    {
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("session.pause needs an id and a request"); }
        var request = data.Deserialize<StopRequest>(ProtocolJson.Options) ?? throw new ArgumentException("session.pause needs an id and a request");
        if (Paused is null || stops is null) { return new StopResult(StopOutcome.Refused, "this host does not pause sessions"); }
        // A session already gone is the stop path's to answer (stale), as session.stop would.
        if (string.IsNullOrEmpty(request.Id) || source.Get(request.Id) is not { } session) { return await StopAsync(channel, data, audit); }
        if (!Pausable(session.Id)) { return new StopResult(StopOutcome.Refused, "this session can't be paused and resumed here; end it instead"); }
        var result = await StopAsync(channel, data, audit);
        if (result.Outcome == StopOutcome.Ended) { Paused.Add(session, Time.GetUtcNow()); }
        return result;
    }

async Task<LaunchResult> LaunchAsync(IProtocolChannel channel, JsonElement data, AgentAuditLog? audit, GateLaunchIngress? ingress)
    {
        // As for answers: a request without a request UUID fails as a request, and anything
        // that can be read gets an outcome. The whole request is bounded, prompt and all.
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException("session.launch needs a request"); }
        if (System.Text.Encoding.UTF8.GetByteCount(data.GetRawText()) > LaunchProtocol.MaxRequest) { throw new ArgumentException($"session.launch is larger than {LaunchProtocol.MaxRequest / 1024} KiB"); }
        var request = data.Deserialize<LaunchRequest>(ProtocolJson.Options) ?? throw new ArgumentException("session.launch needs a request");
        // A transfer is asked for by a device through the relay, which signs it; this machine's
        // own app has no key the other machine knows.
        if (request.Transfer is not null && (channel is not SecureChannel || transfers is null))
        {
            return new LaunchResult(LaunchOutcome.Refused, $"a session from another machine is brought in through the relay, from {Product.Name}");
        }
        // #1008: a Bypass Permissions yes is a person's, from their own device through the relay; never this machine's pipe.
        // A resend of a launch already admitted is answered by its remembered outcome once its yes has expired (#9086 review), and only
        // then: a yes refused for anything but its age, or a request this device did not send word for word, is refused as ever. Nothing
        // starts again for it, and BypassBy stays unset, so a launch not remembered after all keeps Claude's warning.
        if (request.Bypass is { } bypass)
        {
            var refusal = channel is not SecureChannel || TrustAnswers is null ? "Claude's Bypass Permissions warning is confirmed only from a person's device, through the relay"
                : TrustAnswers.BypassRefusal(channel.PeerId, bypass, request.Request);
            Guid.TryParseExact(request.Request, "D", out var key);
            var binding = key != Guid.Empty ? LaunchService.RequestBinding(request) : "";
            var remembered = refusal is not null && channel is SecureChannel && TrustAnswers is not null && key != Guid.Empty
                && bypassAdmitted.TryGetValue(key, out var admitted) && admitted == (channel.PeerId, binding)
                && launcher!.RemembersLaunch(key) && TrustAnswers.BypassRefusal(channel.PeerId, bypass, request.Request, allowExpired: true) is null;
            if (refusal is not null && !remembered) { return new LaunchResult(LaunchOutcome.Refused, refusal); }
            if (refusal is null)
            {
                foreach (var gone in bypassAdmitted.Keys.Where(k => !launcher!.RemembersLaunch(k)).ToList()) { bypassAdmitted.TryRemove(gone, out _); }
                if (key != Guid.Empty) { bypassAdmitted.TryAdd(key, (channel.PeerId, binding)); }
                request = request with { BypassBy = channel.PeerId };
            }
        }
        var result = audit is null ? await launcher!.LaunchAsync(request, channel.PeerId)
            : await GateLaunchAudit.LaunchAsync(launcher!, request, channel.PeerId, audit,
                ingress ?? new("local", "person-client", "person:local", audit.ControlWriterRun));
        return result.Trust is null ? result : result with { Trust = ForPeer(channel, result.Trust) };
    }

    // #9086 review: each launch a Bypass yes was taken for, by its request UUID: the device that sent it and the request word for word
    // (LaunchService.RequestBinding). Kept while the launcher remembers the launch, so only that device's exact resend is answered.
    readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (string Peer, string Binding)> bypassAdmitted = new();

    // #1008: whether this caller's yes to Claude's Bypass Permissions warning would be taken now, by FolderTrustAnswers.BypassRefusal's
    // own conditions short of the command itself, so a device offers the warning only where its yes would not refuse the launch.
    bool BypassOffered(IProtocolChannel channel) => channel is SecureChannel secure && TrustAnswers is { } answers && launcher is { RemoteFolderTrust: true }
        && launcher.TrustDevices.Contains(secure.PeerId) && answers.NotAPerson(secure.PeerId) is null;

    // A folder-trust question as this caller may answer it: the machine says whether it can be
    // answered at all, and this says whether by this device. Only a device a person approved at
    // the machine, through the relay; never this machine's pipe, which agents and the MCP server
    // reach. So a card never offers buttons that would only be refused.
    // #7697 H2: the launch.options version each link was last sent, with the presence reading it was shaped by (null: none yet).
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<IProtocolChannel, OptionsLink> optionsSent = [];
    sealed record OptionsSent(int Version, string Link);

    // #10595: a whole answer being shaped clears what the link was sent; once sent it is remembered, unless another overlapped it. A reply
    // that is never sent never ends its shaping, so its link is answered whole from then on.
    sealed class OptionsLink
    {
        readonly Lock gate = new();
        OptionsSent? value;
        int shaping;
        bool overlapped;
        public OptionsSent? Value { get { lock (gate) { return value; } } }
        public void Shaping() { lock (gate) { value = null; overlapped |= shaping++ > 0; } }
        public void Sent(OptionsSent sent, bool shaped)
        {
            lock (gate)
            {
                if (!shaped) { value = sent; return; }
                if (--shaping > 0) { return; }
                if (!overlapped) { value = sent; }
                overlapped = false;
            }
        }
    }

    // Why the relay says this link's device is not a person's now; read once per answer, so what is sent is what is remembered.
    string? NotAPerson(IProtocolChannel channel) => channel is SecureChannel secure && TrustAnswers is { } answers ? answers.NotAPerson(secure.PeerId) : null;

    TrustQuestion ForPeer(IProtocolChannel channel, TrustQuestion question) => ForPeer(channel, question, NotAPerson(channel));

    TrustQuestion ForPeer(IProtocolChannel channel, TrustQuestion question, string? notAPerson)
    {
        if (!question.Answerable) { return question; }
        string? why = null;
        if (TrustAnswers is null || channel is not SecureChannel secure)
        {
            why = "Answer at the machine, or from a phone, browser or Windows app through the relay.";
        }
        else if (notAPerson is { } who)
        {
            why = $"Answer at the machine: {who}.";
        }
        else if (launcher!.TrustDevices.Count > 0 && !launcher.TrustDevices.Contains(secure.PeerId))
        {
            why = LaunchService.NotApproved(secure.PeerId);
        }
        return why is null ? question : question with { Answerable = false, AtMachine = why };
    }

    static string? String(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal sealed class Feed(SessionSubscription subscription, bool patch, Subscriber state, TimeProvider time, TimeSpan quiet, bool useHandles = false, Func<bool>? person = null)
    {
        // Put in the subscription's own queue, so what was held goes in order with everything else:
        // Tick when the quiet interval is up, Refocused when the client shows another session.
        static readonly object Tick = new(), Refocused = new();
        readonly CancellationTokenSource stop = new();
        readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // With patch: each session as this channel last sent it, and the seq it went with. Only what
        // got through: an event that could not be sent leaves the client on the one before, which
        // the next patch then goes on from.
        readonly Dictionary<string, (long Seq, JsonObject Json)> sent = new(StringComparer.Ordinal);
        readonly Dictionary<string, int> handles = new(StringComparer.Ordinal);
        int nextHandle;

        int Handle(string id) => handles.TryGetValue(id, out var handle) ? handle : handles[id] = checked(++nextHandle);
        // With focus: the latest change of each session the client does not show, until the quiet
        // interval is up, and the latest revision read before its first held change (Floor). That
        // change was made after Floor, so nothing sent meanwhile says a later revision: a client
        // that resumed from one would never be sent the change held here.
        readonly Dictionary<string, (SessionEvent Event, long Floor)> held = new(StringComparer.Ordinal);
        // Each session as this channel was last sent it, patch or not: what Urgent compares with.
        readonly Dictionary<string, Session> shown = new(StringComparer.Ordinal);
        readonly Lock timerGate = new();
        ITimer? timer;
        DateTimeOffset quietUntil = DateTimeOffset.MinValue;
        // The latest revision read from the subscription: everything up to it is sent or held.
        long read;
        int heldCount;
        // Past this subscription's sessions.synced: upserts from here on are live changes.
        bool live;
        int started;

        public SessionSubscription Subscription => subscription;

        // Sessions whose change waits for the quiet interval; tests read it.
        internal int Held => Volatile.Read(ref heldCount);

        public void Refocus() => subscription.Channel.Writer.TryWrite(new SessionEvent("", Refocused));

        // Sends the subscription's events, in order, until the channel ends or it is
        // replaced. The channel numbers them: seq continues across subscriptions.
        public async Task RunAsync(IProtocolChannel channel, Action<string> log)
        {
            if (Interlocked.Exchange(ref started, 1) == 1) { return; }
            try
            {
                await foreach (var arrived in subscription.Events.ReadAllAsync(stop.Token))
                {
                    // Stripped before it is held, compared or remembered: nothing this sends carries it.
                    var ev = Strip(arrived);
                    if (ReferenceEquals(ev.Data, Tick) || ReferenceEquals(ev.Data, Refocused))
                    {
                        await ReleaseAsync(channel, log, all: ReferenceEquals(ev.Data, Tick));
                        continue;
                    }
                    var floor = read;
                    if (ev.Revision is { } revision && revision > read) { read = revision; }
                    if (ev.Data is SessionsSynced synced)
                    {
                        live = true;
                        if (synced.Revision > read) { read = synced.Revision; }
                    }
                    if (live && ev.Data is Session session && Quiet(session.Id) && !Urgent(session))
                    {
                        var now = time.GetUtcNow();
                        // The first change after a quiet spell goes at once; the next ones wait for the
                        // interval's end and go together, each session's latest only.
                        if (held.Count > 0 || now < quietUntil)
                        {
                            Hold(session.Id, ev, floor, now);
                            continue;
                        }
                        quietUntil = now + quiet;
                    }
                    // What this sends of a session supersedes what was held of it: a session opened
                    // since it was held, its newer change read before the Refocused marker. Released
                    // after, the older state would have gone back over the newer one.
                    if (ev.Data is SessionRemoved removed && held.Remove(removed.Id)) { Volatile.Write(ref heldCount, held.Count); }
                    if (live && ev.Data is Session superseding && held.Remove(superseding.Id)) { Volatile.Write(ref heldCount, held.Count); }
                    await SendAsync(channel, held.Count == 0 ? ev : ev with { Revision = Cap(ev.Revision) }, log);
                }
            }
            catch (OperationCanceledException) { }
            // The channel has gone; End, waiting on Closed, removes the feed.
            catch (IOException) { }
            finally
            {
                lock (timerGate)
                {
                    timer?.Dispose();
                    timer = null;
                }
                subscription.Dispose();
                done.TrySetResult();
            }
        }

        // Held only once the channel has said what it shows; the open session, while on screen, never.
        bool Quiet(string id) => Volatile.Read(ref state.Focus) is { } focus && !(focus.Visible && focus.Open == id);

        // What a person must see at once, on screen or not: a question asked, answered or changed
        // (its id, what it asks, its decision's choices, answerAtMachine), a session starting to
        // wait or ask, or ending. Held with the rest, a phone on another session showed a new
        // approval up to 12 s late (#697). Sent, it replaces what was held of the session.
        bool Urgent(Session now)
        {
            // Not sent on this subscription: new, or left out of a resumed snapshot, where the client
            // may still hold a question this change answers. Nothing to compare with, so at once,
            // once per session per subscription.
            if (!shown.TryGetValue(now.Id, out var before)) { return true; }
            if (now.Status != before.Status && now.Status is SessionStatus.Waiting or SessionStatus.Ending) { return true; }
            if (now.WaitingOn is not null && now.WaitingOn != before.WaitingOn) { return true; }
            if (ReferenceEquals(now.Question, before.Question)) { return false; }
            if (now.Question is null || before.Question is null) { return true; }
            // Rebuilt on each read, so compared as sent: Fields is a list, which a record compares
            // by reference. Only while a question is up, which is rare.
            return JsonSerializer.Serialize(now.Question, ProtocolJson.Options) != JsonSerializer.Serialize(before.Question, ProtocolJson.Options);
        }

        long? Cap(long? revision) => revision is { } r ? Math.Min(r, held.Values.Min(h => h.Floor)) : null;

        // Asked again at every send: a caller that became credentialed after subscribing (#8481 review) is sent nothing
        // sensitive from then on, held changes and patches included.
        SessionEvent Strip(SessionEvent ev) => person?.Invoke() != true && ev.Data is Session raw ? ev with { Data = SensitiveFields.ForOthers(raw) } : ev;

        void Hold(string id, SessionEvent ev, long floor, DateTimeOffset now)
        {
            held[id] = (ev, held.TryGetValue(id, out var before) ? before.Floor : floor);
            Volatile.Write(ref heldCount, held.Count);
            lock (timerGate)
            {
                var due = quietUntil - now;
                timer ??= time.CreateTimer(_ => subscription.Channel.Writer.TryWrite(new SessionEvent("", Tick)), null,
                    due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
        }

        // At the interval's end everything held goes; on a refocus, only what is no longer quiet.
        async Task ReleaseAsync(IProtocolChannel channel, Action<string> log, bool all)
        {
            if (all)
            {
                lock (timerGate)
                {
                    timer?.Dispose();
                    timer = null;
                }
            }
            var going = held.Where(h => all || !Quiet(h.Key)).OrderBy(h => h.Value.Floor).Select(h => h.Key).ToList();
            foreach (var id in going)
            {
                var ev = held[id].Event;
                held.Remove(id);
                Volatile.Write(ref heldCount, held.Count);
                // The last to go leaves nothing read unsent, so it can say so.
                var revision = ev.Revision is { } r ? held.Count == 0 ? Math.Max(r, read) : Cap(r) : null;
                await SendAsync(channel, ev with { Revision = revision }, log);
            }
            if (all && going.Count > 0) { quietUntil = time.GetUtcNow() + quiet; }
        }

        async Task SendAsync(IProtocolChannel channel, SessionEvent ev, Action<string> log)
        {
            ev = Strip(ev);
            var (name, data, id, json) = Shape(ev);
            if (name is null) { return; }
            try
            {
                var seq = await channel.SendEventAsync(name, data, stop.Token);
                if (id is not null && json is not null) { sent[id] = (seq, json); }
                if (ev.Data is Session session) { shown[session.Id] = session; }
                else if (ev.Data is SessionRemoved removed) { shown.Remove(removed.Id); }
            }
            catch (MessageTooLargeException e)
            {
                // Every session has been through SessionBudget.Fit, so this is a bug.
                // The size is checked before encrypting, so the channel is intact and
                // the session's next change can still get through.
                log($"skipped a {name} too large to send ({e.Size} bytes)");
            }
        }
        // The event as this client asked for it: to one that asked for patches, a live upsert is a
        // session.patch on what it last sent (null name: nothing it reads changed), and a removal
        // carries the revision. Json: the session as the client will hold it once sent.
        (string? Name, object Data, string? Id, JsonObject? Json) Shape(SessionEvent ev)
        {
            if (!patch) { return (ev.Name, ev.Data, null, null); }
            switch (ev.Data)
            {
                case Session session:
                    var json = SessionPatches.Json(session);
                    var known = handles.ContainsKey(session.Id);
                    var handle = useHandles ? Handle(session.Id) : (int?)null;
                    if (!live) { return (ev.Name, ev.Data, session.Id, json); }
                    var next = (!useHandles || known) && sent.TryGetValue(session.Id, out var last)
                        ? SessionPatches.Next(last.Json, last.Seq, json, ev.Revision, handle)
                        : SessionPatches.Next(null, 0, json, ev.Revision, known ? handle : null);
                    if (next is not null && useHandles && !known) { next = next with { Handle = handle }; }
                    return next is null ? (null, ev.Data, null, null) : (Events.SessionPatch, next, session.Id, json);
                case SessionRemoved removed:
                    sent.Remove(removed.Id);
                    return (ev.Name, removed with { Revision = ev.Revision }, null, null);
                case SessionsSynced synced:
                    live = true;
                    if (useHandles)
                    {
                        foreach (var id in synced.Live ?? []) { Handle(id); }
                        var mapped = synced with { Handles = new Dictionary<string, int>(handles) };
                        if (ProtocolJson.ByteCount(mapped) > ProtocolJson.MaxMessageBytes - 1024)
                        { handles.Clear(); mapped = synced with { Handles = new Dictionary<string, int>() }; }
                        return (ev.Name, mapped, null, null);
                    }
                    return (ev.Name, synced, null, null);
                default:
                    return (ev.Name, ev.Data, null, null);
            }
        }

        public async Task StopAsync()
        {
            stop.Cancel();
            // Replaced before its snapshot started (the response never left): nothing runs.
            if (Interlocked.Exchange(ref started, 1) == 0)
            {
                subscription.Dispose();
                done.TrySetResult();
            }
            await done.Task;
        }
    }
}
