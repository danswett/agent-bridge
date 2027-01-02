using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// What HostControl needs from the process it manages, so tests can stand in for it.
public sealed class HostControlOptions
{
    public required string Profile { get; init; }
    public required string Folder { get; init; }
    public required string Version { get; init; }
    public bool Dev { get; init; }
    public bool Elevated { get; init; }
    public required MachineInfo Machine { get; init; }
    // What the host is running with; config.json may since have changed.
    public required HostSettingsView Running { get; init; }
    public bool LocalOnly { get; init; }
    public string? Log { get; init; }
    public Func<HostAccount?> Account { get; init; } = () => null;
    // The account's token with the relay that issued it, for host.relay.account: one snapshot,
    // so a sign-in to another relay never pairs the new token with the old relay's address.
    public Func<RelayAccount?> Credential { get; init; } = () => null;
    // The device id the app beside this host gives when it reads the relay account (#801).
    public Action<string?>? LocalAppDevice { get; init; }
    // host.crashes (#742): the host's newest crash records, closed fields only (HostCrashes). Null where there is no journal.
    public Func<IReadOnlyList<JsonElement>>? Crashes { get; init; }
    // host.roster.stats: RosterStats as read now; null where this host keeps none.
    public Func<object?>? RosterStats { get; init; }
    // Who can sign an agent in here from their device (#972), given the app's device id: read-only,
    // for the app's Settings. Null where nothing says.
    public Func<string?, SignInDevices>? SignInDevices { get; init; }
    public Func<Uri?> Relay { get; init; } = () => null;
    // The relay a sign-in naming this one goes to: a release host's is always the one relay.
    public Func<Uri, Uri> RelayFor { get; init; } = relay => relay;
    public Func<string?> AgentHaBridge { get; init; } = () => null;
    // What Home Assistant's refusals of this machine say now (HaAuthGuard.Problem), or null.
    public Func<string?> HomeAssistant { get; init; } = () => null;
    public Func<FleetPublicationStatus?> FleetPublication { get; init; } = () => null;
    // GitHub's device flow through a relay: (relay, show(code, uri), ct) -> the account.
    public required Func<Uri, Action<string, string>, CancellationToken, Task<SignInResult>> SignIn { get; init; }
    // Keeps a finished sign-in (the profile's account and relay) and starts using it.
    public required Action<SignInResult, Uri> SignedIn { get; init; }
    public required Action Stop { get; init; }
    public Action? AbandonUsageProbes { get; init; }
    public Action? PrepareReplacement { get; init; }
    public Func<Task<IDisposable?>>? PrepareStop { get; init; }
    // An update's stop (PlannedReplacement): the same fence, waiting longer (HostStopRequest.ReplacementFence).
    // With the request's TurnWait (a person's Update, #8864) keepers in a turn get that long to finish it; past it a person's press (OverTurns) goes on (#9043), an unattended one is refused until it has refused for turns for an hour (#10714).
    public Func<TimeSpan?, bool, CancellationToken, Task<IDisposable?>>? PrepareUpdateStop { get; init; }
    public required Action Restart { get; init; }
    // The same restart, for a host.restart that says a person asked for it (#1964); Restart where nothing is given.
    public Action? RestartAsked { get; init; }
    // U4b: a host.restart for a slot switch ({"switch":{"transaction","generation"}}) first writes the switch's baseline
    // (SwitchBaseline.Write): null when written, otherwise why not, and the host does not leave. Null here refuses every switch.
    public Func<string, long, string?>? SwitchBaseline { get; init; }
    // host.probes.hold: holds the usage probes whose process goes with the host, and says why the
    // host should not be stopped yet, or null when it may be (#238).
    public Func<string?> HoldProbes { get; init; } = () => null;
    public TimeProvider Time { get; init; } = TimeProvider.System;
    // Applies launch.remoteFolderTrust to the running host when the app changes it; null where it
    // takes a restart like the rest.
    public Action<bool>? ApplyRemoteFolderTrust { get; init; }
    // And launch.remoteFolderTrustDevices, the devices approved to answer them.
    public Action<IReadOnlyList<string>>? ApplyRemoteFolderTrustDevices { get; init; }
    // Applies devBox.keepAwake to the running host's keep-awake; null where there is none (not
    // Windows), and a change takes a restart.
    public Action<bool>? ApplyDevBoxKeepAwake { get; init; }
    // The Dev Box keep-awake's state for the status; null when this is not a Dev Box.
    public Func<DevBoxStatus?> DevBox { get; init; } = () => null;
    // Other devices' presses of Check and Install, carried to the app in the status, and the
    // app's reports of its updater (host.update.report); null where there is nothing to carry.
    public UpdateService? Updates { get; init; }
    // Why the host acts on nothing from other devices now, or null (HostStatus.ReadOnly): as
    // pushed with every status, which may be a few seconds old (agent-ha-bridge is looked for at
    // most every few seconds), and as host.status asks it, afresh. That is what the app reads
    // just before it stops the host for an install a device asked for.
    public Func<string?> ReadOnly { get; init; } = () => null;
    public Func<string?>? ReadOnlyNow { get; init; }
    // HostStatus.Disk: what ProfileDisk says of the profile's disk; null when fine.
    public Func<string?> Disk { get; init; } = () => null;
    public Func<string?> PathWarning { get; init; } = () => null;
    public Func<string?> SenderCustody { get; init; } = () => null;
    public Func<string?> InboxStore { get; init; } = () => null;
    public Func<UpdateTurnWait?> UpdateTurnWait { get; init; } = () => null;
    public AgentReadinessService? Agents { get; init; }
    public AgentSetupService? AgentSetup { get; init; }
    public AgentInstallService? AgentInstall { get; init; }
    // Host-only seam for graceful departures; it is not exposed as a pipe/relay operation.
    public LifecycleCoordinator? Lifecycle { get; init; }
    public AgentVerificationService? AgentVerification { get; init; }
    public AgentCliSignInService? AgentSignIn { get; init; }
    // Approve-gesture enrollment's descriptor and attempt state (HostEnrollment), app-only on the pipe.
    public Func<(string? Descriptor, string? Refusal)>? EnrollDescribe { get; init; }
    public Func<string>? EnrollStatus { get; init; }
    // Code 1 to show, code 2 as typed, and the pin once the approver's add is in the relay's chain (brief 184b).
    public Func<(string? Code, DateTimeOffset? Expires, string? Peer)>? EnrollShown { get; init; }
    public Func<string, string>? EnrollCode { get; init; }
    public Func<Task<string>>? EnrollFinish { get; init; }
}

// The host's management ops (AgentBridge.Local.HostOps), for the desktop app on the local
// pipe only: what the host is and how it is doing, signing it in to the relay, its settings,
// and stopping or restarting it. The relay's channels never reach this.
public sealed class HostControl
{
    public LifecycleCoordinator? Lifecycle => options.Lifecycle;
    // #805 N1: the committed-departure watchdog's state, for this host's status/health readers.
    // Deliberately not in HostStatus: that is the app's local-pipe contract.
    public DepartureStatus Departure => options.Lifecycle?.Departure ?? DepartureStatus.None;
    readonly HostControlOptions options;
    internal object RoleLaunchSettings(JsonElement data, Action authorizeChange)
    {
        lock (settingsGate) { return FleetRoleLaunchSettings.Handle(options.Folder, data, log, authorizeChange); }
    }

    internal object WorkspaceFleetWorkers(JsonElement data)
    {
        lock (settingsGate) { return FleetWorkerSettings.Handle(options.Folder, data, log); }
    }

    // host.agents.switches: the same parse, catalog binding and write as manage.agents.set (ManageAgents), for the local app.
    internal object AgentSwitches(JsonElement data, Action authorizeChange)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => p.Name is not ("args" or "roles")))
        { throw new InvalidOperationException("refused: host.agents.switches takes { args, roles? }"); }
        var (change, reason, detail) = ManageAgents.Parse(data.TryGetProperty("args", out var args) ? args : null);
        if (change is { } parsed) { (change, reason, detail) = ManageAgents.Bind(parsed, data); }
        lock (settingsGate)
        {
            if (change is null) { return new { outcome = "refused", reason, detail }; }
            authorizeChange();
            var (outcome, refused, said) = ManageAgents.Apply(options.Folder, change);
            log($"local pipe: {HostOps.AgentSwitches} by the local app: {outcome.ToString().ToLowerInvariant()}{(refused is null ? "" : $": {refused}")}: {said}");
            return new { outcome = outcome.ToString().ToLowerInvariant(), reason = refused, detail = said };
        }
    }

    internal object FleetRoles(JsonElement data, Action authorizeChange)
    {
        lock (settingsGate) { return FleetRoleCatalogSettings.Handle(options.Folder, data, log, authorizeChange); }
    }

    internal object WorkspaceAdd(JsonElement data)
    {
        lock (settingsGate) { return WorkspaceAddOp.Handle(options.Folder, data, log); }
    }

    internal object WorkspaceList()
    {
        lock (settingsGate) { return WorkspaceRemoveOp.List(options.Folder, log); }
    }

    internal object WorkspaceRemove(JsonElement data)
    {
        lock (settingsGate) { return WorkspaceRemoveOp.Handle(options.Folder, data, log); }
    }

    readonly Action<string> log;
    readonly object gate = new();
    readonly DateTimeOffset startedAt;
    // What the host runs with: options.Running, and a setting applied since without a restart.
    HostSettingsView running;
    readonly Dictionary<IProtocolChannel, Subscriber> subscribers = [];
    RelayStatus relay;
    SignInStatus signIn = new(SignInState.Idle);
    CancellationTokenSource? signInStop;
    long version;
    // The device id the app beside this host gave last (host.relay.account), for its own row.
    string? appDevice;

    public HostControl(HostControlOptions options, Action<string>? log = null)
    {
        this.options = options;
        this.log = log ?? (_ => { });
        startedAt = options.Time.GetUtcNow();
        running = options.Running;
        if (options.Updates is { } updates) { updates.AsksChanged += Changed; }
        if (options.Agents is { } agents) { agents.Changed += Changed; }
        if (options.AgentSetup is { } setup) { setup.Changed += Changed; }
        if (options.AgentInstall is { } install) { install.Changed += Changed; }
        if (options.AgentVerification is { } verification) { verification.Changed += Changed; }
        relay = options.LocalOnly ? new RelayStatus(RelayState.Off, Detail: "this host serves this machine's apps only (--local-only)")
            : options.Account() is null ? new RelayStatus(RelayState.SignedOut, options.Relay()?.ToString())
            : new RelayStatus(RelayState.Connecting, options.Relay()?.ToString());
    }

    // agent-ha-bridge's state is read for every status the app asks for; looking at most every
    // few seconds keeps that from listing the session's named objects on every event. The first
    // read always looks: a "never looked" sentinel of long.MinValue overflowed the subtraction
    // and kept it from ever looking.
    public static Func<string?> Cached(Func<string?> probe, Func<long> milliseconds, long everyMs = 5000)
    {
        var gate = new object();
        long? at = null;
        string? last = null;
        return () =>
        {
            lock (gate)
            {
                var now = milliseconds();
                if (at is not { } then || now - then > everyMs) { last = probe(); at = now; }
                return last;
            }
        };
    }

    public HostStatus Status(bool fresh = false)
    {
        lock (gate) { return StatusLocked(fresh); }
    }

    public bool HasAgentReadiness => options.Agents is not null;
    public DateTimeOffset StartedAt => startedAt;

    // The relay connection as SetRelay last reported it, without the rest of Status (which reads
    // settings and the account): diagnostics.get projects only its state and time. Not under
    // gate: Status holds it while it reads config.json and looks at agent-ha-bridge, so a read
    // that waited on it could outlast diagnostics' deadline. Each change publishes a whole
    // immutable record (written under gate, read with Volatile.Read), so this is never torn.
    public RelayStatus RelayNow => Volatile.Read(ref relay);
    public bool HasAgentSetup => options.AgentSetup is not null;
    public bool HasAgentInstall => options.AgentInstall is not null;
    public bool HasAgentVerification => options.AgentVerification is not null;
    public bool HasAgentSignIn => options.AgentSignIn is not null;

    HostStatus StatusLocked(bool fresh = false)
    {
        var (loaded, _) = HostSettings.Load(options.Folder);
        var now = Settings(loaded, HostConfigFile.ReadName(options.Folder), options.Folder);
        return new HostStatus
        {
            Version = options.Version,
            Dev = options.Dev,
            Profile = options.Profile,
            Folder = options.Folder,
            ProcessId = Environment.ProcessId,
            StartedAt = startedAt,
            Elevated = options.Elevated,
            Machine = options.Machine,
            Account = options.Account(),
            Relay = relay,
            FleetPublication = options.FleetPublication(),
            HostSigning = HostSignCustody.Read(options.Folder),
            SignIn = signIn,
            AgentHaBridge = options.AgentHaBridge(),
            HomeAssistant = options.HomeAssistant(),
            Settings = now,
            RestartRequired = NeedsRestart(now) || options.AgentSetup?.RestartRequired == true,
            Log = options.Log,
            UpdateAsks = options.Updates?.Asks is { Count: > 0 } asks ? asks : null,
            ReadOnly = fresh && options.ReadOnlyNow is { } afresh ? afresh() : options.ReadOnly(),
            Disk = options.Disk(),
            PathWarning = options.PathWarning(),
            SenderCustody = options.SenderCustody(),
            InboxStore = options.InboxStore(),
            UpdateTurnWait = options.UpdateTurnWait(),
            AgentsConfig = loaded.AgentsProblems.Count == 0 ? null
                : $"agents config has a problem: {string.Join("; ", loaded.AgentsProblems)}; run agent-bridge-host config show",
            DevBox = options.DevBox(),
            Agents = options.Agents?.Snapshot,
            AgentInstallation = options.AgentInstall?.Snapshot,
            McpRegistration = options.AgentSetup?.McpRegistration,
            SignInDevices = options.SignInDevices?.Invoke(Volatile.Read(ref appDevice)),
            AgentVerifications = options.AgentVerification?.Snapshot,
        };
    }

    HostSettingsView Configured()
    {
        var (settings, _) = HostSettings.Load(options.Folder);
        return Settings(settings, HostConfigFile.ReadName(options.Folder), options.Folder);
    }

    bool NeedsRestart(HostSettingsView now) => now != (Volatile.Read(ref running) with { FleetLaunchRule = now.FleetLaunchRule, AgentMessagingScope = now.AgentMessagingScope, AgentMessagingOffBy = now.AgentMessagingOffBy });

    // The messaging scope is the effective one: a recorded kill (the epoch file) with no agentMessaging.remote own-account keeps messaging
    // dead whatever the config says, so it is reported off with the reason, never as on (the folder is only unknown in the running copy at start).
    public static HostSettingsView Settings(HostSettings settings, string? name, string? folder = null)
    {
        // Off with the reason (the app's toggle disabled, so it never flips back) whenever the app's turn-on could not take: on but held
        // off by a recorded kill, or off where writing scope "same-person" would be refused (WhyNotOn): see local-pipe.md host.settings.
        var m = settings.AgentMessaging;
        var on = m.RemoteEnabled && (folder is null || LiteKill.IsOn(folder, m));
        var offBy = on || folder is null ? null : WhyNotOn(folder);
        return new(settings.RemoteApproval, name, settings.Launch.RemoteFolderTrust, settings.Launch.RemoteFolderTrustDevices is { Count: > 0 } d ? d : null, settings.DevBox.KeepAwake,
            settings.EscapedApproval, settings.EscapedApprovalDevices, settings.PhoneSignIn, settings.FleetShare, settings.FleetLaunchRule,
            on ? m.Scope : "off", offBy);
    }

    // What the app's turn-on (scope "same-person" and remote "own-account", nothing else) would meet, by the same read-back SettingsLocked
    // checks before it writes: null when it would take; "config" when config.json has a problem that refuses the write; "kill" when
    // messaging would still be off, which with remote own-account is only a held or unreadable kill record.
    static string? WhyNotOn(string folder)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        try
        {
            // Only "not found" is absent, as HostSettings.Load reads it: a config.json that is a folder or unreadable refuses the write.
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { text = "{}"; }
            if (JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonObject root
                || root["version"] is JsonValue v && v.TryGetValue<int>(out var version) && version > HostSettings.Version) { return "config"; }
            if (root["agentMessaging"] is not JsonObject messaging)
            {
                if (root.ContainsKey("agentMessaging")) { return "config"; }
                root["agentMessaging"] = messaging = [];
            }
            messaging["scope"] = "same-person";
            messaging["remote"] = "own-account";
            var (saved, problem) = HostSettings.Parse(root.ToJsonString(), path);
            if (problem is not null) { return "config"; }
            if (saved.AgentMessaging.Scope == "same-person" && LiteKill.IsOn(folder, saved.AgentMessaging)) { return null; }
            // Not read back as on: a section problem (an unknown key or value, a misspelt section) is "config"; otherwise it is held off.
            return saved.AgentMessaging.Scope != "same-person" && saved.AgentMessagingProblems.Count > 0 ? "config" : "kill";
        }
        // ArgumentException: duplicate keys, which JsonNode refuses to materialize, as the write would.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return "config"; }
    }

    // The relay loop reports each change of its connection here.
    public void SetRelay(RelayState state, string? detail = null)
    {
        lock (gate)
        {
            if (relay.State == state && relay.Detail == detail) { return; }
            Volatile.Write(ref relay, new RelayStatus(state, options.Relay()?.ToString(), detail, options.Time.GetUtcNow()));
        }
        Changed();
    }

    public async Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data)
    {
        switch (op)
        {
            case HostOps.Status:
                return Status(fresh: true);
            case HostOps.Subscribe:
                return Subscribe(channel);
            case HostOps.AgentsRefresh when options.Agents is not null:
                return await options.Agents.RefreshAsync(fresh: true);
            case HostOps.AgentsSetup when options.AgentSetup is not null:
                return await options.AgentSetup.ApplyAsync(Read<AgentSetupRequest>(data)
                    ?? throw new ArgumentException("Agent setup needs an agent and an action."));
            case HostOps.AgentsInstall when options.AgentInstall is not null:
                return await options.AgentInstall.InstallAsync(Read<AgentInstallRequest>(data)
                    ?? throw new ArgumentException("CLI installation needs an agent and explicit consent."));
            case HostOps.AgentsInstallCancel when options.AgentInstall is not null:
                return new { cancellationRequested = options.AgentInstall.Cancel() };
            case HostOps.AgentsVerify when options.AgentVerification is not null:
                return options.AgentVerification.Start(Read<AgentVerificationRequest>(data)
                    ?? throw new ArgumentException("Verification needs a request UUID, agent, workspace and explicit confirmation."));
            case HostOps.AgentsVerifyCancel when options.AgentVerification is not null:
                return options.AgentVerification.Cancel((Read<AgentVerificationCancel>(data)
                    ?? throw new ArgumentException("Choose the verification to stop observing.")).Request);
            case HostOps.AgentsSignIn when options.AgentSignIn is not null:
                return await options.AgentSignIn.OpenAsync(Read<AgentSignInRequest>(data)
                    ?? throw new ArgumentException("CLI sign-in needs an agent and explicit confirmation."));
            case HostOps.SignIn:
                return await SignInAsync(Read<SignInRequest>(data) ?? new SignInRequest());
            case HostOps.SignInCancel:
                CancelSignIn();
                return Status().SignIn;
            case HostOps.Settings:
                return Settings(Read<SettingsRequest>(data) ?? new SettingsRequest());
            case HostOps.RelayAccount:
                var device = Read<RelayAccountRequest>(data)?.Device;
                options.LocalAppDevice?.Invoke(device);
                // Its own row in Who can sign Copilot in says so from then on.
                if (device is not null && TransferProtocol.IsDeviceId(device) && Interlocked.Exchange(ref appDevice, device) != device) { Changed(); }
                return RelayAccount();
            case HostOps.Stop:
                log("stopping: asked by the app");
                var abandonProbes = Read<HostStopRequest>(data)?.AbandonUsageProbes == true;
                var replacement = Read<HostStopRequest>(data)?.PlannedReplacement == true;
                var turnWait = HostStopRequest.TurnWaitFor(Read<HostStopRequest>(data)?.TurnWait);
                var overTurns = Read<HostStopRequest>(data)?.OverTurns == true;
                IDisposable? prepared;
                if (replacement && options.PrepareUpdateStop is { } updateStop)
                {
                    // An update's stop waits longer (HostStopRequest.ReplacementFence); if the app that asked
                    // goes meanwhile, nothing will install or restore, so the fence is given back and the host stays up.
                    using var gone = new CancellationTokenSource();
                    _ = channel.Closed.ContinueWith(_ => { try { gone.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
                    try { prepared = await updateStop(turnWait, overTurns, gone.Token); }
                    catch (OperationCanceledException) when (gone.IsCancellationRequested)
                    {
                        log("not stopping for the update: the app that asked went before deliveries here finished");
                        throw new InvalidOperationException(HostStopRequest.DeliveryBusy);
                    }
                    if (prepared is null) { throw new InvalidOperationException(HostStopRequest.DeliveryBusy); }
                    if (gone.IsCancellationRequested || channel.Closed.IsCompleted)
                    {
                        prepared.Dispose();
                        log("not stopping for the update: the app that asked went before deliveries here finished");
                        throw new InvalidOperationException(HostStopRequest.DeliveryBusy);
                    }
                }
                else
                {
                    prepared = options.PrepareStop is { } prepare ? await prepare() : null;
                    if (options.PrepareStop is not null && prepared is null)
                    {
                        throw new InvalidOperationException(HostStopRequest.DeliveryBusy);
                    }
                }
                // Accepted: the host stops once this is answered, or even if the answer cannot be sent (RunsIfUnsent, #4134), so the stop lease taken above
                // is never given back here: a Stop the client did not hear is still a Stop.
                return new ChannelReply(new { stopping = true }, async _ =>
                {
                    if (abandonProbes) { options.AbandonUsageProbes?.Invoke(); }
                    if (replacement) { options.PrepareReplacement?.Invoke(); }
                    else if (options.Lifecycle is { } lifecycle && !await lifecycle.AnnounceStopAsync())
                    {
                        log("stopping without the relay hearing it: the stop announce was not accepted");
                    }
                    options.Stop();
                }, RunsIfUnsent: true);
            case HostOps.Restart:
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("switch", out var switching))
                {
                    // Nothing for a switch is left to a default: without its baseline the host stays.
                    if (switching.ValueKind != JsonValueKind.Object || !switching.TryGetProperty("transaction", out var txn) || txn.ValueKind != JsonValueKind.String
                        || !switching.TryGetProperty("generation", out var gen) || gen.ValueKind != JsonValueKind.Number || !gen.TryGetInt64(out var generation))
                    {
                        log("not restarting for the switch: it has no transaction and generation");
                        throw new InvalidOperationException($"switch-baseline-refused: {HostOps.Restart} for a switch needs its transaction and generation");
                    }
                    string? refused;
                    try { refused = options.SwitchBaseline is { } baseline ? baseline(txn.GetString()!, generation) : "this host cannot write a switch baseline"; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { refused = e.Message; }
                    if (refused is not null)
                    {
                        log($"not restarting for the switch: {refused}");
                        throw new InvalidOperationException($"switch-baseline-refused: {refused}");
                    }
                    log("restarting for a switch: its baseline is written");
                }
                log("restarting: asked by the app");
                // The updater, migrate and rollback send no "asked", so no cause is recorded for their restarts (#1964).
                var leave = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("asked", out var asked) && asked.ValueKind == JsonValueKind.True
                    && options.RestartAsked is { } byPerson ? byPerson : options.Restart;
                return new ChannelReply(new { restarting = true }, _ => { leave(); return Task.CompletedTask; }, RunsIfUnsent: true);
            case HostOps.UpdateReport when options.Updates is not null:
                return options.Updates.Report(channel, Read<UpdateReport>(data) ?? throw new ArgumentException($"{HostOps.UpdateReport} needs the updater's state"));
            case HostOps.UpdateDepart when options.Updates is not null:
                return Read<UpdateDepartRequest>(data) is { Request: { } departing } depart
                    ? await options.Updates.DepartForAppAsync(departing, depart.KeepRunning)
                    : throw new ArgumentException($"{HostOps.UpdateDepart} needs the press's request");
            case HostOps.ProbeHold:
                return options.HoldProbes() is { } why ? new ProbeHoldResult(true, why) : new ProbeHoldResult(false);
            case HostOps.RosterStats:
                return options.RosterStats?.Invoke() ?? throw new InvalidOperationException("this host keeps no roster stats yet");
            case HostOps.Crashes:
                return new HostCrashesResult(options.Crashes?.Invoke() ?? []);
            case HostOps.EnrollDescribe when options.EnrollDescribe is not null:
                var (descriptor, refusal) = options.EnrollDescribe();
                return new { device = descriptor is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(descriptor), refusal };
            case HostOps.EnrollStatus when options.EnrollStatus is not null:
                var shown = options.EnrollShown?.Invoke() ?? default;
                return new { state = options.EnrollStatus(), code = shown.Code, expires = shown.Expires, peer = shown.Peer };
            case HostOps.EnrollCode when options.EnrollCode is not null:
                return new { result = options.EnrollCode(data.ValueKind == JsonValueKind.Object && data.TryGetProperty("code", out var code) ? code.GetString() ?? "" : "") };
            case HostOps.EnrollFinish when options.EnrollFinish is not null:
                return new { state = await options.EnrollFinish() };
            case AgentBridge.Local.Updates.HostUpdateOps.Proof:
                // #8403: what this start has proved so far, a read of what is already known. Null (unknown op) with no report.
                return Proof?.Now(onThePipe: true);
            case AgentBridge.Local.Updates.HostUpdateOps.HandOver:
                // #8403: answered at once and never refused (SupervisorHandOver): no fence, latch, turn or earlier ask is consulted.
                // Null, where the installation is not the supervisor's, is the "unknown op" a host from before this op answers.
                return HandOver is { } handOver && handOver.Accept() is { } leaving
                    ? new ChannelReply(leaving, asker => { _ = handOver.LeaveAsync(); return Task.CompletedTask; }, RunsIfUnsent: true) : null;
            default:
                return null;
        }
    }

    static T? Read<T>(JsonElement data) where T : class
    {
        if (data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) { return null; }
        try { return data.Deserialize<T>(ProtocolJson.Options); }
        catch (JsonException e) { throw new ArgumentException($"the request could not be read: {e.Message}"); }
    }

    object Settings(SettingsRequest request)
    {
        if (request.Name is { } name && name.Length > 0 && HostConfigFile.CleanName(name) is null) { throw new ArgumentException("the name has no visible characters"); }
        // Every entry checked, a missing one too, and no more than config.json is read back with:
        // a list saved that the host then could not read would turn launching off at its next start.
        if (request.RemoteFolderTrustDevices is { } asked && asked.ToList().FindIndex(d => !TransferProtocol.IsDeviceId(d)) is var at and >= 0)
        {
            throw new ArgumentException(asked[at] is { } bad ? $"'{bad}' is not a device id" : "a device id is missing");
        }
        var devices = request.RemoteFolderTrustDevices?.Distinct(StringComparer.Ordinal).ToList();
        if (devices is { Count: > LaunchProtocol.MaxChoices }) { throw new ArgumentException($"at most {LaunchProtocol.MaxChoices} devices can be approved"); }
        // One change at a time, saved and applied together: two at once could save off and then
        // apply the other's on, leaving devices able to answer that the file says may not.
        lock (settingsGate) { return SettingsLocked(request, devices); }
    }

    readonly object settingsGate = new();

    SettingsResult SettingsLocked(SettingsRequest request, List<string>? devices)
    {
        if (request.RegisterMcp && (options.AgentSetup is null || (request.AgentMessagingScope ?? Configured().AgentMessagingScope) != "same-person"))
            throw new InvalidOperationException("MCP setup requires a current host and agent messaging turned on.");
        string? mcpProblem = null;
        // The scope asked for is the one in force (a kill counts): nothing is written and nothing is logged for it.
        if (request.AgentMessagingScope is { } sameScope && Configured().AgentMessagingScope == sameScope)
        {
            // An entry the host will not remove does not stop the rest of this save, as on any other scope save (#8397).
            if (sameScope == "off")
            {
                try { options.AgentSetup?.MessagingMcp(false, ownedOnly: true); }
                catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    log($"agent messaging is off but its MCP entry was left as it is: {e.Message}");
                    mcpProblem = $"Agent messaging is off. The {Product.Name} MCP entry was left as it is: {e.Message}";
                }
            }
            request = request with { AgentMessagingScope = null };
            if (request == new SettingsRequest() && devices is null)
            {
                var unchanged = Configured();
                return new SettingsResult(unchanged, NeedsRestart(unchanged), McpProblem: mcpProblem);
            }
        }
        // Made from a list that is no longer the one saved: nothing is changed, and the caller
        // reads the list again and makes its change from that.
        if (devices is not null && request.RemoteFolderTrustDevicesWas is { } was && Configured() is var before
            && !(before.RemoteFolderTrustDevices ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(was.Where(d => d is not null)))
        {
            log("settings not changed by the app: the devices approved for folder trust changed meanwhile");
            return new SettingsResult(before, NeedsRestart(before), Conflict: true, McpProblem: mcpProblem);
        }
        // The keep-awake is applied to the running service as well as saved, so what is saved must
        // read back as asked: a file the host rejects for another setting reads as all defaults,
        // keep-awake off, so the reply would say off while the service ran, and the next start
        // would turn it off with nothing said. Refused instead, the file as it was.
        Action<string, string>? check = request.DevBoxKeepAwake is not null || request.FleetLaunchRule is not null || request.AgentMessagingScope is not null ? (path, text) =>
        {
            var (saved, problem) = HostSettings.Parse(text, path);
            var setting = request.DevBoxKeepAwake is not null ? "Dev Box keep-awake" : request.AgentMessagingScope is not null ? "Agent messaging scope" : "Fleet launch name rule";
            if (problem is not null) { throw new InvalidOperationException($"{setting} was not changed: {problem}; fix config.json first"); }
            if (request.DevBoxKeepAwake is { } want && saved.DevBox.KeepAwake != want) { throw new InvalidOperationException($"Dev Box keep-awake was not changed: {path} would not read back as {(want ? "on" : "off")}; fix its devBox section first"); }
            if (request.FleetLaunchRule is { } rule && saved.FleetLaunchRule != rule) { throw new InvalidOperationException($"Fleet launch name rule was not changed: {path} would not read back as {rule}"); }
            if (request.AgentMessagingScope == "same-person" && saved.AgentMessaging.RemoteEnabled && !LiteKill.IsOn(options.Folder, saved.AgentMessaging)) { throw new InvalidOperationException($"Agent messaging scope was not changed: this machine's kill record ({LiteKill.FileName}) is held or unreadable, so messaging would stay off; a person at the machine fixes it first"); }
            if (request.AgentMessagingScope is { } scope && saved.AgentMessaging.Scope != scope) { throw new InvalidOperationException($"Agent messaging scope was not changed: {path} would not read back as {scope}; a turned-off agentMessaging.remote (a kill), or an unknown agentMessaging key or misspelt section, keeps it off until a person at the machine fixes that"); }
        } : null;
        // Turning messaging on also sets remote own-account (owner ruling Dec 12): logged as soon as that write commits, before MCP setup,
        // with what remote was under the config lease and whether a kill was recorded.
        void RemoteSet(string? was) => log($"agent messaging remote set to own-account by the person in the app (was {was ?? "absent"}){(File.Exists(Path.Combine(options.Folder, LiteKill.FileName)) ? "; the recorded kill no longer holds messaging off" : "")}");
        try { HostConfigFile.Patch(options.Folder, request.RemoteApproval, request.Name, request.RemoteFolderTrust, devices, request.DevBoxKeepAwake, check, request.PhoneSignIn, request.FleetLaunchRule, request.AgentMessagingScope, remoteSetOwnAccount: RemoteSet); }
        catch (Exception e) when (request.AgentMessagingScope is not null && e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            log($"agent messaging scope not changed by the app: {e.Message}");
            throw;
        }
        // Answering folder-trust questions from devices applies at once, so it can be allowed
        // while a question waits; the rest when the host restarts.
        if (request.RemoteFolderTrust is { } trust && options.ApplyRemoteFolderTrust is { } apply)
        {
            apply(trust);
            lock (gate) { running = running with { RemoteFolderTrust = trust }; }
        }
        if (devices is not null && options.ApplyRemoteFolderTrustDevices is { } approve)
        {
            approve(devices);
            lock (gate) { running = running with { RemoteFolderTrustDevices = devices.Count > 0 ? devices : null }; }
        }
        // So does the Dev Box keep-awake: turned off, the next pass does not run; turned on, one
        // runs now.
        if (request.DevBoxKeepAwake is { } keepAwake && options.ApplyDevBoxKeepAwake is { } keep)
        {
            keep(keepAwake);
            lock (gate) { running = running with { DevBoxKeepAwake = keepAwake }; }
        }
        // MCP failure must not leave the live host using permissions already revoked in config.
        AgentMcpRegistrationNotice? mcp = null;
        if (request.AgentMessagingScope is not null || request.RegisterMcp)
        {
            try { mcp = options.AgentSetup?.MessagingMcp(Configured().AgentMessagingScope == "same-person", ownedOnly: !request.RegisterMcp); }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                Changed();
                log($"agent messaging scope saved but MCP setup failed: {e.Message}");
                // Only a registration the person asked for with this save fails it (#8397). Saving the scope and keeping
                // an existing entry current are separate: before, an entry the host would not touch made every scope save
                // an error, though the scope had been saved.
                if (request.RegisterMcp) { throw new InvalidOperationException($"Messaging scope was saved, but MCP setup failed: {e.Message}", e); }
                mcpProblem = $"Messaging scope was saved. The {Product.Name} MCP entry was left as it is: {e.Message}";
            }
        }
        log($"settings changed by the app{(request.RemoteApproval is { } r ? $": remote approval {(r ? "on" : "off")}" : "")}{(request.RemoteFolderTrust is { } t ? $"; folder trust from devices {(t ? "on" : "off")}" : "")}{(devices is not null ? $"; devices approved for folder trust: {(devices.Count == 0 ? "none" : string.Join(", ", devices.Select(d => d[..8])))}" : "")}{(request.DevBoxKeepAwake is { } k ? $"; Dev Box keep-awake {(k ? "on" : "off")}" : "")}{(request.PhoneSignIn is { } p ? $"; sign-in from devices {(p ? "on" : "off")} at the next start" : "")}{(request.Name is not null ? "; machine name changed" : "")}");
        if (request.FleetLaunchRule is { } launchRule) { log($"fleet name launch rule changed by the app: {launchRule}"); }
        if (request.AgentMessagingScope is { } messagingScope) { log($"agent messaging scope changed by the app: {messagingScope}"); }
        var now = Configured();
        Changed();
        return new SettingsResult(now, NeedsRestart(now), McpRegistration: mcp, McpProblem: mcpProblem);
    }

    // Only ever with the relay that issued the account, so the app never sends the token
    // anywhere else.
    RelayAccount RelayAccount()
    {
        if (options.LocalOnly) { throw new InvalidOperationException("this host was started with --local-only and does not use the relay"); }
        if (options.Credential() is not { } account) { throw new InvalidOperationException("this host is not signed in to the relay"); }
        log("relay account read by the app");
        return account;
    }

    async Task<SignInStatus> SignInAsync(SignInRequest request)
    {
        if (options.LocalOnly) { throw new InvalidOperationException("this host was started with --local-only and does not use the relay"); }
        var relayUri = options.RelayFor(request.Relay is { Length: > 0 } r ? ParseRelay(r) : options.Relay() ?? throw new ArgumentException("which relay? give its URL"));
        CancellationTokenSource stop;
        int attempt;
        lock (gate)
        {
            // One at a time: a second press while the person is entering the code shows that code.
            if (signIn.State == SignInState.Pending && signInStop is not null) { return signIn; }
            signInStop = stop = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            signIn = new SignInStatus(SignInState.Pending, Attempt: attempt = signIn.Attempt + 1);
        }
        Changed();
        var shown = new TaskCompletionSource<SignInStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await options.SignIn(relayUri, (code, uri) =>
                {
                    SignInStatus now;
                    lock (gate) { now = signIn = new SignInStatus(SignInState.Pending, code, uri, Attempt: attempt); }
                    Changed();
                    shown.TrySetResult(now);
                }, stop.Token);
                options.SignedIn(result, relayUri);
                log($"signed in as {result.Login} through {relayUri.Host}");
                lock (gate)
                {
                    signIn = new SignInStatus(SignInState.Idle, Attempt: attempt);
                    Volatile.Write(ref relay, new RelayStatus(RelayState.Connecting, relayUri.ToString(), null, options.Time.GetUtcNow()));
                }
            }
            catch (Exception e)
            {
                var why = stop.IsCancellationRequested ? "sign-in was cancelled or the code expired" : e.Message;
                var (failure, status) = SignInFailureOf(e, stop.IsCancellationRequested);
                log($"sign-in failed ({failure}{(status is { } code ? $" {code}" : "")}): {why}");
                lock (gate) { signIn = new SignInStatus(SignInState.Failed, Error: why, Failure: failure, HttpStatus: status, Attempt: attempt); }
                shown.TrySetResult(signIn);
            }
            finally
            {
                lock (gate) { if (signInStop == stop) { signInStop = null; } }
                stop.Dispose();
            }
            Changed();
        });
        return await shown.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    // Why a device flow failed, as a closed reason: from the exception's type, the relay's status and the device flow's own OAuth
    // error (SignInRefusedException: an expired code is Expired, any other refusal Denied), never any text.
    internal static (SignInFailure Failure, int? HttpStatus) SignInFailureOf(Exception e, bool cancelled) => e switch
    {
        _ when cancelled => (SignInFailure.Cancelled, null),
        TimeoutException => (SignInFailure.Expired, null),
        HttpRequestException { StatusCode: { } code } => (SignInFailure.Refused, (int)code),
        HttpRequestException or TaskCanceledException { InnerException: TimeoutException } => (SignInFailure.Unreachable, null),
        SignInRefusedException { Error: "expired_token" } => (SignInFailure.Expired, null),
        SignInRefusedException => (SignInFailure.Denied, null),
        _ => (SignInFailure.Other, null),
    };

    void CancelSignIn()
    {
        lock (gate) { signInStop?.Cancel(); }
    }

    // https, or http to this machine for a test stack; nothing else carries a token.
    static Uri ParseRelay(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("the relay must be an https URL");
        }
        return uri;
    }

    // host.subscribe: the status now, then a host.status event whenever it changes. As for
    // usage.subscribe, nothing is sent ahead of the response.
    object Subscribe(IProtocolChannel channel)
    {
        Subscriber s;
        HostStatus status;
        lock (gate)
        {
            if (!subscribers.TryGetValue(channel, out s!))
            {
                subscribers[channel] = s = new Subscriber();
                _ = channel.Closed.ContinueWith(_ => { lock (gate) { subscribers.Remove(channel); } }, TaskScheduler.Default);
            }
            status = StatusLocked();
            s.Sent = version;
            s.Open = false;
        }
        return new ChannelReply(status, ch =>
        {
            lock (gate) { s.Open = true; }
            return PushAsync(ch, s);
        });
    }

    void Changed()
    {
        List<(IProtocolChannel, Subscriber)> open;
        lock (gate)
        {
            version++;
            open = [.. subscribers.Select(kv => (kv.Key, kv.Value))];
        }
        foreach (var (ch, s) in open) { _ = PushAsync(ch, s); }
    }

    async Task PushAsync(IProtocolChannel channel, Subscriber s)
    {
        await s.Gate.WaitAsync();
        try
        {
            HostStatus status;
            long at;
            lock (gate)
            {
                if (!s.Open || version <= s.Sent) { return; }
                status = StatusLocked();
                at = version;
            }
            if (!channel.IsOpen) { return; }
            await channel.SendEventAsync(HostOps.StatusEvent, status);
            lock (gate) { s.Sent = at; }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { s.Gate.Release(); }
    }

    // Anything outside the ops that changes what the status says (agent-ha-bridge starting,
    // say) is announced by whoever notices it.
    public void Refresh() => Changed();

    // #8403: this start's proof (ProofReport), for host.proof; null where the supervisor does not own updates.
    internal ProofReport? Proof { get; set; }

    // #8403: the supervisor's hand-over (SupervisorHandOver), for host.handover; null where the host has none. Set after construction, so the
    // options every other stop is made from stay as they were.
    internal SupervisorHandOver? HandOver { get; set; }

    sealed class Subscriber
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long Sent;
        public bool Open;
    }
}
