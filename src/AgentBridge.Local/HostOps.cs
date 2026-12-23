using AgentBridge.Protocol;

namespace AgentBridge.Local;

// The host's management ops, served on the local pipe only (never through the relay): what a
// desktop app needs to run the host for the person at the machine. docs/protocol/local-pipe.md.
public static class HostOps
{
    // In hello's capabilities on the pipe, beside the sessions ones.
    public const string Capability = "host.manage";
    public const string AgentReadinessCapability = "host.agents";
    public const string AgentsRefresh = "host.agents.refresh";
    public const string AgentSetupCapability = "host.agents.setup";
    public const string AgentMcpSetupCapability = "host.agents.setup.mcp";
    public const string AgentMcpMultiAgentSetupCapability = "host.agents.setup.mcp.multi-agent";
    public const string AgentsSetup = "host.agents.setup";
    public const string AgentInstallCapability = "host.agents.install";
    public const string AgentsInstall = "host.agents.install";
    public const string AgentsInstallCancel = "host.agents.install.cancel";
    public const string AgentVerificationCapability = "host.agents.verify";
    public const string AgentsVerify = "host.agents.verify";
    public const string AgentsVerifyCancel = "host.agents.verify.cancel";
    public const string AgentSignInCapability = "host.agents.signIn";
    public const string AgentsSignIn = "host.agents.signIn";

    // The person's script credentials (HA retirement row 1): the app lists, mints, rotates, revokes and ticks launch:fleet,
    // each press with the host's confirmation for that action. In hello only for the app, on Windows.
    public const string ScriptCredentialsCapability = "host.scripts";
    public const string ScriptList = "scripts.list";
    public const string ScriptConfirm = "scripts.confirm";
    public const string ScriptAdd = "scripts.add";
    public const string ScriptRevoke = "scripts.revoke";
    public const string ScriptGrantFleet = "scripts.grant-fleet";
    public const string ScriptRevokeFleet = "scripts.revoke-fleet";

    // The person approves a folder for launching from the app, no terminal (host.workspace.add). In hello only for the app.
    public const string WorkspacesCapability = "host.workspaces";
    public const string WorkspaceAdd = "host.workspace.add";
    public const string WorkspaceList = "host.workspace.list";
    public const string WorkspaceRemove = "host.workspace.remove";
    // The person reads or replaces the role catalog, fleet.roles (#6862 N8b). Person-only, like the workspace ops.
    public const string FleetRoles = "host.fleet.roles";
    // Phase 1 (#6382): the agent switches and role catalog on this machine, from the person in the local app (as manage.agents.set
    // from another device): data { args, roles? }, args as that press's signed args.
    public const string AgentSwitches = "host.agents.switches";

    public const string Status = "host.status";
    // Answers with the status, then sends a host.status event whenever it changes.
    public const string Subscribe = "host.subscribe";
    public const string StatusEvent = "host.status";
    public const string SignIn = "host.signIn";
    public const string SignInCancel = "host.signIn.cancel";
    public const string Settings = "host.settings";
    public const string Restart = "host.restart";
    public const string Stop = "host.stop";
    // The account this host signed in to, token included, so the app can reach the account's
    // other machines through the relay as a device of its own without a second sign-in. For
    // the app alone, like every management op: never an agent session's to read.
    public const string RelayAccount = "host.relay.account";
    // The app tells its host what its updater is doing, for the host to serve to the account's
    // other devices (update.*, docs/protocol/v1-update.md), and which of the host's asks
    // (HostStatus.UpdateAsks) it has taken on. The canonical app may report regardless of ancestry;
    // this does not give it person-only management authority.
    public const string UpdateReport = "host.update.report";
    // The app is about to stop the host, or replace it with an update (#238): the host starts no
    // usage probe whose process would go with it for the next while, and says whether one is still
    // running or in its grace. Ordinary Stop waits until none is before stopping the host. For the app
    // alone, like every management op. An older host answers "unknown op": it runs no such probe.
    public const string ProbeHold = "host.probes.hold";
    // The host's own newest crash records (#742), for the app to offer on its next launch. For the app alone, like every
    // host.* op that is not a read; an older host answers "unknown op", and the app offers nothing.
    public const string Crashes = "host.crashes";
    // Roster performance and reliability counters (RosterStats; `agent-bridge-host roster stats`): counts, fixed codes and
    // latencies only, so any local caller may read them.
    public const string RosterStats = "host.roster.stats";
    // Update now's departure (#1159, docs/protocol/v1-update.md, Going, step 3): the app, its
    // download checked and its probe hold over, asks the host to leave for the press it carries.
    // The host takes #805's quiet lease as purpose Update, compares what is busy with what the
    // person confirmed, announces and commits (UpdateService.DepartAsync), and answers committed
    // (the app then stops it and installs), waiting (the download kept for the next quiet moment)
    // or refused. For the app alone, like every management op. This is the departure step #870's
    // lane owns: wired here, minimally, to the contract the design gives it. An older host answers
    // "unknown op", and the press ends refused.
    public const string UpdateDepart = "host.update.depart";
    // Approve-gesture enrollment (#3450, brief 184): this host's v1 enrollment descriptor and the
    // state of its one open attempt. For the app alone, like every management op; never the relay's.
    public const string EnrollDescribe = "host.enroll.describe";
    public const string EnrollStatus = "host.enroll.status";
    // Code 2 as the person typed it here, and the pin once the approver's add is in the chain (brief 184b).
    public const string EnrollCode = "host.enroll.code";
    public const string EnrollFinish = "host.enroll.finish";
}

// Request: the asker's id for this stop, carried back in the reason for refusing it (StopRefusal.Request); older hosts ignore it.
public sealed record HostStopRequest(bool AbandonUsageProbes = false, bool PlannedReplacement = false, TimeSpan? TurnWait = null, string? Request = null)
{
    // The host's refusal while a delivery or typing outlasts its stop fence: the app's updater
    // keeps the install it was carrying and tries again, rather than failing it (#6493). Every app since matches these exact words,
    // so they never change: what was busy is said beside them, in HostStatus.StopRefused.
    public const string DeliveryBusy = "a delivery or typing is still in progress; the host was not stopped, try again later";

    // An update's stop holds new deliveries at once and waits this long for those already admitted
    // to finish typing and confirming (a Lite confirmation alone may take 60 s), rather than refusing
    // after a planned stop's 15 s; ReplacementCall is how long the app waits for the host's answer.
    public static readonly TimeSpan ReplacementFence = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan ReplacementCall = ReplacementFence + TimeSpan.FromSeconds(25);

    // A person's Update (TurnWait, #8864): headless keepers between turns are held at once and those in a turn get
    // this long to finish it (never cut), retried on the host's clock; past it the stop is refused DeliveryBusy and
    // every held keeper is given back. The host takes no longer than this whatever the app asks; the app's call
    // waits ReplacementCall beyond it.
    public static readonly TimeSpan PersonTurnWait = TimeSpan.FromMinutes(10);
    // An unattended auto-update gets a shorter wait (#2866): without one it needed every headless session
    // idle at one instant, which a busy host never was (one VM, Dec 20: refused on 6 tries, a different session in a turn each time).
    public static readonly TimeSpan AutoTurnWait = TimeSpan.FromMinutes(3);
    public static TimeSpan? TurnWaitFor(TimeSpan? asked) =>
        asked is { } wait && wait > TimeSpan.Zero ? (wait < PersonTurnWait ? wait : PersonTurnWait) : null;

    // The refusal past it: DeliveryBusy (the app retries on that prefix), with how many sessions were still in a turn.
    public static string TurnsBusy(int busy, TimeSpan wait) =>
        $"{DeliveryBusy} ({busy} headless session{(busy == 1 ? "" : "s")} still in a turn after {wait.TotalMinutes:0.#} min; none was interrupted, and every session held was resumed)";
    // The refusal at the stop itself (#9039): DeliveryBusy too, naming the turn that refused it.
    public static string TurnBusyNow(string why, bool resumed = false) =>
        $"{DeliveryBusy} ({why}; none was interrupted{(resumed ? ", and every session held was resumed" : "")})";
}

// What made the host refuse a stop with DeliveryBusy: a typed delivery or typing outlasting the fence; a typing worker that failed and cannot be proven
// gone; a headless session in a turn (Session, Name); keepers that could not be suspended or ended; another stop holding the latch. Unknown reads as Other.
[UnknownAs(Other)]
public enum StopRefusalKind { Other, Delivery, WorkerUncertain, HeadlessTurn, KeepersNotSuspended, StopUnderWay }

// Why the host refused its last host.stop (HostStatus.StopRefused). On Dec 18 an update waited all day on a headless session's turn while
// the app could say only DeliveryBusy's words, under "an unexpected error"; host.log alone named the session. Session and Name: the session's
// id and fleet name, for HeadlessTurn. The host's log line (Says) and the app's words (Waiting) are made from the one record, so they agree.
public sealed record StopRefusal(StopRefusalKind Kind, DateTimeOffset? At = null, string? Session = null, string? Name = null, string? Request = null)
{
    // Said this long after its refusal: the app retries after minutes and shows its LATEST refusal's reason; a stale one is worse than none.
    public static readonly TimeSpan SaidFor = TimeSpan.FromSeconds(60);

    string Who() => (Name, Session is { Length: > 0 } id ? id[..Math.Min(8, id.Length)] : null) switch
    {
        ({ Length: > 0 } name, { } start) => $"{name} ({start})",
        ({ Length: > 0 } name, null) => name,
        (_, { } start) => start,
        _ => "(not named)",
    };

    // As the host's log says it, after "not stopping for the update yet: " or "the host was not stopped: ".
    public string Says() => Kind switch
    {
        StopRefusalKind.Delivery => "a delivery or typing is still in progress",
        StopRefusalKind.WorkerUncertain => "a typing worker that failed may still be sending keys, and its end cannot be confirmed",
        StopRefusalKind.HeadlessTurn => $"headless session {Who()} is in a turn",
        StopRefusalKind.KeepersNotSuspended => "headless keepers could not be suspended",
        StopRefusalKind.StopUnderWay => "another stop of the host is already under way",
        _ => "the host is busy",
    };

    // As a person is told it while an update waits.
    public string Waiting() => Kind switch
    {
        StopRefusalKind.Delivery => "Waiting for a delivery or typing to finish before updating",
        StopRefusalKind.WorkerUncertain => "Waiting until a typing worker that failed is confirmed gone before updating",
        StopRefusalKind.HeadlessTurn => $"Waiting for {(Name is { Length: > 0 } name ? name : $"session {Who()}")} to finish its turn before updating",
        StopRefusalKind.KeepersNotSuspended => "Waiting for this machine's headless sessions to pause before updating",
        StopRefusalKind.StopUnderWay => "Waiting for another stop of the host to finish before updating",
        _ => "Waiting for the host to be ready before updating",
    };
}

// host.update.depart's request: the press (an Update now's request) the app is carrying. KeepRunning (D3c, a slot install,
// sent only while the activation setting is on): the same checks and lease as a departure, but nothing is announced,
// committed or stopped; omitted when false, so the legacy request is unchanged.
public sealed record UpdateDepartRequest(string Request, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool KeepRunning = false);

// host.update.depart's answer: Committed (the host is fenced until it exits; Transition names the
// departure), Waiting (Code is the waiting code: turn-running, question-waiting or unknown) or
// Refused (Code says why, as UpdateCommandResult.Code), or Cleared (KeepRunning only: every check passed, the lease is let
// go, nothing departed; the app installs without stopping the host). An unknown outcome reads as Refused.
[UnknownAs(Refused)]
public enum UpdateDepartOutcome { Committed, Waiting, Refused, Cleared }

public sealed record UpdateDepartResult(UpdateDepartOutcome Outcome, string? Code = null, string? Transition = null);

// host.probes.hold's answer. Busy: a probe whose process goes with the host is running or in its
// grace; Why says which, for the app's log.
public sealed record ProbeHoldResult(bool Busy, string? Why = null);

// host.crashes' answer: each record exactly as JournalCodec writes it (closed fields, no text), newest first.
public sealed record HostCrashesResult(IReadOnlyList<System.Text.Json.JsonElement> Records);

// A device's press of Check or Install, waiting for this machine's app: carried in the host's
// status, which the app follows, until the app says it has taken it (UpdateReport.Taken). By:
// the device, as the host's log names it ("pwa 1a2b3c4d"). Now: an Update now (#1159), an Install
// that skips the app's wait for a quiet machine; it is handed only to an app that says it carries
// one (UpdateReport.CarriesUpdateNow), so an older app never reads it as a plain Install.
public sealed record UpdateAsk(string Request, UpdateAskKind Kind, string By, DateTimeOffset At, UpdateNowAsk? Now = null);

// An Update now's terms, as the person signed them: the release they were shown, what they
// confirmed it may go over (absent on a quiet machine), and the end of the press's life (15 minutes
// from its signature), after which the host admits departure only at a quiet moment.
public sealed record UpdateNowAsk(string Release, UpdateBusy? Accept, DateTimeOffset Until);

// An unknown kind reads as Check, which changes nothing on the machine.
[UnknownAs(Check)]
public enum UpdateAskKind { Check, Install }

// host.update.report: the app's updater now, and the asks it has taken on. CarriesUpdateNow: the app
// can carry an Update now (#1159); an older one says nothing, and the devices are told old-app.
public sealed record UpdateReport(UpdateState State, IReadOnlyList<string>? Taken = null, bool CarriesUpdateNow = false);

// host.relay.account: the relay that issued the account, and the account. Token is a bearer
// credential for that relay, as private as the device key.
public sealed record RelayAccount(string Relay, string Token, string AccountId, string Login);

// host.relay.account's request: the app's own device id, when it says it (#801). The host then
// refuses manage.* through the relay from that key: the app manages its own machine from Settings,
// and an agent here could use its key as the same user. Absent from an older app.
public sealed record RelayAccountRequest(string? Device = null);

[UnknownAs(Off)]
public enum RelayState { Off, SignedOut, Connecting, Connected, Refused }

[UnknownAs(Idle)]
public enum SignInState { Idle, Pending, Failed }

public sealed record HostAccount(string Login, string AccountId);

// Off: this host never goes to the relay (--local-only). SignedOut: nobody has signed in on
// this profile. Refused: the relay turned the account down; sign in again.
public sealed record RelayStatus(RelayState State, string? Url = null, string? Detail = null, DateTimeOffset? Since = null);

public sealed record FleetPublicationStatus(string Result, int SkippedInvalidIds = 0, int Failures = 0, DateTimeOffset? NextRetry = null, string? Failure = null);

public sealed record HostSigningStatus(string Result, string? Storage = null, string? KeyId = null);

// A device-flow sign-in the host is running: the code to enter, and where. A failed one also says why as a closed reason
// (and the relay's HTTP status where it answered with one), which the app keeps in its diagnostics journal (#7608): Error is
// the text a person reads, never journalled. Attempt numbers this host run's sign-ins (0 before the first), the same on every
// status of one, so a reader that missed an attempt's Pending still knows a new one ended.
public sealed record SignInStatus(SignInState State, string? UserCode = null, string? VerificationUri = null, DateTimeOffset? ExpiresAt = null, string? Error = null,
    SignInFailure? Failure = null, int? HttpStatus = null, int Attempt = 0);

// Unreachable: the relay did not answer. Refused: it answered with an HTTP error. Denied: the device flow ended with GitHub's
// or the relay's refusal. Expired: the code ran out. Cancelled: the person cancelled, or the host's 20 minutes ran out.
[UnknownAs(Other)]
public enum SignInFailure { Other, Unreachable, Refused, Denied, Expired, Cancelled }

// What the host's config.json says now. A change takes effect when the host restarts, which
// RestartRequired on the status says.
// RemoteFolderTrust: launch.remoteFolderTrust, folder-trust questions answered from a person's devices.
// RemoteFolderTrustDevices: launch.remoteFolderTrustDevices, the devices (by id) approved to answer
// them; null when none is.
// DevBoxKeepAwake: devBox.keepAwake, keeping this Dev Box from hibernating on disconnect.
// EscapedApproval: permissions.escapedApproval, confirm or machine (#803); null from a host before it.
// EscapedApprovalDevices: permissions.escapedApprovalDevices, the devices that may confirm one; null
// while absent, when the folder-trust devices may, and only while folder trust is on.
// PhoneSignIn: permissions.phoneSignIn, signing an agent in from a person's device (#972).
// FleetLaunchRule: fleetNames.launchRule, on or off, read fresh for each launch; null from older hosts.
// AgentMessagingScope: the effective agentMessaging scope (docs/design/beta-messaging.md section 3), same-person or off,
// read fresh for each message, with the kill epoch and agentMessaging.remote counted in; null from older hosts.
// AgentMessagingOffBy: why messaging is off although the config does not ask for it: "kill" when a recorded kill with no
// agentMessaging.remote own-account keeps it off (only a person at the machine sets that key); null otherwise.
public sealed record HostSettingsView(bool RemoteApproval, string? Name = null, bool RemoteFolderTrust = false, IReadOnlyList<string>? RemoteFolderTrustDevices = null,
    bool DevBoxKeepAwake = false, string? EscapedApproval = null, IReadOnlyList<string>? EscapedApprovalDevices = null, bool PhoneSignIn = false, bool FleetShare = true, string? FleetLaunchRule = null,
    string? AgentMessagingScope = null, string? AgentMessagingOffBy = null)
{
    // By the devices in it, not the list object, so a restart is not asked for because two reads
    // of the same file made two lists.
    public bool Equals(HostSettingsView? other) =>
        other is not null && RemoteApproval == other.RemoteApproval && Name == other.Name && RemoteFolderTrust == other.RemoteFolderTrust
        && (RemoteFolderTrustDevices ?? []).SequenceEqual(other.RemoteFolderTrustDevices ?? [], StringComparer.Ordinal)
        && DevBoxKeepAwake == other.DevBoxKeepAwake && EscapedApproval == other.EscapedApproval
        && (EscapedApprovalDevices is null) == (other.EscapedApprovalDevices is null)
        && (EscapedApprovalDevices ?? []).SequenceEqual(other.EscapedApprovalDevices ?? [], StringComparer.Ordinal)
        && PhoneSignIn == other.PhoneSignIn && FleetShare == other.FleetShare && (FleetLaunchRule ?? "on") == (other.FleetLaunchRule ?? "on") && (AgentMessagingScope ?? "same-person") == (other.AgentMessagingScope ?? "same-person")
        && AgentMessagingOffBy == other.AgentMessagingOffBy;

    public override int GetHashCode() => HashCode.Combine(RemoteApproval, Name, RemoteFolderTrust, RemoteFolderTrustDevices?.Count ?? 0, DevBoxKeepAwake);
}

// The Dev Box keep-awake (devBox.*, docs/host-config.md), present when this machine is a Microsoft
// Dev Box: when the Dev Box agent is installed, whether or not the host can use its settings.
// KeepAwake: whether passes run now. Last: the last pass, its outcome in agent-ha-bridge's words
// (skipped, delayed, safe, no-action, blocked, failed) or the host's own (stood-back, busy,
// not-a-devbox), and what it did; Alarming when a person should look (failed, blocked, or a
// stand-back with no evidence agent-ha-bridge keeps it awake: the Dev Box may hibernate). NextAt:
// when the next pass is due, while on. Problem: why the agent's settings could not be used, when
// they could not, so the Dev Box cannot be kept awake.
public sealed record DevBoxStatus(bool KeepAwake, int IntervalMinutes, DevBoxPass? Last = null, DateTimeOffset? NextAt = null, string? Problem = null);

public sealed record DevBoxPass(DateTimeOffset At, string Outcome, string Detail, bool Alarming = false);

public sealed record HostStatus
{
    public required string Version { get; init; }
    public bool Dev { get; init; }
    public required string Profile { get; init; }
    public required string Folder { get; init; }
    public required int ProcessId { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public bool Elevated { get; init; }
    public required MachineInfo Machine { get; init; }
    public HostAccount? Account { get; init; }
    public required RelayStatus Relay { get; init; }
    public FleetPublicationStatus? FleetPublication { get; init; }
    public HostSigningStatus? HostSigning { get; init; }
    public required SignInStatus SignIn { get; init; }
    // Why delivery is off: agent-ha-bridge is running for this user (design G5). Null when it
    // is not, so answers, replies and stops are this host's to deliver.
    public string? AgentHaBridge { get; init; }
    // Why the Home Assistant connector is not reaching Home Assistant: it rejected the token, or
    // has banned this machine's address, with what to do. Null when nothing is refused.
    public string? HomeAssistant { get; init; }
    public required HostSettingsView Settings { get; init; }
    public bool RestartRequired { get; init; }
    // The host's log file, for an app to show the end of.
    public string? Log { get; init; }
    // Presses of Check and Install from the account's other devices, for the app to act on.
    public IReadOnlyList<UpdateAsk>? UpdateAsks { get; init; }
    // Why the host acts on nothing from other devices now (delivery.readOnly, or agent-ha-bridge
    // running), absent when it does: an install a device asked for before is not carried out.
    public string? ReadOnly { get; init; }
    // The profile's disk for fleet launches (#2771): "diskLow: ..." under 1 GiB free (the fleet grant and fleet launches are refused), "disk unknown" when
    // free space cannot be read (launches are still allowed), absent when fine.
    public string? Disk { get; init; }
    public string? PathWarning { get; init; }
    // Cross-machine sends held in the sender outbox (#6809): "Sender outbox: N held (X MB), M unreadable"; absent when empty or on older hosts.
    public string? SenderCustody { get; init; }
    // An inbox store the host cannot open or read for input ownership (#7788); absent when every store reads, and on older hosts.
    public string? InboxStore { get; init; }
    // The Dev Box keep-awake, absent when this machine is not a Dev Box.
    public DevBoxStatus? DevBox { get; init; }
    // Read-only setup evidence; absent on older hosts and until the first scan completes.
    public AgentReadinessReport? Agents { get; init; }
    public AgentInstallProgress? AgentInstallation { get; init; }
    public AgentMcpRegistrationNotice? McpRegistration { get; init; }
    // Who can sign an agent in on this machine from their device (#972), read-only, from the
    // machine's person-device roster: none until #55's roster lands. Absent from an older host.
    public SignInDevices? SignInDevices { get; init; }
    // Current-host-run tests, latest per selected launcher; no persisted ready flags.
    public IReadOnlyList<AgentVerificationReport>? AgentVerifications { get; init; }
    // Why this host last refused a host.stop (DeliveryBusy), with the request it refused; the app reads it on the pipe that was refused and
    // takes only its own. Absent when none was refused, once what it names is over or after StopRefusal.SaidFor, and from an older host.
    public StopRefusal? StopRefused { get; init; }
}

// host.signIn: start GitHub's device flow through this relay (or the one the profile used).
public sealed record SignInRequest(string? Relay = null);

// host.settings: any of these; absent ones are left as they are. Name "" clears it.
// RemoteFolderTrustDevices replaces the whole list ([] approves none). RemoteFolderTrustDevicesWas:
// the list that one was made from; when the host's differs (another app, or a person's terminal,
// changed it meanwhile), nothing is changed and the result says Conflict, so a device revoked
// elsewhere is never approved again by a list made before. DevBoxKeepAwake: devBox.keepAwake,
// applied at once. PhoneSignIn: permissions.phoneSignIn, at the next start.
// FleetLaunchRule: fleetNames.launchRule, on or off, applied at the next launch without restart.
// AgentMessagingScope: agentMessaging.scope, same-person or off, applied from the next message without restart; only a
// person's app may send it, and a kill (agentMessaging.remote off) keeps it off, which refuses the change.
public sealed record SettingsRequest(bool? RemoteApproval = null, string? Name = null, bool? RemoteFolderTrust = null, IReadOnlyList<string>? RemoteFolderTrustDevices = null,
    IReadOnlyList<string>? RemoteFolderTrustDevicesWas = null, bool? DevBoxKeepAwake = null, bool? PhoneSignIn = null, string? FleetLaunchRule = null,
    string? AgentMessagingScope = null, bool RegisterMcp = false);

public sealed record SettingsResult(HostSettingsView Settings, bool RestartRequired, bool Conflict = false, AgentMcpRegistrationNotice? McpRegistration = null,
    // Everything asked for was saved, but the MCP entry could not be brought up to date: what was found, for the person to read.
    string? McpProblem = null);

public sealed record AgentSetupRequest(string Agent, string Action, bool RegisterMcp = false);

// A failure can leave owned, repairable partial work. Neither completion nor a restart is
// evidence of authentication, hook trust or a successful fresh session.
public sealed record AgentSetupResult(bool Completed, string Detail, bool RestartRequired, AgentMcpRegistrationNotice? McpRegistration = null);

public sealed record AgentMcpRegistrationNotice(string ConfigPath, string? BackupPath, bool Migrated);

public sealed record AgentInstallRequest(string Agent, bool AcceptAgreements = false);
public sealed record AgentInstallResult(bool Completed, string Detail, string? Executable = null);
public sealed record AgentInstallProgress(string Agent, bool InProgress, string Detail, bool Blocked = false);
public sealed record AgentSignInRequest(string Agent, bool Confirmed = false);
public sealed record AgentSignInResult(bool Opened, string Detail);
