using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Launch;

// S3 row 3: a slot proof's answer. Refusal null lets the launch go on; StillFresh, when given, is asked once more immediately before
// the process starts, under the launcher's lock, so it should be short (a kill-gate read and the clock): null while the evidence
// holds, else the fixed refusal code (say `kill-switch`, or `unavailable` once its window has passed), and nothing starts.
public sealed record SlotProof(string? Refusal, Func<string?>? StillFresh = null);

// launch.options and session.launch for a host: what hello offers, the options, and one launch.
public interface ISessionLauncher
{
    // The folder-trust questions launched agents wait on now; the host tells the owner of one that waits long (PushNotifier).
    IReadOnlyList<TrustQuestion> TrustQuestions() => [];
    // Whether hello offers sessions.launch now; asked per hello, like answers.
    bool Available { get; }

    Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default);
    // #7697 H2: launch.options asked with ifVersion: null when what it would answer now is exactly what it answered at that version
    // in this run, else the whole answer. A launcher that keeps no versions always answers in whole.
    async Task<LaunchOptions?> OptionsSinceAsync(int version, CancellationToken cancellationToken = default) => await OptionsAsync(cancellationToken);

    Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default);
    // dispatch is asked again just before the process starts; a launcher with no start queue can only ask it now.
    Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, Func<string?> dispatch, CancellationToken cancellationToken = default) =>
        dispatch() is { } denied ? Task.FromResult(new LaunchResult(LaunchOutcome.Refused, denied)) : LaunchAsync(request, peer, cancellationToken);
    // S3 row 3 (native-launcher-remote-slot.md): a proof the launch with this request id must pass once at its start slot, after
    // every awaited preparation and just before the process starts (a remote source's signed revalidation). False: this launcher
    // cannot run one, and the caller refuses rather than launching without it.
    bool RequireSlotProof(Guid request, Func<CancellationToken, Task<SlotProof>> proof) => false;
    void ForgetSlotProof(Guid request) { }

    Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new LaunchResult(LaunchOutcome.Refused, "This launcher cannot write durable launch evidence."));
    Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
        Func<string?> dispatch, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LaunchResult(LaunchOutcome.Refused, "This launcher cannot fence grant dispatch."));
    // #6382: an ungranted agent launch (agents.restrictions off), fenced like a grant's and recorded as a fleet worker, so the
    // local by-record end covers it. No fleet-route reservation or fleet credential: only the record's marker differs.
    Task<LaunchResult> LaunchWorkerAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
        Func<string?> dispatch, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LaunchResult(LaunchOutcome.Refused, "This launcher cannot record an ungranted fleet worker."));

    Task<LaunchResult>? ReplayAsync(LaunchRequest request, string principal) => null;
    Task<LaunchResult> LaunchFleetAsync(LaunchRequest request, string principal, Func<Guid, Action<string>?> prepare,
        CancellationToken cancellationToken = default) => Task.FromResult(new LaunchResult(LaunchOutcome.Refused, "fleet launch is unavailable"));
    bool IsFleetWorker(string session, SessionProcess? process) => false;
    // #5650: that request's own fleet launch started this exact process (never a resume of it).
    bool LaunchedBy(Guid request, string session, SessionProcess? process) => false;
    // This request's own launch record bound exactly this session and process.
    bool BoundTo(Guid request, string session, SessionProcess? process) => false;
    bool IsAgentLaunched(string session, SessionProcess? process) => IsFleetWorker(session, process);
    bool HoldRecoveryTree(string session, SessionProcess? process, bool pending) => false;
    bool RecoveryHeld(string session, SessionProcess? process) => false;
    bool WasFleetLaunched(string session) => false;
    // #10751: the processes launches here bound this session to, running or not; none when none did, null when that cannot be read.
    IReadOnlyList<SessionProcess>? RecordedProcesses(string session) => [];
    // The same, with act run while no launch or resume of the session can be prepared or bound.
    bool WhileRecorded(string session, Func<IReadOnlyList<SessionProcess>?, bool> act) => act(RecordedProcesses(session));
    bool HasFleetLaunchProvenance(string session) => WasFleetLaunched(session);
    string? LaunchRole(string session) => null;
    // The role the records of this one incarnation carry; a launcher without per-incarnation records answers LaunchRole.
    string? LaunchRoleOf(string session, SessionProcess process) => LaunchRole(session);
    string? SessionRoleOf(string session, SessionProcess? process) => null;
    LaunchConfig? FleetConfig => null;
    IReadOnlyList<LaunchStatus> LaunchStatuses() => [];
    void PublishAlias(string principal, string request, LaunchRequest source, LaunchResult result) { }
    Task<LaunchResult>? ReplayAuditedAsync(LaunchRequest request, string peer) => null;
    // #8257 review: an audited headless resume retried after a host restart (its intent written, its outcome not remembered) whose request
    // already has a launch row: reconciled with that launch (its keeper's session, or the suspended row replayed), never a second intent.
    // Null when the request has no such row. worker and dispatch are the original audited call's (an ungranted worker, its live checks).
    Task<LaunchResult>? ReconcileHeadlessAsync(LaunchRequest request, string peer, bool worker = false, Func<string?>? dispatch = null) => null;

    Task<LaunchResult> LaunchVerificationAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LaunchResult(LaunchOutcome.Refused, "This launcher cannot guarantee standard permissions for verification."));

    // Also raised when registration succeeds after the initial answer was unconfirmed.
    event Action<Guid, string>? RequestRegistered { add { } remove { } }
    // Display metadata only: a proven session/process, not necessarily a ready console. May repeat.
    event Action<Guid, string>? RequestObserved { add { } remove { } }
    // Only a proven failure, including after an initial unconfirmed answer.
    event Action<Guid>? RequestFailed { add { } remove { } }
    // The starter failed before publishing any process identity; unlike RequestFailed, nothing ran.
    event Action<Guid>? RequestNotStarted { add { } remove { } }
    // Following ended; the session, if observed, may still be live without a ready window.
    event Action<Guid, string?>? RequestFollowingEnded { add { } remove { } }
    // #7698 S2: what launch.options answers changed, with its version now. Gathered over NoticeDelay, and raised outside any lock.
    event Action<int>? OptionsChanged { add { } remove { } }
    // #7698 S2b: how many channels watch now; config.json is watched only while that is above zero.
    void Watched(int count) { }
    // Whether this launcher tells every change to launch.options, so hello may announce LaunchProtocol.Notice.
    bool Notices => false;

    // The agents launches started that still run, registered or not: whatever runs inside one
    // is an agent's, and may not manage the host (§6.3 invariant 13).
    IReadOnlyList<Started> LaunchedProcesses() => [];

    bool LaunchedSession(string session, SessionProcess? process) => false;
    // S59: this host's launch records of the session follow its live process when that launch's keeper proves it (LaunchProvenance.Follow);
    // the processes they named before, none when nothing moved.
    IReadOnlyList<SessionProcess> Follow(string session, SessionProcess process) => [];
    // S59: a person's Make Chief press records a live session's incarnation no launch record here names (LaunchProvenance.RecordSeated).
    bool RecordSeated(string session, SessionProcess process) => false;
    // S59: whether no record of the session says one-shot or a non-lead role, and its folder is in a workspace approved here.
    bool PersonSeatable(string session, string? folder) => false;
    // S59: a session's launch records followed it from one process to another (Follow).
    event Action<string, SessionProcess, SessionProcess>? SessionRebound { add { } remove { } }
    // S59: the process a launch record of the session was followed to from this earlier one (LaunchProvenance.SuccessorOf).
    SessionProcess? SuccessorOf(string session, SessionProcess was) => null;
    // Available while RequestObserved or RequestRegistered handlers run, including late registration.
    bool RegisteredLaunch(Guid request, string session, SessionProcess? process) => false;
    bool FirstRegisteredLaunch(Guid request, string session, SessionProcess? process) => false;

    // launch.trust.answer, for a person whose signed command the caller has checked: answers a
    // folder-trust question a launched agent is waiting on (trust, or quit).
    Task<TrustAnswerResult> AnswerTrustAsync(Guid request, string question, bool trust, string device, string by, CancellationToken cancellationToken = default) =>
        Task.FromResult(new TrustAnswerResult(TrustAnswerOutcome.Refused, "this machine does not answer folder-trust questions from other devices; answer at the machine"));

    // Whether it takes launch.trust.answer at all (hello's launch.trust).
    bool AnswersTrust => false;

    // The devices approved at the machine to answer from (LaunchService.TrustDevices).
    IReadOnlyCollection<string> TrustDevices => [];

    // launch.remoteFolderTrust as it is now (LaunchService.RemoteFolderTrust).
    bool RemoteFolderTrust => false;

    // Whether this launch request's outcome is remembered now, pending or settled: a resend of it starts nothing.
    bool RemembersLaunch(Guid request) => false;
}

public sealed class LaunchServiceOptions
{
    public string MachineName { get; init; } = "this machine";
    public required string CopilotHome { get; init; }
    public required string ClaudeHome { get; init; }
    public bool? ClaudeConfigDirExplicit { get; init; }
    public required string CodexHome { get; init; }
    // Whether this profile's hook setup record for an agent id is absent, so the agent was never set up
    // here. Null: not known, and nothing is refused. Only Codex is asked (see CodexHooksMissing).
    public Func<string, bool>? HooksNotSetUp { get; init; }
    public LaunchConfig Config { get; init; } = LaunchConfig.Default;
    // launch.workspaces as the profile says now, so an approval or a removal applies to the next launch without a restart.
    // Null: Config's own list, as the host started with it.
    public Func<IReadOnlyList<WorkspaceConfig>>? CurrentWorkspaces { get; init; }
    // The coordinator roles the person listed in agents.resume.roles, read when a launch names one. Null or empty: not checked (the role is
    // recorded and has no authority until a person lists it). Listed: a person's launch naming another role is a typo, refused with the list.
    public Func<IReadOnlyList<string>>? CoordinatorRoles { get; init; }
    // Whether the person excluded agents from a workspace label (agents.inbound.exclude.workspaces); read when an agent resumes a session,
    // whose folder names no workspace in the request. Unset: none is excluded. A setting that cannot be read should answer true.
    public Func<string, bool>? AgentExcludedWorkspace { get; init; }
    // Whether the person excluded agents from a session id (agents.inbound.exclude.sessions); read when an agent's unfinished headless resume
    // is recovered after a restart. Unset: none is excluded. A setting that cannot be read should answer true.
    public Func<string, bool>? AgentExcludedSession { get; init; }
    // Whether the machine's agent launch switch is on (agents.enabled and agents.launch.enabled). Null or false: off, so a launch cannot give a session the
    // agent launch scope (the May start agents tick, #2777) and launch.options does not offer the tick.
    public Func<bool>? AgentLaunchOn { get; init; }
    // Whether agents.enabled is on, read fresh. False: a headless launch mints no agent credential (Eng's #7509 (4)). Null: not checked.
    public Func<bool>? AgentsOn { get; init; }
    // The headless path (L3); without it, or until it is Composed, a headless request is refused, never started as a console.
    public IHeadlessLauncher? Headless { get; init; }
    // The person's agents.headless.copilot, read fresh: launch.options offers the Headless tick only while it is on and Headless is Composed.
    public Func<bool>? HeadlessOn { get; init; }
    // L1b: the person's agents.headless.forms, read fresh: launch.options says headlessForms false beside an offered Headless tick while it is off.
    public Func<bool>? HeadlessFormsOn { get; init; }
    // L5 (inbox-contract §6): whether a session's input is its inbox. Such a session is never resumed into a console: that process would be
    // typed into (folder trust, sizing) and would run beside its keeper. Null: no session is inbox-owned.
    public IInputOwnership? InputOwnership { get; init; }
    public bool PlatformSupported { get; init; } = OperatingSystem.IsWindows();

    // How long a launch request waits for the session to register before it answers
    // unconfirmed. Copilot registers in seconds; a first launch that has to sign in can take
    // minutes, and is followed on after the answer.
    public TimeSpan RegistrationWait { get; init; } = TimeSpan.FromSeconds(60);

    // How long a launch is followed in all, after which the host stops looking: the backstop
    // agent-ha-bridge's Update-DaemonPendingLaunch keeps.
    public TimeSpan FollowFor { get; init; } = TimeSpan.FromMinutes(10);

    // How long one is followed while its folder-trust question waits, when a person may answer
    // it from their devices (launch.remoteFolderTrust): they may not see it at once.
    public TimeSpan TrustFollowFor { get; init; } = TimeSpan.FromMinutes(30);

    // After a folder-trust answer is typed, how long the session is given to be seen started
    // (trust) or the agent to close (quit) before the answer reads unconfirmed. A first Codex
    // turn writes its session only once the model answers.
    public TimeSpan TrustConfirmWait { get; init; } = TimeSpan.FromSeconds(60);

    // How long a trust question keeps other launches busy: agent-ha-bridge's two minutes.
    public TimeSpan TrustBusyFor { get; init; } = TimeSpan.FromSeconds(120);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    // How long the window is given to draw before it is read, and how often it is read after.
    public TimeSpan ScreenAfter { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ScreenEvery { get; init; } = TimeSpan.FromSeconds(1);

    // How long a session that registers before its window is ready (Copilot) is given to show
    // it ready, or ask a startup question, before its launch answers unconfirmed.
    public TimeSpan ReadyWait { get; init; } = TimeSpan.FromSeconds(20);

    // A Copilot window first seen ready only after ReadyWait was still drawing its start: a reply typed the moment it showed
    // ready was cut partway by the next redraw and left in the box, which then held every later message (session c77c98a8,
    // Dec 12). Replies to such a launch wait this long after it is seen ready; the lane waits and retries, nothing typed.
    public TimeSpan LateReadySettle { get; init; } = TimeSpan.FromSeconds(10);

    // How long a started process that exited is given for its session to show, for a launcher
    // that hands the session on to another process and exits.
    public TimeSpan ExitGrace { get; init; } = TimeSpan.FromSeconds(3);

    // After a launch settles. A client resends a transfer launch for up to 20 minutes from its
    // first send (pwa/js/launch-service.js), and settling comes after that send, so 25 minutes
    // means a resend always finds the outcome rather than starting the launch again, which for a
    // transfer would be refused (its command is spent) and read as not launched.
    public TimeSpan RememberFor { get; init; } = TimeSpan.FromMinutes(25);

    public TimeProvider Time { get; init; } = TimeProvider.System;

    // Where each finished launch or resume leaves one content-free entry (#737); null records nothing.
    public IDiagnosticsJournal? Journal { get; init; }

    // The whole of one launch.options call, measured from its start. Each resumable session's folder
    // is checked one at a time and a git check can take 30 s, so without it the call outlasted a
    // client's 90 s deadline and the Launch form never loaded. Sessions not checked by then are left out.
    public TimeSpan OptionsBudget { get; init; } = TimeSpan.FromSeconds(60);
    // #7698 S2: how long changes are gathered into one launch.options.changed notice. Above zero.
    public TimeSpan NoticeDelay { get; init; } = TimeSpan.FromSeconds(2);
    // #7698 S2b: the folder holding the person's config.json; while a channel watches, a write to it is rechecked after ConfigSettle,
    // as is a resumable store's change or discovery's hold (#7697).
    public string? ConfigFolder { get; init; }
    public TimeSpan ConfigSettle { get; init; } = TimeSpan.FromSeconds(1);

    // Test-only: runs before each folder is checked, where a test holds the pass as a stuck git would.
    internal Action<string?, CancellationToken>? BeforeFolderCheck { get; init; }

    // Test-only: where git is and when it last changed, in place of the one found on PATH (#7698 S3).
    internal Func<string?>? GitStamp { get; init; }

    // Test-only: runs when a pass ends, however it ends.
    internal Action? PassEnded { get; init; }

    // Test-only: runs once a budgeted headless admission has its check, true where it waits on one already running (#9596 review).
    internal Action<bool>? AdmissionChosen { get; init; }

    // Test-only: observes the follower and its decision before LaunchAsync's continuation.
    internal Action<Task, Task<LaunchResult>>? FollowingStarted { get; init; }

    // Folders no session is launched in (Folders.IsSystemDirectory). Temp is one, which is
    // where tests keep their workspaces, so they replace it.
    public Func<string, bool> IsSystemDirectory { get; init; } = Folders.IsSystemDirectory;

    // The clock a worktree's name is stamped from: local time, as agent-ha-bridge names them.
    public Func<DateTime> LocalNow { get; init; } = () => DateTime.Now;

    // Which folders live sessions work in, asked before a finished worktree is removed. Null
    // is "cannot tell", which removes none.
    public IWorktreeUsage? WorktreeUsage { get; init; }
    // The fleet route's limits in force now (null: not readable, so a fleet launch is refused); read fresh for each launch (#2770).
    public Func<FleetLimits?>? FleetAdmission { get; init; }
    // Whether messageDelivery.mailbox covers a new Copilot launch now, fleet-launched or not (#5942; owner GO Dec 12: every host
    // launch), so its prompt opens with FleetInboxPrompt and proves its reader before the first message comes. Read fresh for each
    // launch; the argument is whether it is a fleet launch. Null: never.
    public Func<bool, bool>? InboxReadAtLaunch { get; init; }
    // The profile this host serves; FleetInboxPrompt names it, since inbox read otherwise reaches the "default" profile's host (#5942).
    public string HostProfile { get; init; } = "default";
    // Where named tokens' values are read at launch (launch.tokens; Windows' Credential Manager in the product, a fake in tests).
    // Null: no store, so a token source refuses with a plain reason (off Windows, Eng ruling Q4).
    public AgentBridge.Host.Core.Usage.ICredentialStore? TokenStore { get; init; }
    public Func<WorkspaceConfig, WorktreeResult, string, string?>? AgentWorktreeCheck { get; init; }
    public Func<Guid, string, string, bool>? AgentWorktreeRefusalAudit { get; init; }
    // The most launches left waiting at a question that are listed at once (#4742); a test lowers it.
    internal int MostLeftListed { get; init; } = 16;

    // Brings sessions from the account's other machines (session.launch's transfer). Null: none.
    public ISessionFetcher? Transfers { get; init; }

    // A private folder of this host's where a fetched bundle is unpacked before it is installed.
    public string? TransferStaging { get; init; }

    // The profile's launch-provenance.json, independent of credential storage.
    public string? ProvenanceFile { get; init; }
    public string? StatusFolder { get; init; }
    public Action<string, string, DateTimeOffset>? RecordOwner { get; init; }
}

// Launches and resumes agent sessions as agent-ha-bridge's Launch button does
// (hooks/daemon-launch.ps1, Use-DaemonLaunchRequest, Resolve-DaemonRequestedLaunch,
// Start-DaemonLaunch, Update-DaemonPendingLaunch; hooks/session-launch.ps1,
// Start-BridgeCopilotSession), for a request that carries every setting and the whole prompt:
//   * Only approved folders: a new session starts in a workspace a person listed in this
//     host's config at the machine, and a resumed one only if its own folder is in one (or in a
//     worktree this host made for one). A workspace marked isolate starts each new session in
//     a git worktree of its own, and fails closed (Worktrees).
//   * Every setting is checked against what launch.options offers before anything starts; a
//     value nobody offered is refused, never passed on.
//   * The agent starts in a visible console of its own on the person's desktop, unelevated
//     (IAgentStarter), and the launch is bound to the session by the id it was given (Codex,
//     which picks its own, by the first new Codex session after the start). The answer waits
//     for that session to register: started, with its id.
//   * A question the agent asks before it registers (whether to trust the folder) is never
//     answered from here: only a person at the machine answers it. While one waits, other
//     launches are busy, so a second press is never taken for an answer. Copilot registers
//     before it asks, so its launch is started only once its window shows it ready.
//   * Never while agent-ha-bridge is active for this user (G5), and never twice for one request
//     (OutcomeMemory). One start at a time, so worktrees and Codex's binding cannot race.
public sealed partial class LaunchService : ISessionLauncher, ISessionResumer
{
    public event Action<Guid, string>? RequestRegistered;
    public event Action<Guid, string>? RequestObserved;
    public event Action<Guid>? RequestFailed;
    public event Action<Guid>? RequestNotStarted;
    public event Action<Guid, string?>? RequestFollowingEnded;
    // Signal-only handlers: durable provenance commits notify under its gate.
    public event Action? RegistryMetadataCommitted;

    readonly ISessionSource source;
    readonly IAgentHaBridgeProbe probe;
    readonly IConsoleInjector injector;
    readonly IAgentStarter starter;
    readonly IAgentLocator locator;
    readonly AgencyCatalog agency;
    readonly ResumableStore resumable;
    internal ResumableStore Resumable => resumable;
    readonly LaunchProvenance provenance;
    internal LaunchProvenance Provenance => provenance;
    readonly LaunchStatusLedger statusLedger;
    readonly LaunchServiceOptions options;
    readonly Action<string> log;
    readonly AttachmentStore? attachments;
    readonly OutcomeMemory<LaunchResult> requests;
    readonly OutcomeMemory<TrustAnswerResult> trustAnswers;
    readonly SemaphoreSlim starting = new(1, 1);
    // Agent launches' start turns (TakeTurnAsync), bounded by launch.queue.
    readonly LaunchStartQueue queue;
    readonly SemaphoreSlim processCreation = new(1, 1);
    readonly Lock pendingGate = new();
    PendingCopilotLaunch? creatingConsole;
    // Sessions whose launch here was never seen ready, with whether the agent it started still runs
    // (HeldForReply). Under pendingGate; dropped once that agent has gone, or its own transcript
    // shows activity after its process started (Copilot), or,
    // for an agent that registers only once ready, its registration.
    readonly Dictionary<string, Unready> neverReady = new(StringComparer.OrdinalIgnoreCase);
    // Sessions whose launch was seen ready late, and when: replies wait out options.LateReadySettle (HeldForReply).
    readonly Dictionary<string, (DateTimeOffset At, string Label)> settling = new(StringComparer.OrdinalIgnoreCase);

    // Alive: the launcher's process, or, once that handed the session on and exited, the session's own
    // (AgentHeld). Transcript: only this session's Copilot events.jsonl.
    sealed record Unready(Func<bool> Alive, string Label, bool RegistersBeforeReady, CopilotInput? Transcript, DateTimeOffset StartedAt, bool Settle = false);

    // A window never seen ready and never seen asking: its first transcript turn says the agent started, not that its screen has
    // finished drawing, so the first reply waits LateReadySettle (c1ed40b3, Dec 12). A person past a question has used the window.
    bool SettlesOnActivity(Pending p) =>
        p.ReadyMissed && p.Question == StartupQuestion.None && p.Launcher.RegistersBeforeReady && options.LateReadySettle > TimeSpan.Zero;
    readonly ILaunchCredentials? credentials;
    readonly ILaunchAccount? launchAccount;
    readonly List<Pending> pending = [];
    readonly Dictionary<Guid, Pending> registering = [];
    // A headless launch's session while its RequestRegistered handlers run: the process it registered with (RegisteredLaunch).
    readonly Dictionary<Guid, SessionProcess> headlessRegistering = [];
    // Launches no longer followed whose process still runs with no session, at a question only a person at the
    // machine answers (#4742), each as it is listed from then on. Under pendingGate.
    readonly List<(Pending Launch, TrustQuestion Listed)> leftAsking = [];
    // Every session id a launch has started an agent on (given, resumed, or the Codex session
    // bound to it), with its process: while that process runs, the session is not resumed
    // again, even after its launch has stopped being followed, and a Codex session bound to
    // one launch is never bound to another.
    readonly Dictionary<string, Started> launchedOn = new(StringComparer.OrdinalIgnoreCase);

    // Test-only compatibility overload; production must pass the shared gate explicitly.
    internal LaunchService(ISessionSource source, IAgentHaBridgeProbe probe, IConsoleInjector injector, IAgentStarter starter, IAgentLocator locator,
        AgencyCatalog agency, LaunchServiceOptions options, Action<string>? log = null, AttachmentStore?         attachments = null, DeliveryGate? gate = null, ILaunchCredentials? credentials = null, ILaunchAccount? account = null)
                : this(gate ?? new DeliveryGate(), source, probe, injector, starter, locator, agency, options, log, attachments, credentials, account ?? new AcceptingAccount()) { }

    // Existing launch tests are about other things; they take a fake token. The checks themselves
    // are tested with their own fakes, and the public constructor has no such default.
    sealed class AcceptingAccount : ILaunchAccount
    {
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken) => Task.FromResult(LaunchAccount.Allowed("fake-test-token"));
    }

    public LaunchService(DeliveryGate gate, ISessionSource source, IAgentHaBridgeProbe probe, IConsoleInjector injector, IAgentStarter starter, IAgentLocator locator,
        AgencyCatalog agency, LaunchServiceOptions options, Action<string>? log = null,         AttachmentStore? attachments = null, ILaunchCredentials? credentials = null, ILaunchAccount? account = null)
    {
        this.credentials = credentials;
                launchAccount = account;
        this.source = source;
        this.probe = probe;
        this.injector = new GateTrackedInjector(injector, gate);
        this.starter = starter;
        this.locator = locator;
        this.agency = agency;
        this.options = options;
        this.log = log ?? (_ => { });
        provenance = new LaunchProvenance(options.ProvenanceFile, this.log, () => RegistryMetadataCommitted?.Invoke(), options.Time,
            ended: (session, process) => process.StartedAt is { } at && source.ProcessOf(session) != process && !starter.Running(new Started(process.Id, at)));
        statusLedger = new LaunchStatusLedger(options.StatusFolder, this.log);
        this.attachments = attachments;
        resumable = new ResumableStore(options.CopilotHome, options.ClaudeHome, options.CodexHome);
        var deliveryGate = gate ?? throw new ArgumentNullException(nameof(gate));
        requests = new OutcomeMemory<LaunchResult>(options.Time, options.RememberFor, deliveryGate,
            () => new LaunchResult(LaunchOutcome.Busy, "the host is preparing a departure"));
        trustAnswers = new OutcomeMemory<TrustAnswerResult>(options.Time, options.RememberFor, deliveryGate,
            () => new TrustAnswerResult(TrustAnswerOutcome.Refused, "the host is preparing a departure"));
        remoteFolderTrust = options.Config.RemoteFolderTrust;
        trustDevices = new HashSet<string>(options.Config.RemoteFolderTrustDevices, StringComparer.Ordinal);
        queue = new(options.Time, options.Config.QueueMax, options.Config.QueueWait);
        if (source is not null)
        {
            // Changed is raised async, so a session live before this service can arrive late as an Upserted: seed the
            // models from a snapshot so it is not seen as moved. Under the gate, no change is handled before the seed,
            // and one at or before the revision the snapshot was taken at is already in it (#10179). The two are read
            // together, so discovery cannot commit a change between them.
            lock (versionGate)
            {
                source.Changed += (_, change) => { if (Moved(change)) { OptionsStale(); } };
                source.HeldChanged += () => ResumableMoved(null);
                var (revision, sessions) = source.RevisedSnapshot();
                seeded = revision;
                foreach (var live in sessions) { models[live.Id] = live.Model; }
            }
        }
        resumable.Touched = ResumableMoved;
    }

    LaunchConfig Config => options.CurrentWorkspaces is { } current ? options.Config with { Workspaces = current() } : options.Config;

    // ResumableRetention, when launch.resumableKeep turns it on; a dry run, counting only, until launch.resumableArchive. Null,
    // deciding nothing, while discovery is held (a session missing from it may still be live) or suspended sessions cannot be read.
    // Protected: every live session, every one a launch here started or is starting (resumes still waiting their turn included),
    // and every headless one suspended for a keeper to resume or inbox-owned, in any profile. Launches and discovery are checked again as each
    // folder is decided and, under pendingGate, as it moves: a pass is minutes long, and either may change meanwhile.
    public RetentionResult? RetainResumable()
    {
        if (Config.ResumableKeep == 0 || source.Held is not null) { return null; }
        var live = new HashSet<string>(source.Snapshot().Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
        IReadOnlySet<string> suspended = new HashSet<string>();
        if (options.Headless is { } headless)
        {
            if (headless.SuspendedSessions() is not { } read)
            {
                log("resumable retention: suspended sessions could not be read; nothing archived");
                return null;
            }
            suspended = read;
        }
        var dryRun = !Config.ResumableArchive;
        try
        {
            var folders = new GuardedFolders(new CopilotResumableFolders(options.CopilotHome), this);
            var result = new ResumableRetention(folders, options.Time, log)
                .Prune(new RetentionLimits(Config.ResumableKeep, TimeSpan.FromDays(Config.ResumableMinAgeDays), dryRun),
                    id => live.Contains(id) || suspended.Contains(id) || RetentionProtects(id));
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"resumable retention: could not list sessions ({e.GetType().Name})");
            return null;
        }
    }

    // Resumes between their request and their launch's end, counted per session and held by file for other host processes
    // (ResumableHold): ResumableRetention leaves them alone. A keeper holds its session the same way for as long as it runs it.
    readonly Dictionary<string, int> resuming = new(StringComparer.OrdinalIgnoreCase);

    // How long a resume waits out a move before it is refused (tests shorten it).
    internal TimeSpan ResumeHoldWait { get; set; } = TimeSpan.FromSeconds(5);

    // Fails closed (#8678 review): a hold that cannot be taken refuses the resume, with why, rather than starting it unheld.
    internal async Task<(IDisposable? Hold, string? Refused)> ResumingHoldAsync(string? id, CancellationToken ct = default)
    {
        if (id is null) { return (null, null); }
        lock (pendingGate) { resuming[id] = resuming.GetValueOrDefault(id) + 1; }
        IDisposable? shared = null;
        var release = new Release(() => { shared?.Dispose(); lock (pendingGate) { if (--resuming[id] == 0) { resuming.Remove(id); } } });
        try { shared = await ResumableHold.ShareAsync(options.CopilotHome, id, ct, ResumeHoldWait); }
        catch { release.Dispose(); throw; }
        if (shared is null)
        {
            release.Dispose();
            return (null, HoldRefused(id));
        }
        return (release, null);
    }

    internal static string HoldRefused(string id) =>
        $"session '{id}' could not be held against resumable retention (it may be being archived); nothing was started";

    sealed class Release(Action release) : IDisposable { public void Dispose() => release(); }

    // Discovery is read outside pendingGate: SessionSource takes its own lock for it. Get finds a session resumed since the pass's snapshot.
    bool RetentionProtects(string id) => source.Held is not null || source.Get(id) is not null || LaunchHolds(id);

    internal bool LaunchHolds(string id)
    {
        lock (pendingGate)
        {
            return launchedOn.ContainsKey(id) || resuming.ContainsKey(id)
                || string.Equals(creatingConsole?.SessionId, id, StringComparison.OrdinalIgnoreCase)
                || pending.Any(p => string.Equals(p.SessionId, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    // Moves a folder only while no launch here holds it and no host process holds its file, under the lock a launch takes to claim one; the
    // resume list is forgotten before that lock is let go, so no launch is offered the moved session.
    sealed class GuardedFolders(IResumableFolders inner, LaunchService service) : IResumableFolders
    {
        public IReadOnlyList<ResumableFolder> List() => inner.List();
        public bool Restore(string id) => inner.Restore(id);
        public bool CanArchive(ResumableFolder seen) => inner.CanArchive(seen);
        public bool Archive(ResumableFolder seen)
        {
            if (service.source.Held is not null || service.source.Get(seen.Id) is not null) { return false; }
            lock (service.pendingGate)
            {
                if (service.LaunchHolds(seen.Id)) { return false; }
                // #8678 review: held until the resume list is forgotten, so no one is offered the moved session under a hold.
                using (var alone = ResumableHold.Alone(service.options.CopilotHome, seen.Id))
                {
                    if (alone is null || !inner.Archive(seen)) { return false; }
                    service.resumable.Forget();
                }
                return true;
            }
        }
    }

    public async Task RetainResumableAsync(TimeSpan first, TimeSpan every, CancellationToken ct)
    {
        try
        {
            await Task.Delay(first, options.Time, ct);
            using var timer = new PeriodicTimer(every, options.Time);
            do
            {
                try { await Task.Run(RetainResumable, ct); }
                // One failed pass must not end the watch.
                catch (Exception e) when (e is not OperationCanceledException) { log($"resumable retention failed: {e.GetType().Name}"); }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    public IReadOnlyList<LaunchStatus> LaunchStatuses() => statusLedger.Read();
    public void PublishAlias(string principal, string request, LaunchRequest source, LaunchResult result)
    {
        if (Guid.TryParseExact(request, "D", out var id))
        { statusLedger.Publish(new(id.ToString("D"), result.Outcome.ToString().ToLowerInvariant(), Registered(result), result.Launched?.Permissions, false, options.Time.GetUtcNow()) { Principal = principal, SourceRequest = source.Request, Profile = result.Launched?.Profile, McpProfiles = result.Launched?.McpProfiles }); }
    }
    void PublishStatus(string principal, Guid request, string outcome, LaunchResult? result = null) =>
        statusLedger.Publish(new(request.ToString("D"), outcome, result is null ? null : Registered(result), result?.Launched?.Permissions, false, options.Time.GetUtcNow()) { Principal = principal, Profile = result?.Launched?.Profile, McpProfiles = result?.Launched?.McpProfiles });
    // Copilot review (#8484): a still-headless refusal names a session to open, not one the launch registered; launch.status must not say it did.
    static string? Registered(LaunchResult result) => result is { Outcome: LaunchOutcome.Refused, Code: IInputOwnership.ConsoleRetired } ? null : result.Session;

    public IReadOnlyList<Started> LaunchedProcesses()
    {
        lock (pendingGate) { return [.. launchedOn.Values.Concat(pending.Select(p => p.Started)).Distinct().Where(starter.Running)]; }
    }

    public bool LaunchedSession(string session, SessionProcess? process) => provenance.Contains(session, process);

    public event Action<string, SessionProcess, SessionProcess>? SessionRebound;

    public IReadOnlyList<SessionProcess> Follow(string session, SessionProcess process)
    {
        if (options.Headless is not { } headless) { return []; }
        var moved = provenance.Follow(session, process, key => headless.Owns(key, process));
        foreach (var was in moved.Distinct())
        {
            log($"launch: session {Short(session)}'s launch record follows it from pid {was.Id} to pid {process.Id}");
            try { SessionRebound?.Invoke(session, was, process); }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"launch: following session {Short(session)} stopped: {e.GetType().Name}"); }
        }
        return moved;
    }

    public bool RecordSeated(string session, SessionProcess process)
    {
        Guid? keeper;
        try { keeper = options.Headless?.KeeperOf(session, process); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // r5115226177: recorded under a random key, its next resume could not follow it; the press is refused to be tried again.
            log($"launch: the keeper of session {Short(session)} could not be read ({e.GetType().Name}); its record is not made");
            return false;
        }
        return provenance.RecordSeated(session, process, keeper);
    }

    public SessionProcess? SuccessorOf(string session, SessionProcess was) => provenance.SuccessorOf(session, was);

    public bool PersonSeatable(string session, string? folder) => folder is not null && provenance.SeatableHistory(session) && Approved(folder) is not null;

    public bool RegisteredLaunch(Guid request, string session, SessionProcess? process)
    {
        Pending? launch;
        SessionProcess? headlessBound;
        lock (pendingGate) { launch = registering.GetValueOrDefault(request); headlessBound = headlessRegistering.GetValueOrDefault(request); }
        // A headless launch has no console starter: its session is the one its authenticated keeper named, bound to the process it registered with.
        if (headlessBound is not null) { return process == headlessBound && provenance.Matches(request, session, process); }
        return launch is not null && process is { Id: > 0, StartedAt: not null }
            && starter.Owns(launch.Started, process.Id) == true && provenance.Matches(request, session, process);
    }

    public bool FirstRegisteredLaunch(Guid request, string session, SessionProcess? process)
    {
        bool first;
        lock (pendingGate)
        {
            // A headless launch's first observation is the process its keeper bound before registering.
            first = headlessRegistering.TryGetValue(request, out var bound) ? process == bound
                : registering.TryGetValue(request, out var launch) && launch.RegisteredProcess == process;
        }
        return first && RegisteredLaunch(request, session, process);
    }

    // agent-ha-bridge's $script:BridgeResumeCacheLimit: how many of the newest sessions in
    // approved folders it caches, and so decides the resume labels over.
    const int KindsAmong = 200;

    public bool Available => Config.Enabled && options.PlatformSupported && probe.Recent() is null && starter.Unavailable() is null;

    // A session a launch started, with what it was started with: the host's restore record keeps it,
    // so a session restored after a reboot is resumed as it was launched (#780). Raised as the launch
    // is decided; a handler that throws costs only itself.
    public event Action<string, LaunchedWith>? SessionStarted;

    // #9135: a headless session resumed by a new keeper (after an app update, or converted), raised once that keeper's runtime registers.
    public event Action<string, LaunchedWith>? SessionResumed;

    // The launching principal of a started session, told once with it (session watch S1b, #4262): the AUTHENTICATED principal of the
    // launch call, never a request field. The owner record keeps only an agent principal.
    public event Action<string, string>? SessionOwned;

    // A launch already answered Unconfirmed (its window not seen ready in time) whose window is seen
    // ready later, while it is still followed: the restore record counts and shows it restored then
    // (#780). Raised once per launch; a handler that throws costs only itself.
    public event Action<string>? SeenReadyLate;

    public bool AnswersTrust => Available;

    // launch.remoteFolderTrust as it is now: config.json's at start, and the app's setting at once
    // when it changes it (HostControl), so it can be allowed while a question waits.
    public bool RemoteFolderTrust
    {
        get => Volatile.Read(ref remoteFolderTrust);
        set
        {
            var was = Volatile.Read(ref remoteFolderTrust);
            Volatile.Write(ref remoteFolderTrust, value);
            if (was != value) { OptionsStale(); }
        }
    }

    bool remoteFolderTrust;

    // The devices a person approved at the machine to answer folder-trust questions from
    // (launch.remoteFolderTrustDevices), by device id. The relay's kind for a device is what it
    // says it is, and any device of the account can say "pwa", so this list, not the kind, is
    // what lets one answer. Live from the app, as RemoteFolderTrust.
    public IReadOnlyCollection<string> TrustDevices
    {
        get => Volatile.Read(ref trustDevices);
        set
        {
            var now = new HashSet<string>(value, StringComparer.Ordinal);
            if (!Interlocked.Exchange(ref trustDevices, now).ToHashSet(StringComparer.Ordinal).SetEquals(now)) { OptionsStale(); }
        }
    }

    IReadOnlyCollection<string> trustDevices = new HashSet<string>(StringComparer.Ordinal);

    // #9076: whether a device is still a person's at this machine as a launch starts (its pin current while pins are on), so a pin
    // revoked between the yes and the start keeps Claude's Bypass Permissions warning. Unset, every device is.
    public Func<string, bool>? BypassPerson { get; set; }

    // ---- launch.options ----

    public async Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => (await OptionsResolvedAsync(cancellationToken)).Options;

    // #7697 H2: null only when this read moved nothing and matched, byte for byte, the answer stamped with that version. A trust
    // question is shaped per peer after this (SessionService.ForPeer), so an answer that carries one is always sent whole.
    public async Task<LaunchOptions?> OptionsSinceAsync(int version, CancellationToken cancellationToken = default)
    {
        var read = await OptionsResolvedAsync(cancellationToken);
        return read.Same && read.Options.Version == version && read.Options.Trust is null ? null : read.Options;
    }

    public async Task<LaunchOptions> NewLaunchOptionsAsync(CancellationToken cancellationToken = default) =>
        (await ResolveAsync(cancellationToken, listResumable: false)).Options;

    // OptionsAsync with what was left out kept on the result (client-visible disclosure is #95 S2 to S4).
    // #7698 S3: askers at the same version share one read, which no one asker's cancellation stops; each stops waiting on its own.
    internal async Task<Resolved> OptionsResolvedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<Resolved> read;
        lock (versionGate)
        {
            if (reading is not { IsCompleted: false } || readingAt != optionsVersion)
            {
                var before = readingAt = optionsVersion;
                reading = Task.Run(() => ReadAsync(before), CancellationToken.None);
                _ = reading.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            read = reading;
        }
        return await read.WaitAsync(cancellationToken);
    }

    Task<Resolved>? reading;
    int readingAt;
    // While a channel watches, the last whole read at the version it was stamped with, and the mark of what no event marks taken
    // before it (Eng R7b, #10045): an ask whose mark differs, or whose checked sessions' ownership moved, reads in full (S2b).
    (int Version, Scan Scan, string Mark)? held;

    async Task<Resolved> ReadAsync(int before)
    {
        using var budget = new CancellationTokenSource(options.OptionsBudget, options.Time);
        (int Version, Scan Scan, string Mark)? h;
        bool watched;
        lock (versionGate) { (watched, h) = (watching, watching && held is { } x && x.Version == before ? x : null); }
        var moves = resumable.Moves;
        var (mark, stored) = watched ? await MarkWithinAsync(budget.Token) : (null, null);
        var scan = h is { } k && k.Mark == mark && await OwnersUnmovedAsync(k.Scan, budget.Token) ? k.Scan : null;
        if (scan is not null) { scan = await ProfilesRereadAsync(scan); }
        var resolved = scan is null
            ? await ResolveAsync(CancellationToken.None, logged: true, budget.Token)
            : await FinishAsync(scan, CancellationToken.None, budget.Token);
        var (version, same) = Compared(before, resolved.Options);
        Hold(resolved, version, resumable.Moves == moves && resolved.Scan?.Stored == stored ? mark : null);
        return resolved with { Options = resolved.Options with { Version = version }, Same = same };
    }

    // Only a whole read, only while watched, and only at the version now current: a read the version moved under is not kept, nor
    // one the resumable store moved under after its mark (#10068.5), which may have passed a session over that the mark listed, nor
    // one whose stores listed other candidates than its mark did (r5085309578: a store changed and changed back, A to B to A).
    void Hold(Resolved resolved, int version, string? mark)
    {
        lock (versionGate)
        {
            if (resolved.Omitted is null && resolved.Scan is { } scan && mark is not null && watching && version == optionsVersion) { held = (version, scan, mark); }
        }
    }

    // r5085251555: the mark's reads (a workspace or candidate folder on a dead share, git's stamp) can block, so the mark is taken off
    // the caller within the read's budget. One not taken in time, or asked while a stuck one still runs, is no mark: the read is
    // made in full and not held, and no second mark is started beside a stuck one.
    Task<(string Mark, string Stored)>? marking;

    async Task<(string? Mark, string? Stored)> MarkWithinAsync(CancellationToken budget)
    {
        Task<(string Mark, string Stored)> task;
        lock (versionGate)
        {
            if (marking is { IsCompleted: false }) { return (null, null); }
            task = marking = Task.Run(MarkAsync, CancellationToken.None);
        }
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try { return await task.WaitAsync(budget); }
        catch (OperationCanceledException) when (budget.IsCancellationRequested) { return (null, null); }
    }

    // What a read depends on that no event marks, cheap to take: where each agent is found, the workspaces configured, the
    // resumable candidates (each store's list is kept until its watcher sees a change) and where each one's folder resolves now,
    // and where git is and when it last changed. #10163: and what leaves a candidate out that its event may not have told yet:
    // the sessions discovery lists (its Changed comes after its list moves) and those a launch here started that still run.
    async Task<(string Mark, string Stored)> MarkAsync()
    {
        var stored = "";
        var mark = new System.Text.StringBuilder();
        var executables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var l in Launchers.All)
        {
            if (locator.Find(l, Config.Agent(l.Id)) is { } exe) { executables[l.Id] = exe; }
            mark.Append(l.Id).Append('=').Append(executables.GetValueOrDefault(l.Id)).Append('\n');
        }
        foreach (var w in Config.Workspaces)
        {
            var physical = Folders.Physical(w.Path);
            mark.Append(w.Label).Append('|').Append(w.Path).Append('|').Append(w.Isolate).Append('|').Append(physical).Append('|').Append(physical is not null && options.IsSystemDirectory(physical)).Append('\n');
        }
        // r5085251599: and each one's agent and model, which the agents' model choices are taken from, resumable list or not.
        foreach (var s in source.Snapshot().OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase)) { mark.Append("live ").Append(s.Id).Append('|').Append(s.Agent).Append('|').Append(s.Model).Append('\n'); }
        if (Config.ResumeCount > 0)
        {
            var folders = new HashSet<string>(StringComparer.Ordinal);
            var candidates = (await CandidatesAsync(executables, CancellationToken.None)).ToList();
            mark.Append(stored = Stored(candidates));
            foreach (var e in candidates) { if (e.Folder is { } folder) { folders.Add(folder); } }
            // A start folder (Folders.StartFolder) is approved only once it exists.
            foreach (var folder in folders.Order(StringComparer.Ordinal)) { mark.Append("folder ").Append(folder).Append('|').Append(Folders.Physical(folder)).Append('\n'); }
            List<string> running;
            lock (pendingGate) { running = [.. launchedOn.Where(x => starter.Running(x.Value)).Select(x => x.Key)]; }
            foreach (var id in running.Order(StringComparer.OrdinalIgnoreCase)) { mark.Append("running ").Append(id).Append('\n'); }
        }
        return (mark.Append("git ").Append((options.GitStamp ?? GitStamp)()).ToString(), stored);
    }

    // The stored candidates as a mark lists them. Round-trip times: a record's ToString drops the fraction of a second.
    static string Stored(IEnumerable<ResumeEntry> candidates)
    {
        var lines = new System.Text.StringBuilder();
        foreach (var e in candidates)
        {
            lines.Append(e.Id).Append('|').Append(e.Agent).Append('|').Append(e.Launcher).Append('|').Append(e.Summary).Append('|').Append(e.Folder).Append('|').Append(e.Updated?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        }
        return lines.ToString();
    }

    // The git a worktree check starts (by name, so off PATH) and its write time.
    static string? GitStamp()
    {
        string[] names = OperatingSystem.IsWindows() ? ["git.exe", "git.cmd", "git.bat"] : ["git"];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var path = Path.Combine(dir.Trim().Trim('"'), name);
                    if (File.Exists(path)) { return $"{path} {File.GetLastWriteTimeUtc(path).Ticks}"; }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }
        }
        return null;
    }

    // Agency's profiles are cached by its catalog, not marked: a held scan takes them again at each ask.
    async Task<Scan> ProfilesRereadAsync(Scan scan)
    {
        var agents = new List<LaunchAgent>(scan.Agents.Count);
        foreach (var a in scan.Agents)
        {
            if (Launchers.Find(a.Id) is { TakesProfile: true } && scan.Executables.TryGetValue(a.Id, out var exe))
            {
                var (profiles, profile) = await ProfilesAsync(exe, CancellationToken.None);
                agents.Add(a with { Profiles = profiles, Defaults = (a.Defaults ?? new LaunchTuning()) with { Profile = profile } });
            }
            else { agents.Add(a); }
        }
        return scan with { Agents = agents };
    }

    // The recheck runs off the caller so a read that blocks cannot hold the reply past its budget; one stuck recheck is waited on
    // again by the next ask of the same scan, and any other scan reads in full rather than start a second.
    (Task<bool> Task, Scan Scan)? ownersCheck;

    async Task<bool> OwnersUnmovedAsync(Scan scan, CancellationToken budget)
    {
        Task<bool> check;
        lock (versionGate)
        {
            if (ownersCheck is { Task.IsCompleted: false } running)
            {
                if (!ReferenceEquals(running.Scan, scan)) { return false; }
                check = running.Task;
            }
            else
            {
                check = Task.Run(() => OwnersUnmoved(scan, budget), CancellationToken.None);
                ownersCheck = (check, scan);
            }
        }
        try { return await check.WaitAsync(budget); }
        catch (OperationCanceledException) { return false; }
    }

    // The input ownership of each session the held read checked, read again; a read that fails or does not finish counts as moved.
    bool OwnersUnmoved(Scan scan, CancellationToken budget)
    {
        foreach (var (id, was) in scan.Owners)
        {
            if (budget.IsCancellationRequested) { return false; }
            try { if ((options.InputOwnership?.Read(id, budget) ?? default) != was) { return false; } }
            catch (Exception e) when (e is not OutOfMemoryException) { return false; }
        }
        return true;
    }

    // Same: nothing moved while this was read and it is exactly what was last answered at the version it is stamped with.
    (int Version, bool Same) Compared(int before, LaunchOptions answer)
    {
        var content = System.Text.Json.JsonSerializer.Serialize(answer, ProtocolJson.Options);
        lock (versionGate)
        {
            // Moved while this was read: stamped as it was asked, so the notice of the move makes a client ask again.
            if (optionsVersion != before) { return (before, false); }
            var same = answered == content;
            if (answered is not null && !same) { OptionsStale(); }
            answered = content;
            return (optionsVersion, same);
        }
    }

    // #7698 S2b: what no event marks (an agent put on PATH, git approval, input ownership) is found when launch.options is next
    // asked, never on a timer (#7698 bans fixed max-age rescans); config.json is read again ConfigSettle after it is written while
    // any channel watches. A read that fails or leaves sessions out changes nothing. The watch stops with the last watcher.
    bool watching;
    ITimer? settle;
    FileSystemWatcher? configWatch;
    int rechecks;

    internal bool Rechecking => Volatile.Read(ref rechecks) > 0;

    internal bool ConfigSettling { get { lock (versionGate) { return settle is not null; } } }

    // #7697 H3: advertised now that a resumable store's change is told (H1) and a client asks with ifVersion when its Launch page opens
    // (H2), which finds what no event marks (#10056 review).
    public bool Notices => true;

    public void Watched(int count)
    {
        lock (versionGate)
        {
            if (count > 0 && !watching)
            {
                watching = true;
                configWatch = WatchConfig();
            }
            else if (count <= 0 && watching)
            {
                settle?.Dispose();
                configWatch?.Dispose();
                (watching, settle, configWatch, held) = (false, null, null, null);
            }
        }
    }

    FileSystemWatcher? WatchConfig()
    {
        if (options.ConfigFolder is not { } folder) { return null; }
        try
        {
            var watch = new FileSystemWatcher(folder, "config.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
            FileSystemEventHandler written = (_, _) => Settle();
            watch.Changed += written;
            watch.Created += written;
            watch.Deleted += written;
            watch.Renamed += (_, _) => Settle();
            watch.EnableRaisingEvents = true;
            return watch;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            log($"launch.options: config.json is not watched ({e.GetType().Name}); its changes are found when launch.options is next asked");
            return null;
        }
    }

    void Settle()
    {
        lock (versionGate)
        {
            if (!watching) { return; }
            settle?.Dispose();
            settle = options.Time.CreateTimer(_ => _ = RecheckAsync(), null, options.ConfigSettle, Timeout.InfiniteTimeSpan);
        }
    }

    // One read at a time; a recheck asked for during one runs once more after it, so a write it may have missed is read.
    internal async Task RecheckAsync()
    {
        if (Interlocked.Increment(ref rechecks) > 1) { return; }
        while (true)
        {
            try
            {
                using var budget = new CancellationTokenSource(options.OptionsBudget, options.Time);
                int before;
                lock (versionGate) { before = optionsVersion; }
                var moves = resumable.Moves;
                var (mark, stored) = await MarkWithinAsync(budget.Token);
                var resolved = await ResolveAsync(CancellationToken.None, budget: budget.Token);
                if (resolved.Omitted is null) { Hold(resolved, Compared(before, resolved.Options).Version, resumable.Moves == moves && resolved.Scan?.Stored == stored ? mark : null); }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"launch.options: a recheck failed: {e.GetType().Name}"); }
            if (Interlocked.CompareExchange(ref rechecks, 0, 1) == 1) { return; }
            Interlocked.Exchange(ref rechecks, 1);
        }
    }

    // #7698 S2: launch.options' version (docs/protocol/v1-launch.md, Change notice). An evented input bumps it at once; each ask
    // also compares its answer with the last one and bumps when it differs, which catches an input not evented yet (#7698 S2b).
    public event Action<int>? OptionsChanged;
    readonly Lock versionGate = new();
    int optionsVersion = 1;
    string? answered;
    ITimer? notice;
    readonly Dictionary<string, string?> models = new(StringComparer.Ordinal);
    // The source revision the models were seeded at: a change at or before it is already in them.
    long seeded;

    internal void OptionsStale()
    {
        lock (versionGate)
        {
            optionsVersion++;
            answered = null;
            notice ??= options.Time.CreateTimer(_ => Notify(), null, options.NoticeDelay, Timeout.InfiniteTimeSpan);
        }
    }

    void Notify()
    {
        int version;
        lock (versionGate) { notice?.Dispose(); notice = null; version = optionsVersion; }
        try { OptionsChanged?.Invoke(version); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch.options: a change notice failed: {e.GetType().Name}"); }
    }

    // #7698 S2b: a change no event marks, at the time it is due (a trust question stops making the machine busy after TrustBusyFor).
    readonly List<ITimer> due = [];

    void StaleAt(DateTimeOffset at)
    {
        lock (versionGate)
        {
            ITimer? timer = null;
            timer = options.Time.CreateTimer(_ =>
            {
                lock (versionGate) { if (timer is not null && due.Remove(timer)) { timer.Dispose(); } }
                OptionsStale();
            }, null, (at - options.Time.GetUtcNow()).Add(TimeSpan.FromMilliseconds(1)) is { Ticks: > 0 } wait ? wait : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
            due.Add(timer);
        }
    }

    // #7697: a resumable store's change, or discovery's hold, rechecks the options soon after while a channel watches, and the
    // recheck tells a notice when the answer moved (a write can change nothing offered). Not a write of a session still live here
    // (by discovery, or a launch's process still running): a live transcript changes every few seconds, and Moved tells its end.
    void ResumableMoved(string? id)
    {
        lock (versionGate) { if (!watching || id is not null && models.ContainsKey(id)) { return; } }
        if (id is not null) { lock (pendingGate) { if (launchedOn.TryGetValue(id, out var started) && starter.Running(started)) { return; } } }
        Settle();
    }

    // A session that came, went or changed model: the resumable list and each agent's models follow the live sessions.
    bool Moved(SessionChange change)
    {
        lock (versionGate)
        {
            // Already in the seed; a source that numbers no changes (revision 0) is never skipped.
            if (change.Revision > 0 && change.Revision <= seeded) { return false; }
            // Any session that ends can leave the resumable list, including one live before this service was built.
            if (change.Kind == SessionChangeKind.Removed) { models.Remove(change.Id); return true; }
            var model = change.Session?.Model;
            if (models.TryGetValue(change.Id, out var was) && was == model) { return false; }
            models[change.Id] = model;
            return true;
        }
    }

    // Resumable sessions left out because their folders were not checked in time.
    internal sealed record Omission(int Count, string Reason, int Unreadable = 0);

    // The options, with what a launch needs that a client is not sent: each launcher's
    // executable and each resumable session's entry.
    internal sealed record Resolved(LaunchOptions Options, IReadOnlyDictionary<string, string> Executables, IReadOnlyList<ResumeEntry> Resumable, Omission? Omitted = null, Scan? Scan = null)
    {
        public bool Same { get; init; }
    }

    // logged: launch.options, the only call logged.
    // budget: expires the folder checks of launch.options; a launch has none.
    // listResumable: false for a launch that resumes nothing. The list is all it would be used for,
    // and building it (every store's transcripts, each folder's check) held new sessions for most
    // of a minute on a busy machine.
    // ownership: false for a launch's resume, which checks only the session it names (Owned), so no other session's is read (#8484 review).
    async Task<Resolved> ResolveAsync(CancellationToken ct, bool logged = false, CancellationToken budget = default, bool listResumable = true, bool ownership = true)
    {
        var clock = TimeProvider.System;
        var phase = clock.GetTimestamp();
        long Lap() { var now = clock.GetTimestamp(); var ms = (long)clock.GetElapsedTime(phase, now).TotalMilliseconds; phase = now; return ms; }
        long profilesMs = 0;
        var executables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var l in Launchers.All)
        {
            ct.ThrowIfCancellationRequested();
            if (locator.Find(l, Config.Agent(l.Id)) is { } exe) { executables[l.Id] = exe; }
        }
        ct.ThrowIfCancellationRequested();
        var lookupMs = Lap();
        var live = source.Snapshot();
        var agents = new List<LaunchAgent>();
        foreach (var l in Launchers.All.Where(l => executables.ContainsKey(l.Id)))
        {
            ct.ThrowIfCancellationRequested();
            var (models, efforts, contexts, defaults) = Tuning(l, live);
            IReadOnlyList<string>? profiles = null;
            string? profile = null;
            if (l.TakesProfile)
            {
                Lap();
                (profiles, profile) = await ProfilesAsync(executables[l.Id], ct);
                profilesMs += Lap();
            }
            agents.Add(new LaunchAgent
            {
                Id = l.Id,
                Label = l.Label,
                Kind = l.Kind,
                Models = models,
                Efforts = efforts,
                Contexts = contexts,
                Profiles = profiles,
                Defaults = defaults with { Profile = profile },
                Attachments = l.TakesAttachments && attachments is not null ? true : null,
                NeedsPrompt = l.NeedsPrompt ? true : null,
                OneShot = l.Id == "copilot" && Config.Agent(l.Id).ExtraArgs.Count == 0 ? true : null,
            });
        }

        ct.ThrowIfCancellationRequested();
        var workspaces = Config.Workspaces
            .Where(w => Folders.Physical(w.Path) is { } p && !options.IsSystemDirectory(p))
            .Select(w => new LaunchWorkspace { Label = w.Label, Path = w.Path, Isolate = w.Isolate ? true : null })
            .ToList();

        Lap();
        var (entries, omitted, owners, stored) = listResumable ? await ResumableAsync(executables, live, ct, budget, ownership) : ([], null, [], "");
        if (omitted is not null)
        {
            // Off the caller's path: a slow log writer must not hold the reply the budget exists to bound.
            var late = omitted.Count - omitted.Unreadable;
            var budgetWords = $"whose folders were not checked within {options.OptionsBudget.TotalSeconds:0.#} s";
            var line = omitted.Unreadable > 0
                ? $"launch.options: left out {omitted.Count} resumable sessions: {omitted.Unreadable} whose input ownership could not be read ({omitted.Reason[UnreadablePrefix.Length..]}){(late > 0 ? $", {late} {budgetWords}" : "")}"
                : $"launch.options: left out {omitted.Count} resumable sessions {budgetWords} (reason: {omitted.Reason})";
            _ = Task.Run(() => { try { log(line); } catch (Exception e) when (e is not OutOfMemoryException) { } });
        }
        var resumableMs = Lap();
        var resumableList = entries.Select(e => new ResumableSession
        {
            Id = e.Entry.Id,
            Agent = e.Entry.Agent,
            Launcher = e.Entry.Launcher,
            Title = e.Title,
            Cwd = e.Entry.Folder,
            Workspace = e.Workspace,
            UpdatedAt = e.Entry.Updated,
        }).ToList();

        var resolved = await FinishAsync(new Scan(agents, workspaces, resumableList, executables, [.. entries.Select(e => e.Entry)], omitted, owners) { Stored = stored }, ct, budget);
        if (logged)
        {
            // Counts and milliseconds only, one line per call, so a slow phase can be told from a slow reply.
            log($"launch.options: lookup {lookupMs} ms ({executables.Count} launchers), profiles {profilesMs} ms, resumable {resumableMs} ms ({resolved.Options.Resumable.Count} sessions)");
        }
        ct.ThrowIfCancellationRequested();
        return resolved;
    }

    // #7698 S3: what a read finds by looking (agents, workspaces, resumable sessions), which a held answer keeps.
    internal sealed record Scan(IReadOnlyList<LaunchAgent> Agents, IReadOnlyList<LaunchWorkspace> Workspaces, IReadOnlyList<ResumableSession> Resumable,
        IReadOnlyDictionary<string, string> Executables, IReadOnlyList<ResumeEntry> Entries, Omission? Omitted, IReadOnlyList<(string Id, OwnershipRead Read)> Owners)
    {
        // The candidates the stores listed to this read, as its mark lists them.
        public string Stored { get; init; } = "";
    }

    // The parts read at every ask, held or not: defaults, busy, trust, agent launch and headless, then the byte budget.
    async Task<Resolved> FinishAsync(Scan scan, CancellationToken ct, CancellationToken budget)
    {
        var (agents, workspaces, executables, omitted) = (scan.Agents, scan.Workspaces, scan.Executables, scan.Omitted);
        var defaultAgent = Config.DefaultAgent != "auto" && executables.ContainsKey(Config.DefaultAgent) ? Config.DefaultAgent : agents.FirstOrDefault()?.Id;
        var defaultWorkspace = workspaces.FirstOrDefault(w => w.Label == Config.DefaultWorkspace)?.Label ?? workspaces.FirstOrDefault()?.Label;
        var headlessOffered = options.Headless is { Composed: true } && options.HeadlessOn?.Invoke() == true && await HeadlessAdmitsAsync(options.Headless, ct, budget);
        var result = new LaunchOptions
        {
            Agents = agents,
            Workspaces = workspaces,
            Resumable = scan.Resumable,
            Defaults = new LaunchDefaults { Agent = defaultAgent, Workspace = defaultWorkspace, Permissions = Config.Permissions },
            Busy = BusyReason(status: true),
            AgentLaunch = options.AgentLaunchOn?.Invoke() == true ? true : null,
            FleetNames = FleetNamesOn?.Invoke(),
            // Only while a launch would be admitted now: a full headless store hides the app's and phone's Headless box (#7634).
            Headless = headlessOffered ? true : null,
            HeadlessForms = headlessOffered && options.HeadlessFormsOn?.Invoke() == false ? false : null,
            Trust = TrustQuestions() is { Count: > 0 } trust ? trust : null,
            ResumableIncomplete = omitted is { Count: >= 1 } ? new ResumableIncomplete(omitted.Count, omitted.Reason) : null,
        };
        // #8558: where a headless session cannot answer permission prompts, the tick is offered with Allow all only (N7c2: else with either).
        if (result.Headless == true && options.Headless?.AnswersPermissions != true) { result = result with { HeadlessPermissions = LaunchProtocol.AllowAll }; }
        // Within its budget, losing the oldest resumable sessions first, then the longest lists.
        while (ProtocolJson.ByteCount(result) > LaunchProtocol.MaxOptionsBytes && result.Resumable.Count > 0)
        {
            result = result with { Resumable = [.. result.Resumable.Take(result.Resumable.Count - 1)] };
        }
        while (ProtocolJson.ByteCount(result) > LaunchProtocol.MaxOptionsBytes && result.Agents.Any(a => a.Models.Count > 8))
        {
            result = result with { Agents = [.. result.Agents.Select(a => a with { Models = [.. a.Models.Take(Math.Max(8, a.Models.Count - 8))] })] };
        }
        return new Resolved(result, executables, scan.Entries, omitted, scan);
    }

    // Model, effort and context for a launcher, as agent-ha-bridge's Get-BridgeTuningOptions
    // offers them: the configured default first (so a machine set to a preview model can still
    // see and choose it), then the configured list, or else the built-in one. This host adds
    // the models its live sessions of that kind are using, in place of the roster
    // agent-ha-bridge discovers by starting each agent headless.
    (IReadOnlyList<string> Models, IReadOnlyList<string> Efforts, IReadOnlyList<string> Contexts, LaunchTuning Defaults) Tuning(Launcher l, IReadOnlyList<Session> live)
    {
        var config = Config.Agent(l.Tuning);
        var table = Launchers.TuningFor(l.Tuning);
        IEnumerable<string> models = config.Models.Count > 0 ? config.Models : table.Models.Concat(live.Where(s => s.Agent == l.Kind && s.Model is not null).Select(s => s.Model!));
        var m = Offer(config.Model, models, ModelName());
        var e = Offer(config.Effort, config.Efforts.Count > 0 ? config.Efforts : table.Efforts, EffortName());
        var c = Offer(config.Context, config.Contexts.Count > 0 ? config.Contexts : table.Contexts, ModelName());
        var defaults = new LaunchTuning
        {
            Model = config.Model is { } dm && m.Contains(dm) ? dm : null,
            Effort = config.Effort is { } de && e.Contains(de) ? de : null,
            Context = config.Context is { } dc && c.Contains(dc) ? dc : null,
        };
        return (m, e, c, defaults);
    }

    // Distinct, in order, and only what may reach a command line.
    static List<string> Offer(string? first, IEnumerable<string> values, Regex valid)
    {
        var list = new List<string>();
        foreach (var v in (first is null ? values : values.Prepend(first)))
        {
            if (list.Count >= LaunchProtocol.MaxChoices) { break; }
            if (valid.IsMatch(v) && v is not ("true" or "false" or "inf" or "nan") && !list.Contains(v, StringComparer.Ordinal)) { list.Add(v); }
        }
        return list;
    }

    // agent-ha-bridge's filters for a model name and an effort name.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:\[\]-]{0,127}$")]
    private static partial Regex ModelName();

    [GeneratedRegex(@"^[a-z][a-z0-9_-]{0,31}$")]
    private static partial Regex EffortName();

    // Agency's profiles as agent-ha-bridge offers them (Get-BridgeAgencyProfiles): every one it
    // lists, or only those of them launch.profiles names (all, if that leaves none); the
    // configured list alone when Agency cannot be asked. The default is launch.defaultProfile
    // when offered, else the first.
    async Task<(IReadOnlyList<string>, string?)> ProfilesAsync(string exe, CancellationToken ct)
    {
        var found = await agency.ProfilesAsync(exe, ct);
        IReadOnlyList<string> offered;
        if (found is null) { offered = Config.Profiles; }
        else if (Config.Profiles.Count == 0) { offered = found; }
        else
        {
            var both = found.Where(p => Config.Profiles.Contains(p, StringComparer.Ordinal)).ToList();
            offered = both.Count > 0 ? both : found;
        }
        offered = [.. offered.Where(p => p.Length <= LaunchProtocol.MaxName && !p.Any(char.IsControl)).Take(LaunchProtocol.MaxChoices)];
        var def = Config.DefaultProfile is { } d && offered.Contains(d) ? d : offered.FirstOrDefault();
        return (offered, def);
    }

    sealed record Offered(ResumeEntry Entry, string Title, string? Workspace);

    // agent-ha-bridge's Get-BridgeResumableSessions: every installed agent's sessions from its own
    // store, each once and under its own agent, with the live ones left out (two CLIs on one
    // transcript would corrupt it) and only those in approved folders kept, before the list is
    // cut to resumeCount. Newest first.
    async Task<(List<Offered> Offered, Omission? Omitted, List<(string Id, OwnershipRead Read)> Owners, string Stored)> ResumableAsync(IReadOnlyDictionary<string, string> executables, IReadOnlyList<Session> live, CancellationToken ct, CancellationToken budget, bool ownership = true)
    {
        if (Config.ResumeCount <= 0) { return ([], null, [], ""); }
        var candidates = (await CandidatesAsync(executables, ct)).ToList();
        var once = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = candidates.Where(e => once.Add(e.Id))
            .OrderByDescending(e => e.Updated ?? DateTimeOffset.MinValue)
            .ToList();
        // Live or launching when the pass starts: never offered, so not counted towards an early stop (#8484 review).
        var busy = new HashSet<string>(live.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
        lock (pendingGate) { busy.UnionWith(launchedOn.Where(x => starter.Running(x.Value)).Select(x => x.Key)); }
        // #8484 review: and any discovery found during the profile and transcript reads above, so none of them counts towards the stop.
        busy.UnionWith(source.Snapshot().Select(s => s.Id));
        var (eligible, omitted) = await ApprovedWithinBudgetAsync(ordered, busy, ct, budget, ownership);
        // The live list read after the hold, not the one taken before the awaits above: a session
        // that discovery found meanwhile is listed before its hold is said to clear, so a clear
        // hold here means it is in this snapshot.
        var excluded = new HashSet<string>(live.Concat(source.Snapshot()).Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
        // And any a launch has started an agent on that has not registered yet.
        lock (pendingGate) { excluded.UnionWith(launchedOn.Where(x => starter.Running(x.Value)).Select(x => x.Key)); }
        // #8484 review: the pass skipped the ownership reads of these, so they stay out even if one has since stopped.
        excluded.UnionWith(busy);
        var offered = new List<Offered>();
        // The agent is named once the sessions that could be offered are of more than one kind:
        // agent-ha-bridge decides it over its cached list (the newest 200 in approved folders,
        // live ones still in it). Decided over every session found instead, one Claude session
        // in a folder nobody approved put "Agency: " on every label of a Copilot-only list.
        var prefixed = eligible.Take(KindsAmong).Select(x => x.Entry.Agent).Distinct().Count() > 1;
        // Labels are told apart over that same list, live ones included and ignoring case, as
        // agent-ha-bridge's Get-BridgeResumableSessions does: a repeat gets its id's first eight
        // characters, and one that still repeats is not offered. Told apart over what is left
        // after the live ones, an older namesake of a running session kept a plain label here
        // and a suffixed one there (#40).
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unchecked_ = 0;
        string? cause = null;
        foreach (var (e, workspace, read) in eligible)
        {
            if (offered.Count >= Config.ResumeCount) { break; }
            var title = Title(e, prefixed);
            if (!labels.Add(title))
            {
                title = Repeated(title, e.Id);
                if (!labels.Add(title)) { continue; }
            }
            if (excluded.Contains(e.Id)) { continue; }
            // Unbudgeted (a transfer, a resume), ownership not read in the pass is read only for a session that would be offered (#8584 review).
            var owned = read ?? (ownership ? options.InputOwnership?.Read(e.Id, ct) ?? default : default);
            if (owned.Unreadable is { } why) { unchecked_++; cause ??= why; }
            else if (!owned.Owned) { offered.Add(new Offered(e, title, workspace!.Label)); }
        }
        // Eng R5 (Dec 18): an unreadable ownership gate still leaves its sessions out (fail closed), and says so rather than show a short or empty list.
        if (unchecked_ > 0)
        {
            omitted = new Omission(unchecked_ + (omitted?.Count ?? 0), $"{UnreadablePrefix}{cause}", unchecked_);
        }
        // #7698 S3: what a held answer reads again; a live session's was not read, and its end is an event.
        List<(string Id, OwnershipRead Read)> owners = [.. eligible.Where(x => x.Read is not null && !busy.Contains(x.Entry.Id)).Select(x => (x.Entry.Id, x.Read!.Value))];
        return (offered, omitted, owners, Stored(candidates));
    }

    // Approval can ask git (a worktree's top and marker), so each folder is asked once per pass,
    // and newest first, so the older sessions past the limit are never asked about. The pass runs
    // on a worker: at the budget the caller stops waiting and takes what was checked, and the
    // worker, which checks its token before each folder and each step, starts nothing more.
    // A session not checked (approved and its ownership read) is never offered. The caller's own cancellation still throws.
    async Task<(List<(ResumeEntry Entry, WorkspaceConfig? Workspace, OwnershipRead? Read)> Eligible, Omission? Omitted)> ApprovedWithinBudgetAsync(List<ResumeEntry> ordered, IReadOnlySet<string> busy, CancellationToken ct, CancellationToken budget, bool ownership)
    {
        var checkedSoFar = new List<(ResumeEntry Entry, WorkspaceConfig? Workspace, OwnershipRead? Read)>();
        var gate = new object();
        var closed = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, budget);
        var token = stop.Token;
        void Pass()
        {
            try { Walk(); }
            finally { options.PassEnded?.Invoke(); }
        }
        void Walk()
        {
            var approvals = new Dictionary<string, WorkspaceConfig?>(StringComparer.Ordinal);
            var approved = 0;
            var offerable = 0;
            foreach (var e in ordered)
            {
                token.ThrowIfCancellationRequested();
                options.BeforeFolderCheck?.Invoke(e.Folder, token);
                WorkspaceConfig? w = null;
                if (e.Folder is { Length: > 0 } folder && !approvals.TryGetValue(folder, out w)) { approvals[folder] = w = Approved(folder, token); }
                // #8564 (Eng R7b, option c): an approved session's input ownership is read here, under the same token, so a stuck
                // read is held to the budget too; a session whose read has not finished at the budget is left out as not checked.
                // #9595 review: unbudgeted, it is read here only until enough could be offered, so the pass can still end early
                // without reading past the sessions it offers; a resume (ownership: false) reads none.
                OwnershipRead? read = w is null ? null
                    : budget.CanBeCanceled ? (busy.Contains(e.Id) ? default(OwnershipRead) : options.InputOwnership?.Read(e.Id, token) ?? default)
                    : !ownership ? default(OwnershipRead)
                    : offerable < Config.ResumeCount && !busy.Contains(e.Id) ? options.InputOwnership?.Read(e.Id, token) ?? default : null;
                lock (gate)
                {
                    if (closed) { return; }
                    // #8484 review: a read that returned after the deadline counts as not checked, not as offered.
                    token.ThrowIfCancellationRequested();
                    checkedSoFar.Add((e, w, read));
                }
                if (w is null) { continue; }
                // The newest KindsAmong approved decide the labels; past them the walk goes on only until enough could be offered (#8484 review).
                if (read is { Owned: false, Unreadable: null } && !busy.Contains(e.Id)) { offerable++; }
                if (++approved >= KindsAmong && offerable >= Config.ResumeCount) { return; }
            }
        }
        var pass = Task.Run(Pass, CancellationToken.None);
        // Whatever the abandoned pass ends with is of no interest to anyone.
        _ = pass.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var expired = false;
        try { await pass.WaitAsync(token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { expired = true; }
        List<(ResumeEntry Entry, WorkspaceConfig? Workspace, OwnershipRead? Read)> done;
        lock (gate)
        {
            closed = true;
            done = [.. checkedSoFar];
        }
        var left = ordered.Count - done.Count;
        return ([.. done.Where(x => x.Workspace is not null)], expired && left > 0 ? new Omission(left, "deadline") : null);
    }

    // #8584 review: the admission reads the launch store, whose lock a stuck ownership read may hold, so within a budget it runs on a
    // worker and is waited for only until the budget ends; a check that did not finish hides the Headless box. Unbudgeted, as before.
    // #8484 review: one admission check at a time. A refresh while one is still stuck waits on that same check, so repeated
    // refreshes behind a held lock add no blocked worker each.
    Task<string?>? admitting;
    readonly object admittingGate = new();

    async Task<bool> HeadlessAdmitsAsync(IHeadlessLauncher headless, CancellationToken ct, CancellationToken budget)
    {
        if (!budget.CanBeCanceled) { return headless.Admits() is null; }
        if (budget.IsCancellationRequested) { return false; }
        Task<string?> probe;
        bool reused;
        lock (admittingGate)
        {
            reused = admitting is { IsCompleted: false };
            if (!reused)
            {
                admitting = Task.Run(headless.Admits, CancellationToken.None);
                _ = admitting.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            probe = admitting!;
        }
        options.AdmissionChosen?.Invoke(reused);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, budget);
        try { return await probe.WaitAsync(stop.Token) is null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { return false; }
    }

    // A label already offered, told apart by the start of its session's id.
    public static string Repeated(string title, string id) => Limits.KeepStart($"{title} ({id[..Math.Min(8, id.Length)]})", LaunchProtocol.MaxLabel * 2)!;

    // Every installed agent's stored sessions, each under the launcher that resumes it, before any is checked or cut.
    // Copilot's come from its own store, under Agency when Agency is installed (#7526): Agency's own list rebuilt its whole
    // catalog on every ask (#7471) and held no session the store lacks. Under Agency, not one with no conversation, which
    // Agency does not list either.
    async Task<IEnumerable<ResumeEntry>> CandidatesAsync(IReadOnlyDictionary<string, string> executables, CancellationToken ct)
    {
        var copilotLauncher = CopilotLauncher(executables);
        var stored = await Task.Run(() => resumable.Read(Kinds(executables, copilotLauncher)), ct);
        var candidates = stored.Where(e => e.Agent != AgentKind.Copilot).Concat(stored
            .Where(e => e.Agent == AgentKind.Copilot && (copilotLauncher != "agency" || HasTranscript(e.Id)))
            .Select(e => e with { Launcher = copilotLauncher! }));
        // An agent whose discovery is held may have a live session discovery could not see, and
        // offering it would put two CLIs on one transcript; none of its sessions is offered
        // until a complete pass (§6.3 invariants 6 and 10).
        if (source.Held is { } held) { candidates = candidates.Where(e => !held.Agents.Contains(e.Agent)); }
        return candidates;
    }

    static string? CopilotLauncher(IReadOnlyDictionary<string, string> executables) =>
        executables.ContainsKey("agency") ? "agency" : executables.ContainsKey("copilot") ? "copilot" : null;

    static HashSet<string> Kinds(IReadOnlyDictionary<string, string> executables, string? copilotLauncher)
    {
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        if (executables.ContainsKey("claude")) { kinds.Add("claude"); }
        if (executables.ContainsKey("codex")) { kinds.Add("codex"); }
        if (copilotLauncher is not null) { kinds.Add("copilot"); }
        return kinds;
    }

    bool HasTranscript(string id)
    {
        try { return new FileInfo(Path.Combine(options.CopilotHome, "session-state", id, "events.jsonl")) is { Exists: true, Length: > 0 }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // One stored session by its id: among the candidates, else read by its id alone,
    // whatever its age (ResumableStore.Find), under the launcher that resumes it here. Never one
    // whose agent's discovery is held.
    async Task<ResumeEntry?> FindAsync(IReadOnlyDictionary<string, string> executables, string id, CancellationToken ct)
    {
        bool Same(ResumeEntry e) => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase);
        if ((await CandidatesAsync(executables, ct)).FirstOrDefault(Same) is { } listed) { return listed; }
        var copilotLauncher = CopilotLauncher(executables);
        if (await Task.Run(() => resumable.Find(id, Kinds(executables, copilotLauncher)), ct) is not { } found) { return null; }
        if (found.Agent == AgentKind.Copilot) { found = found with { Launcher = copilotLauncher! }; }
        return source.Held is { } held && held.Agents.Contains(found.Agent) ? null : found;
    }

    // A Copilot session ResumableRetention archived is moved back before it is looked up, so it resumes as before. True: moved back;
    // null: nothing to move; false: still archived, so it cannot be resumed (#8176 read: a warm listed entry would start without its folder).
    bool? RestoreArchived(string id)
    {
        var live = Path.Combine(options.CopilotHome, "session-state", id);
        if (!Guid.TryParseExact(id, "D", out _) || Directory.Exists(live)
            || !Directory.Exists(Path.Combine(options.CopilotHome, "session-state-archive", id))) { return null; }
        if (new CopilotResumableFolders(options.CopilotHome).Restore(id))
        {
            log($"resumable retention: restored {id}");
            resumable.Forget();
            return true;
        }
        // Another caller may have moved it back meanwhile; then it resumes as restored.
        if (Directory.Exists(live)) { resumable.Forget(); return true; }
        log($"resumable retention: could not restore {id}");
        return false;
    }

    // "<summary> - <folder>", the agent named when the list holds more than one kind, cut to 120
    // characters, as agent-ha-bridge labels its resume list.
    public static string Title(ResumeEntry e, bool prefixed)
    {
        var summary = ResumableStore.Collapse(e.Summary);
        if (summary.Length == 0) { summary = $"Session {e.Id[..8]}"; }
        if (prefixed) { summary = $"{(Launchers.Find(e.Launcher)?.Label ?? e.Launcher)}: {summary}"; }
        var leaf = e.Folder?.TrimEnd('\\', '/').Split('\\', '/').LastOrDefault();
        var label = string.IsNullOrEmpty(leaf) ? summary : $"{summary} - {leaf}";
        return label.Length > LaunchProtocol.MaxLabel ? label[..(LaunchProtocol.MaxLabel - 3)] + "..." : label;
    }

    // The approved workspace a session ran in: that folder itself, as agent-ha-bridge's
    // Test-BridgeWorkspacePathApproved has it, or anywhere in a worktree this host made for an
    // isolated one; null when neither. Not a folder below a workspace: approving ~\repos
    // approved resuming every session in every repository under it, which agent-ha-bridge
    // never offered (found by the shadow comparison, #40). A workspace's start folder is the
    // workspace's own: a session launched into a folder of repositories ran there.
    // An agent's resume names no workspace, so Unsettled cannot hold it: its folder must still be in an approved workspace, one not excluded for agents.
    // A folder named by path (#9067) has no workspace either, so its exclusions are asked again here too.
    string? AgentResumeUnsettled(Plan plan) => plan.Resume is null ? (plan.Workspace is null && InExcluded(plan.Directory) ? "scope" : null)
        : Approved(plan.Directory) is not { } workspace ? "workspace"
        : options.AgentExcludedWorkspace?.Invoke(workspace.Label) == true || InExcluded(plan.Directory) ? "scope" : null;

    // Any workspace holding the folder that the person excluded for agents, not only the first listed.
    bool InExcluded(string folder) => options.AgentExcludedWorkspace is { } excluded && Folders.AllContaining(Config.Workspaces, folder).Any(w => excluded(w.Label));

    // A workspace's own folder whose workspace is isolated now: its sessions run in worktrees, never there.
    bool InIsolatedRoot(string folder) => Path.IsPathFullyQualified(folder) && Folders.Physical(folder) is { } physical
        && Folders.Launched(Config.Workspaces, physical) is { Isolate: true };

    WorkspaceConfig? Approved(string folder, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(folder) || Folders.Physical(folder) is not { } physical || options.IsSystemDirectory(physical)) { return null; }
        ct.ThrowIfCancellationRequested();
        return Folders.Launched(Config.Workspaces, physical) ?? Worktrees.Managed(Config.Workspaces, physical, ct)?.Workspace;
    }

    // ---- session.transfer, the source's half ----

    public AgentHomes Homes => new(options.CopilotHome, options.ClaudeHome, options.CodexHome);

    public TransferConfig TransferConfig => Config.Transfer;

    // Whether this machine hands its sessions to the account's other machines now.
    public string? ServeUnavailable => ServeUnavailableWith(probe.Active);

    // The same for what hello offers only (session.transfer.serve), from G5's shared answer, which
    // may be a moment old (SharedAgentHaBridgeProbe); a transfer itself asks ServeUnavailable.
    public string? OfferedServeUnavailable => ServeUnavailableWith(probe.Recent);

    string? ServeUnavailableWith(Func<string?> agentHaBridge) =>
        !Config.Transfer.Serve ? "this machine does not hand its sessions to other machines (launch.transfer.serve in its config)"
        : !Config.Enabled ? "launching is turned off on this machine (launch.enabled in its config)"
        : agentHaBridge();

    // A session another machine asks for, if this machine offers it now, with its title; else
    // why not. Only what the resume list offers can be taken: an ended session in an approved
    // folder. The approved-folder filter on what is listed is a filter on what can be taken too,
    // or any session in the agent's home could be asked for by name.
    public async Task<(ResumeEntry? Entry, string? Title, string? Problem)> TransferableAsync(string id, CancellationToken cancellationToken = default)
    {
        if (ServeUnavailable is { } why) { return (null, null, why); }
        var resolved = await ResolveAsync(cancellationToken);
        var entry = resolved.Resumable.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return (null, null, source.Get(id) is not null || Starting(id)
                ? "that session is running on its machine; it can be brought over once it has ended there"
                : "that session is not one its machine offers (it is not on its resume list)");
        }
        return (entry, resolved.Options.Resumable.FirstOrDefault(x => x.Id == entry.Id)?.Title ?? entry.Summary, null);
    }

    // Asked again just before a session is packed: one resumed at its machine meanwhile is live.
    public bool Running(string id) => source.Get(id) is not null || Starting(id);

    // ---- session.launch ----

    public Task<LaunchResult> LaunchVerificationAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default)
    {
        if (Launchers.Find(request.Agent) is not { } agent) { return Task.FromResult(Refused("Choose an explicit agent for verification.")); }
        // Extra arguments are provider-defined, including aliases and config overrides. Do
        // not claim standard permissions by attempting an incomplete bypass-flag denylist.
        if (Config.Agent(agent.Id).ExtraArgs.Count > 0)
        {
            return Task.FromResult(Refused($"Verification cannot guarantee standard permissions with configured launch.agents.{agent.Id}.extraArgs. Remove those extra arguments at the machine before testing; nothing was started."));
        }
        return Verify(request with { Permissions = LaunchProtocol.Ask });

        // A verification's prompt must reach the session exactly as asked (AgentVerificationService matches it), so it never takes
        // FleetInboxPrompt: its key is held here while it launches.
        async Task<LaunchResult> Verify(LaunchRequest asked)
        {
            var key = Guid.TryParseExact(asked.Request, "D", out var parsed) ? parsed : Guid.Empty;
            // Only the caller that marked the key unmarks it: a repeat of the same request never clears another's mark.
            var mine = verifying.TryAdd(key, 0);
            try { return await LaunchAsync(asked, peer, cancellationToken); }
            finally { if (mine) { verifying.TryRemove(key, out _); } }
        }
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> verifying = new(), reopening = new();
    // Tests: runs once a live reopen has let go of its key, before it follows its session (the window a keeper's late Committed lands in).
    internal Action<Guid>? AfterReopenReleased { get; set; }

    public Func<LaunchRequest, string, Func<Task<LaunchResult>>, Task<LaunchResult>>? NamedLaunch { get; set; }
    // #9752: whether NamedLaunch takes a fleet name now, read fresh for each launch.options. Null: not said, as an older host.
    public Func<bool>? FleetNamesOn { get; set; }

    sealed record LaunchOwner(string Principal, string Hash);

    public static string RequestBinding(LaunchRequest request) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            request with { Request = Guid.Parse(request.Request).ToString("D") }, ProtocolJson.Options)));

    static LaunchOwner? Owner(LaunchRequest request, string peer) =>
        peer.StartsWith("agent:", StringComparison.Ordinal) ? new(peer, RequestBinding(request)) : null;

    public Task<LaunchResult>? ReplayAsync(LaunchRequest request, string principal) =>
        Guid.TryParseExact(request.Request, "D", out var key) && Owner(request, principal) is { } owner
            && requests.Read(key, owner) is { } remembered ? AgentResultAsync(remembered) : null;

    public Task<LaunchResult>? ReplayAuditedAsync(LaunchRequest request, string peer) =>
        Guid.TryParseExact(request.Request, "D", out var key)
            ? requests.Read(key, new LaunchOwner(peer, RequestBinding(request))) : null;

    public bool RemembersLaunch(Guid request) => requests.Knows(request);

    // #8257 review: run as the original audited call (its owner, worker mode and live dispatch checks), so an ungranted worker's suspended
    // row is resumed rather than refused. A session its keeper already named is followed directly, never from a remembered outcome, so a
    // retry after an earlier Unconfirmed sees the load once the keeper confirms it; nothing is spawned for it.
    public Task<LaunchResult>? ReconcileHeadlessAsync(LaunchRequest request, string peer, bool worker = false, Func<string?>? dispatch = null)
    {
        if (request.Headless != true || request.Resume is not { } wanted || options.Headless is not { Composed: true } keeper
            || !Guid.TryParseExact(request.Request, "D", out var key) || !keeper.HasLaunch(key)) { return null; }
        if (keeper.Named(key) is { } named)
        {
            return string.Equals(named, wanted, StringComparison.OrdinalIgnoreCase)
                ? HeadlessReplayAsync(key, named, peer, null, request.Workspace ?? "its folder")
                : Task.FromResult(Refused("that launch request already resumed a different session; send a new request id"));
        }
        // #10373 review: a keeper that could not be spawned, a refusal or a busy answer (discovery held) leaves the adopted resume suspended;
        // a retry runs the live checks and its resume again rather than being answered with that remembered outcome.
        if (keeper.ResumeOwned(key))
        { requests.Retire(key, new LaunchOwner(peer, RequestBinding(request)), r => r.Outcome is LaunchOutcome.Failed or LaunchOutcome.Refused or LaunchOutcome.Busy); }
        return LaunchOnceAsync(request, peer, null, dispatch: dispatch, worker: worker, audited: true);
    }

    static async Task<LaunchResult> AgentResultAsync(Task<LaunchResult> remembered)
    {
        var result = await remembered;
        return result with
        {
            Trust = null,
            Code = null,
            Reason = result.Outcome == LaunchOutcome.Busy
                ? "a launch on this machine is waiting for a person at the machine; try again in a few minutes"
                : result.Trust is not null ? "the launched session is waiting for a person at the machine"
                : result.Reason switch
                {
                    null => null,
                    "request must be a UUID" or "fleetName is not supported by this host"
                        or "launching is turned off on this machine (launch.enabled in the host's config)" => result.Reason,
                    _ => "the launch could not be completed; check details at the machine",
                },
            Launched = result.Launched is { } launched ? launched with
                { Cwd = null, Resume = null, Transfer = null, Profile = null, McpProfiles = null } : null,
        };
    }

    public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) =>
        LaunchOnceAsync(request, peer, null);
    public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, Func<string?> dispatch, CancellationToken cancellationToken = default) =>
        LaunchOnceAsync(request, peer, null, dispatch: dispatch);
    public Task<LaunchResult> LaunchFleetAsync(LaunchRequest request, string principal, Func<Guid, Action<string>?> prepare,
        CancellationToken cancellationToken = default) => LaunchOnceAsync(request, principal, prepare, fleet: true);
    public bool IsFleetWorker(string session, SessionProcess? process) => provenance.IsFleetWorker(session, process);
    public bool LaunchedBy(Guid request, string session, SessionProcess? process) => provenance.LaunchedBy(request, session, process);
    public bool BoundTo(Guid request, string session, SessionProcess? process) => provenance.BoundTo(request, session, process);
    public bool IsAgentLaunched(string session, SessionProcess? process) => provenance.IsAgentLaunched(session, process);
    public bool HoldRecoveryTree(string session, SessionProcess? process, bool pending) => provenance.HoldRecoveryTree(session, process, pending);
    public bool RecoveryHeld(string session, SessionProcess? process) => provenance.RecoveryHeld(session, process);
    public bool WasFleetLaunched(string session) => provenance.WasFleetLaunched(session);
    public IReadOnlyList<SessionProcess>? RecordedProcesses(string session) => provenance.Recorded(session);
    public bool WhileRecorded(string session, Func<IReadOnlyList<SessionProcess>?, bool> act) => provenance.WhileRecorded(session, act);
    public bool HasFleetLaunchProvenance(string session) => provenance.HasFleetLaunchProvenance(session);
    public string? LaunchRole(string session) => provenance.RoleOf(session);
    public string? LaunchRoleOf(string session, SessionProcess process) => provenance.RoleOf(session, process);
    public string? LaunchAgentScope(string session) => provenance.ScopeOf(session);
    public string? SessionRoleOf(string session, SessionProcess? process) => provenance.SessionRoleOf(session, process);
    public string? DisplayRoleOf(string session, SessionProcess? process) => provenance.DisplayRoleOf(session, process);
    public string? ReplacesOf(string session, SessionProcess? process) => provenance.ReplacesOf(session, process);
    public LaunchOrigin? LaunchOf(string session, SessionProcess? process) => provenance.LaunchOf(session, process);
    public LaunchConfig FleetConfig => Config;

    public Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        return LaunchOnceAsync(request, peer, prepare);
    }
    public Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
        Func<string?> dispatch, CancellationToken cancellationToken = default) => LaunchOnceAsync(request, peer, prepare, dispatch: dispatch);
    public Task<LaunchResult> LaunchWorkerAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
        Func<string?> dispatch, CancellationToken cancellationToken = default) => LaunchOnceAsync(request, peer, prepare, dispatch: dispatch, worker: true);

    readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Func<CancellationToken, Task<SlotProof>>> slotProofs = new();
    public bool RequireSlotProof(Guid request, Func<CancellationToken, Task<SlotProof>> proof) => slotProofs.TryAdd(request, proof);
    public void ForgetSlotProof(Guid request) => slotProofs.TryRemove(request, out _);

    Task<LaunchResult> LaunchOnceAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?>? prepare, bool fleet = false, Func<string?>? dispatch = null, bool worker = false,
        bool audited = false)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var key)) { return Task.FromResult(Refused("request must be a UUID")); }
        return requests.Once(key, () => request.FleetName is null ? RunAsync(request, key, peer, prepare: prepare, fleet: fleet, dispatch: dispatch, worker: worker)
            : NamedLaunch is { } policy ? policy(request, peer, () => RunAsync(request, key, peer, prepare: prepare, fleet: fleet, dispatch: dispatch, worker: worker))
            : Task.FromResult(Refused("fleetName is not supported by this host")), result =>
            Settled(request, result, $"launch {Short(key)}", peer),
            owner: prepare is null && !audited ? Owner(request, peer) : new LaunchOwner(peer, RequestBinding(request)),
            foreign: () => Task.FromResult(Refused("request is not a repeat owned by this caller")));
    }

    // Once per finished request, never for a repeat answered from the remembered outcome (that
    // is what requests.Once's settled callback guarantees).
    void Settled(LaunchRequest request, LaunchResult result, string who, string principal)
    {
        PublishStatus(principal, Guid.Parse(request.Request), result.Outcome.ToString().ToLowerInvariant(), result);
        log($"{who}: {result.Outcome.ToString().ToLowerInvariant()}{(result.Session is { } s ? $" session {Short(s)}" : "")}{(result.Reason is null ? "" : $" ({result.Reason})")}");
        var index = Launchers.All.ToList().FindIndex(l => l.Id == request.Agent);
        try { options.Journal?.Record(JournalEvents.LaunchRequested(result.Outcome, index < 0 ? null : index + 1)); }
        catch { /* the journal never decides a launch */ }
    }

    // A restore after a reboot or a crash (#780, RestoreRecorder): a resume like any other, through
    // every check a resume from Launch meets (G5, launch.enabled, busy while a folder-trust question
    // waits, held discovery, the folder still approved, not already running), with no prompt, so the
    // session opens idle. Not limited to the resume list's length. Its settings are what this host
    // launched it with, each only while launch.options still offers it; a session started by hand, of
    // which nothing is known, asks permission whatever the machine's default is: it is never given
    // Allow all it may not have had.
    public Task<LaunchResult> ResumeAsync(ResumeAsk ask, CancellationToken cancellationToken = default) => ResumeCore(ask, fleet: false, cancellationToken);

    // A fleet worker resumed in place (#4318): the same session id and folder, as a fleet worker again (its read+reply credential,
    // a fleet record), with the settings it was launched with and never the machine's defaults, so a session with none recorded
    // is refused rather than guessed at.
    public Task<LaunchResult> ResumeFleetAsync(ResumeAsk ask, CancellationToken cancellationToken = default) =>
        ask.Launch is null ? Task.FromResult(new LaunchResult(LaunchOutcome.Refused, "the settings this session was launched with are not recorded"))
            : ResumeCore(ask, fleet: true, cancellationToken);

    Task<LaunchResult> ResumeCore(ResumeAsk ask, bool fleet, CancellationToken cancellationToken)
    {
        var key = Guid.NewGuid();
        var l = ask.Launch;
        var request = new LaunchRequest
        {
            Request = key.ToString("D"),
            Resume = ask.Id,
            Agent = l?.Launcher,
            // For one this host launched, a setting it left out was the agent's own (""), not the
            // machine's default, which may have changed since; one started by hand gets the
            // machine's defaults (null).
            Profile = l is null ? null : l.Profile ?? "",
            Model = l is null ? null : l.Model ?? "",
            Effort = l is null ? null : l.Effort ?? "",
            Context = l is null ? null : l.Context ?? "",
            Permissions = l?.Permissions == LaunchProtocol.AllowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask,
        };
        return requests.Once(key, () => RunAsync(request, key, ask.By, restoring: true, cancellationToken, fleet: fleet), result =>
            Settled(request, result, $"launch {Short(key)} ({ask.By})", ask.By));
    }

    // A restore's settings, each kept only while this machine still offers it (else its default),
    // and its launcher only while installed and of the session's own agent (else the one that
    // resumes it here).
    static LaunchRequest StillOffered(LaunchRequest r, Resolved resolved)
    {
        var resume = resolved.Resumable.FirstOrDefault(e => string.Equals(e.Id, r.Resume, StringComparison.OrdinalIgnoreCase));
        var agentId = r.Agent is { } named && Launchers.Find(named) is { } l && resolved.Executables.ContainsKey(l.Id) && (resume is null || l.Kind == resume.Agent) ? named : null;
        var agent = resolved.Options.Agents.FirstOrDefault(a => a.Id == (agentId ?? resume?.Launcher));
        static string? Keep(string? value, IReadOnlyList<string>? offered) => value is "" || value is not null && offered?.Contains(value, StringComparer.Ordinal) == true ? value : null;
        return r with
        {
            Agent = agentId,
            Profile = Keep(r.Profile, agent?.Profiles),
            Model = Keep(r.Model, agent?.Models),
            Effort = Keep(r.Effort, agent?.Efforts),
            Context = Keep(r.Context, agent?.Contexts),
        };
    }

    // "workspace" when the plan's workspace is no longer approved here at the same folder with the same isolation.
    string? Unsettled(Plan plan)
    {
        if (plan.Workspace is not { } label) { return null; }
        var now = Config.Workspaces.FirstOrDefault(w => w.Label == label);
        return now is not null && now.Isolate == (plan.Isolated is not null) && Folders.Physical(now.Path) is { } physical
            && Folders.Same(physical, plan.Directory) ? null : "workspace";
    }

    // Everything a launch was settled on before it starts.
    sealed record Plan(Launcher Launcher, string Executable, string Directory, string? Workspace, WorkspaceConfig? Isolated, ResumeEntry? Resume,
        string Where, string Profile, string Model, string Effort, string Context, bool AllowAll, string Prompt, LaunchTransfer? Transfer = null, string? Role = null, string? CoordinatorRole = null, string? SessionRole = null, bool OneShot = false, string? DisplayRole = null, string? AgentScope = null, string? Name = null, string? Replaces = null, string? BypassBy = null);

    // ct: a restore's, cancelled as the host stops or its caller withdraws it. Honoured until the
    // agent is started, never after: a started session is followed whatever happens.
    async Task<LaunchResult> RunAsync(LaunchRequest request, Guid key, string peer, bool restoring = false, CancellationToken ct = default,
        Func<Guid, Action<string>?>? prepare = null, bool fleet = false, Func<string?>? dispatch = null, bool worker = false)
    {
        PublishStatus(peer, key, "starting");
        try
        {
            if (!options.PlatformSupported) { return Refused("launching sessions is not supported on this platform yet; start it at the machine"); }
            if (probe.Active() is { } active) { return Refused(active); }
            if (!Config.Enabled) { return Refused("launching is turned off on this machine (launch.enabled in the host's config)", KillSwitchCode); }
            if (starter.Unavailable() is { } unavailable) { return Refused(unavailable); }
            if (LaunchProtocol.Check(request) is { } invalid) { return Refused(invalid); }
            if (request.Headless == true && options.Headless is not { Composed: true }) { return Refused("headless launch is not available on this host"); }
            // Only a person's launch gives a session a coordinator role: a new coordinator needs the owner (Nov 23 decision, item 2).
            if (request.CoordinatorRole is not null && (fleet || peer.StartsWith("agent:", StringComparison.Ordinal)))
            { return Refused("a coordinator role is for a person's launch, not an agent's or a script's"); }
            if (request.AgentScope is not null && (fleet || peer.StartsWith("agent:", StringComparison.Ordinal)))
            { return Refused("an agent scope is for a person's launch, not an agent's or a script's"); }
            if (request.AgentScope is not null && options.AgentLaunchOn?.Invoke() != true)
            { return Refused("agent launch is off on this machine (agents.launch.enabled), so a launch cannot give the session the agent launch scope", KillSwitchCode); }
            if (request.CoordinatorRole is { } named && options.CoordinatorRoles?.Invoke() is { Count: > 0 } listed && !listed.Contains(named, StringComparer.Ordinal))
            { return Refused($"'{named}' is not a coordinator role this machine lists in agents.resume.roles; use one of: {string.Join(", ", listed)}"); }
            var settings = string.Join(", ", new[] { ("agent", request.Agent), ("workspace", request.Workspace), ("resume", request.Resume), ("profile", request.Profile), ("model", request.Model), ("effort", request.Effort), ("context", request.Context), ("permissions", request.Permissions) }
                .Where(x => x.Item2 is not null).Select(x => $"{x.Item1}={x.Item2}"));
            log($"launch {Short(key)} received ({(settings.Length > 0 ? settings : "machine defaults")}; prompt of {(request.Prompt ?? "").Length} chars{((request.Attachments?.Count ?? 0) > 0 ? $", {request.Attachments!.Count} attachment(s)" : "")})");
            // A replayed headless resume (a host restart after the keeper named this request's session) answers with that session before
            // anything checks whether it is running: it is, because this request started it. The key is the caller's own request id.
            if (request.Headless == true && request.Resume is { } replayed && options.Headless is { Composed: true } keeper
                && keeper.Named(key) is { } replaying && string.Equals(replaying, replayed, StringComparison.OrdinalIgnoreCase))
            {
                slotProofs.TryRemove(key, out _);
                return await HeadlessReplayAsync(key, replaying, peer, null, request.Workspace ?? "its folder");
            }
            // An agent's launch waits for its start turn instead (TakeTurnAsync).
            if (!fleet && !peer.StartsWith("agent:", StringComparison.Ordinal) && BusyReason() is { } busy) { return new LaunchResult(LaunchOutcome.Busy, busy) { Trust = BusyQuestion() }; }

            // Held from before the resume list is read until the start returns (#8170 read): retention must not move the folder while the
            // list is read or a folder approval waits, or the launch would resume an entry whose folder has gone.
            var holding = await ResumingHoldAsync(request.Resume, ct);
            using var resumeHold = holding.Hold;
            if (holding.Refused is { } unheld) { return Refused(unheld); }
            // Settle reads the resume list for a resume only; a transfer brings its own session.
            // A session its keeper still holds is said so first, held discovery or not: it is running, only headless.
            // #8484 review: before the resume list, so a slow folder check elsewhere does not hold the refusal.
            // #10076: one whose keeper an update, a crash or a reboot ended is reopened headless instead (ReopenAsync).
            var owner = request.Resume is { } resumed ? Owned(resumed) : null;
            // #10076 S2: discovery can still list a session for a moment after an update ended its keeper. Once that keeper is proven
            // gone, sessions are read again before it is said to run; one still listed then is held by a process, and stays refused.
            if (owner?.Code == IInputOwnership.ConsoleRetired && owner.Session is { } retired && options.Headless is { Composed: true } stale
                && options.HeadlessOn?.Invoke() == true && stale.Reopenable(retired).Kept is not null)
            {
                await source.RefreshAsync(ct);
                owner = Owned(retired);
            }
            if (request.Resume is { } ownedId && owner is { } heldRefusal)
            {
                return heldRefusal.Reason == HeadlessUnavailableReason
                    ? await ReopenAsync(Guid.TryParseExact(ownedId, "D", out var owned) ? owned.ToString("D") : ownedId, key, heldRefusal,
                        !string.IsNullOrEmpty(request.Prompt) || request.Attachments is { Count: > 0 }, peer, fleet, worker, prepare, dispatch, ct)
                    : heldRefusal;
            }
            // #9537: a resume resolves only the session it names, not the whole resume list, whose folder checks (git, per worktree)
            // could hold it; Settle and StartAsync still check that session's folder and that it is not running.
            var resolved = await ResolveAsync(ct, listResumable: false, ownership: false);
            // An archived session is moved back before it is looked up.
            if (request.Resume is { } archivedId && CopilotLauncher(resolved.Executables) is not null
                && await Task.Run(() => RestoreArchived(archivedId), ct) is { } restored && !restored)
            {
                return Refused($"session {archivedId} is archived and could not be moved back to session-state; see the log");
            }
            // #9541 review: and again after the list, which leaves out a session its keeper took meanwhile and Settle would call only running.
            if (request.Resume is { } takenId && Owned(takenId) is { } takenRefusal) { return takenRefusal; }
            // Any resume is looked up among every stored session (owner, Dec 15: an agent's fleet resume as a person's).
            if (request.Resume is { } restoreId)
            {
                var found = source.Get(restoreId) is null && !Starting(restoreId) ? await FindAsync(resolved.Executables, restoreId, ct) : null;
                // Not found while discovery is held, it may be running unseen; that cannot be told until a complete pass, so it waits.
                if (found is null && source.Held is { } held) { return new LaunchResult(LaunchOutcome.Busy, HeldReason(held)); }
                if (found is not null) { resolved = resolved with { Resumable = [found] }; }
                if (restoring) { request = StillOffered(request, resolved); }
            }
            var (plan, problem) = Settle(request, resolved, worker, out var problemCode);
            if (plan is null) { return problemCode is null ? Refused(problem!) : Refused(problem!, problemCode); }
            // Owner decision (Dec 15, headless by default): an agent's ungranted fleet launch that leaves headless unset is headless whenever this
            // host would take it as one, and otherwise typed, said in the log, never refused for it. false (--typed) is typed; true is asked for,
            // and refused when it cannot be. A person's, a script's and a granted launch are as before.
            if (request.Headless is null && worker && !fleet && peer.StartsWith("agent:", StringComparison.Ordinal))
            {
                if (TypedByDefault(plan, request) is { } why) { log($"launch {Short(key)}: typed, not headless by default: {why}"); }
                // Owner P1 (#8288 headless parity): an effort or context the request asks for no longer keeps the launch typed; the
                // keeper's runtime applies it (HeadlessAsync forwards only fields the request set, never the host's defaults).
                else { request = request with { Headless = true }; }
            }
            // An agent's resume (owner, Dec 15) is still held to an approved workspace the person has not excluded, now and at dispatch.
            // A person's resume is held to an approved workspace at dispatch too (#8257 review): approval can be withdrawn while the
            // account and slot checks are awaited.
            // #8257 review: a headless resume never starts its keeper in the own folder of a workspace made isolated since (a managed worktree is its own).
            string? Excluded() => (fleet || worker || peer.StartsWith("agent:", StringComparison.Ordinal) ? AgentResumeUnsettled(plan)
                : plan.Resume is not null && Approved(plan.Directory) is null ? "workspace" : null)
                ?? (request.Headless == true && plan.Resume is not null && InIsolatedRoot(plan.Directory) ? "workspace" : null);
            if (Excluded() is { } excluded) { return Refused(excluded); }
            // Workspaces are read live (CurrentWorkspaces), so a checked launch is held to the one it was settled on: the dispatch checks
            // compare config.json with the launcher's list now, and a workspace moved or made isolated meanwhile must not start as planned.
            if (dispatch is { } checks) { dispatch = () => checks() ?? Unsettled(plan) ?? Excluded(); }
            else if (fleet || plan.Resume is not null) { dispatch = () => Unsettled(plan) ?? Excluded(); }
            if (request.Headless == true) { return await HeadlessAsync(plan, request, key, peer, ct, prepare, fleet, dispatch, worker); }

            Claim? claim = null;
            if (request.Attachments is { Count: > 0 } refs)
            {
                if (!plan.Launcher.TakesAttachments || attachments is null) { return Refused($"{plan.Launcher.Label} cannot be given attachments when it starts; send them with a reply once it has"); }
                (claim, var missing) = attachments.Claim(peer, refs);
                if (claim is null) { return Refused(missing!); }
            }
            var handed = new StrongBox<bool>();
            FetchedBundle? fetched = null;
            try
            {
                // A session from another machine is fetched, and checked, before anything here is
                // touched: a transfer that fails leaves no worktree and no session behind. Inside
                // this try, so however it fails the attachments claimed above are released.
                if (plan.Transfer is { } transfer)
                {
                    log($"launch {Short(key)}: bringing session {Short(transfer.Session)} from {Short(transfer.From)}");
                    try { fetched = await options.Transfers!.FetchAsync(transfer, peer, Config.Transfer.MaxBytes, CancellationToken.None); }
                    catch (TransferRefusedException e)
                    {
                        log($"launch {Short(key)}: the session could not be brought from {Short(transfer.From)}: {e.Message}");
                        return Refused("the session couldn't be brought from the other machine");
                    }
                    if (fetched.About.Agent != plan.Launcher.Kind)
                    {
                        var theirs = Launchers.Find(fetched.About.Launcher)?.Label ?? fetched.About.Agent.ToString();
                        return Refused($"'{fetched.About.Title}' is a {theirs} session, so it resumes in {theirs}, not {plan.Launcher.Label}");
                    }
                }
                return await StartAsync(plan, claim, key, peer, handed, fetched, ct, restoring,
                    fleet || peer.StartsWith("agent:", StringComparison.Ordinal) ? peer : null, prepare: prepare, fleet: fleet, dispatch: dispatch, mcpProfiles: request.McpProfiles, worker: worker);
            }
            finally
            {
                // Anything not handed to the agent stays held for another try.
                if (claim is not null && !handed.Value) { attachments!.Release(claim); }
                fetched?.Dispose();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Refused(Withdrawn);
        }
        catch (SessionConsoleUnavailableException e)
        {
            log($"launch {Short(key)}: {e.Message}");
            return Refused("the session console runtime is unavailable; repair the host installation before retrying", StartFailedCode);
        }
        catch (Exception e)
        {
            log($"launch {Short(key)}: failed before the agent was started: {e.Message}");
            return Refused("the machine couldn't start the session", StartFailedCode);
        }
    }

    const string Withdrawn = "the restore was withdrawn (the host is stopping, or its caller cancelled it) before anything started";

    // L3 (inbox-contract §6): a settled headless request goes to the host's keeper path with the session's environment, the launch's checked
    // Copilot account in it as for a console launch (#1518). The pilot is a new Copilot session in a plain approved workspace. An audited launch
    // is held to what a console launch is (MESSAGING's m144): the audit's intent and the launch's record before the keeper starts; once the
    // session the keeper named registers (Copilot's hooks register an ACP session as a console one), the record bound to its process, the
    // audit's terminal row and RequestRegistered. An agent's is the plain ungranted worker's only; its credential is named once its session is bound (H2).
    // Why an agent's launch that leaves headless unset is typed on this host, or null when it is headless: HeadlessAsync's own conditions, and
    // the headless side's own (its account and its launch store's room, IHeadlessLauncher.Admits), so a defaulted launch is never refused for
    // being headless. All read before anything is persisted or started.
    string? TypedByDefault(Plan plan, LaunchRequest request) =>
        options.Headless is not { Composed: true } ? "this host's headless path is not composed"
        : options.HeadlessOn?.Invoke() != true ? "agents.headless.copilot is off"
        : plan.Launcher.Id != "copilot" ? "only Copilot runs headless"
        : plan.Resume is not null || plan.Transfer is not null || plan.OneShot ? "only a new session runs headless"
        : plan.Isolated is not null ? "a new worktree runs typed"
        : request.Attachments is { Count: > 0 } ? "it has attachments"
        : plan.Role is not null ? "a worker role runs typed (launch.workerMcp)"
        : plan.AgentScope is not null ? "the agent launch scope runs typed"
        : !plan.AllowAll && !options.Headless.AnswersPermissions ? AskTyped
        : request.Profile is not null || request.McpProfiles is { Count: > 0 } ? "a launch profile or MCP profiles"
        // Last: it may open the headless store, so a launch that is typed anyway never touches it.
        : options.Headless.Admits();

    // #8539: on a headless path whose keepers do not answer permission prompts (IHeadlessLauncher.AnswersPermissions), an Ask session would
    // wait on its first prompt for good. There Ask runs typed by default, and an asked-for headless Ask launch, or converting an Ask session to
    // headless, is refused. N7c2: where they do, Ask runs headless and each prompt is answered by a person through the inbox (N7c1).
    const string AskTyped = "permissions are ask (a headless session cannot answer permission prompts yet)";
    const string AskCannotAnswer = "a headless session cannot answer permission prompts yet";
    const string AskRefused = AskCannotAnswer + "; launch it with permissions allowAll, or typed; nothing was started";
    const string AskNotConverted = AskCannotAnswer + "; this session asks for permissions, so it was left as it is";

    async Task<LaunchResult> HeadlessAsync(Plan plan, LaunchRequest request, Guid key, string peer, CancellationToken ct,
        Func<Guid, Action<string>?>? prepare = null, bool fleet = false, Func<string?>? dispatch = null, bool worker = false)
    {
        // #7338 follow-up: a remote launch's slot proof is taken now, so every refusal below still drops it; it is run once checks pass.
        slotProofs.TryRemove(key, out var proof);
        if (options.Headless is not { Composed: true } headless) { return Refused("headless launch is not available on this host"); }
        // Ruling A (Dec 15): a resume reopens an ended headless session in its own folder (HeadlessLauncher checks that it is one).
        if (plan.Launcher.Id != "copilot" || plan.Transfer is not null || plan.Isolated is not null || plan.OneShot)
        { return Refused("a headless launch is a Copilot session, new or resumed, in a plain approved workspace"); }
        var agentPrincipal = fleet || peer.StartsWith("agent:", StringComparison.Ordinal) ? peer : null;
        if (agentPrincipal is not null && (fleet || !worker))
        { return Refused("an agent's headless launch is an ungranted fleet worker's new session in a plain workspace; nothing was started"); }
        if (plan.AgentScope is not null) { return Refused("a headless session cannot be given the agent launch scope yet; nothing was started"); }
        // launch.workerMcp narrows a role's MCP servers by Copilot's command line (#1525), which the keeper's ACP runtime does not take yet.
        if (plan.Role is not null) { return Refused("a headless session cannot take a worker role yet (launch.workerMcp is not applied to it); nothing was started"); }
        if (!plan.AllowAll && !headless.AnswersPermissions) { return Refused(AskRefused); }
        var launched = new LaunchedWith
        {
            Agent = plan.Launcher.Id,
            Workspace = plan.Workspace,
            Resume = plan.Resume?.Id,
            Cwd = plan.Directory,
            Model = plan.Model.Length > 0 ? plan.Model : null,
            // As HeadlessStart below: the host's default for a field the request left out is not forwarded, so it is not reported either.
            Effort = request.Effort is not null && plan.Effort.Length > 0 ? plan.Effort : null,
            Context = request.Context is not null && plan.Context.Length > 0 ? plan.Context : null,
            Permissions = plan.AllowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask,
        };
        Task<LaunchResult> Registered(Task<LaunchResult> registering, string? session) => RegisteredAsync(registering, session, launched, plan.Where);
        // A replay (a host restart between the keeper naming its session and that session registering) finishes the launch's record; nothing
        // is spawned or audited again (the audit's own replay answers an audited one).
        if (headless.Named(key) is { } named)
        {
            // #8257 review: a reused request id whose launch named another session is refused, never answered with that session.
            if (plan.Resume is { } wanted && !string.Equals(named, wanted.Id, StringComparison.OrdinalIgnoreCase))
            { return Refused("that launch request already resumed a different session; send a new request id"); }
            return await HeadlessReplayAsync(key, named, peer, launched, plan.Where);
        }
        if (dispatch?.Invoke() is { } denied) { return Refused(denied); }
        var (account, login) = await CheckAgentAccount(key, plan.Launcher.Id, ct);
        if (account.Refusal is { } why) { return AccountRefused(key, why); }
        // A remote launch's slot proof (#7338 follow-up), as StartAsync runs it: once, after every awaited check above and before anything is
        // prepared or started; a refusal or a throw starts nothing, and an agent's is audited. Its freshness is asked again at the keeper's
        // spawn (HeadlessStart.StillFresh). This path takes no queue turn, so the proof is bounded only by the caller's cancellation.
        Func<string?>? proofFresh = null;
        if (proof is not null)
        {
            SlotProof proved;
            try { proved = await proof(ct); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log($"launch {Short(key)}: the slot proof failed: {e.GetType().Name}");
                proved = new("unavailable");
            }
            if (proved.Refusal is { } unproven) { return agentPrincipal is null ? Refused(unproven) : RefuseAudited(key, agentPrincipal, unproven, "the slot proof refusal"); }
            proofFresh = proved.StillFresh ?? (() => null);
        }
        var environment = AgentEnvironment.For(options.CopilotHome, options.ClaudeHome, options.CodexHome, options.ClaudeConfigDirExplicit,
            locator.ChildPath());
        environment[Launchers.SessionVariable] = "launched";
        environment[Launchers.TokenVariable] = null;
        ApplyAccount(environment, account, login);
        // #9075 review: the whole dispatch check once more after the awaits (Excluded with it), and again at the keeper's spawn below.
        if (dispatch?.Invoke() is { } unsettled) { return Refused(unsettled); }
        // A resume's session read again after every wait above (the account check, the slot proof), as StartAsync reads it: one resumed since,
        // at a console or by another launch, or whose discovery became held, is refused before anything is prepared, so it stays ended and
        // resumable under its old launch. HeadlessStart.Holder asks once more just before the adopt commits (ACP's session/load takes no lock).
        string? Holder() => plan.Resume is not { } target ? null
            : HeldFor(plan) is { } held ? HeldReason(held)
            : source.Get(target.Id) is not null || Starting(target.Id) ? "that session is already running; two agents on one session would corrupt it"
            : source.OtherHolder(target.Id, new HashSet<SessionProcess>()) is { } other ? $"another process may hold that session ({other}); two agents on one session would corrupt it"
            : null;
        if (plan.Resume is not null && HeldFor(plan) is { } heldNow) { return new LaunchResult(LaunchOutcome.Busy, HeldReason(heldNow)); }
        if (Holder() is { } holding) { return Refused(holding); }
        if (ct.IsCancellationRequested) { return Refused(Withdrawn); }
        Action<string>? auditRegistered = null;
        if (prepare is not null && (auditRegistered = prepare(Guid.NewGuid())) is null) { return Refused("the launch audit could not be written durably"); }
        // Marked headless, so a restart before the keeper's launch row exists is still recovered (RecoverHeadless).
        // A resume keeps the session's recorded depth and roles, as a typed resume does (#8257 review).
        var depth = agentPrincipal is not null ? 1 : plan.Resume is not { } kept ? 0 : provenance.DepthKept(kept.Id);
        // #8257 review: a retry of a resume whose adoption is still suspended (or claimed by an attempt now loading it) keeps that adoption's
        // own record; recovery or that attempt binds or gives it up.
        if (!(plan.Resume is not null && headless.ResumeOwned(key) && provenance.Unfinished(key)))
        {
            provenance.Preparing(key, "", worker ? "fleet" : null, provenance.RoleFor(plan.CoordinatorRole, agentPrincipal), depth: depth,
                supersedesFleet: worker && plan.Resume is not null, resumes: plan.Resume?.Id,
                sessionRole: plan.Resume is { } roled ? provenance.SessionRoleKept(roled.Id) : plan.SessionRole,
                displayRole: plan.Resume is { } shown ? provenance.DisplayRoleKept(shown.Id) : plan.DisplayRole, agentOrigin: agentPrincipal is not null, headless: true, replaces: plan.Replaces);
        }
        // H2 (Eng ruling, Dec 14): the session's agent credential, issued before Copilot chooses the session's id, one per launch under the
        // launch's provisional session with a short life to commit. It is bound to the keeper at spawn and answers nothing until the keeper
        // names its session (NameLaunched, on the first keeper.session ack). It reaches the keeper by its environment only (Eng's (5)), which
        // the keeper's Copilot and its agent-bridge MCP server inherit, so the session can send as a console one can (owner, pilot Dec 14).
        // Only with agents on (a host with no switch wired mints nothing: fails closed).
        if (credentials is not null && options.AgentsOn?.Invoke() == true)
        {
            try { environment[Launchers.TokenVariable] = credentials.PrepareHeadless(Provisional(key), Provisional(key), depth); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
            { log($"launch {Short(key)}: no agent credential was issued: {e.GetType().Name}"); }
        }
        // The launching call's own follow: the first commit (or Started answer) starts it, and only its result answers this launch.
        var registered = new TaskCompletionSource<LaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var following = 0;
        // The keeper gone before it named a session: the record is given up unless a follower bound it first.
        void GiveUp(bool failed)
        {
            // #8257 review: an adoption still suspended (a refused retry, or a keeper that could not be spawned after the adopt committed) is
            // recovered at the next host start, which binds or gives up its record; only this attempt's credential goes. One that lost the
            // row's claim to another attempt (its keeper loading the session) leaves the record for that winner to bind.
            bool suspended;
            try { suspended = plan.Resume is not null && headless.ResumeOwned(key); }
            catch (Exception e) when (e is not OutOfMemoryException) { suspended = true; log($"launch {Short(key)}: its row could not be read ({e.GetType().Name}); its record is kept"); }
            if (suspended) { DropCredential(key, "its headless resume stays suspended"); return; }
            bool gone;
            try { gone = provenance.AbandonUnbound(key); }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            { log($"launch {Short(key)}: the headless launch record could not be given up: {e.Message}"); return; }
            if (!gone) { return; }
            DropCredential(key, "its headless launch was given up");
            if (failed) { RequestFailed?.Invoke(key); } else { RequestNotStarted?.Invoke(key); }
        }
        // The keeper's commit, or a Started answer with no commit (the keeper path found the session already named): one follower either way.
        void Committed(string session)
        {
            if (Interlocked.Exchange(ref following, 1) != 0) { return; }
            NameCredential(key, session);
            _ = FollowHeadless(key, session, peer, launched, auditRegistered).ContinueWith(t => registered.TrySetResult(t.Result), TaskScheduler.Default);
        }
        log($"launch {Short(key)}: headless Copilot in {plan.Where}");
        LaunchResult result;
        try
        {
            result = await headless.LaunchAsync(new(request, key, peer, plan.Directory, plan.Executable, plan.Model.Length > 0 ? plan.Model : null,
                plan.AllowAll, environment) { Committed = Committed, Ended = () => GiveUp(failed: true), Spawned = (pid, at) => BindCredential(key, pid, at), StillFresh = dispatch is null ? proofFresh : () => dispatch() ?? proofFresh?.Invoke(),
                Holder = plan.Resume is null ? null : Holder,
                // Only what the request named: the host's own defaults are not applied to a headless start (RunAsync, v1-launch.md).
                Depth = depth, Effort = request.Effort is not null && plan.Effort.Length > 0 ? plan.Effort : null,
                Context = request.Context is not null && plan.Context.Length > 0 ? plan.Context : null }, ct);
        }
        catch { GiveUp(failed: false); throw; }
        if (result.Outcome is LaunchOutcome.Refused or LaunchOutcome.Failed) { GiveUp(failed: false); return result; }
        if (result.Outcome != LaunchOutcome.Started || result.Session is not { } answered) { return result; }
        Committed(answered);
        return await Registered(registered.Task, answered);
    }

    // One registration follower per headless launch request, whoever asks first: the keeper's commit, a Started answer, a replay or the
    // recovery at host start. Forgotten once it ends; the record it settled is then bound or gone, so a later ask finds nothing to follow.
    readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Lazy<Task<LaunchResult>>> headlessFollows = new();

    // A replayed headless launch answers with the session its keeper named: following its registration while the record is unfinished.
    async Task<LaunchResult> HeadlessReplayAsync(Guid key, string session, string peer, LaunchedWith? launched, string where) =>
        provenance.Unfinished(key) ? await RegisteredAsync(FollowHeadless(key, session, peer, launched, null), session, launched, where)
            : new(LaunchOutcome.Started) { Session = session };

    async Task<LaunchResult> RegisteredAsync(Task<LaunchResult> registering, string? session, LaunchedWith? launched, string where)
    {
        var waited = await Task.WhenAny(registering, Task.Delay(options.RegistrationWait, options.Time, CancellationToken.None));
        return waited == registering ? await registering : new(LaunchOutcome.Unconfirmed,
            $"the headless Copilot session started in {where}, but it had not registered after {options.RegistrationWait.TotalSeconds:0} s; check the host log")
        { Session = session, Launched = launched };
    }

    Task<LaunchResult> FollowHeadless(Guid key, string session, string? principal, LaunchedWith? launched, Action<string>? auditRegistered)
    {
        Lazy<Task<LaunchResult>>? made = null;
        made = new(() => Task.Run(async () =>
        {
            try { return await RegisterHeadlessAsync(key, session, principal, launched, auditRegistered); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log($"launch {Short(key)}: the headless session's registration could not be followed: {e.GetType().Name}");
                return new LaunchResult(LaunchOutcome.Unconfirmed, "the headless session's registration could not be followed; check the host log");
            }
            finally { headlessFollows.TryRemove(new(key, made!)); }
        }));
        return headlessFollows.GetOrAdd(key, made).Value;
    }

    // After a host restart: a headless launch left unfinished (the host stopped before its session registered) is finished here, as the
    // audit gate's replay of it answers without reaching HeadlessAsync. Its session, if its keeper named one, is bound once it registers
    // under that keeper; one never named is given up. Called once at host start, before any launch is admitted, so nothing it gives up is
    // a new launch's; only the following runs on. A store that cannot be read leaves its records as they are.
    public void RecoverHeadless()
    {
        if (options.Headless is not { } headless) { return; }
        IReadOnlyList<Guid> unfinished;
        try { unfinished = provenance.UnfinishedHeadless(); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { return; }
        HashSet<Guid> suspended;
        try { suspended = headless.Suspended().Select(s => s.Key).ToHashSet(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return; }
        foreach (var key in unfinished)
        {
            if (suspended.Contains(key)) { continue; }
            string? session;
            try { session = headless.Named(key); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log($"launch {Short(key)}: a headless launch left unfinished by a restart could not be read ({e.GetType().Name}); its record is kept");
                continue;
            }
            if (session is not null) { NameCredential(key, session); _ = FollowHeadless(key, session, null, null, null); continue; }
            // Its keeper still running (negotiating ACP when the host stopped): it reconnects and names the session, so the record is kept.
            if (KeeperAlive(headless, key)) { _ = FollowUnnamedAsync(headless, key); continue; }
            // #8257 review: an adoption whose keeper had not registered is resumed by ResumeSuspended, which binds this record (or gives it up).
            bool adopting;
            try { adopting = headless.Adopting(key); }
            catch (Exception e) when (e is not OutOfMemoryException) { adopting = true; log($"launch {Short(key)}: its row could not be read ({e.GetType().Name}); its record is kept"); }
            if (adopting) { continue; }
            log($"launch {Short(key)}: a headless launch left unfinished by a restart named no session; its launch record is given up");
            // Unnamed only: a null Named can be an account store this host cannot read now (signed out), not proof the keeper named nothing, so
            // a named credential is left to its keeper's life. (An unnamed one is already gone: the credential store drops them at load.)
            try { if (provenance.AbandonUnbound(key)) { credentials?.AbandonUnnamed(Provisional(key)); } }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { }
        }
    }

    // Once the local pipe is listening and the host serves: a resumed keeper connects to it at once.
    public void ResumeSuspended(CancellationToken ct)
    {
        if (options.Headless is { } headless) { _ = Task.Run(() => ResumeSuspendedAsync(headless, ct)); }
    }

    // After an app update (inbox-contract §7): each headless launch the update suspended is resumed, one at a time, its account and agent
    // credential made again. One that cannot be resumed is given up, and the account's devices told.
    async Task ResumeSuspendedAsync(IHeadlessLauncher headless, CancellationToken ct)
    {
        try
        {
            IReadOnlySet<Guid> reopened;
            try { reopened = provenance.UnfinishedHeadless().ToHashSet(); }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                log("headless: launch records are unreadable; suspended headless launches stay suspended until the next host start");
                return;
            }
            foreach (var s in headless.Suspended())
            {
                try
                {
                    // Recovery runs while the pipe serves: a reopen recorded since the read above is read again, and fences the update resume.
                    string? Reopened()
                    {
                        try { return provenance.UnfinishedHeadless().Contains(s.Key) ? "it was reopened" : null; }
                        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
                        { return "its launch records are unreadable"; }
                    }
                    // Recovery admits like a launch: the workspace must still be approved and not excluded, checked again just before the resume starts.
                    string? Admit() => Approved(s.Directory, ct) is not { } w ? "its workspace is not approved" : options.AgentExcludedWorkspace?.Invoke(w.Label) == true || InExcluded(s.Directory) ? "its workspace is excluded" : null;
                    var now = reopened.Contains(s.Key) ? "it was reopened" : Reopened();
                    if (now is null)
                    {
                        // #8257 review: an adoption left unfinished by a crash (its record still unbound) is a new launch, so its policy is
                        // checked again against its saved settings: approval or exclusions withdrawn while the host was down give it up.
                        if (ResumeUnsettled(s) is { } unsettled)
                        {
                            log($"launch {Short(s.Key)}: its unfinished resume is no longer allowed ({unsettled}); it is given up");
                            headless.GiveUpResume(s.Key, s.Session, unsettled);
                            AbandonGivenUp(headless, s.Key);
                            continue;
                        }
                        var unfinished = provenance.Unfinished(s.Key);
                        await ResumeOneAsync(headless, s, "after an app update", ct,
                            () => Reopened() is { } r ? Keep + r : (unfinished ? ResumeUnsettled(s) : null) ?? Admit(), stillFresh: Admit, keepHeld: true);
                    }
                    // #10367: a reopen left unfinished (refused, or cut off by the restart) is not resumed here: its caller's dispatch and slot proof
                    // cannot be got again, so it stays suspended, its record kept, until a live caller reopens it (and takes it over).
                    else { log($"launch {Short(s.Key)}: not resumed, {(now == "it was reopened" ? "its reopen's caller cannot be checked again" : now)}; it stays suspended"); }
                }
                catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
                { log($"launch {Short(s.Key)}: its resume stopped ({e.GetType().Name}); it stays suspended until the next host start"); }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"headless: resuming suspended sessions stopped: {e.GetType().Name}"); }
    }

    // Why an unfinished adoption (a resume whose keeper never registered before the host stopped) may not start now; null when allowed or
    // when the row is an update's suspended keeper (its record long bound).
    string? ResumeUnsettled(HeadlessSuspended s)
    {
        if (provenance.UnfinishedAgentOrigin(s.Key) is not { } agent) { return null; }
        // #8257 review: the launch switches a new headless launch is held to.
        if (!Config.Enabled) { return KillSwitchCode; }
        if (probe.Active() is not null) { return "agent-ha-bridge"; }
        if (options.HeadlessOn?.Invoke() != true) { return "headless-unavailable"; }
        // An agent's or a fleet worker's launch is admitted only while agents.enabled and agents.launch.enabled are on (AgentLaunchGate);
        // an unset switch is off (#9858 review).
        if (agent && options.AgentLaunchOn?.Invoke() != true) { return KillSwitchCode; }
        if (Approved(s.Directory) is not { } workspace || InIsolatedRoot(s.Directory)) { return "workspace"; }
        return agent && (options.AgentExcludedWorkspace?.Invoke(workspace.Label) == true || InExcluded(s.Directory)
            || options.AgentExcludedSession?.Invoke(s.Session) == true) ? "scope" : null;
    }

    // #8257 review: an unfinished adoption whose row was given up (terminal, no longer suspended) leaves no record behind: an unbound record's
    // empty session would block role and fleet-history reads. One still suspended keeps it for the next host start.
    void AbandonGivenUp(IHeadlessLauncher headless, Guid key)
    {
        try { if (!headless.ResumeOwned(key) && provenance.AbandonUnbound(key)) { credentials?.AbandonUnnamed(Provisional(key)); } }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {Short(key)}: its given-up record could not be dropped ({e.GetType().Name}); it is kept"); }
    }

    // KeeperTurnWatch: a launch suspended for a turn that never ended, resumed as after an update; null once loaded, else why (retry: RetryPrefix, kept suspended; read-only too).
    public Task<string?> ResumeStuckAsync(HeadlessSuspended s, bool retry, CancellationToken ct, Func<string?>? readOnly = null) =>
        options.Headless is { } headless ? ResumeOneAsync(headless, s, "after its turn never ended", ct, retry: retry, readOnly: readOnly) : Task.FromResult<string?>("headless-unavailable");

    // #8439 part 2: the one launch whose keeper a refresh suspended, resumed as an update's is (its account and credential made again).
    public async Task ResumeRefreshedAsync(Guid key, CancellationToken ct)
    {
        if (options.Headless is not { } headless || headless.Refreshed(key) is not { } s) { return; }
        await ResumeOneAsync(headless, s, "to refresh its keeper's release", ct);
    }

    // Null once the keeper loaded the session; otherwise why not, and the launch was given up.
    // held, when given, is the last fence before the keeper loads it (ACP's load takes no lock): read after every wait the host makes, so a
    // runtime that resumed it since is left alone and the launch given up rather than loaded beside it. The keeper's own spawn and ACP
    // initialize still come after it.
    const string HeldPrefix = "held: ";
    const string Unsure = "unsure: ";
    // A holder reason that keeps the row suspended rather than giving it up.
    const string Keep = "keep: ";
    const int UnsureTries = 5;
    internal static TimeSpan UnsureRetry = TimeSpan.FromSeconds(2);
    string? HeldBy(string id) => source.Get(id) is not null ? "it is running again" : source.OtherHolder(id, new HashSet<SessionProcess>());
    async Task<string?> ResumeOneAsync(IHeadlessLauncher headless, HeadlessSuspended s, string why, CancellationToken ct, Func<string?>? held = null,
        (LaunchAccount Account, bool Login)? checkedAccount = null, Func<string?>? stillFresh = null, bool keepHeld = false, bool liveReopen = false, bool retry = false, Func<string?>? readOnly = null)
    {
        var unfinished = provenance.Unfinished(s.Key);
        var failed = await ResumeAttemptAsync(headless, s, why, ct, held, checkedAccount, stillFresh, keepHeld, liveReopen, retry, readOnly);
        // A held result keeps its record: the row stays suspended (#9858 Q29).
        if (failed is not null && unfinished && !failed.StartsWith(HeldPrefix, StringComparison.Ordinal)) { AbandonGivenUp(headless, s.Key); }
        return failed;
    }

    async Task<string?> ResumeAttemptAsync(IHeadlessLauncher headless, HeadlessSuspended s, string why, CancellationToken ct, Func<string?>? held,
        (LaunchAccount Account, bool Login)? checkedAccount, Func<string?>? stillFresh, bool keepHeld, bool liveReopen, bool retry, Func<string?>? readOnly)
    {
        var retained = await ResumingHoldAsync(s.Session, ct);
        using var hold = retained.Hold;
        string Refuse(string refusal) // a retried (stuck-turn) resume stays suspended, never a give-up (Eng R5)
        {
            if (retry) { log($"launch {Short(s.Key)}: not resumed yet, {refusal}"); return HeadlessStart.RetryPrefix + refusal; }
            headless.GiveUpResume(s.Key, s.Session, refusal); return refusal;
        }
        if (retained.Refused is { } unheld) { return Refuse(unheld); }
        var (account, login) = checkedAccount ?? await CheckAgentAccount(s.Key, "copilot", ct);
        if (account.Refusal is { } refused) { return Refuse(refused); }
        if (readOnly?.Invoke() is { } serving) { log($"launch {Short(s.Key)}: not resumed yet, the host serves read-only ({serving})"); return HeadlessStart.RetryPrefix + $"the host serves read-only ({serving})"; }
        var environment = AgentEnvironment.For(options.CopilotHome, options.ClaudeHome, options.CodexHome, options.ClaudeConfigDirExplicit,
            locator.ChildPath());
        environment[Launchers.SessionVariable] = "launched";
        environment[Launchers.TokenVariable] = null;
        ApplyAccount(environment, account, login);
        var provisional = Provisional(Guid.NewGuid());
        if (credentials is not null && options.AgentsOn?.Invoke() == true)
        {
            try { environment[Launchers.TokenVariable] = credentials.PrepareHeadless(provisional, provisional, s.Depth); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
            { log($"launch {Short(s.Key)}: no agent credential was issued for its resume: {e.GetType().Name}"); }
        }
        // #8257 review: an unfinished adoption's record is bound when its keeper registers, with the roles it was prepared with.
        var adopting = provenance.Unfinished(s.Key);
        string? late = null, stale = null;
        var start = new HeadlessStart(new() { Request = s.Key.ToString("D") }, s.Key, "", s.Directory, "", s.Model, s.AllowAll, environment)
        {
            Committed = session =>
            {
                if (credentials is not null) { _ = NameWithRetryAsync(s.Key, session, provisional); }
                // A live reopen binds its own keyed follow (owner, audit, SessionStarted); only recovery binds here. Fixed when the attempt
                // starts: the keeper may call this after the live caller has let go of its key (#9858 review).
                if (adopting && !liveReopen) { _ = FollowHeadless(s.Key, session, null, null, null); }
            },
            Spawned = (pid, at) => BindCredential(s.Key, pid, at, provisional), Depth = s.Depth, Retry = retry, Effort = s.Effort, Context = s.Context,
            StillFresh = keepHeld && stillFresh is not null ? () => stale = stillFresh() : stillFresh,
            // #8257 review: read again inside the nonce update, after any store wait.
            Holder = held is null ? null : () => late = held(),
        };
        for (var tries = 1; held?.Invoke() is { } holder; tries++)
        {
            if (holder.StartsWith(Unsure, StringComparison.Ordinal))
            {
                if (tries < UnsureTries) { await Task.Delay(UnsureRetry, options.Time, ct); continue; }
                DropCredential(s.Key, holder, provisional);
                log($"launch {Short(s.Key)}: not resumed yet, {holder[Unsure.Length..]}; it stays suspended until the next host start");
                return HeldPrefix + holder[Unsure.Length..];
            }
            DropCredential(s.Key, holder, provisional);
            if (holder.StartsWith(Keep, StringComparison.Ordinal))
            {
                log($"launch {Short(s.Key)}: not resumed, {holder[Keep.Length..]}; it stays suspended");
                return HeldPrefix + holder[Keep.Length..];
            }
            log($"launch {Short(s.Key)}: not resumed, {holder}");
            if (!keepHeld) { headless.GiveUpResume(s.Key, s.Session, holder); }
            return HeldPrefix + holder;
        }
        log($"launch {Short(s.Key)}: resuming its headless session {why}");
        string? failed = "its resume stopped";
        try { failed = await headless.ResumeAsync(start, s.Session, ct); }
        finally { if (failed is not null) { DropCredential(s.Key, failed, provisional); } }
        if (failed is not null && failed == late)
        {
            if (late.StartsWith(Unsure, StringComparison.Ordinal))
            {
                log($"launch {Short(s.Key)}: not resumed yet, {late[Unsure.Length..]}; it stays suspended until the next host start");
                return HeldPrefix + late[Unsure.Length..];
            }
            var kept = late.StartsWith(Keep, StringComparison.Ordinal) ? late[Keep.Length..] : null;
            if (kept is not null || keepHeld)
            {
                log($"launch {Short(s.Key)}: not resumed, {kept ?? late}; it stays suspended");
                return HeldPrefix + (kept ?? late);
            }
            log($"launch {Short(s.Key)}: not resumed, {late}");
            headless.GiveUpResume(s.Key, s.Session, late);
            return HeldPrefix + late;
        }
        if (stale is not null && failed == stale) { log($"launch {Short(s.Key)}: not resumed, {stale}; it stays suspended"); return HeldPrefix + stale; }
        if (failed == IHeadlessLauncher.AlreadyStarting) { log($"launch {Short(s.Key)}: not resumed, {failed}; it stays suspended"); return HeldPrefix + failed; }
        // FollowHeadless (Committed) binds an unfinished record; FollowResumedAsync's SessionResumed
        // restores the new process's delivery grant (LiteReplyGate), so both run (#9858 Q33).
        if (failed is null) { _ = FollowResumedAsync(headless, s, ct); }
        return failed;
    }

    // #9135: a resumed (or converted) session's new keeper runtime is a launch of this host: once it registers under that keeper, the
    // launch record that admits deliveries to it is made again (SessionResumed), as its first launch's was, or every delivery to it is
    // refused once the old process's record is pruned. Not the restore record's SessionStarted: that keeps its first launch's settings.
    async Task FollowResumedAsync(IHeadlessLauncher headless, HeadlessSuspended s, CancellationToken ct)
    {
        try
        {
            var until = options.Time.GetUtcNow() + options.FollowFor;
            while (!ct.IsCancellationRequested)
            {
                try { await source.RefreshAsync(); } catch (Exception e) when (e is not OutOfMemoryException) { }
                if (source.Get(s.Session) is not null && source.ProcessOf(s.Session) is { StartedAt: not null } process && headless.Owns(s.Key, process))
                {
                    // S59: its launch record follows the new runtime, so the session stays this host's launch (and a Chief seat follows it).
                    try { Follow(s.Session, process); }
                    catch (Exception e) when (e is InvalidOperationException) { log($"launch {Short(s.Key)}: its launch record could not follow the resumed session ({e.Message})"); }
                    SessionResumed?.Invoke(s.Session, new LaunchedWith { Agent = "copilot", Resume = s.Session, Cwd = s.Directory, Model = s.Model,
                        Permissions = s.AllowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask });
                    log($"launch {Short(s.Key)}: resumed session {Short(s.Session)} registered (pid {process.Id})");
                    return;
                }
                if (options.Time.GetUtcNow() >= until)
                {
                    log($"launch {Short(s.Key)}: resumed session {Short(s.Session)} was not seen registering under its keeper; deliveries to it are refused");
                    return;
                }
                await Task.Delay(options.PollInterval, options.Time, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {Short(s.Key)}: following its resumed session stopped: {e.GetType().Name}"); }
    }

    // Convert to headless (inbox-contract §7): a typed Copilot session this host sees is ended at its console and resumed by a keeper that
    // loads it, in the folder and with the model it ran with, and its permissions (Allow all, what this host launched it with; a session
    // started by hand asks, and one that asks is refused where the keepers cannot answer its prompts: #8539, N7c2), at the depth it keeps (DepthKept). exit types /exit between turns and adopts the session once its console is gone
    // (StopService.ExitToHeadlessAsync); nothing is typed unless the account check passes first. Null once the keeper loaded the session;
    // otherwise why not. Refused before /exit, the session is untouched; its console gone but not adopted, it is simply ended, resumable at
    // the machine; adopted, a resume that fails is given up as an update's is (the session's error raised). hold, when given, refuses while
    // mail accepted for the console still waits (it would be dropped as target-ended once the console exits) and otherwise holds new
    // console mail off from just before /exit until the adopt has settled.
    public async Task<string?> ToHeadlessAsync(string sessionId, bool allowAll, Func<Guid, Func<string?>, Task<HeadlessExit>> exit, CancellationToken ct,
        Func<string, (string? Refusal, IDisposable? Hold)>? hold = null)
    {
        if (options.Headless is not { Composed: true } headless || options.HeadlessOn?.Invoke() != true) { return "headless-unavailable"; }
        // Checked before /exit, as a launch is: launching turned off leaves the console as it is.
        if (!Config.Enabled) { return KillSwitchCode; }
        if (!allowAll && !headless.AnswersPermissions) { return AskNotConverted; }
        if (source.Get(sessionId) is not { Agent: AgentKind.Copilot } session) { return "session-ended"; }
        if (session.Cwd is not { } cwd || !Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd)) { return "folder-unknown"; }
        var key = Guid.NewGuid();
        if ((await CheckAgentAccount(key, "copilot", ct)).Account.Refusal is { } refused) { return refused; }
        // The effort and context it ran with too (headless parity, #8288): the keeper sets them again after loading it.
        var settings = new HeadlessSuspended(key, sessionId, cwd, session.Model is { Length: > 0 } model ? model : null, allowAll, provenance.DepthKept(sessionId),
            string.IsNullOrWhiteSpace(session.Effort) ? null : session.Effort, string.IsNullOrWhiteSpace(session.Context) ? null : session.Context);
        var (waiting, held) = hold?.Invoke(sessionId) ?? (null, null);
        if (waiting is not null) { return waiting; }
        HeadlessExit exited;
        using (held) { exited = await exit(key, () => headless.Adopt(settings)); }
        if (!exited.Exited) { return exited.Refusal ?? "console-did-not-exit"; }
        if (exited.Refusal is { } notAdopted) { return $"its console exited but it was not adopted ({notAdopted}); resume it at the machine"; }
        var console = new HashSet<SessionProcess>(exited.Console ?? new HashSet<SessionProcess>());
        var resumed = await ResumeOneAsync(headless, settings, "converted from its console", ct, () => source.OtherHolder(sessionId, console));
        return resumed is { } r && r.StartsWith(HeldPrefix, StringComparison.Ordinal)
            ? $"its console exited but another process may hold it ({r[HeldPrefix.Length..]}); resume it at the machine" : resumed;
    }

    // #10076: a session whose keeper is proven gone is reopened headless, held to a headless launch's checks (HeadlessAsync).
    async Task<LaunchResult> ReopenAsync(string id, Guid key, LaunchResult refused, bool input, string peer, bool fleet, bool worker,
        Func<Guid, Action<string>?>? prepare, Func<string?>? dispatch, CancellationToken ct)
    {
        slotProofs.TryRemove(key, out var proof);
        if (options.Headless is not { Composed: true } headless || options.HeadlessOn?.Invoke() != true) { return refused; }
        var (kept, why) = headless.Reopenable(id);
        if (kept is null) { log($"launch {Short(key)}: session {Short(id)} not reopened headless ({why})"); return refused; }
        // #10372 review (Jvzvx): a reopen still owned by its live caller is not taken over.
        if (reopening.ContainsKey(kept.Key)) { log($"launch {Short(key)}: session {Short(id)} not reopened headless (its reopen is in progress)"); return refused; }
        if (input) { return Refused("a headless reopen carries no prompt or attachments; send them once it has started"); }
        var agentPrincipal = fleet || peer.StartsWith("agent:", StringComparison.Ordinal) ? peer : null;
        var agent = agentPrincipal is not null || worker;
        string? Unsettled() => dispatch?.Invoke() ?? (Approved(kept.Directory, ct) is not { } workspace ? "workspace"
            : agent && (options.AgentExcludedWorkspace?.Invoke(workspace.Label) == true || InExcluded(kept.Directory)) ? "scope" : null);
        if (Unsettled() is { } unsettled) { return Refused(unsettled); }
        if (!kept.AllowAll && !headless.AnswersPermissions) { return Refused(AskCannotAnswer); }
        var account = await CheckAgentAccount(key, "copilot", ct);
        if (account.Account.Refusal is { } noAccount) { return AccountRefused(key, noAccount); }
        Func<string?>? proofFresh = null;
        if (proof is not null)
        {
            SlotProof proved;
            try { proved = await proof(ct); }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {Short(key)}: the slot proof failed: {e.GetType().Name}"); proved = new("unavailable"); }
            if (proved.Refusal is { } unproven) { return agentPrincipal is null ? Refused(unproven) : RefuseAudited(key, agentPrincipal, unproven, "the slot proof refusal"); }
            proofFresh = proved.StillFresh;
        }
        if (Unsettled() is { } unsettledNow) { return Refused(unsettledNow); }
        if (ct.IsCancellationRequested) { return Refused(Withdrawn); }
        string? Held() => HeldBy(id);
        if (Held() is { } holder) { log($"launch {Short(key)}: session {Short(id)} not reopened headless, {holder}"); return Refused(HeldPrefix + holder); }
        Action<string>? auditRegistered = null;
        if (prepare is not null && (auditRegistered = prepare(Guid.NewGuid())) is null) { return Refused("the launch audit could not be written durably"); }
        var depth = agentPrincipal is not null ? 1 : kept.Depth;
        var (role, sessionRole, displayRole, agentOrigin) = (provenance.RoleKept(id), provenance.SessionRoleKept(id), provenance.DisplayRoleKept(id), provenance.AgentOriginKept(id));
        try { provenance.Preparing(key, id, fleet || worker ? "fleet" : null, role, depth: depth, sessionRole: sessionRole, displayRole: displayRole, agentOrigin: agentOrigin, headless: true, supersedesFleet: fleet || worker, agentCaller: agent, fresh: true, takesOver: kept.Key); }
        catch (InvalidOperationException e) { log($"launch {Short(key)}: session {Short(id)} not reopened headless ({e.Message})"); return Refused("the launch record could not be written"); }
        string? adoptHolder = null;
        reopening[key] = 0; // recovery must not resume a reopen its live caller owns
        if (headless.Reopen(key, kept with { Depth = depth }, () => adoptHolder = Held()) is { } notAdopted)
        {
            provenance.AbandonUnbound(key); reopening.TryRemove(key, out _);
            log($"launch {Short(key)}: session {Short(id)} not reopened headless ({notAdopted})");
            return adoptHolder is not null && notAdopted == adoptHolder ? Refused(HeldPrefix + adoptHolder) : refused;
        }
        // A source taken over (a reopen left unfinished): its record is abandoned, so it reaches no later adopt.
        try { if (provenance.AbandonUnbound(kept.Key)) { credentials?.AbandonUnnamed(Provisional(kept.Key)); } }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { }
        var launched = new LaunchedWith { Agent = "copilot", Resume = id, Cwd = kept.Directory, Model = kept.Model, Permissions = kept.AllowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask };
        string? failed = null;
        try { failed = await ResumeOneAsync(headless, kept with { Key = key, Depth = depth }, "reopened after its keeper ended", ct, Held, account, () => Unsettled() ?? proofFresh?.Invoke(), keepHeld: true, liveReopen: true); }
        finally { reopening.TryRemove(key, out _); AfterReopenReleased?.Invoke(key); if (failed is not null && !failed.StartsWith(HeldPrefix, StringComparison.Ordinal) && provenance.AbandonUnbound(key)) { RequestFailed?.Invoke(key); } }
        if (failed is not null) { return failed.StartsWith(HeldPrefix, StringComparison.Ordinal) ? Refused(failed) : new(LaunchOutcome.Failed, failed); }
        var registering = FollowHeadless(key, id, peer, launched, auditRegistered);
        var waited = await Task.WhenAny(registering, Task.Delay(options.RegistrationWait, options.Time, CancellationToken.None));
        return waited == registering ? await registering
            : new(LaunchOutcome.Unconfirmed, $"session {Short(id)} was reopened headless, but it had not registered after {options.RegistrationWait.TotalSeconds:0} s; check the host log") { Session = id, Launched = launched };
    }

    bool KeeperAlive(IHeadlessLauncher headless, Guid key)
    {
        try { return headless.KeeperAlive(key); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {Short(key)}: its keeper could not be read ({e.GetType().Name})"); return false; }
    }

    // After a restart: a launch whose keeper still runs but had not named its session yet. Followed (each PollInterval, within FollowFor) until
    // the keeper names it, then bound as any recovered launch; its keeper gone, or FollowFor past, it is given up as one that named nothing.
    async Task FollowUnnamedAsync(IHeadlessLauncher headless, Guid key)
    {
        var until = options.Time.GetUtcNow() + options.FollowFor;
        try
        {
            while (true)
            {
                await Task.Delay(options.PollInterval, options.Time);
                if (!provenance.Unfinished(key)) { return; }
                string? session = null;
                try { session = headless.Named(key); }
                catch (Exception e) when (e is not OutOfMemoryException) { log($"launch {Short(key)}: its launch could not be read ({e.GetType().Name})"); }
                if (session is not null) { _ = FollowHeadless(key, session, null, null, null); return; }
                if (!KeeperAlive(headless, key) || options.Time.GetUtcNow() >= until) { break; }
            }
            log($"launch {Short(key)}: a headless launch left unfinished by a restart named no session; its launch record is given up");
            provenance.AbandonUnbound(key);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { log($"launch {Short(key)}: a headless launch left unfinished by a restart could not be followed ({e.GetType().Name}); its record is kept"); }
    }

    // H2: the provisional session an unnamed headless credential is issued under. Made from the launch's key but never a session id an
    // agent gives (those are dashed UUIDs), so a caller choosing its request id cannot make Prepare's one-per-session rule revoke a live
    // session's credential.
    internal static string Provisional(Guid key) => "h" + key.ToString("N");

    // H2: the credential answers only inside the keeper's tree from its spawn on, and only once the keeper has named its session.
    void BindCredential(Guid key, int pid, DateTimeOffset startedAt, string? provisional = null)
    {
        try { credentials?.Bind(provisional ?? Provisional(key), pid, startedAt); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        { log($"launch {Short(key)}: the agent credential could not be bound to the keeper: {e.GetType().Name}"); }
    }

    // The keeper's commit names the credential once. A save that fails leaves the token unnamed and still nameable (NameLaunched is atomic),
    // so the naming is retried (#7509 gpt P2), backing off, until it names, finds nothing to name, or the token's commit window has passed.
    // The first attempt is made at once, before this returns.
    void NameCredential(Guid key, string session)
    {
        if (credentials is null) { return; }
        _ = NameWithRetryAsync(key, session);
    }

    static readonly TimeSpan NamingWindow = TimeSpan.FromSeconds(110), NamingFirstRetry = TimeSpan.FromMilliseconds(100), NamingMaxRetry = TimeSpan.FromSeconds(5);

    async Task NameWithRetryAsync(Guid key, string session, string? provisional = null)
    {
        var (delay, left) = (NamingFirstRetry, NamingWindow);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (credentials!.NameLaunched(provisional ?? Provisional(key), session) == false)
                { log($"launch {Short(key)}: headless session {Short(session)} has no agent credential to name (none issued, expired or named)"); }
                return;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            { log($"launch {Short(key)}: the agent credential could not be named (attempt {attempt}): {e.GetType().Name}"); }
            // Unawaited: anything else is a bug, logged here and not retried, never left unobserved.
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log($"launch {Short(key)}: the agent credential could not be named: {e.GetType().Name}; not retried");
                return;
            }
            if (left <= TimeSpan.Zero)
            {
                log($"launch {Short(key)}: headless session {Short(session)} was left with no agent credential: naming kept failing");
                return;
            }
            try { await Task.Delay(delay, options.Time); }
            catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException) { return; }
            left -= delay;
            delay = delay * 2 > NamingMaxRetry ? NamingMaxRetry : delay * 2;
        }
    }

    // A headless launch given up: its credential (H2) is dead too, revoked by its launch whether it is named yet or not, in one step under the
    // store's lock. An unnamed-only drop would miss one named already (the keeper committed, then its session was never bound, or a naming
    // racing this give-up) and leave it valid for days; a naming after this finds nothing to name.
    void DropCredential(Guid key, string why, string? provisional = null)
    {
        try { credentials?.RevokeLaunch(provisional ?? Provisional(key), why); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        { log($"launch {Short(key)}: the unnamed agent credential could not be given up: {e.GetType().Name}"); }
    }

    // The keeper named this session: followed until it registers from a process under that keeper (IHeadlessLauncher.Owns; a console launch's
    // starter proves its own), then bound, only while the launch's record is still unbound, and registered. The record given up meanwhile
    // ends the follow; not seen within FollowFor, the record is given up. principal null: a recovery after a restart, which binds only.
    async Task<LaunchResult> RegisterHeadlessAsync(Guid key, string session, string? principal, LaunchedWith? launched, Action<string>? auditRegistered)
    {
        const string Ended = "the headless launch was given up before its session registered";
        // Settled by another follower: bound to this session already (a replay racing the recovery), or given up.
        LaunchResult Settled() => provenance.BoundTo(key, session) ? new(LaunchOutcome.Started) { Session = session, Launched = launched } : new(LaunchOutcome.Unconfirmed, Ended);
        var until = options.Time.GetUtcNow() + options.FollowFor;
        SessionProcess bound;
        while (true)
        {
            if (!provenance.Unfinished(key)) { return Settled(); }
            try { await source.RefreshAsync(); } catch (Exception) { }
            if (source.Get(session) is not null && source.ProcessOf(session) is { StartedAt: not null } process && options.Headless!.Owns(key, process))
            { bound = process; break; }
            if (options.Time.GetUtcNow() >= until)
            {
                if (provenance.AbandonUnbound(key))
                {
                    DropCredential(key, "its headless session was never seen registering");
                    log($"launch {Short(key)}: headless session {Short(session)} was not seen registering; its launch record is given up");
                    RequestFollowingEnded?.Invoke(key, null);
                }
                return new(LaunchOutcome.Unconfirmed, "the headless session was not seen registering; check the host log") { Session = session, Launched = launched };
            }
            await Task.Delay(options.PollInterval, options.Time);
        }
        if (!provenance.BindUnfinished(key, session, bound)) { return Settled(); }
        if (principal is null || launched is null)
        {
            log($"launch {Short(key)}: headless session {Short(session)} recovered after a restart (pid {bound.Id})");
            return new(LaunchOutcome.Started) { Session = session };
        }
        try { options.RecordOwner?.Invoke(session, principal, bound.StartedAt!.Value); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch: the owner record writer could not note session {Short(session)}: {e.Message}"); }
        try { SessionStarted?.Invoke(session, launched); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch: the restore record could not note session {Short(session)}: {e.Message}"); }
        try { SessionOwned?.Invoke(session, principal); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch: the owner record could not note session {Short(session)}: {e.Message}"); }
        lock (pendingGate) { headlessRegistering[key] = bound; }
        try
        {
            // Inside the registration scope, so the terminal audit's FirstRegisteredLaunch sees the process the keeper bound.
            auditRegistered?.Invoke(session);
            RequestRegistered?.Invoke(key, session);
        }
        finally { lock (pendingGate) { headlessRegistering.Remove(key); } }
        var started = new LaunchResult(LaunchOutcome.Started) { Session = session, Launched = launched };
        PublishStatus(principal, key, "started", started);
        log($"launch {Short(key)}: headless session {Short(session)} registered (pid {bound.Id})");
        return started;
    }

    string NotOffered(string cause, string? value, IReadOnlyList<string> offered, string? agent = null)
    {
        var choices = offered.Count == 0 ? "only its own default" : string.Join(", ", offered);
        var shown = Limits.KeepStart(choices, 512)!;
        if (shown != choices) { shown += $"... (see launch.options for all {offered.Count} choices)"; }
        var machine = Limits.KeepStart(LaunchProtocol.Flatten(options.MachineName), 64);
        var requested = cause == "workspace" ? "" : $": '{Limits.KeepStart(value, 64)}'";
        return $"{cause} not offered by {machine}{requested}{(agent is null ? "" : $" for {agent}")}; it offers {shown}";
    }

    // agent-ha-bridge's Resolve-DaemonRequestedLaunch: what the request names, against what this
    // machine offers, with its defaults filling what the request leaves out.
    // worker: an ungranted fleet launch (restrictions off), whose workspace may also be an existing folder by full path (#9067, owner u74 C1).
    (Plan?, string?) Settle(LaunchRequest r, Resolved resolved, bool worker, out string? code)
    {
        code = null;
        var o = resolved.Options;
        Launcher? launcher;
        ResumeEntry? resume = null;
        WorkspaceConfig? workspace = null;
        string directory;
        string where;
        if (r.Transfer is { } transfer)
        {
            if (!Config.Transfer.Receive) { return (null, "bringing sessions from other machines is turned off here (launch.transfer.receive in the host's config)"); }
            if (options.Transfers is null || options.TransferStaging is null) { return (null, "this host cannot bring sessions from other machines"); }
            if (options.Transfers.Unavailable is { } unavailable) { return (null, unavailable); }
            // The launcher it resumes in is named by the client, from the other machine's list,
            // and checked against the bundle once it is here.
            launcher = r.Agent is { } named ? Launchers.Find(named) : null;
            if (launcher is null || !resolved.Executables.ContainsKey(launcher.Id))
            {
                return (null, r.Agent is null ? "name the agent that resumes it, as the other machine lists it" : $"{launcher?.Label ?? r.Agent} is not installed here, so that session can't be resumed here");
            }
            if (o.Workspaces.Count == 0) { return (null, "no workspace is approved on this machine yet; approve one at the machine (agent-bridge-host workspace add <folder>)"); }
            workspace = Config.Workspaces.FirstOrDefault(w => w.Label == r.Workspace && o.Workspaces.Any(x => x.Label == w.Label));
            if (workspace is null) { return (null, NotOffered("workspace", r.Workspace, [.. o.Workspaces.Select(w => w.Label)])); }
            if (Folders.Physical(workspace.Path) is not { } physical) { return (null, "Launch refused: select a currently configured workspace."); }
            directory = physical;
            where = workspace.Label;
        }
        else if (r.Resume is { } resumeId)
        {
            resume = resolved.Resumable.FirstOrDefault(e => string.Equals(e.Id, resumeId, StringComparison.OrdinalIgnoreCase));
            // Checked under the resume's hold (#8616): another profile's host may have archived it since this one's list was read.
            if (resume is { Agent: AgentKind.Copilot } && !Directory.Exists(Path.Combine(options.CopilotHome, "session-state", resume.Id)))
            {
                resumable.Forget();
                resume = null;
            }
            if (resume is null)
            {
                return (null, source.Get(resumeId) is not null || Starting(resumeId)
                    ? "that session is already running; two agents on one session would corrupt it"
                    : $"No resumable session '{Limits.KeepStart(resumeId, 64)}' on this machine; it is not on its resume list");
            }
            launcher = Launchers.Find(r.Agent ?? resume.Launcher);
            // #9584 review: a resume by id lists only its own session, unlabelled, so the title is the list's bounded label, never the raw summary.
            var title = o.Resumable.FirstOrDefault(x => x.Id == resume.Id)?.Title ?? Title(resume, prefixed: false);
            if (launcher is null || !resolved.Executables.ContainsKey(launcher.Id))
            {
                return (null, $"{launcher?.Label ?? r.Agent} is not installed here, so that session can't be resumed");
            }
            if (launcher.Kind != resume.Agent)
            {
                var theirs = Launchers.Find(resume.Launcher)?.Label ?? resume.Agent.ToString();
                return (null, $"'{title}' is a {theirs} session, so it resumes in {theirs}, not {launcher.Label}");
            }
            if (resume.Folder is not { } folder || Approved(folder) is null || Folders.Physical(folder) is not { } physical)
            {
                return (null, "Resume refused: the original directory must exist and be an approved workspace.");
            }
            directory = physical;
            where = title;
        }
        else
        {
            var agentId = r.Agent ?? o.Defaults.Agent;
            if (o.Agents.Count == 0) { return (null, "no agent is installed on this machine (Copilot, Agency, Claude or Codex)"); }
            launcher = Launchers.Find(agentId);
            if (launcher is null || !resolved.Executables.ContainsKey(launcher.Id))
            {
                return (null, NotOffered("agent", agentId, [.. o.Agents.Select(a => a.Id)]));
            }
            var label = r.Workspace ?? o.Defaults.Workspace;
            workspace = Config.Workspaces.FirstOrDefault(w => w.Label == label && o.Workspaces.Any(x => x.Label == w.Label));
            if (workspace is null && worker)
            {
                // Not a listed label: an existing folder by full path starts there, not as a workspace; anything else is an unknown name.
                if (!Folders.IsExistingPath(label) || Folders.Physical(label!) is not { } folder || options.IsSystemDirectory(folder))
                {
                    code = WorkspaceUnknownCode;
                    return (null, $"Unknown workspace '{Limits.KeepStart(label, 64)}': name a workspace this machine lists or the full path of a folder that exists");
                }
                // Exclusions stay (#9067): a folder inside a workspace the person excluded for agents is out of scope.
                if (InExcluded(folder)) { return (null, "scope"); }
                directory = folder;
                where = folder;
            }
            else
            {
                if (o.Workspaces.Count == 0)
                {
                    return (null, "no workspace is approved on this machine yet; approve one at the machine (agent-bridge-host workspace add <folder>)");
                }
                if (workspace is null) { return (null, NotOffered("workspace", label, [.. o.Workspaces.Select(w => w.Label)])); }
                if (Folders.Physical(workspace.Path) is not { } physical) { return (null, "Launch refused: select a currently configured workspace."); }
                directory = physical;
                where = workspace.Label;
            }
            if (launcher.NeedsPrompt && LaunchProtocol.Flatten(r.Prompt).Length == 0 && (r.Attachments?.Count ?? 0) == 0)
            {
                return (null, $"{launcher.Label} starts its session only on a first message; give it a prompt");
            }
        }

        // Codex with no hook setup record on this profile (a migrated profile never had one, #3648) would run
        // but could never report; refuse it by name instead of starting a session that ends unconfirmed (#3644).
        if (launcher.Kind == AgentKind.Codex && options.HooksNotSetUp?.Invoke(launcher.Id) == true) { return (null, CodexHooksMissing); }
        var agent = o.Agents.First(a => a.Id == launcher.Id);
        var profile = "";
        if (launcher.TakesProfile && agent.Profiles is { } profiles)
        {
            var asked = r.Profile ?? agent.Defaults?.Profile;
            if (asked is { Length: > 0 })
            {
                if (!profiles.Contains(asked, StringComparer.Ordinal)) { return (null, $"Unknown profile '{Limits.KeepStart(asked, 64)}'; this machine has {(profiles.Count == 0 ? "none" : string.Join(", ", profiles))}"); }
                profile = asked;
            }
        }
        string? Axis(string name, string? asked, string? configured, IReadOnlyList<string> offered, out string? why)
        {
            why = null;
            // Absent: the machine's default. "": the agent's own, over the machine's.
            var value = asked ?? configured ?? "";
            if (value.Length == 0) { return ""; }
            if (offered.Contains(value, StringComparer.Ordinal)) { return value; }
            why = name == "model" ? NotOffered(name, value, offered, launcher!.Label)
                : $"Unknown {name} '{Limits.KeepStart(value, 64)}' for {launcher!.Label}; it offers {(offered.Count == 0 ? "only its own default" : string.Join(", ", offered))}";
            return null;
        }
        var model = Axis("model", r.Model, agent.Defaults?.Model, agent.Models, out var badModel);
        if (model is null) { return (null, badModel); }
        var effort = Axis("effort", r.Effort, agent.Defaults?.Effort, agent.Efforts, out var badEffort);
        if (effort is null) { return (null, badEffort); }
        var context = Axis("context", r.Context, agent.Defaults?.Context, agent.Contexts, out var badContext);
        if (context is null) { return (null, badContext); }
        var allowAll = (r.Permissions ?? Config.Permissions) == LaunchProtocol.AllowAll;

        return (new Plan(launcher, resolved.Executables[launcher.Id], directory, workspace?.Label, workspace?.Isolate == true ? workspace : null, resume, where,
            profile, model, effort, context, allowAll, LaunchProtocol.Flatten(r.Prompt), r.Transfer, r.Role, r.CoordinatorRole, r.SessionRole, r.OneShot == true, r.DisplayRole, r.AgentScope, r.FleetName, r.Replaces, r.BypassBy), null);
    }

    // No account checker is a refusal, not a pass: production always wires one, and a launch must
    // not start on whatever login the CLI finds.
    async Task<LaunchAccount> CheckAccount(Guid key, CancellationToken ct)
    {
        if (launchAccount is null) { return LaunchAccount.Refuse("this host has no way to check the Copilot account, so no Copilot session was started"); }
        try { return await launchAccount.CheckAsync(Config.CopilotAccount, Config.CopilotAuth, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log($"launch {Short(key)}: the account check failed: {e.GetType().Name}");
            return LaunchAccount.Refuse("could not check the account; no Copilot session was started");
        }
    }

    // #9088: a Copilot account refusal carries its own code and is logged with its cause, never "policy" with none.
    // The cause never echoes the token: it names a login or host only when the value has that shape.
    LaunchResult AccountRefused(Guid key, string why)
    {
        log($"launch {Short(key)}: refused reason={CopilotAccountCode} cause={why}");
        return Refused(why, CopilotAccountCode);
    }

    // The account every Copilot-family path starts under: launch.agents.<agent>.account, else COPILOT_GITHUB_TOKEN checked against
    // launch.copilotAccount (P1 on #7183). An unread launch section refuses rather than fall back to the user-level token (Q16 on #10114).
    async Task<(LaunchAccount Account, bool Login)> CheckAgentAccount(Guid key, string agent, CancellationToken ct) => Config.Unread
        ? (LaunchAccount.Refuse("this host's launch settings could not be read, so the account they choose is unknown; no Copilot session was started"), false)
        : Config.Agent(agent).Account switch
    {
        { Token: { } name } => (await CheckNamedToken(key, agent, name, Config.CopilotAccount, ct), false),
        { Login: true } => (new LaunchAccount(null, null), true),
        _ => (await CheckAccount(key, ct), false),
    };

    // The child's token, or none so an inherited one never overrides the stored login; `login` also clears GH_TOKEN and GITHUB_TOKEN.
    static void ApplyAccount(IDictionary<string, string?> environment, LaunchAccount account, bool login)
    { environment[CopilotLaunchAccount.Variable] = account.Token; if (login) { environment["GH_TOKEN"] = null; environment["GITHUB_TOKEN"] = null; } }

    // A `login` source on Claude or Codex clears, in the child only, what each reads ahead of its stored login (agent-accounts.md).
    static void ClearLoginOverrides(IDictionary<string, string?> environment, AgentKind kind)
    { foreach (var name in kind == AgentKind.Claude ? ClaudeLoginOverrides : kind == AgentKind.Codex ? CodexLoginOverrides : []) { environment[name] = null; } }

    static readonly string[] CodexLoginOverrides = ["OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN", "OPENAI_FEDERATION_RULE_ID", "OPENAI_IDENTITY_TOKEN_FILE", "OPENAI_IDENTITY_TOKEN_SOURCE", "OPENAI_SPIFFE_AUDIENCE", "OPENAI_SPIFFE_ID"];
    static readonly string[] ClaudeLoginOverrides = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY"];

    // settings.json env or apiKeyHelper would bill ahead of a Claude `login` source (Q23 on #10114); managed settings are out of scope.
    string? ClaudeSettingsOverride(string directory)
    {
        foreach (var file in new[] { Path.Combine(options.ClaudeHome, "settings.json"), Path.Combine(directory, ".claude", "settings.json"),
            Path.Combine(directory, ".claude", "settings.local.json") }.Where(File.Exists))
        {
            string? found;
            try { using var doc = JsonDocument.Parse(File.ReadAllText(file), new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); var root = doc.RootElement;
                found = root.ValueKind != JsonValueKind.Object ? "cannot be read" : root.TryGetProperty("apiKeyHelper", out _) ? "sets apiKeyHelper"
                    : root.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object && env.EnumerateObject().Select(p => p.Name)
                        .FirstOrDefault(n => ClaudeLoginOverrides.Contains(n, StringComparer.OrdinalIgnoreCase)) is { } name ? $"sets {name}" : null; }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { found = "cannot be read"; }
            if (found is not null) { return $"{file} {found}, which would bill ahead of the `login` account source; remove it at the machine"; }
        }
        return null;
    }

    // launch.agents.<agent>.account names a token (docs/design/agent-accounts.md): it must be listed in launch.tokens for copilot
    // or agency (both run the Copilot CLI), saved in this user's credential store, and pass the identity check against its
    // expectedLogin, else fallbackLogin (launch.copilotAccount, for copilot and Agency alike: a profile is not an account). The
    // value is read here, only into the child's environment, and never logged or kept.
    async Task<LaunchAccount> CheckNamedToken(Guid key, string agent, string name, string? fallbackLogin, CancellationToken ct)
    {
        if (Config.Tokens.FirstOrDefault(t => t.Name == name) is not { } listed || listed.Agent is not ("copilot" or "agency"))
        { return LaunchAccount.Refuse($"launch.agents.{agent}.account names token '{AgentToken.LogName(name)}', which is not a token listed for copilot or agency in launch.tokens; no Copilot session was started"); }
        if (options.TokenStore is not { } store) { return LaunchAccount.Refuse($"token '{AgentToken.LogName(name)}' needs Windows' credential store, which this host does not have; no Copilot session was started"); }
        if (launchAccount is null) { return LaunchAccount.Refuse("this host has no way to check the Copilot account, so no Copilot session was started"); }
        string? value;
        try { value = store.Read(listed.Target); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log($"launch {Short(key)}: reading token '{AgentToken.LogName(name)}' failed: {e.GetType().Name}");
            return LaunchAccount.Refuse($"could not read token '{AgentToken.LogName(name)}' from this user's credential store; no Copilot session was started");
        }
        if (string.IsNullOrWhiteSpace(value)) { return LaunchAccount.Refuse($"token '{AgentToken.LogName(name)}' is listed but missing or not a valid token in this user's credential store; no Copilot session was started"); }
        try { return await launchAccount.CheckTokenAsync(name, value, listed.ExpectedLogin ?? fallbackLogin, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log($"launch {Short(key)}: the account check for token '{AgentToken.LogName(name)}' failed: {e.GetType().Name}");
            return LaunchAccount.Refuse($"could not check the account for token '{AgentToken.LogName(name)}'; no Copilot session was started");
        }
    }

    LaunchResult RefuseAgentWorktree(Guid key, string principal, string reason)
    {
        log($"launch {Short(key)}: agent worktree refused: {reason}");
        return RefuseAudited(key, principal, reason, "the agent worktree refusal", WorkspaceCode);
    }

    // Recorded through the agent refusal audit before the start turn is let go; a refusal that cannot be recorded says so.
    // A recorded refusal carries the given fixed code; an unrecorded one never does, so it stays audit-unavailable.
    LaunchResult RefuseAudited(Guid key, string principal, string reason, string what, string? code = null)
    {
        bool recorded = false;
        try { recorded = options.AgentWorktreeRefusalAudit?.Invoke(key, principal, reason) == true; }
        catch (Exception e) { log($"launch {Short(key)}: refusal audit failed: {e.GetType().Name}"); }
        return !recorded ? Refused($"{reason} auditUnwritable: {what} could not be recorded.") : code is null ? Refused(reason) : Refused(reason, code);
    }

    async Task<string?> DiscardWorktreeAsync(WorktreeResult made, Guid key)
    {
        try { return await Task.Run(() => Worktrees.DiscardCreated(made, key)); }
        catch (Exception e)
        {
            log($"launch {Short(key)}: refused worktree cleanup failed: {e.GetType().Name}");
            return "Its cleanup could not be completed safely.";
        }
    }

    // S3: a dispatch check asked while a launch waits is a look, not the decision to start: a route that records its decisions
    // (FleetRoleLaunchAdapter) records a refusal but no allowed row for it, so a launch queued for minutes adds no audit rows.
    // The check is synchronous, so the mark is exact for the call it wraps.
    [ThreadStatic] static bool waitingLook;
    public static bool WaitingLook => waitingLook;
    public static string? LookWhileWaiting(Func<string?> dispatch)
    {
        var outer = waitingLook;
        waitingLook = true;
        try { return dispatch(); }
        finally { waitingLook = outer; }
    }

    // #5551: an agent's launch takes a start turn, first in, first out, and keeps it while a trust or Bypass Permissions question or
    // held discovery would have made it busy, so later ones stay behind it; at its queue deadline it fails queue-timeout, nothing
    // started. A person's launch takes the slot alone and is still told busy. Returns holding `starting` unless it returns an outcome.
    // S3: while it waits, queued or holding its turn, dispatch is asked again every PollInterval; a refusal (grant revoked, credential
    // ended, policy, kill switch) settles it refused at once and gives up its place, nothing started.
    async Task<(LaunchStartQueue.Turn? Turn, LaunchResult? Outcome)> TakeTurnAsync(Plan plan, Guid key, bool agent, Func<string?>? dispatch, CancellationToken ct,
        StrongBox<Func<TimeSpan>?>? budget = null)
    {
        if (!agent) { await starting.WaitAsync(ct); return (null, null); }
        var began = options.Time.GetTimestamp();
        var until = options.Time.GetUtcNow() + Config.QueueWait;
        // The sooner of the wall-clock deadline and the budget by elapsed time, so a clock set back never lengthens the wait.
        TimeSpan Left() { var (wall, spent) = (until - options.Time.GetUtcNow(), Config.QueueWait - options.Time.GetElapsedTime(began)); return wall < spent ? wall : spent; }
        // S3 row 3: the slot proof (StartAsync) is bounded by what is left of this deadline, which wins over the proof.
        if (budget is not null) { budget.Value = Left; }
        var timedOut = new LaunchResult(LaunchOutcome.Failed, "queue-timeout") { Code = "queue-timeout" };
        // A check that throws is refused as the slot's own throw is (RunAsync), but here as a proven no-start that gives up its place.
        LaunchResult? Lost()
        {
            string? denied;
            try { denied = dispatch is null ? null : LookWhileWaiting(dispatch); }
            catch (Exception e)
            {
                log($"launch {Short(key)}: the dispatch check failed while waiting to start: {e.GetType().Name}");
                return Refused("the machine couldn't start the session", StartFailedCode);
            }
            if (denied is null) { return null; }
            log($"launch {Short(key)}: refused while waiting to start: {denied}");
            return Refused(denied);
        }
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var entering = queue.EnterAsync(key, until, leave.Token);
        if (!entering.IsCompleted) { log($"launch {Short(key)}: queued at position {queue.Position(key)?.Position}"); }
        LaunchResult? lost = null;
        var admitted = false;
        try
        {
            while (!entering.IsCompleted && lost is null)
            {
                await Task.WhenAny(entering, Task.Delay(options.PollInterval, options.Time, leave.Token));
                if (!entering.IsCompleted) { lost = Lost(); }
            }
            admitted = lost is null;
        }
        finally
        {
            // Every other way out gives up its place, and a turn granted meanwhile is handed straight on.
            if (!admitted)
            {
                leave.Cancel();
                if (entering.IsCompletedSuccessfully) { entering.Result.Dispose(); }
            }
        }
        if (lost is not null) { return (null, lost); }
        leave.Cancel();
        LaunchStartQueue.Turn turn;
        try { turn = await entering; }
        catch (LaunchQueueException e) { return (null, e.Code == "queue-full" ? new(LaunchOutcome.Refused, e.Code) { Code = e.Code } : timedOut); }
        // The deadline bounds the wait for the slot too, and is checked again once it is held: nothing starts past it.
        using var expiry = new CancellationTokenSource(TimeSpan.FromTicks(Math.Max(0, Left().Ticks)), options.Time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
        // The slot is waited for a look at a time, so a launch holding its turn behind another's start is rechecked too.
        async Task<LaunchResult?> SlotAsync()
        {
            using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(bounded.Token);
            var acquiring = starting.WaitAsync(giveUp.Token);
            try
            {
                while (!acquiring.IsCompleted)
                {
                    await Task.WhenAny(acquiring, Task.Delay(options.PollInterval, options.Time, giveUp.Token));
                    if (acquiring.IsCompleted || Lost() is not { } refused) { continue; }
                    giveUp.Cancel();
                    // Acquired in the same moment: let it go again.
                    try { await acquiring; starting.Release(); }
                    catch (OperationCanceledException) { }
                    return refused;
                }
                await acquiring;
                return null;
            }
            finally { giveUp.Cancel(); }
        }
        try
        {
            for (var told = false; ; told = true)
            {
                if (!told && starting.CurrentCount == 0) { log($"launch {Short(key)}: waiting to start: another launch is starting"); }
                if (await SlotAsync() is { } refusedAtSlot) { turn.Dispose(); return (null, refusedAtSlot); }
                var question = BusyReason() is not null;
                var late = Left() <= TimeSpan.Zero;
                if (!late && !question && HeldFor(plan) is null) { return (turn, null); }
                starting.Release();
                if (late) { turn.Dispose(); return (null, timedOut); }
                if (Lost() is { } refused) { turn.Dispose(); return (null, refused); }
                if (!told) { log($"launch {Short(key)}: waiting to start: {(question ? "a launched agent is asking a startup question" : "session discovery is held")}"); }
                await Task.Delay(options.PollInterval, options.Time, bounded.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { turn.Dispose(); return (null, timedOut); }
        catch { turn.Dispose(); throw; }
    }

    async Task<LaunchResult> StartAsync(Plan plan, Claim? claim, Guid key, string principal, StrongBox<bool> handed, FetchedBundle? fetched, CancellationToken ct = default, bool restoring = false, string? agentPrincipal = null,
        Func<Guid, Action<string>?>? prepare = null, bool fleet = false, Func<string?>? dispatch = null, IReadOnlyList<string>? mcpProfiles = null, bool worker = false)
    {
        Pending follow = null!;
        Pending? preparing = null;
        LaunchedWith launched;
        var queueLeft = new StrongBox<Func<TimeSpan>?>();
        var holding = await ResumingHoldAsync(plan.Resume?.Id, ct);
        using var resumingHold = holding.Hold;
        if (holding.Refused is { } unheld) { RequestNotStarted?.Invoke(key); return Refused(unheld); }
        var (turn, early) = await TakeTurnAsync(plan, key, agentPrincipal is not null, dispatch, ct, queueLeft);
        // queue-full, queue-timeout or refused while waiting: a proven no-start, which settles a role launch's reservation (FleetRoleLaunchAdapter).
        if (early is not null) { RequestNotStarted?.Invoke(key); return early; }
        string? reservation = null, reserved = null;
        WorktreeResult? created = null;
        try
        {
            if (dispatch?.Invoke() is { } denied) { return Refused(denied); }
            var isolatedAgency = plan.Launcher.Id == "agency" && (agentPrincipal is not null || plan.Resume is { } resumed && provenance.AgentOriginKept(resumed.Id));
            if (mcpProfiles is not null && !isolatedAgency) { return Refused("mcpProfiles requires an Agency fleet launch; nothing was started"); }
            IReadOnlyList<string>? appliedProfiles = null;
            // Checked again: agent-ha-bridge may have started while this one waited its turn.
            if (probe.Active() is { } active) { return Refused(active); }
            if (BusyReason() is { } busy) { return new LaunchResult(LaunchOutcome.Busy, busy) { Trust = BusyQuestion() }; }
            // And the session to resume, which another press may have resumed while this one
            // waited: two agents on one transcript would corrupt it.
            // Its keeper first (Copilot review, #8484): a headless session is running too, and its refusal says how to open it.
            if (plan.Resume is { } owned && Owned(owned.Id) is { } ownedRefusal) { return ownedRefusal; }
            if (plan.Resume is { } again && (source.Get(again.Id) is not null || Starting(again.Id)))
            {
                return Refused("that session is already running; two agents on one session would corrupt it");
            }
            // Or whose agent's discovery became held meanwhile. And a new Codex session, which is
            // bound to its launch as the first new Codex session to appear: with Codex's
            // discovery held, one that was running unseen could appear first and be taken for it.
            if (HeldFor(plan) is { } held) { return new LaunchResult(LaunchOutcome.Busy, HeldReason(held)); }
            // The one exception (#4318): a fleet worker resumed in place keeps its own worktree. FleetResume is the only caller
            // that sets restoring and fleet together, and it has checked the session is one the host's record shows a fleet launch.
            var fleetResume = fleet && restoring && plan.Resume is not null && plan.Transfer is null;
            // Owner, Dec 13 16:24 (Phase 1): an ungranted fleet worker may start new in an approved plain workspace, as a person's launch does.
            // No worktree is made there, so none is checked; a grant's and every other agent launch still needs a fresh isolated worktree.
            var plainWorker = worker && plan.Isolated is null && plan.Resume is null && plan.Transfer is null;
            // Owner (Dec 15, Phase 1): an ungranted fleet launch may also reopen a stored session in its own folder, which Settle has held to an
            // approved workspace and the check above to one that is not live.
            var workerResume = worker && plan.Resume is not null && plan.Isolated is null && plan.Transfer is null;
            if (agentPrincipal is not null && !fleetResume && !plainWorker && !workerResume && (plan.Isolated is null || plan.Resume is not null || plan.Transfer is not null))
            {
                return RefuseAgentWorktree(key, agentPrincipal, "Agent launches require a fresh isolated worktree; existing sessions and trees cannot be reused.");
            }
            // Read once, so the arguments checked are the ones passed. A restore opens idle: extra
            // arguments carrying a prompt would submit one with nobody pressing Continue (Copilot on
            // #837), so it is refused before anything is made, and stays offered.
            var extras = Config.Agent(plan.Launcher.Id).ExtraArgs;
            if (plan.OneShot && extras.Count > 0)
            { return Refused("oneShot does not accept configured extraArgs, which could override non-interactive mode"); }
            if (restoring && Launchers.PromptFlag(plan.Launcher) is var flag && extras.Contains(flag, StringComparer.Ordinal))
            {
                return Refused($"{plan.Launcher.Label}'s extraArgs in the host's config carry {flag}, which would start the restored session with a prompt; resume it from Launch");
            }
            // And with its recorded permission mode: only options on the agent's allowlist, with their
            // values in the expected form, are passed on (Engineering's ruling on #837). The reason,
            // logged, names the option and never a value.
            if (restoring && Launchers.RestoreRefusal(plan.Launcher, extras) is { } refusal)
            {
                return Refused($"{plan.Launcher.Label}'s extraArgs in the host's config hold {refusal}, which a restore does not pass on (only options known to start no prompt and widen no permission); resume it from Launch");
            }

            // Before a worktree or a process exists (#1518): a Copilot session spends the account of the
            // token it is handed, so one that is missing, rejected or the wrong account is refused here and
            // never falls back to a stored login. Agency wraps the Copilot CLI and gets the same account; a profile
            // is not an account and never picks or implies one (owner P0, Dec 13 19:33).
            var accountSource = Config.Agent(plan.Launcher.Id).Account;
            var copilotFamily = plan.Launcher.Kind == AgentKind.Copilot;
            if (accountSource is { Token: { } named } && !copilotFamily)
            { return Refused($"launch.agents.{plan.Launcher.Id}.account names token '{named}', but only Copilot and Agency take a token in this release; {plan.Launcher.Label} uses its own sign-in"); }
            // Extras that switch the Codex provider would bill another key despite the login (Copilot review on #10114).
            if (accountSource is { Login: true } && plan.Launcher.Kind == AgentKind.Codex
                && extras.Any(e => e.Contains("model_provider", StringComparison.OrdinalIgnoreCase) || e == "--oss" || e.StartsWith("--local-provider", StringComparison.Ordinal)))
            { return Refused($"launch.agents.{plan.Launcher.Id}.extraArgs switch the model provider, which would bypass its `login` account source; remove them at the machine"); }
            if (accountSource is { Login: true } && plan.Launcher.Kind == AgentKind.Claude && ClaudeSettingsOverride(plan.Directory) is { } settingsWhy) { return Refused(settingsWhy); }
            LaunchAccount? copilotAccount = null; var copilotLogin = false;
            if (copilotFamily)
            {
                (copilotAccount, copilotLogin) = await CheckAgentAccount(key, plan.Launcher.Id, ct);
                if (copilotAccount.Refusal is { } why) { return AccountRefused(key, why); }
            }

            // A worker launched for a role keeps only the MCP servers launch.workerMcp lists for it
            // (#1525). Only the direct copilot launcher: Agency is already narrowed by --profile-only,
            // and a launch with no role is a person's. Counts only are logged, never names.
            if (plan.Role is { } role && plan.Launcher.Id == "copilot")
            {
                var mcp = WorkerMcp.For(options.CopilotHome, Config.WorkerMcp, role);
                if (mcp.Refusal is { } mcpWhy) { return Refused(mcpWhy); }
                extras = [.. extras, .. mcp.Arguments];
                log($"launch {Short(key)}: worker role MCP: {mcp.Disabled} of the person's servers disabled, {mcp.Kept} kept");
            }

            var directory = plan.Directory;
            string? worktree = null;
            if (plan.Isolated is { } isolated)
            {
                var made = await Task.Run(() => Worktrees.Create(directory, Config, options.LocalNow, new HeldWorktreeUsage(source, options.WorktreeUsage), m => log($"launch {Short(key)}: worktree: {m}"), launchRequest: agentPrincipal is null ? null : key));
                created = agentPrincipal is not null ? made : null;
                if (agentPrincipal is not null)
                {
                    string? worktreeRefusal;
                    try
                    {
                        worktreeRefusal = options.AgentWorktreeCheck is { } check ? check(isolated, made, plan.Launcher.Id)
                            : "This host has no agent worktree check; nothing was started.";
                    }
                    catch (Exception e)
                    {
                        log($"launch {Short(key)}: agent worktree check failed: {e.GetType().Name}");
                        worktreeRefusal = "The agent worktree check could not be completed; nothing was started.";
                    }
                    if (worktreeRefusal is not null)
                    {
                        var cleanup = await DiscardWorktreeAsync(made, key);
                        created = null;
                        if (cleanup is not null) { worktreeRefusal += $" The new worktree was retained: {cleanup}"; }
                        return RefuseAgentWorktree(key, agentPrincipal, worktreeRefusal);
                    }
                }
                if (made.Detail.Length > 0) { log($"launch {Short(key)}: worktree: {made.Detail}"); }
                if (made.Path is null) { return Refused($"Launch refused: requested isolation failed. {made.Problem}", WorkspaceCode); }
                directory = made.Path;
                worktree = made.Worktree;
            }
            else if (plan.Resume is not null)
            {
                worktree = (await Task.Run(() => Worktrees.Managed(Config.Workspaces, directory)))?.Worktree;
            }
            else if (plan.Transfer is null && plan.Launcher.Kind == AgentKind.Copilot && await Task.Run(() => Folders.HoldsRepositories(directory)))
            {
                // See Folders.StartFolder. Unusable, it starts where it always did, in the approved workspace.
                if (await Task.Run(() => Folders.StartIn(directory)) is { } start) { directory = start; }
                else { log($"launch {Short(key)}: the workspace's start folder {Folders.StartFolder} is unusable; starting in the workspace"); }
            }
            if (worktree is not null)
            {
                var (token, problem) = await Task.Run(() => Worktrees.Reserve(worktree));
                if (problem is not null) { return Refused($"Launch refused: {problem}", WorkspaceCode); }
                if (token is not null) { (reservation, reserved) = (token, worktree); }
            }

            if (isolatedAgency)
            {
                var tasks = mcpProfiles ?? [];
                if (await WorkerMcp.AgencyRefusalAsync(agency, plan.Executable, directory, extras, tasks, ct) is { } why) { return Refused(why); }
                appliedProfiles = [WorkerMcp.AgencyProfile, .. tasks];
                plan = plan with
                {
                    Profile = WorkerMcp.AgencyProfile,
                    Prompt = restoring || plan.Prompt.Length == 0 ? plan.Prompt : $"Applied Agency profile: {string.Join(", ", appliedProfiles)}; {plan.Prompt}"
                };
                extras = [.. extras, .. WorkerMcp.AgencyArguments, .. tasks.SelectMany(p => new[] { "--profile-only", p })];
            }
            var prompt = plan.Prompt;
            if (claim is not null)
            {
                IReadOnlyList<string> staged;
                try { staged = attachments!.Stage(claim); }
                catch (SpacedFolderException e) { return Refused($"{e.Message}; nothing was started"); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                {
                    log($"launch {Short(key)}: the attachments could not be staged privately: {e.Message}");
                    return Refused("the machine couldn't stage the attachments privately; nothing was started");
                }
                if (CopilotReply.WithAttachments(prompt, staged) is not { } line) { return Refused("an attachment's staged path cannot be mentioned; nothing was started"); }
                prompt = line;
            }

            // A session from another machine resumes under an id of its own. The command line is
            // checked before it is installed, so a refusal leaves no copy behind.
            var newId = fetched is not null ? Guid.NewGuid().ToString() : null;
            var sessionId = newId ?? plan.Resume?.Id ?? (plan.Launcher.ChoosesOwnSessionId ? "" : Guid.NewGuid().ToString());
            // A new Copilot session the mailbox covers, a person's launch or a fleet one, is told its id and asked for one inbox read
            // (#5942; owner GO Dec 12), so it is a proven reader before its first message; a restore never carries a prompt, and an
            // empty prompt keeps the session idle.
            if (!restoring && plan.Resume is null && plan.Launcher.Kind == AgentKind.Copilot && prompt.Length > 0 && sessionId.Length > 0
                && !verifying.ContainsKey(key) && options.InboxReadAtLaunch?.Invoke(fleet) == true) { prompt = FleetInboxPrompt.For(sessionId, options.HostProfile, prompt); }
            // #1008: Claude's Bypass Permissions warning goes unasked only when the person said yes to it from their own approved device for this
            // launch (SessionService checked the command); an agent's, a fleet or a pipe launch keeps it for a person at the machine.
            bool StillBypasses(string device) => RemoteFolderTrust && TrustDevices.Contains(device) && BypassPerson?.Invoke(device) != false;
            var bypassBy = plan.AllowAll && plan.Launcher.Tuning == "claude" && plan.BypassBy is { } by && by == principal && agentPrincipal is null && !fleet && !restoring
                && StillBypasses(by) ? by : null;
            // #9518 review: the arguments carry the yes, so a pin revoked or a device unapproved during the starter's own waits
            // refuses the start at its final fence (Stale, below) rather than run Claude with the warning skipped.
            Func<string?>? bypassFresh = bypassBy is null ? null
                : () => StillBypasses(bypassBy) ? null : "Claude's Bypass Permissions yes from this device lapsed before the start; nothing was started";
            if (bypassBy is not null) { log($"launch {Short(key)}: Claude's Bypass Permissions warning accepted from device {bypassBy[..Math.Min(8, bypassBy.Length)]}"); }
            var args = Launchers.Arguments(plan.Launcher, sessionId, plan.Resume is not null || newId is not null, plan.Model, plan.Effort, plan.Context, plan.AllowAll,
                extras, plan.Profile, prompt, plan.OneShot, name: plan.Name ?? "", bypassAccepted: bypassBy is not null);
            var environment = AgentEnvironment.For(options.CopilotHome, options.ClaudeHome,
                options.CodexHome, options.ClaudeConfigDirExplicit, locator.ChildPath());
            environment[Launchers.SessionVariable] = sessionId.Length > 0 ? sessionId : "launched";
            // Set to nothing when none is issued, so a token of the host's own is never inherited.
            environment[Launchers.TokenVariable] = null;
            // GH_TOKEN and GITHUB_TOKEN stay unless the source is `login`: the session's own gh work needs them.
            if (copilotAccount is not null) { ApplyAccount(environment, copilotAccount, copilotLogin); }
            else if (accountSource is { Login: true }) { ClearLoginOverrides(environment, plan.Launcher.Kind); }
            // A configured provider's env_key would bill ahead of the login; -c outranks config and profiles (Q16 on #10114).
            if (copilotAccount is null && accountSource is { Login: true } && plan.Launcher.Kind == AgentKind.Codex) { args = ["-c", "model_provider=openai", .. args]; }
            var spec = new StartSpec(plan.Executable, args, directory, environment);
            if (starter.CommandLine(spec, out var tooLong) is null)
            {
                return Refused($"the prompt is too long to start {plan.Launcher.Label} with on this machine: {tooLong}; shorten it, or send the rest as a reply once it has started", BadArgumentCode);
            }

            // It becomes one of this machine's sessions, working in the folder settled on here;
            // then it resumes like any other.
            if (fetched is not null && newId is not null)
            {
                try
                {
                    var unpack = Path.Combine(PrivateFolder.Ensure(options.TransferStaging!), $"unpack-{Guid.NewGuid():N}");
                    await Task.Run(() => SessionBundles.Install(fetched.Zip, fetched.About.Agent, plan.Transfer!.Session, newId, directory, Homes, unpack, Config.Transfer.MaxSourceBytes, options.Time.GetUtcNow()));
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    log($"launch {Short(key)}: the session from the other machine could not be installed here: {e.Message}");
                    return Refused("the session from the other machine couldn't be installed here; nothing was started");
                }
                log($"launch {Short(key)}: installed session {Short(plan.Transfer!.Session)} from {Short(fetched.From)} as {Short(newId)} ({TransferLimits.Mib(fetched.About.Size)}, {fetched.About.Files} file(s))");
                plan = plan with { Resume = new ResumeEntry(newId, fetched.About.Agent, plan.Launcher.Id, fetched.About.Title, directory, options.Time.GetUtcNow()), Where = fetched.About.Title };
            }

            launched = new LaunchedWith
            {
                Agent = plan.Launcher.Id,
                OneShot = plan.OneShot ? true : null,
                Workspace = plan.Workspace,
                Resume = plan.Resume?.Id,
                Cwd = directory,
                Worktree = plan.Isolated is not null ? true : null,
                Profile = plan.Profile.Length > 0 ? plan.Profile : null,
                McpProfiles = mcpProfiles is null ? null : appliedProfiles,
                Model = plan.Model.Length > 0 ? plan.Model : null,
                Effort = plan.Effort.Length > 0 ? plan.Effort : null,
                Context = plan.Context.Length > 0 ? plan.Context : null,
                Permissions = plan.AllowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask,
                Transfer = fetched is null ? null : new LaunchedTransfer { From = fetched.From, Session = plan.Transfer!.Session, Bytes = fetched.About.Size },
            };
            // S3 row 3: a slot proof runs here, once, after every awaited step above, bounded by what is left of the queue deadline,
            // which wins: a deadline that passes during it is queue-timeout, nothing started. Its freshness is checked again just
            // before the process starts (StillFresh), and the discovery hold below is checked after it. A refusal or a throw starts
            // nothing; an agent's is audited.
            Func<string?>? proofFresh = null;
            Func<CancellationToken, Task<SlotProof>>? reprove = null;
            if (slotProofs.TryRemove(key, out var proof))
            {
                var left = queueLeft.Value?.Invoke();
                if (left <= TimeSpan.Zero) { RequestNotStarted?.Invoke(key); return QueueTimedOut; }
                using var queueDeadline = left is { } budget ? new CancellationTokenSource(budget, options.Time) : new CancellationTokenSource();
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, queueDeadline.Token);
                SlotProof proved;
                try { proved = await proof(bounded.Token); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    log($"launch {Short(key)}: the slot proof failed: {e.GetType().Name}");
                    proved = new("unavailable");
                }
                if (queueLeft.Value?.Invoke() <= TimeSpan.Zero) { RequestNotStarted?.Invoke(key); return QueueTimedOut; }
                if (proved.Refusal is { } unproven) { return agentPrincipal is null ? Refused(unproven) : RefuseAudited(key, agentPrincipal, unproven, "the slot proof refusal"); }
                proofFresh = proved.StillFresh;
                reprove = proof;
            }
            // And again last thing: preparing a worktree takes seconds, in which a hold can begin.
            // The reservation and any staged attachments are released below.
            if (HeldFor(plan) is { } heldNow) { return new LaunchResult(LaunchOutcome.Busy, HeldReason(heldNow)); }
            // A checked launch's workspace once more after the waits above (account, worktree, slot proof): workspaces are read live.
            if (dispatch is not null && (Unsettled(plan) ?? (agentPrincipal is not null ? AgentResumeUnsettled(plan) : null)) is { } unsettled) { return Refused(unsettled); }
            var codexBefore = source.Snapshot().Where(s => s.Agent == AgentKind.Codex).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tuning = string.Join(" / ", new[] { plan.Model, plan.Effort, plan.Context, plan.AllowAll ? "allow all" : "" }.Where(x => x.Length > 0));
            log($"launch {Short(key)}: {(plan.Resume is null ? "new" : "resuming")} {plan.Launcher.Label} session in '{plan.Where}' ({directory}){(plan.Profile.Length > 0 ? $" profile '{plan.Profile}'" : "")}{(tuning.Length > 0 ? $" [{tuning}]" : "")}");

            // Last chance to withdraw: nothing has started yet.
            if (ct.IsCancellationRequested) { return Refused(Withdrawn); }
            var launchId = Guid.NewGuid().ToString("N");
            Action<string>? auditRegistered = null;
            // An ungranted worker's resume (Dec 15) is audited and admitted again here like its new launch; a person's resume has no prepare.
            if (prepare is not null && (plan.Resume is null || workerResume) && plan.Transfer is null)
            {
                auditRegistered = prepare(Guid.Parse(launchId));
                if (auditRegistered is null) { return Refused("the launch audit could not be written durably"); }
            }
            // A resume here keeps what the session's own records say, whoever asks; only a new session's launch says anything new.
            var sessionRole = plan.Resume is not null ? provenance.SessionRoleKept(sessionId) : plan.SessionRole;
            var displayRole = plan.Resume is not null ? provenance.DisplayRoleKept(sessionId) : plan.DisplayRole;
            var replaces = plan.Resume is null ? plan.Replaces : null;
            // Depth 0 only for a person's new session, or a resume of one the record shows is a person's: an agent's or the fleet's
            // launch is 1 (agent-launch-scope.md §4). Read before this launch writes its own row.
            var depth = agentPrincipal is not null ? 1 : plan.Resume is null ? 0 : provenance.DepthKept(sessionId);
            var agentOrigin = plan.Resume is null ? agentPrincipal is not null : provenance.AgentOriginKept(sessionId);
            // A crash before registration must not turn an unbound launch into an adoptable process.
            if (fleet && !fleetResume)
            {
                // Atomic and durable: counted and reserved in the launch record's own lock (#2770).
                if (options.FleetAdmission?.Invoke() is not { } fleetLimits) { return Refused("the fleet launch limits could not be read"); }
                if (provenance.ReserveFleet(key, sessionId, provenance.RoleFor(plan.CoordinatorRole, agentPrincipal), fleetLimits, options.Time.GetUtcNow(), id => source.ProcessOf(id), sessionRole, displayRole, replaces) is { } full)
                { return Refused(full); }
            }
            else
            {
                provenance.Preparing(key, sessionId, fleet || worker ? "fleet" : null,
                    provenance.RoleFor(plan.CoordinatorRole, agentPrincipal) ?? (restoring && plan.Resume is not null ? provenance.RoleKept(sessionId) : null), supersedes: fleetResume, supersedesFleet: workerResume, depth: depth, sessionRole: sessionRole, displayRole: displayRole, scope: plan.AgentScope, agentOrigin: agentOrigin, replaces: replaces, agentCaller: agentPrincipal is not null);
            }
            // A session whose id the agent chooses (Codex) has none to bind a credential to yet.
            var credentialIssued = false;
            if (plan.AgentScope is not null && options.AgentLaunchOn?.Invoke() != true)
            { provenance.Abandon(key); return Refused("agent launch is off on this machine (agents.launch.enabled), so a launch cannot give the session the agent launch scope", KillSwitchCode); }
            if (credentials is not null && sessionId.Length > 0)
            {
                try { environment[Launchers.TokenVariable] = fleet ? credentials.PrepareFleet(sessionId, launchId) : plan.AgentScope is { } wider ? credentials.PrepareScoped(sessionId, launchId, wider) : credentials.Prepare(sessionId, launchId, depth); credentialIssued = environment[Launchers.TokenVariable] is not null; }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
                {
                    log($"launch {Short(key)}: no agent credential was issued: {e.GetType().Name}");
                }
            }
            if (plan.AgentScope is not null && !credentialIssued) { provenance.Abandon(key); return Refused("the agent launch scope could not be given: no credential was issued for this session", CredentialCode); }
            if (fleet && !credentialIssued) { provenance.Abandon(key); return Refused("a read+reply fleet worker credential could not be issued", CredentialCode); }
            // #3644: the worktree check passes Codex, and a grant's launch or an agent's has no fleet flag. None may start a Codex
            // with no worker credential, whatever permissions it asks.
            if (agentPrincipal is not null && plan.Launcher.Kind == AgentKind.Codex && !credentialIssued)
            { provenance.Abandon(key); return Refused("a Codex worker credential could not be issued", CredentialCode); }
            // S3 row 3: the slot proof's evidence and then the queue deadline, once more, under the same lock as the last step before
            // the process starts, so nothing that can wait sits between this look and the starter. The deadline, read last, wins.
            // The starter asks again (StartSpec.StillFresh) after its own waits, with the agent created but not yet resumed.
            LaunchResult? lapsed = null;
            Started started;
            string? Stale() => (proofFresh is null ? null : proofFresh() is var fresh && queueLeft.Value?.Invoke() <= TimeSpan.Zero ? "queue-timeout" : fresh) ?? bypassFresh?.Invoke();
            // #7492: evidence whose window passed only through this host's own waits (`unavailable`, the queue deadline still open) is
            // proved again once, by a fresh challenge, at whichever look first finds it so: here or the starter's last look, before the
            // agent runs. Never a retry of a lost reply; a kill switch, a deadline, a refusal or a second lapse still refuses.
            async Task<string?> ProvedAgainAsync(CancellationToken token)
            {
                Func<CancellationToken, Task<SlotProof>> prove;
                lock (pendingGate)
                {
                    if (Stale() is var stale && (stale != "unavailable" || reprove is null)) { return stale; }
                    (prove, reprove) = (reprove, null);
                }
                log($"launch {Short(key)}: the slot proof's window passed during the start; proving it again once");
                var left = queueLeft.Value?.Invoke();
                using var queueDeadline = left is { } budget ? new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, options.Time) : new CancellationTokenSource();
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, token, queueDeadline.Token);
                SlotProof proved;
                try { proved = await prove(bounded.Token); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    log($"launch {Short(key)}: the second slot proof failed: {e.GetType().Name}");
                    proved = new("unavailable");
                }
                lock (pendingGate)
                {
                    if (queueLeft.Value?.Invoke() <= TimeSpan.Zero) { return "queue-timeout"; }
                    if (proved.Refusal is { } refused) { return refused; }
                    proofFresh = proved.StillFresh ?? (static () => null);
                    return Stale();
                }
            }
            LaunchResult Lapsed(string stale) { log($"launch {Short(key)}: the slot proof lapsed before the start: {stale}"); return stale == "queue-timeout" ? QueueTimedOut : new(LaunchOutcome.Refused, stale); }
            LaunchResult Settle(LaunchResult result)
            {
                if (result.Outcome == LaunchOutcome.Failed) { RequestNotStarted?.Invoke(key); return result; }
                return agentPrincipal is null ? result : RefuseAudited(key, agentPrincipal, result.Reason!, "the slot proof refusal");
            }
            try
            {
                // A window that passes between that look and this one goes round once more, to the unused re-prove.
                for (var lookAgain = true; lookAgain;)
                {
                    var beforeStart = proofFresh is null ? null : await ProvedAgainAsync(ct);
                    lock (pendingGate)
                    {
                        var stale = beforeStart ?? Stale();
                        lookAgain = beforeStart is null && stale == "unavailable" && reprove is not null;
                        if (lookAgain) { continue; }
                        if (stale is not null) { lapsed = Lapsed(stale); }
                        else { creatingConsole = plan.Launcher.Kind == AgentKind.Copilot ? new(sessionId, 0, options.Time.GetUtcNow(), DateTimeOffset.MaxValue) : null; }
                    }
                }
                if (lapsed is not null)
                {
                    if (credentialIssued) { credentials!.Abandon(launchId); }
                    provenance.Abandon(key);
                    return Settle(lapsed);
                }
                // The bootstrap waits for registration before resuming the suspended client.
                started = await starter.StartAsync(proofFresh is null && bypassFresh is null ? spec : spec with { StillFresh = () => { lock (pendingGate) { return Stale(); } }, Reprove = ProvedAgainAsync }, identity =>
                {
                    lock (pendingGate)
                    {
                        creatingConsole = null;
                        follow = new Pending(key, plan.Launcher, sessionId, identity, plan.Where, options.Time.GetUtcNow(), codexBefore, reserved, reservation, launched)
                        { Transcript = TranscriptOf(plan.Launcher, sessionId, identity.StartedAt), AuditRegistered = auditRegistered, Principal = principal };
                        pending.Add(follow);
                        preparing = follow;
                    }
                }, plan.Launcher.Kind is AgentKind.Copilot or AgentKind.Claude ? processCreation : null);
                created = null;
            }
            catch (Exception e)
            {
                if (credentialIssued) { credentials!.Abandon(launchId); }
                provenance.Abandon(key);
                if (e is SessionConsoleUnavailableException) { throw; }
                // Lapsed during the starter's own waits: the agent never ran, and it settles as above.
                if (e is StartLapsedException late) { return Settle(Lapsed(late.Message)); }
                var (code, detail) = e switch
                {
                    Win32Exception { NativeErrorCode: 2 } or FileNotFoundException =>
                        ("executableNotFound", ": the launch executable was not found"),
                    Win32Exception { NativeErrorCode: 3 or 267 } or DirectoryNotFoundException =>
                        ("pathNotFound", ": a launch path was not found"),
                    Win32Exception { NativeErrorCode: 5 } or UnauthorizedAccessException =>
                        ("accessDenied", ": access to a launch resource was denied"),
                    _ => ("processStartFailed", ""),
                };
                log($"launch {Short(key)}: {plan.Launcher.Label} could not be started: code={code}");
                if (preparing is null) { RequestNotStarted?.Invoke(key); }
                return new LaunchResult(LaunchOutcome.Failed, $"{plan.Launcher.Label} couldn't be started{detail}") { Code = code, Launched = launched };
            }
            if (credentialIssued) { credentials!.Bind(launchId, started.ProcessId, started.StartedAt); }
            if (claim is not null) { attachments!.Consume(claim); handed.Value = true; }
            if (sessionId.Length > 0) { Launched(sessionId, started); }
            var consoleSize = plan.Launcher.Kind == AgentKind.Copilot ? new LaunchedConsoleSize(injector, started, log) : null;
            follow.ConsoleSize = consoleSize;
            if (consoleSize is not null) { await consoleSize.AtLaunchAsync(); }
            log($"launch {Short(key)}: {(plan.Resume is null ? "started" : "resumed")} pid {started.ProcessId} in {directory} via {plan.Launcher.Label} (session {(sessionId.Length > 0 ? sessionId : "id chosen by the agent")})");
            // The reservation is the follow's now, released when the session registers.
            reservation = null;
            resumable.Forget();
            preparing = null;
        }
        finally
        {
            lock (pendingGate) { creatingConsole = null; if (preparing is not null) { pending.Remove(preparing); } }
            if (reservation is not null && reserved is not null) { Worktrees.Release(reserved, reservation); }
            if (created is not null && await DiscardWorktreeAsync(created, key) is { } retained)
            { log($"launch {Short(key)}: the unstarted worktree was retained: {retained}"); }
            starting.Release();
            turn?.Dispose();
        }

        var following = Task.Run(() => FollowAsync(follow));
        var registrationWait = Task.Delay(options.RegistrationWait, options.Time);
        options.FollowingStarted?.Invoke(following, follow.Decided.Task);
        var waited = await Task.WhenAny(follow.Decided.Task, registrationWait);
        if (waited == follow.Decided.Task) { return await follow.Decided.Task; }
        // A session that registered but whose window is not yet seen ready (Copilot) did appear;
        // it is the window that is not known.
        var unconfirmed = new LaunchResult(LaunchOutcome.Unconfirmed, follow.RegisteredAt is not null
            ? $"{plan.Launcher.Label} started in {plan.Where}, but its window was not seen ready, so whether it is waiting on a question there is not known; check its window"
            : $"{plan.Launcher.Label} started in {plan.Where} (pid {follow.Started.ProcessId}), but its session had not appeared after {options.RegistrationWait.TotalSeconds:0} s; it may still be starting, so check its window")
        {
            Session = follow.SessionId.Length > 0 ? follow.SessionId : null,
            Launched = launched,
            Code = follow.RegisteredAt is not null ? NotReadyCode : NotRegisteredCode,
        };
        follow.Decided.TrySetResult(unconfirmed);
        return await follow.Decided.Task;
    }

    // What its window last showed is quoted: an agent that refuses its arguments says why there,
    // and the window may already be gone when the launch is decided.
    async Task<string> ClosedEarlyAsync(Pending p, string label)
    {
        await ReadLaunchScreenAsync(p, p.Window ?? p.Started.ProcessId, options.Time.GetUtcNow());
        var shown = (p.LastRows ?? []).Select(r => r.Trim()).Where(r => r.Length > 0).TakeLast(3).ToList();
        if (shown.Count == 0) { return $"{label} in {p.Where} closed before it started; start it at the machine to see why"; }
        var quote = string.Join(" | ", shown);
        if (quote.Length > 300) { quote = quote[..299] + "\u2026"; }
        return $"{label} in {p.Where} closed before it started; its window last showed: {quote}";
    }

    async Task<ConsoleScreen> ReadLaunchScreenAsync(Pending p, int window, DateTimeOffset now)
    {
        p.Reads++;
        ConsoleScreen screen;
        try { screen = await injector.ReadScreenAsync(window); }
        catch (Exception) { screen = new ConsoleScreen(null, "unreadable"); }
        if (screen.Rows is not { } rows) { p.UnreadableReads++; return screen; }
        p.LastReadAt = now;
        p.LastRows = rows;
        p.EverReady |= StartupQuestions.CopilotReady(rows);
        p.FooterSeen = rows.Any(r => r.TrimStart().Contains(" / commands ", StringComparison.Ordinal));
        p.InputBoxSeen = StartupQuestions.CopilotInputBoxSeen(rows);
        return screen;
    }

    // One launch followed from its start until its session registers, its process exits, or
    // FollowFor runs out, a look every PollInterval: agent-ha-bridge's Update-DaemonPendingLaunch.
    async Task FollowAsync(Pending p)
    {
        var label = p.Launcher.Label;
        var lastScreen = DateTimeOffset.MinValue;
        try
        {
            while (true)
            {
                // Discovery runs on its own every second; while its answer is awaited a launch
                // looks itself, so that answer does not wait a pass.
                if (options.Time.GetUtcNow() - p.At < options.RegistrationWait)
                {
                    try { await source.RefreshAsync(); } catch (Exception) { }
                }
                var now = options.Time.GetUtcNow();
                if (OneShotStarted(p)) { return; }
                var registered = Registered(p);
                if (registered is { } id)
                {
                    p.RegisteredAt ??= now;
                    p.LiveId = id;
                    Noted(p, id);
                    if (!p.Launcher.RegistersBeforeReady || p.Ready)
                    {
                        log($"launch {Short(p.Key)}: {label} in {p.Where} registered as session {Short(id)} after {(now - p.At).TotalSeconds:0.0} s");
                        Decide(p, new LaunchResult(LaunchOutcome.Started) { Session = id, Launched = p.Launched });
                        return;
                    }
                    // Answered once, and followed on: a trust question drawn later still keeps
                    // other launches busy, and a window that becomes ready still counts.
                    if (p.Question == StartupQuestion.None && !p.ReadyMissed && now - p.RegisteredAt >= options.ReadyWait)
                    {
                        p.ReadyMissed = true;
                        log($"launch {Short(p.Key)}: {label} in {p.Where} registered as session {Short(id)}, but its window was not seen ready within {options.ReadyWait.TotalSeconds:0} s");
                        var lastReadAgeMs = p.LastReadAt == default ? -1 : (now - p.LastReadAt).TotalMilliseconds;
                        log(FormattableString.Invariant($"launch unconfirmed: reads={p.Reads} unreadable={p.UnreadableReads} lastReadAgeMs={lastReadAgeMs:0} everReady={p.EverReady} footer={p.FooterSeen} inputBox={p.InputBoxSeen}"));
                        p.Decided.TrySetResult(new LaunchResult(LaunchOutcome.Unconfirmed,
                            $"{label} started in {p.Where}, but its window was not seen ready, so whether it is waiting on a question there is not known; check its window")
                        { Session = id, Launched = p.Launched, Code = NotReadyCode });
                    }
                }
                if (!p.HandedOn && !starter.Running(p.Started))
                {
                    // A launcher that hands the session to another process may exit first: its
                    // session is given a moment to show before the launch counts as failed.
                    await Task.Delay(options.ExitGrace, options.Time);
                    try { await source.RefreshAsync(); } catch (Exception) { }
                    if (OneShotStarted(p)) { return; }
                    if (Registered(p) is not { } late)
                    {
                        log(p.Declined is { } by
                            ? $"launch {Short(p.Key)}: {label} in {p.Where} closed: a person declined to trust the folder (from {by})"
                            : p.RegisteredAt is null
                            ? $"launch {Short(p.Key)}: {label} (pid {p.Started.ProcessId}) exited before its session registered"
                            : $"launch {Short(p.Key)}: {label} in {p.Where} closed before its window was seen ready");
                        Decide(p, new LaunchResult(LaunchOutcome.Failed, await ClosedEarlyAsync(p, label)) { Launched = p.Launched });
                        return;
                    }
                    p.RegisteredAt ??= options.Time.GetUtcNow();
                    p.LiveId = late;
                    Noted(p, late);
                    if (!p.Launcher.RegistersBeforeReady || p.Ready)
                    {
                        Decide(p, new LaunchResult(LaunchOutcome.Started) { Session = late, Launched = p.Launched });
                        return;
                    }
                    // Handed on before its window was seen ready: the session's own window is
                    // read from here on, as it would have been.
                    p.HandedOn = true;
                }
                else if (p.HandedOn && registered is null)
                {
                    log($"launch {Short(p.Key)}: {label} in {p.Where} closed before its window was seen ready");
                    Decide(p, new LaunchResult(LaunchOutcome.Failed, await ClosedEarlyAsync(p, label)) { Launched = p.Launched });
                    return;
                }
                if (now - p.At >= options.ScreenAfter && now - lastScreen >= options.ScreenEvery)
                {
                    lastScreen = now;
                    var window = p.HandedOn && registered is { } handed && source.ProcessOf(handed) is { } owner ? owner.Id : p.Started.ProcessId;
                    p.Window = window;
                    var screen = await ReadLaunchScreenAsync(p, window, now);
                    if (screen.Rows is not null && p.ConsoleSize is { } sizing)
                    {
                        // One final sizing check when a console is first readable. A handoff never
                        // widens a different PID: the worker still checks the original creation time.
                        p.ConsoleSize = null;
                        await sizing.FirstReadAsync();
                        screen = await ReadLaunchScreenAsync(p, window, now);
                    }
                    var question = StartupQuestions.Read(screen.Rows);
                    // A window that can't be read has not shown that its question went away.
                    if (screen.Rows is not null) { p.LastRead = question; }
                    p.Ready = p.Launched.OneShot != true && p.Launcher.RegistersBeforeReady && StartupQuestions.CopilotReady(screen.Rows);
                    // Read again on every look while it waits: what is shown to a person is what
                    // the window shows now.
                    if (question == StartupQuestion.Trust)
                    {
                        var read = StartupQuestions.ReadTrust(p.Launcher.Kind, screen.Rows, p.Launched.Cwd ?? "");
                        // A question whose root or words change is another question, under a new
                        // id: a command signed for the one shown must not answer it. The id and what
                        // it names are one value, so nobody ever sees one with the other's words.
                        // One still unreadable is the same question: a new id on each look made every look a change (#7698 S3).
                        var was = p.Trust;
                        p.Trust = was is not null && (read is null && was.Screen is null || StartupQuestions.SameQuestion(read, was.Screen)) ? was with { Screen = read } : new TrustSnapshot(Guid.NewGuid().ToString(), read);
                        if (p.Trust.Id != was?.Id) { OptionsStale(); }
                    }
                    if (question != p.Question && !p.Closed)
                    {
                        // Before the question is listed: when it first asked is what its one notice is kept by.
                        if (question == StartupQuestion.Trust) { p.TrustAt ??= now; }
                        p.Question = question;
                        OptionsStale();
                        if (p.TrustAt is { } asked) { StaleAt(asked + options.TrustBusyFor); }
                        if (question == StartupQuestion.Trust)
                        {
                            p.TrustAt ??= now;
                            log($"launch {Short(p.Key)}: {label} in {p.Where} is asking whether to trust the folder; {(RemoteFolderTrust ? "a person can answer it here or from their devices" : "left for a person at the machine")}");
                            p.Decided.TrySetResult(new LaunchResult(LaunchOutcome.Unconfirmed,
                                RemoteFolderTrust
                                ? $"{label} started, and is asking whether to trust {p.Where}. A person can answer that here or at the machine; the session appears here once they do"
                                : $"{label} started, and is asking whether to trust {p.Where}. Only a person at the machine can answer that; the session appears here once they do")
                            { Session = p.SessionId.Length > 0 ? p.SessionId : null, Launched = p.Launched, Trust = Question(p) });
                        }
                        else if (question == StartupQuestion.BypassPermissions)
                        {
                            // Turns other launches away as a trust question does, but is never one:
                            // listed only once left (#4742), not answerable, and said for what it is (#149).
                            p.TrustAt ??= now;
                            log($"launch {Short(p.Key)}: {label} in {p.Where} is asking to confirm Bypass Permissions mode (Allow all); left for a person at the machine");
                            p.Decided.TrySetResult(new LaunchResult(LaunchOutcome.Unconfirmed,
                                $"{label} started in {p.Where}, and is asking you to confirm Bypass Permissions mode (Allow all). Only a person at the machine can answer that; the session appears here once they do")
                            { Session = p.SessionId.Length > 0 ? p.SessionId : null, Launched = p.Launched });
                        }
                        else if (question == StartupQuestion.HooksReview)
                        {
                            log($"launch {Short(p.Key)}: {label} in {p.Where} is waiting on a question in its window (hooks need review)");
                            p.Decided.TrySetResult(new LaunchResult(LaunchOutcome.Unconfirmed,
                                $"{label} started in {p.Where}, and is asking in its window for its hooks to be trusted; answer it at the machine, and the session appears here")
                            { Launched = p.Launched });
                        }
                    }
                }
                // A question a person may answer from their devices is followed for longer, so it
                // can still be answered, and its answer seen, after the usual ten minutes.
                var followFor = (RemoteFolderTrust && p.Question == StartupQuestion.Trust) || Volatile.Read(ref p.Answering) != 0
                    ? TimeSpan.FromTicks(Math.Max(options.FollowFor.Ticks, options.TrustFollowFor.Ticks)) : options.FollowFor;
                // Never while an answer is being typed or its effect looked for: what it started is
                // only seen by following, so stopping now would read a session that started as not.
                if (now - p.At >= followFor && Volatile.Read(ref p.Answering) == 0)
                {
                    // #4742: one left waiting for a person must not read as one that was merely slow.
                    var at = p.LastRead switch
                    {
                        StartupQuestion.Trust => "a folder-trust question",
                        StartupQuestion.BypassPermissions => "a Bypass Permissions question",
                        StartupQuestion.HooksReview => "a hooks-review question",
                        _ => null,
                    };
                    log(at is not null
                        ? $"launch {Short(p.Key)}: {label}: pid {p.Window ?? p.Started.ProcessId} was still at {at} when last read; stopped watching"
                        : p.RegisteredAt is null
                        ? $"launch {Short(p.Key)}: {label} (pid {p.Started.ProcessId}) did not register within {followFor.TotalMinutes:0} minutes; stopped watching"
                        : $"launch {Short(p.Key)}: {label} in {p.Where} registered, but its window was not seen ready within {followFor.TotalMinutes:0} minutes; stopped watching");
                    return;
                }
                await Task.Delay(options.PollInterval, options.Time);
            }
        }
        catch (Exception e)
        {
            log($"launch {Short(p.Key)}: following it failed: {e.Message}");
        }
        finally
        {
            // Stopped following before its window was seen ready: replies stay held while that agent
            // runs, until a turn runs (HeldForReply).
            var started = p.RegisteredLate || p.Decided.Task.IsCompletedSuccessfully && p.Decided.Task.Result.Outcome == LaunchOutcome.Started;
            var unready = !started && !p.Closed ? p.LiveId ?? (p.SessionId.Length > 0 ? p.SessionId : null) : null;
            var holding = false;
            // Outside pendingGate: the session's own process is read from the source.
            var alive = unready is null ? null : AgentHeld(p, unready);
            // What waits for a person stays listed until they act or its process dies (#4742).
            var asking = p.RegisteredAt is null && p.LastRead != StartupQuestion.None && starter.Running(p.Started) ? LeftAsking(p) : null;
            if (asking is not null) { DropAnswered(); }
            var full = false;
            lock (pendingGate)
            {
                pending.Remove(p);
                OptionsStale();
                if (asking is not null) { leftAsking.Add((p, asking)); full = leftAsking.Count > options.MostLeftListed; }
                if (unready is not null && alive is not null && !p.RegisteredLate)
                {
                    neverReady[unready] = new Unready(alive, p.Launcher.Label, p.Launcher.RegistersBeforeReady,
                        string.Equals(p.SessionId, unready, StringComparison.OrdinalIgnoreCase) ? p.Transcript : null, p.Started.StartedAt, SettlesOnActivity(p));
                    holding = true;
                }
            }
            if (full) { log($"launch {Short(p.Key)}: pid {p.Started.ProcessId} is waiting at a question but is not listed: {options.MostLeftListed} launches already are; it is listed once one of them goes"); }
            if (holding) { log($"launch {Short(p.Key)}: replies to session {Short(unready!)} wait for its own transcript activity or it exits"); }
            if (p.Reservation is { } token && p.Worktree is { } worktree)
            {
                // Only once it has registered: one still starting stays protected, and one that
                // never did is left locked for a person to look at, as agent-ha-bridge leaves it.
                // A session seen registered counts, ready or not.
                if (p.Decided.Task.IsCompletedSuccessfully && p.Decided.Task.Result.Outcome == LaunchOutcome.Started || p.RegisteredLate || p.RegisteredAt is not null)
                {
                    try { Worktrees.Release(worktree, token); } catch (Exception) { }
                }
            }
            p.Decided.TrySetResult(new LaunchResult(LaunchOutcome.Unconfirmed, $"{label} in {p.Where} was not seen to start; check its window") { Launched = p.Launched });
            RequestFollowingEnded?.Invoke(p.Key, p.RegisteredAt is not null || p.RegisteredLate ? p.LiveId ?? p.SessionId : null);
        }
    }

    // -p has no interactive composer and can finish between discovery passes.
    // This new session's own activity proves launch, not verdict delivery.
    bool OneShotStarted(Pending p)
    {
        if (p.Launched.OneShot != true || (p.StartedDecided == 0
            && ((p.Question != StartupQuestion.None && starter.Running(p.Started))
                || p.Transcript?.Read().StartedSince(p.Started.StartedAt) != true))) { return false; }
        // Launch proof is latched, but discovery must still account for an unregistered process.
        if (source.Get(p.SessionId) is not null) { p.RegisteredAt ??= options.Time.GetUtcNow(); }
        p.LiveId = p.SessionId;
        var process = source.ProcessOf(p.SessionId);
        // The transcript proves this assigned id ran. Keep the known launch identity even if
        // discovery never lists it; follow a running launcher until discovery can refine it.
        provenance.Bound(p.Key, p.SessionId, process is { StartedAt: not null } ? process : new SessionProcess(p.Started.ProcessId, p.Started.StartedAt));
        p.Ready = process is { StartedAt: not null };
        if (p.StartedDecided == 0) { log($"launch {Short(p.Key)}: {p.Launcher.Label} one-shot turn started as session {Short(p.SessionId)}"); }
        Decide(p, new LaunchResult(LaunchOutcome.Started) { Session = p.SessionId, Launched = p.Launched });
        return p.Ready || !starter.Running(p.Started);
    }

    // The session a launch produced, once it is live: by the id it was given, or for Codex, which
    // chooses its own, a new Codex session that started after the launch and runs in the process
    // the launch started or one under it. Only when that cannot be told (its process is not
    // known, or the launcher has gone) is timing enough, and then only while no other Codex
    // launch is waiting for its session, which could be this one. A session bound to one launch
    // is never bound to another.
    string? Registered(Pending p)
    {
        if (p.SessionId.Length > 0) { return source.Get(p.SessionId) is not null ? p.SessionId : null; }
        if (p.Bound is { } bound) { return bound; }
        List<Pending> others;
        lock (pendingGate) { others = [.. pending.Where(x => x != p && x.SessionId.Length == 0 && x.Bound is null)]; }
        foreach (var s in source.Snapshot())
        {
            if (s.Agent != AgentKind.Codex || !Candidate(p, s.Id, out var process)) { continue; }
            var own = process is null ? null : starter.Owns(p.Started, process.Id);
            if (own == false || (own is null && others.Any(x => Candidate(x, s.Id, out _)))) { continue; }
            lock (pendingGate)
            {
                if (launchedOn.ContainsKey(s.Id)) { continue; }
                launchedOn[s.Id] = p.Started;
                p.Bound = s.Id;
                // Keep Candidate's accepted observation, including null, before Noted reads discovery again.
                p.RegisteredProcess = process;
                p.RegistrationObserved = true;
            }
            return s.Id;
        }
        return null;
    }

    // The Codex launches still waiting for their session, as discovery binds a hook registration that
    // names no process to one (SessionSource.PendingCodexLaunches, #3644): Codex 0.172's hooks do not say
    // which process ran them, so only this host knows which Codex is its own. Not one given a
    // session id (none is for Codex), nor one already bound to a session.
    public IReadOnlyList<PendingCodexLaunch> PendingCodexLaunches()
    {
        lock (pendingGate)
        {
            return [.. pending.Where(p => p.Launcher.Kind == AgentKind.Codex && p.SessionId.Length == 0 && p.Bound is null && !p.Closed)
                .Select(p => new PendingCodexLaunch(p.Started.ProcessId, p.Started.StartedAt, p.Launched.Cwd))];
        }

    }

    public IReadOnlyList<PendingCopilotLaunch> PendingCopilotLaunches()
    {
        processCreation.Wait();
        try
        {
            lock (pendingGate)
            {
                return [.. creatingConsole is { } creating ? new[] { creating } : [], .. Starting(AgentKind.Copilot)
                    .Select(p => new PendingCopilotLaunch(p.SessionId, p.Started.ProcessId, p.Started.StartedAt, StartingUntil(p)))];
            }
        }
        finally { processCreation.Release(); }
    }

    // #9142: the same for Claude (SessionSource.PendingClaudeLaunches), with the same fencing and expiry as Copilot's.
    public IReadOnlyList<PendingClaudeLaunch> PendingClaudeLaunches()
    {
        processCreation.Wait();
        try
        {
            lock (pendingGate)
            {
                return [.. Starting(AgentKind.Claude).Select(p => new PendingClaudeLaunch(p.SessionId, p.Started.ProcessId, p.Started.StartedAt, StartingUntil(p)))];
            }
        }
        finally { processCreation.Release(); }
    }

    // Under pendingGate: the launches of a kind still followed, not yet registered, whose process runs.
    IEnumerable<Pending> Starting(AgentKind kind) => pending.Where(p => p.Launcher.Kind == kind && !p.Closed && p.RegisteredAt is null && starter.Running(p.Started));

    DateTimeOffset StartingUntil(Pending p) => p.At + ((RemoteFolderTrust && p.Question == StartupQuestion.Trust) || Volatile.Read(ref p.Answering) != 0
        ? TimeSpan.FromTicks(Math.Max(options.FollowFor.Ticks, options.TrustFollowFor.Ticks)) : options.FollowFor);

    // Whether a Codex session is new to a launch: not there when it started, and started after.
    bool Candidate(Pending p, string id, out SessionProcess? process)
    {
        process = source.ProcessOf(id);
        return !p.CodexBefore.Contains(id)
            && (process?.StartedAt ?? source.Get(id)?.StartedAt) is { } at && at >= p.Started.StartedAt - TimeSpan.FromSeconds(2);
    }

    // Why a reply must not be typed into this session yet (ReplyService.LaunchHeld): a launch of it
    // here is still being followed and has not seen its window ready, or stopped following before
    // it did, and that agent still runs. Its window may show a startup question, folder trust most
    // of all, which a reply's Enter would answer; only a person at the machine answers that (#780).
    public string? HeldForReply(string sessionId)
    {
        Unready? held;
        Pending? p;
        lock (pendingGate)
        {
            p = pending.FirstOrDefault(x => !x.Closed && (x.LiveId == sessionId || x.SessionId == sessionId)
                && !(x.Decided.Task.IsCompletedSuccessfully && x.Decided.Task.Result.Outcome == LaunchOutcome.Started));
            neverReady.TryGetValue(sessionId, out held);
            if (p is null && held is null) { return Settling(sessionId); }
        }
        // Outside pendingGate: the source and the transcript are read with no lock of this one's held.
        if (p is not null)
        {
            var state = p.Transcript?.Read();
            var active = state?.StartedSince(p.Started.StartedAt) == true;
            var working = WorkingAndAsking(state, p.Started.StartedAt);
            var now = options.Time.GetUtcNow();
            var lost = false;
            lock (pendingGate)
            {
                // One read of the question for both the guard and the settle: the follower writes it without this lock.
                var question = p.Question;
                if (!active || question != StartupQuestion.None)
                {
                    return working && question == StartupQuestion.None ? FirstReplyWords.WaitingForAnAnswer(p.Launcher.Label) : Waiting(p.Launcher.Label, question);
                }
                // Another caller took this launch meanwhile: what holds now is whatever it left, read again outside the lock (#7036 review, P1).
                lost = !pending.Remove(p);
                if (!lost)
                {
                    OptionsStale();
                    p.Ready = true;
                    p.RegisteredLate = true;
                    neverReady.Remove(sessionId);
                    // Its own transcript shows a turn since it started: past its start, so no settle, unless its window was never seen.
                    // The settle replaces the pending hold in this same lock, before Decide publishes anything, so no overlapping
                    // caller ever finds the session unheld in between.
                    if (p.ReadyMissed && p.Launcher.RegistersBeforeReady && options.LateReadySettle > TimeSpan.Zero) { settling[sessionId] = (now, p.Launcher.Label); }
                    else { settling.Remove(sessionId); }
                }
            }
            if (lost) { return HeldForReply(sessionId); }
            Decide(p, new LaunchResult(LaunchOutcome.Started) { Session = sessionId, Launched = p.Launched });
            // Whatever settle stands now, not eligibility read again: the follower may draw a question meanwhile.
            lock (pendingGate) { return Settling(sessionId); }
        }
        // session.resume alone is not activity, and an old resumed transcript is not this launch.
        var heldState = held!.RegistersBeforeReady ? held.Transcript?.Read() : null;
        var past = held.RegistersBeforeReady
            ? heldState?.StartedSince(held.StartedAt) == true
            : source.Get(sessionId) is not null;
        var alive = held.Alive();
        var at = options.Time.GetUtcNow();
        lock (pendingGate)
        {
            if (alive && !past) { return WorkingAndAsking(heldState, held.StartedAt) ? FirstReplyWords.WaitingForAnAnswer(held.Label) : FirstReplyWords.NotSeenReady(held.Label); }
            neverReady.Remove(sessionId);
            if (!alive || !held.Settle) { return null; }
            settling[sessionId] = (at, held.Label);
            return Settling(sessionId);
        }
    }

    // Under pendingGate. A launch seen ready late holds replies for options.LateReadySettle after that, then lets them go.
    string? Settling(string sessionId)
    {
        if (!settling.TryGetValue(sessionId, out var s)) { return null; }
        if (options.Time.GetUtcNow() - s.At < options.LateReadySettle) { return FirstReplyWords.StillStarting(s.Label, false); }
        settling.Remove(sessionId);
        return null;
    }

    // Whether the session's own transcript shows it working since this launch AND a question or permission request open
    // now (not the stale ones of a killed CLI a resume left): it is waiting for an answer, not starting (#3538).
    static bool WorkingAndAsking(CopilotInputState? state, DateTimeOffset? startedAt) =>
        state is { Readable: true, Asking: true, Resumed: false, ActivityAt: { } activity } && startedAt is { } at && activity >= at;

    // What a held reply says while the launch is still followed: the question its window asks,
    // answered from a device where the bridge allows that for folder trust (#947), else the
    // machine; and, with no question drawn, that it is still starting (#1018), naming Needs you only
    // where a trust question would show there with a way to answer it.
    string Waiting(string label, StartupQuestion question) => question switch
    {
        StartupQuestion.None => FirstReplyWords.StillStarting(label, RemoteFolderTrust && TrustDevices.Count > 0),
        StartupQuestion.Trust => FirstReplyWords.AskingTrust(label, RemoteFolderTrust && TrustDevices.Count > 0),
        _ => FirstReplyWords.AskingAtMachine(label),
    };


    // Whether the agent a launch started on this session still runs, as a check to make again later,
    // or null when it has already gone. The launcher's own process; once that handed the session on
    // and exited, the session's process as discovery found it then, by its start time where known.
    // Before, a launcher that handed on read as gone, and replies to its unready window went through.
    Func<bool>? AgentHeld(Pending p, string sessionId)
    {
        if (!p.HandedOn) { return starter.Running(p.Started) ? () => starter.Running(p.Started) : null; }
        if (source.ProcessOf(sessionId) is not { } owner) { return null; }
        if (owner.StartedAt is { } at)
        {
            var child = new Started(owner.Id, at);
            return starter.Running(child) ? () => starter.Running(child) : null;
        }
        return () => source.ProcessOf(sessionId)?.Id == owner.Id;
    }

    CopilotInput? TranscriptOf(Launcher launcher, string sessionId, DateTimeOffset startedAt)
    {
        if (launcher.Kind != AgentKind.Copilot || !Guid.TryParseExact(sessionId, "D", out _)) { return null; }
        return new CopilotInput(Path.Combine(options.CopilotHome, "session-state", sessionId, "events.jsonl"), startedAt);
    }

    // Whether a launch has started an agent on this session that is still running.
    bool Starting(string sessionId)
    {
        lock (pendingGate) { return launchedOn.TryGetValue(sessionId, out var started) && starter.Running(started); }
    }

    void Launched(string sessionId, Started started)
    {
        var live = source.Snapshot().Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (pendingGate)
        {
            foreach (var gone in launchedOn.Where(x => !live.Contains(x.Key) && !starter.Running(x.Value)).Select(x => x.Key).ToList()) { launchedOn.Remove(gone); }
            launchedOn[sessionId] = started;
        }
    }

    void Decide(Pending p, LaunchResult result)
    {
        if (result.Outcome == LaunchOutcome.Started && Interlocked.Exchange(ref p.StartedDecided, 1) != 0) { return; }
        PublishStatus(p.Principal, p.Key, result.Outcome.ToString().ToLowerInvariant(), result);
        // Before the outcome is told, so the record has it by the time anyone hears of the session.
        if (result is { Outcome: LaunchOutcome.Started, Session: { } id })
        {
            if (p.ReadyMissed && p.Launcher.RegistersBeforeReady && options.LateReadySettle > TimeSpan.Zero)
            {
                var now = options.Time.GetUtcNow();
                lock (pendingGate)
                {
                    foreach (var done in settling.Where(s => now - s.Value.At >= options.LateReadySettle).Select(s => s.Key).ToList()) { settling.Remove(done); }
                    settling[id] = (now, p.Launcher.Label);
                }
            }
            Noted(p, id);
            WithRegistration(p, () =>
            {
                Interlocked.Exchange(ref p.AuditRegistered, null)?.Invoke(id);
                RequestRegistered?.Invoke(p.Key, id);
            });
        }
        if (result.Outcome == LaunchOutcome.Failed)
        {
            // A proven failure gives a fleet reservation back at once (a worker that exited before its session registered); a bound launch is not touched (#2770).
            try { provenance.ReleaseFleetReservation(p.Key); } catch (InvalidOperationException) { /* the record is unavailable: the lifetime frees it */ }
            RequestFailed?.Invoke(p.Key);
        }
        if (!p.Decided.TrySetResult(result) && result.Outcome == LaunchOutcome.Started)
        {
            p.RegisteredLate = true;
            // Answered Unconfirmed before its window was seen ready; seen ready now.
            if (result.Session is { } late && p.Decided.Task.Result.Outcome == LaunchOutcome.Unconfirmed && SeenReadyLate is { } ready)
            {
                try { ready(late); }
                catch (Exception e) when (e is not OutOfMemoryException) { log($"launch: the restore record could not note session {late[..Math.Min(8, late.Length)]} seen ready: {e.Message}"); }
            }
        }
    }

    void WithRegistration(Pending p, Action notify)
    {
        lock (pendingGate) { registering[p.Key] = p; }
        try { notify(); }
        finally { lock (pendingGate) { registering.Remove(p.Key); } }
    }

    // Once the agent has registered the session, whatever the launch's outcome comes to: one whose
    // window is never seen ready (Unconfirmed) is still a session this launch started, with what it
    // was started with. Once per session id.
    void Noted(Pending p, string id)
    {
        var process = source.ProcessOf(id);
        // Grant evidence keeps the first observation, even null; ordinary provenance still refines.
        lock (pendingGate)
        {
            if (!p.RegistrationObserved)
            {
                p.RegisteredProcess = process;
                p.RegistrationObserved = true;
            }
        }
        if (process is { StartedAt: not null })
        {
            try { provenance.Bound(p.Key, id, process); }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            { log($"launch {Short(p.Key)}: process provenance could not be bound: {e.Message}"); }
        }
        // Enroll names even if readiness stays unknown; never promote the launch outcome.
        if (RequestObserved is not null)
        {
            WithRegistration(p, () =>
            {
                if (RegisteredLaunch(p.Key, id, process)) { RequestObserved?.Invoke(p.Key, id); }
            });
        }
        if (p.NotedId == id || (SessionStarted is null && SessionOwned is null && options.RecordOwner is null)) { return; }
        p.NotedId = id;
        try { options.RecordOwner?.Invoke(id, p.Principal, process?.StartedAt ?? p.Started.StartedAt); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch: the owner record writer could not note session {id[..Math.Min(8, id.Length)]}: {e.Message}"); }
        try { SessionStarted?.Invoke(id, p.Launched); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch: the restore record could not note session {id[..Math.Min(8, id.Length)]}: {e.Message}"); }
        try { SessionOwned?.Invoke(id, p.Principal); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"launch: the owner record could not note session {id[..Math.Min(8, id.Length)]}: {e.Message}"); }
    }

    // agent-ha-bridge's Test-DaemonTrustAwaitingPress: a launched agent asking whether to trust
    // its folder, within the last two minutes, turns other launches away, so nothing is ever
    // taken as its answer and nothing new starts over it. A launch turned away is told so; what
    // launch.options says (status) reads as the state of the machine, since the person reading it
    // may be the one whose launch is waiting, and it did start (#122).
    string? BusyReason(bool status = false)
    {
        var now = options.Time.GetUtcNow();
        lock (pendingGate)
        {
            // A trust question first: it is the one shown beside the busy (BusyQuestion).
            bool Asking(Pending x, StartupQuestion q) => x.Asks(q) && x.TrustAt is { } at && now - at <= options.TrustBusyFor;
            var p = pending.FirstOrDefault(x => Asking(x, StartupQuestion.Trust)) ?? pending.FirstOrDefault(x => Asking(x, StartupQuestion.BypassPermissions));
            if (p is null) { return null; }
            var bypass = p.Question == StartupQuestion.BypassPermissions;
            if (status)
            {
                return bypass
                    ? $"{p.Launcher.Label} in {p.Where} is asking whether to allow Bypass Permissions. New launches wait until it's answered."
                    : $"{p.Launcher.Label} in {p.Where} is asking whether to trust its folder. New launches wait until it's answered.";
            }
            var waiting = bypass
                ? $"{p.Launcher.Label} in {p.Where} is waiting for a person at the machine to confirm Bypass Permissions mode (Allow all)"
                : $"{p.Launcher.Label} in {p.Where} is waiting for a person to answer whether to trust that folder";
            return $"Busy: {waiting}, so nothing was launched. Try again in a couple of minutes.";
        }
    }

    // The question that makes a launch busy, for a person to see beside it (and answer, where
    // they may).
    TrustQuestion? BusyQuestion()
    {
        var now = options.Time.GetUtcNow();
        Pending? p;
        lock (pendingGate) { p = pending.FirstOrDefault(x => x.Asks(StartupQuestion.Trust) && x.TrustAt is { } at && now - at <= options.TrustBusyFor); }
        return p is null ? null : Question(p);
    }

    // ---- launch.trust ----

    // The most a list carries: each is a few KiB, inside launch.options' budget.
    const int MostTrustQuestions = 4;

    // Folder-trust questions launched agents are waiting on now, newest first; then every launch left at a question
    // when the host stopped reading its window, oldest first and at most MostLeftListed: a newer one waits for a place,
    // so none can push another off.
    public IReadOnlyList<TrustQuestion> TrustQuestions()
    {
        DropAnswered();
        List<Pending> waiting;
        List<TrustQuestion> left;
        int more;
        lock (pendingGate)
        {
            waiting = [.. pending.Where(x => x.Asks(StartupQuestion.Trust) && x.Trust is not null).OrderByDescending(x => x.TrustAt)];
            left = [.. leftAsking.Take(options.MostLeftListed).Select(x => x.Listed)];
            more = leftAsking.Count - left.Count;
        }
        // Nothing that waits is silent: the last one listed says how many more there are, in a label every client shows.
        if (more > 0) { left[^1] = left[^1] with { Label = $"{left[^1].Label} ({more} more waiting, not listed)" }; }
        return [.. waiting.Take(MostTrustQuestions).Select(Question), .. left];
    }

    // A launch left asking goes only when its process has gone, or its session has appeared.
    void DropAnswered()
    {
        List<(Pending Launch, TrustQuestion Listed)> left;
        lock (pendingGate) { left = [.. leftAsking]; }
        var over = left.Where(x => !starter.Running(x.Launch.Started) || Appeared(x.Launch)).ToHashSet();
        if (over.Count > 0) { lock (pendingGate) { leftAsking.RemoveAll(over.Contains); } }
    }

    // By the id it was given; Codex, which picks its own, only by a session in the process started or one under it.
    bool Appeared(Pending p) => p.SessionId.Length > 0
        ? source.Get(p.SessionId) is not null
        : source.Snapshot().Any(s => s.Agent == p.Launcher.Kind && source.ProcessOf(s.Id) is { } process && starter.Owns(p.Started, process.Id) == true);

    // How a launch is listed once its window is no longer read: for the machine only, and as of the last read.
    // A folder-trust question keeps its id, and when it first asked, which its one notice is kept by.
    TrustQuestion LeftAsking(Pending p)
    {
        var asking = p.LastRead switch
        {
            StartupQuestion.Trust => "to trust its folder",
            StartupQuestion.BypassPermissions => "to confirm Bypass Permissions mode (Allow all)",
            _ => "for its hooks to be trusted",
        };
        var at = TimeZoneInfo.ConvertTime(p.LastReadAt, options.Time.LocalTimeZone);
        return new TrustQuestion
        {
            Id = p.LastRead == StartupQuestion.Trust && p.Trust is { } shown ? shown.Id : p.Key.ToString(),
            Agent = p.Launcher.Id,
            Kind = p.Launcher.Kind,
            Label = p.Launcher.Label,
            Workspace = p.Launched.Workspace,
            Folder = p.Launched.Cwd ?? p.Where,
            AskedAt = p.TrustAt ?? p.At,
            Answerable = false,
            AtMachine = $"Waiting at a question: answer at the machine {options.MachineName}. It was asking at {at:HH:mm} (that machine's time) {asking}; its window is no longer read, so it can't be answered from here.",
            WasAskingAt = p.LastReadAt,
        };
    }

    // Why a folder-trust question cannot be answered from a person's device now, and what would
    // change that; null when it can.
    string? AtMachine(Pending? p, StartupQuestions.TrustScreen? screen)
    {
        if (!RemoteFolderTrust)
        {
            return $"Answer at the machine. To answer from your devices, turn on \"Answer folder-trust questions from my devices\" in {AppSettings}, "
                + "or run agent-bridge-host config set launch.remoteFolderTrust true there and restart the host.";
        }
        if (probe.Active() is { } off) { return $"Answer at the machine: {off}."; }
        if (TrustDevices.Count == 0)
        {
            return $"Answer at the machine. No device is approved yet to answer these from: approve yours in {AppSettings}, "
                + "or add its id to launch.remoteFolderTrustDevices there.";
        }
        if (p is { TrustTyped: true }) { return "Answer at the machine: an answer was already typed into its window, and what it did is for a person there to see and finish."; }
        if (p is not null && Volatile.Read(ref p.Answering) != 0) { return "It is being answered from a device now."; }
        if (screen is null) { return "Answer at the machine: its window could not be read in full, so nothing is typed into it from here."; }
        return null;
    }

    TrustQuestion Question(Pending p)
    {
        var shown = p.Trust;
        var screen = shown?.Screen;
        var why = AtMachine(p, screen);
        return new TrustQuestion
        {
            Id = shown?.Id ?? "",
            Agent = p.Launcher.Id,
            Kind = p.Launcher.Kind,
            Label = p.Launcher.Label,
            Workspace = p.Launched.Workspace,
            Folder = p.Launched.Cwd ?? p.Where,
            Root = screen?.Root,
            RootNote = screen?.RootNote,
            Warning = screen?.Warning,
            AskedAt = p.TrustAt ?? p.At,
            Answerable = why is null,
            AtMachine = why,
        };
    }

    // Answers a folder-trust question for a person, whose device the caller has checked: types
    // into that agent's own console, by its process, only while the window still shows exactly
    // the question it read, and then waits to see the session start (trust) or the agent close
    // (quit). Nothing is ever typed twice: a key that did not have its effect is reported, and
    // the question is left for the machine. By request, so a resend gets the first outcome.
    public Task<TrustAnswerResult> AnswerTrustAsync(Guid request, string questionId, bool trust, string device, string by, CancellationToken cancellationToken = default) =>
        trustAnswers.Once(request, () => AnswerTrustOnceAsync(questionId, trust, device, by), r => log($"folder-trust answer {Short(request)} from {by}: {r.Outcome.ToString().ToLowerInvariant()}{(r.Reason is { } why ? $" ({why})" : "")}"));

    static TrustAnswerResult TrustRefused(string reason) => new(TrustAnswerOutcome.Refused, reason);

    async Task<TrustAnswerResult> AnswerTrustOnceAsync(string questionId, bool trust, string device, string by)
    {
        Pending? p;
        lock (pendingGate) { p = pending.FirstOrDefault(x => x.Trust?.Id == questionId); }
        if (p is null || !p.Asks(StartupQuestion.Trust)) { return TrustRefused("that question is no longer waiting: it was answered, or the agent closed"); }
        if (Stopped(device) is not null) { return TrustRefused(Refusal(device)); }
        if (Interlocked.CompareExchange(ref p.Answering, 1, 0) != 0) { return TrustRefused("that question is being answered from another device"); }
        var label = p.Launcher.Label;
        var choice = trust ? "trust" : "quit";
        // Whether a key of this answer may have reached the window: from then on nothing reads as
        // refused, which says nothing was typed.
        var wrote = false;
        try
        {
            // Never a second time: once a key may have reached its window, whatever it did is for
            // a person at the machine to see and finish.
            if (p.TrustTyped) { return TrustRefused("an answer was already typed into its window; answer at the machine"); }
            if (!AgentAlive(p)) { return TrustRefused($"{label} has closed"); }
            var window = p.Window ?? p.Started.ProcessId;
            var screen = await ReadTrustAsync(p, window);
            if (screen is null) { return TrustRefused("its window does not show that question in full now, so nothing was typed; answer at the machine"); }
            // The question the command was signed for, folder, root and words: one that changed is
            // another question, under another id.
            if (!Shown(p, questionId, screen)) { return TrustRefused("the question in its window has changed since it was shown; look at it again"); }

            // Trust: the highlight is moved to the option that trusts, the move is seen, and only
            // then is Enter pressed. Quit: Esc, which each of these agents reads as no.
            if (trust && screen.Selected != screen.TrustAt)
            {
                var steps = screen.TrustAt - screen.Selected;
                var move = string.Concat(Enumerable.Repeat(steps > 0 ? KeyPlan.Down : KeyPlan.Up, Math.Abs(steps)));
                // Asked again at every key, and again once the injector holds the typing slot:
                // agent-ha-bridge starting, the setting turned off or this device no longer
                // approved, while the window was read or another delivery typed, stops it there.
                if (Stopped(device) is not null) { return TrustRefused(Refusal(device)); }
                wrote = true;
                var moved = await injector.InjectAsync(window, new KeyPlan([new KeySend(move, false, 0, TrustKeyPauseMs, screen.Hold)]) { Proceed = () => Stopped(device) });
                wrote = moved.Status != InjectionStatus.NothingTyped;
                p.TrustTyped |= wrote;
                log($"launch {Short(p.Key)}: folder trust for {by}: {Math.Abs(steps)} {(steps > 0 ? "down" : "up")} -> {moved.Status} {moved.Detail}");
                if (moved.Status == InjectionStatus.NothingTyped)
                {
                    return Stopped(device) is not null ? TrustRefused(Refusal(device)) : TrustRefused(NothingTyped(moved.Detail));
                }
                if (moved.Status != InjectionStatus.Typed) { return TrustUnconfirmed("the highlight may have moved, but whether it did is not known"); }
                var asked = screen;
                screen = await ReadTrustAsync(p, window);
                if (screen is null || screen.Selected != screen.TrustAt) { return TrustUnconfirmed("the highlight was not seen on the option that trusts the folder, so Enter was not pressed"); }
                // Enter's expectations come from this read, so it must be the question the command
                // was signed for: the same as before the move, and still under that id.
                if (!StartupQuestions.SameQuestion(screen, asked) || !Shown(p, questionId, screen)) { return TrustUnconfirmed("the question in its window changed after the highlight moved, so Enter was not pressed"); }
            }
            if (Stopped(device) is { } halt) { return wrote ? TrustUnconfirmed($"the highlight was moved, but Enter was not pressed: {halt}") : TrustRefused(Refusal(device)); }
            var plan = new KeyPlan([new KeySend(trust ? "" : KeyPlan.Escape, trust, 0, 0, screen.Hold)]) { Proceed = () => Stopped(device) };
            var before = wrote;
            wrote = true;
            // Said before Esc goes: the agent can close on it while it is still being typed, and the
            // follow-up look that sees it gone then logs why from this, so a Quit read as a launcher
            // that exited on its own.
            if (!trust) { p.Declined = by; }
            var typed = await injector.InjectAsync(window, plan);
            wrote = before || typed.Status != InjectionStatus.NothingTyped;
            if (!trust && typed.Status == InjectionStatus.NothingTyped) { p.Declined = null; }
            p.TrustTyped |= wrote;
            log($"launch {Short(p.Key)}: folder trust for {by}: {choice}: {plan.Describe()} -> {typed.Status} {typed.Detail}");
            if (typed.Status == InjectionStatus.NothingTyped)
            {
                var stopped = Stopped(device);
                return before
                    ? TrustUnconfirmed(stopped is not null ? $"the highlight was moved, but Enter was not pressed: {stopped}" : "the highlight was moved, but its window changed before Enter, so Enter was not pressed")
                    : stopped is not null ? TrustRefused(Refusal(device)) : TrustRefused(NothingTyped(typed.Detail));
            }
            // Esc that closed the agent can end the worker's attach before it says it is done
            // (interrupted): whether Quit worked is then what the agent did, which is looked for.
            // A Trust not known to have gone whole is not.
            if (typed.Status != InjectionStatus.Typed && trust) { return TrustUnconfirmed($"the {choice} may not have reached {label}"); }
            if (!trust) { p.Declined = by; }
            return await ConfirmTrustAsync(p, trust);
        }
        catch (Exception e)
        {
            // A worker that failed part way may have typed: settled, so a resend gets this too.
            if (!wrote)
            {
                log($"launch {Short(p.Key)}: folder trust for {by}: {choice} failed before anything was typed: {e.Message}");
                return TrustRefused("nothing was typed; answer at the machine");
            }
            p.TrustTyped = true;
            log($"launch {Short(p.Key)}: folder trust for {by}: {choice} failed part way: {e.Message}");
            return TrustUnconfirmed($"the {choice} may not have reached {label}");
        }
        finally { Volatile.Write(ref p.Answering, 0); }
    }

    const int TrustKeyPauseMs = 300;

    // A folder-trust key that never went. A worker that did not start says so in Creative's
    // words (#995), the exception in the host's log only (#802), not as a window that changed.
    static string NothingTyped(string detail) => detail == Windows.WorkerInjector.NotStarted
        ? $"{DeliveryReasons.CouldNotDeliver}; answer at the machine"
        : $"its window changed before anything was typed ({detail}); answer at the machine";

    // Whether the window still shows the question that id named when it was shown: one value, read
    // once, so an id is never checked against another read's words.
    static bool Shown(Pending p, string questionId, StartupQuestions.TrustScreen screen) =>
        p.Trust is { } now && now.Id == questionId && StartupQuestions.SameQuestion(screen, now.Screen);

    // Why no key may go now for this device, asked before each one.
    string? Stopped(string device) =>
        probe.Active() ?? (!RemoteFolderTrust ? "answering from devices was turned off at the machine"
            : TrustDevices.Count == 0 ? "no device is approved to answer from any more"
            : !TrustDevices.Contains(device) ? "this device is no longer approved to answer from" : null);

    // What a refused device is told: the machine's reason, or how to approve this device.
    string Refusal(string device) =>
        !RemoteFolderTrust || probe.Active() is not null || TrustDevices.Count == 0 ? AtMachine(null, null)! : NotApproved(device);

    // Where a person at the machine turns on, and approves devices for, answering folder trust remotely.
    const string AppSettings = $"the {Product.App}'s Settings on that machine";

    // For a device not approved: what a person at the machine does to approve it.
    public static string NotApproved(string device) =>
        $"Answer at the machine, or approve this device ({device[..Math.Min(8, device.Length)]}) to answer folder-trust questions in {AppSettings}.";

    static TrustAnswerResult TrustUnconfirmed(string what) => new(TrustAnswerOutcome.Unconfirmed, $"Not confirmed: answer at the machine. {char.ToUpperInvariant(what[0])}{what[1..]}.");

    static TrustAnswerResult BypassAfterTrust(string label) => new(TrustAnswerOutcome.Unconfirmed,
        $"Not confirmed: the folder was trusted, and {label} is now asking in its window to confirm Bypass Permissions mode (Allow all). Only a person at the machine can answer that; the session appears here once they do.");

    // The agent's own process: the launcher's, or, once that handed the session on and exited,
    // the session's own, by its start time where discovery knows it.
    bool AgentAlive(Pending p)
    {
        if (!p.HandedOn) { return starter.Running(p.Started); }
        if (p.LiveId is not { } id || source.ProcessOf(id) is not { } owner) { return false; }
        return owner.StartedAt is not { } at || starter.Running(new Started(owner.Id, at));
    }

    async Task<StartupQuestions.TrustScreen?> ReadTrustAsync(Pending p, int window)
    {
        try
        {
            var screen = await injector.ReadScreenAsync(window);
            return StartupQuestions.ReadTrust(p.Launcher.Kind, screen.Rows, p.Launched.Cwd ?? "");
        }
        catch (Exception) { return null; }
    }

    async Task<bool> StillAskingAsync(Pending p)
    {
        try { return StartupQuestions.Read((await injector.ReadScreenAsync(p.Window ?? p.Started.ProcessId)).Rows) == StartupQuestion.Trust; }
        catch (Exception) { return false; }
    }

    // Trust is confirmed by the session starting (registered, and for Copilot its window ready),
    // which only happens once the question has gone; quit by the agent closing.
    async Task<TrustAnswerResult> ConfirmTrustAsync(Pending p, bool trust)
    {
        var label = p.Launcher.Label;
        var started = options.Time.GetTimestamp();
        while (options.Time.GetElapsedTime(started) < options.TrustConfirmWait)
        {
            await Task.Delay(options.PollInterval, options.Time);
            // Discovery runs on its own every second; looking here does not wait a pass.
            try { await source.RefreshAsync(); } catch (Exception) { }
            if (trust)
            {
                // Registered, and for Copilot its window ready: then the question is gone, which
                // is read once more for an agent that registers without its window being read.
                if (p.LiveId is { } id && (!p.Launcher.RegistersBeforeReady || p.Ready) && !await StillAskingAsync(p))
                {
                    return new TrustAnswerResult(TrustAnswerOutcome.Started) { Session = id };
                }
                // Claude's Allow all asks this next, once the folder is trusted: said for what it
                // is, and left for a person at the machine, never answered from here (#149, #158).
                if (p.Asks(StartupQuestion.BypassPermissions)) { return BypassAfterTrust(label); }
                if (p.LiveId is null && !AgentAlive(p)) { return TrustUnconfirmed($"{label} closed after the answer, before its session was seen"); }
            }
            else if (!AgentAlive(p))
            {
                // No longer asking from now, not from when following sees it gone after its grace:
                // a client asks again on this outcome, and found the launch still busy (live, the
                // app after a Quit from it). And for good: a look at its window begun before the
                // Quit can come back after this with the question it read, and set it again (#416).
                p.Closed = true;
                p.Question = StartupQuestion.None;
                OptionsStale();
                return new TrustAnswerResult(TrustAnswerOutcome.Declined, $"{label} was not trusted with {p.Where}, and closed; nothing was launched");
            }
        }
        if (trust && p.Asks(StartupQuestion.BypassPermissions)) { return BypassAfterTrust(label); }
        return TrustUnconfirmed(trust
            ? p.Question == StartupQuestion.Trust ? $"the question is still in {label}'s window" : $"{label}'s session was not seen to start within {options.TrustConfirmWait.TotalSeconds:0} s"
            : $"{label} was not seen to close within {options.TrustConfirmWait.TotalSeconds:0} s");
    }
    // A waiting folder-trust question as last read: its id and what it names, together.
    sealed record TrustSnapshot(string Id, StartupQuestions.TrustScreen? Screen);

    sealed class Pending(Guid key, Launcher launcher, string sessionId, Started started, string where, DateTimeOffset at, HashSet<string> codexBefore,
        string? worktree, string? reservation, LaunchedWith launched)
    {
        public Guid Key { get; } = key;
        public required string Principal { get; init; }
        public Launcher Launcher { get; } = launcher;
        public string SessionId { get; } = sessionId;
        public Started Started { get; } = started;
        public LaunchedConsoleSize? ConsoleSize;
        public string Where { get; } = where;
        public DateTimeOffset At { get; } = at;
        public HashSet<string> CodexBefore { get; } = codexBefore;
        public string? Worktree { get; } = worktree;
        public string? Reservation { get; } = reservation;
        public LaunchedWith Launched { get; } = launched;
        public Action<string>? AuditRegistered;
        public TaskCompletionSource<LaunchResult> Decided { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile StartupQuestion Question;
        // The question in the last window that could be read, and when: said when following ends (#4742).
        public StartupQuestion LastRead;
        public DateTimeOffset LastReadAt;
        public IReadOnlyList<string>? LastRows;
        public int Reads;
        public int UnreadableReads;
        public bool EverReady;
        public bool FooterSeen;
        public bool InputBoxSeen;
        // Seen to close after a person's Quit: it asks nothing from then on, whatever Question
        // says. Never unset, so a reader needs no lock against the follower's write (Asks).
        public volatile bool Closed;
        public bool Asks(StartupQuestion question) => !Closed && Question == question;
        public DateTimeOffset? TrustAt { get; set; }
        // While a folder-trust question waits: its id, and what its window last showed (null
        // when that could not be read in full). Answering is 1 while an answer is being typed.
        public volatile TrustSnapshot? Trust;
        public int Answering;
        // Whether a key of an answer from a device may have reached its window: then no other is.
        public volatile bool TrustTyped;
        // The window followed (the launcher's, or the process it handed the session on to), the
        // session once it is live, and who declined to trust the folder.
        public int? Window { get; set; }
        public volatile string? LiveId;
        // The session the restore record was told of (#780).
        public string? NotedId;
        public bool RegistrationObserved;
        public SessionProcess? RegisteredProcess;
        public volatile string? Declined;
        // A launcher that registers before its window is ready: whether the last look found it
        // ready, when its session registered, whether its launch has already answered for a
        // window never seen ready, and whether its launcher exited, handing the session on.
        public volatile bool Ready;
        public DateTimeOffset? RegisteredAt { get; set; }
        public CopilotInput? Transcript { get; set; }
        public bool ReadyMissed { get; set; }
        public bool HandedOn { get; set; }
        public bool RegisteredLate { get; set; }
        public int StartedDecided;
        public string? Bound { get; set; }
    }

    static string Short(Guid key) => key.ToString()[..8];

    // Says what is holding it, as agent-ha-bridge's launch note learned to: "discovery is
    // incomplete" alone sent somebody through the log for the process responsible, on a
    // machine where every launch had been refused all day.
    DiscoveryHeld? HeldFor(Plan plan) =>
        source.Held is { } held && held.Agents.Contains(plan.Launcher.Kind) && (plan.Resume is not null || plan.Launcher.ChoosesOwnSessionId) ? held : null;

    static string HeldReason(DiscoveryHeld held) =>
        $"Held: session discovery is waiting on {held.Reason}, so whether that session is still running cannot be told yet. Try again in a minute or two.";

    static string Short(string id) => id.Length > 8 ? id[..8] : id;

    static LaunchResult Refused(string reason) => new(LaunchOutcome.Refused, reason);
    static LaunchResult Refused(string reason, string code) => new(LaunchOutcome.Refused, reason) { Code = code };
    // Chief S54 (Dec 18, owner P1): a resume of a session its keeper still holds, in words a person reads, naming it so the form can open it.
    public const string StillHeadlessReason = "This session is still running headless. Open it instead.";
    static LaunchResult StillHeadless(string id) => new(LaunchOutcome.Refused, StillHeadlessReason) { Code = IInputOwnership.ConsoleRetired, Session = id };
    // Eng R5 (Dec 18): an ownership gate that cannot be read still refuses (fail closed), but says it could not check, not that the session runs headless.
    public const string CantCheckRunning = "Can't check running sessions: ";
    // resumableIncomplete.reason when sessions were left out because ownership could not be read; the cause follows.
    public const string UnreadablePrefix = "unreadable: ";
    // Copilot review (#8484): a suspended or unrestarted keeper leaves its ownership row, so Open is offered only for a live session.
    public const string HeadlessUnavailableReason = "This session runs headless, but it isn't running now, so there is nothing to open.";
    // Copilot review (#8484): a session id compares lowercase, as the stores keep it; and while discovery is held, whether it runs cannot be told.
    LaunchResult? Owned(string id) => Guid.TryParseExact(id, "D", out var g) && g.ToString("D") is var key && key != id ? Owned(key) : options.InputOwnership?.Read(id) switch
    {
        { Unreadable: { } cause } => Refused($"{CantCheckRunning}{cause}"),
        { Owned: true } when source.Held is { } held => new LaunchResult(LaunchOutcome.Busy, HeldReason(held)),
        { Owned: true } when source.Get(id) is not null => StillHeadless(id),
        { Owned: true } => Refused(HeadlessUnavailableReason),
        _ => null,
    };
    static LaunchResult QueueTimedOut => new(LaunchOutcome.Failed, "queue-timeout") { Code = "queue-timeout" };
    // The fixed codes of an unconfirmed launch that did start: its session registered but its window was not seen
    // ready, or its process started but no session appeared in time. A receipt carries them in place of the free text.
    public const string NotReadyCode = "target-not-ready";
    public const string NotRegisteredCode = "target-not-registered";
    // #7799: an unconfirmed answer for a request this host is still queueing or starting; a repeat of the same id is not launched again.
    public const string StartingCode = "starting";
    // The fixed codes of a refusal whose text a fleet receipt cannot carry: the machine could not start the session, no worker
    // credential was issued, launching is off, the workspace or its worktree failed, or the prompt is too long. A busy result is "busy".
    public const string BusyCode = "busy";
    public const string StartFailedCode = "start-failed";
    public const string CredentialCode = "credential";
    public const string KillSwitchCode = "kill-switch";
    public const string WorkspaceCode = "workspace";
    // An ungranted launch naming a workspace that is neither a listed label nor an existing folder by full path (#9067).
    public const string WorkspaceUnknownCode = "workspace-unknown";
    public const string BadArgumentCode = "bad-argument";
    // The Copilot account check refused the launch (#9088): the token was rejected, the account is unsigned or unreachable.
    public const string CopilotAccountCode = "copilot-account";

    // Needs-you text: Set up registers the hook; Codex then asks once for its hooks to be trusted, which
    // the host cannot read, so that is only a hint here and never a refusal.
    const string CodexHooksMissing = "codexHooksMissing: Codex has no hook registration on this machine, so a launched session could not report; run Set up for Codex on this machine, then approve Codex's hook trust prompt once";
}
