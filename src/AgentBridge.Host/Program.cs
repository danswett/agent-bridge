using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using AgentBridge.Hooks;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.DevBox;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Core.Watch;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Host.Delivery.Windows;
using AgentBridge.Host.SignIn;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

// agent-bridge-host: the Bridge Host. A console front for the read-only core, and the
// server that shows its sessions to the user's other devices through the relay:
//
//   agent-bridge-host sessions [--compact]      the host's SessionList as JSON (offline scan if absent)
//   agent-bridge-host get <id>                  one session with its tool history
//   agent-bridge-host history <id> [--before <cursor>] [--limit <n>]
//   agent-bridge-host reply <id> <request-uuid> "<text>"
//   agent-bridge-host approve <session> <question> <request-uuid> <approve|deny> [--profile <name>]
//                                               answer one ordinary person approval
//   agent-bridge-host stop <id> [--confirm <token>] [--profile <name>]
//                                               one local person stop press, with host-owned confirmation
//   agent-bridge-host watch [--json]            a line per upsert and removal, until Ctrl+C
//   agent-bridge-host sign-in --relay <url>     GitHub sign-in through the relay
//   agent-bridge-host serve [--relay <url>] [--name <name>] [--local-only]
//                                               serve Protocol v1 sessions to this machine's
//                                               apps on the local pipe (docs/protocol/
//                                               local-pipe.md, with the host's management) and,
//                                               once signed in, through the relay, reconnecting;
//                                               type answers to their questions and replies,
//                                               and end sessions (Windows; see
//                                               docs/host-answers.md, docs/host-replies.md and
//                                               docs/host-stop.md), and notify subscribed
//                                               phones of questions and finished turns. One per
//                                               profile; it logs to <profile>\logs\host.log too
//   agent-bridge-host whoami                    this device and the account it signed in to
//   agent-bridge-host devices descriptor        dormant: refuses until the pinned reader is wired
//   agent-bridge-host roster-pin set|show       pin this host to the genesis a person compared out
//                                               of band, or read the pin back (docs/runbooks/roster-pin.md)
//   agent-bridge-host usage                     the host's allowance report, as JSON
//                                               (serve does it on a timer; docs/protocol/v1-usage.md)
//   agent-bridge-host workspace list|add|remove the folders sessions may be launched in from
//                                               other devices, approved here at the machine
//   agent-bridge-host config show|set|unset     the rest of the profile's config.json
//                                               (docs/host-config.md, docs/host-launch.md)
//   agent-bridge-host scripts add|revoke <name> refused: script credentials are managed in the Slipgates app (Settings)
//   agent-bridge-host shadow run|once|summary   compare what this host shows with what
//                                               agent-ha-bridge's daemon shows, read-only, and
//                                               report the week (docs/host-shadow.md)
//   agent-bridge-host hooks status              hook handling on this machine: whether this
//                                               profile has taken over agent-ha-bridge's hook
//                                               spool, its heartbeat, and the hooks' timings
//                                               (docs/host-hooks.md)
//   agent-bridge-host audit gate --since <time> [--messages <file>] [--host <id>] [--json]
//                                               the windowed HA-fallback gate, one host (docs/design/ha-gate-counters.md)
//   agent-bridge-host audit [--action <action>] [--outcome <outcome>] [--since <time>]
//                                               read known audit metadata, without changing the profile
//   agent-bridge-host inbox read --session-id <id> [--through m<N> | --page <token>|last] [--profile <name>]
//                                               print this session's unread mailbox page, then commit it
//   agent-bridge-host inbox readiness [--profile <name>]
//                                               say whether this host could turn messageDelivery.mailbox on
//   agent-bridge-host sends list [--since <time>] [--json] [--profile <name>]
//   agent-bridge-host doctor [--json]
//                                               report agent.send audit records and per-outcome counts
//   agent-bridge-host migrate [--dry-run] | rollback [--dry-run] | migration status
//                                               move this machine's hooks and settings from
//                                               agent-ha-bridge to this host, and back
//                                               (docs/migration.md; Windows)
//   agent-bridge-host devbox status | dry-run   the Dev Box keep-awake serve runs (devBox.*): whether
//                                               this is a Dev Box and who keeps it awake, and one
//                                               pass that only reads (docs/host-config.md)
//
// Roots default to the current user's; --copilot-home, --claude-home and --codex-home
// point elsewhere. Nothing under them is ever written. sign-in, serve and whoami take
// --profile <name> (default "default"): the device key, account and push subscriptions
// live in the product's own folder (Identity.DefaultRoot), never agent-ha-bridge's. --relay
// defaults to AGENT_BRIDGE_RELAY, then to the relay the profile signed in to; a serving host
// with an account connects only to the relay that issued it (HostRelayChoice).

// The dedicated console's bootstrap never opens a profile or starts a serving host.
if (args is ["--session-console", var consolePipe] && OperatingSystem.IsWindows())
{ return WindowsAgentStarter.RunConsoleClient(consolePipe); }
// Nor does a standalone Codex probe's custodian (#6729).
if (args is ["--probe-custodian", ..]) { return ProbeCustodian.RunAsync(args[1..]).GetAwaiter().GetResult(); }

// Device names carry characters outside the console's legacy code page ("iPhone · Agent Bridge"),
// which a redirected log otherwise records as replacement characters.
Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args is ["--show-session-window", var windowPid, var windowCreated] && OperatingSystem.IsWindows()
    && uint.TryParse(windowPid, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var showPid)
    && long.TryParse(windowCreated, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var showCreated))
{
    Console.WriteLine(JsonSerializer.Serialize(SessionWindowControl.Run(showPid, showCreated), ProtocolJson.Options));
    return 0;
}
// A profile root override (ProfileFolders.RootVariable, #4520) that is not an absolute path: said once,
// before any profile is read or written, and never replaced by the real folder.
if (ProfileFolders.RootProblem is { } profileRootRefusal) { Console.Error.WriteLine(profileRootRefusal); return 2; }
var arguments = args.ToList();
var command = arguments.Count > 0 ? arguments[0] : "help";
string? Option(string name)
{
    var i = arguments.IndexOf(name);
    return i >= 0 && i + 1 < arguments.Count ? arguments[i + 1] : null;
}
bool Flag(string name) => arguments.Contains(name);

if (command == "stop")
{
    return await StopCommands.RunWithProfileAsync(arguments, Identity.DefaultRoot, () => Refused("end a session"), Console.Out, Console.Error);
}
if (command == "send" && arguments.ElementAtOrDefault(1) == "status") { return await SendStatusCommands.RunAsync(arguments, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "send") { return await SendCommands.RunAsync(arguments, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "outbox") { return OutboxCommands.Run(arguments, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "bundles")
{
    if (arguments.ElementAtOrDefault(1) == "pin" && Refused("pin a managed bundle", stateOnly: true)) { return 4; }
    var callers = ManagedBundleCommands.Guard(() => KnownAgents.Running(new SystemProcessInspector()), () => Environment.ProcessPath);
    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        return await ManagedBundleCommands.RunAsync(arguments, () => callers.Classify(ProcessChain.Read(Environment.ProcessId)),
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN")), Console.Out, Console.Error, ct: stop.Token);
    }
    finally { Console.CancelKeyPress -= cancel; }
}
// Headless launch (L3c): the keeper the host spawns for a headless session; never run by a person.
if (command == "keeper") { return await KeeperCommand.RunAsync(arguments, Identity.DefaultRoot, Console.Error); }
if (command == "inbox" && args.ElementAtOrDefault(1) == "read") { return await InboxReadCommand.RunAsync(args, Identity.DefaultRoot, InboxReadCommand.Stdout(), Console.Error); }
if (command == "inbox" && args.ElementAtOrDefault(1) == "readiness") { return await InboxReadinessCommand.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "inbox" && args.ElementAtOrDefault(1) == "wait") { return await InboxWaitCommand.RunAsync(args, Identity.DefaultRoot, InboxReadCommand.Stdout(), Console.Error); }
if (command == "inbox" && arguments.ElementAtOrDefault(1) == "clear-ended")
{ return await InboxCommands.ClearEndedAsync(arguments, Identity.DefaultRoot, () => Refused("clear ended sessions' inbox rows"), Console.IsInputRedirected ? null : Console.In, Console.Out, Console.Error); }
if (command == "inbox" && arguments.ElementAtOrDefault(1) is "show" or "spill" or "purge" or "ring")
{ return await InboxCommands.RunAsync(arguments, Identity.DefaultRoot, () => Refused("manage an inbox"), Console.Out, Console.Error); }
if (command == "grants") { return await GrantCommands.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "fleet" && args.Length > 1 && args[1] == "options") { return await FleetOptionsCommands.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "fleet" && args.Length > 1 && args[1] == "end") { return await FleetEndCommands.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "fleet" && args.ElementAtOrDefault(1) == "list") { return await FleetListCommands.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "fleet" && args.ElementAtOrDefault(1) == "resume") { return await AgentDoorCommands.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "fleet" && args.ElementAtOrDefault(1) == "roles") { return await FleetRoleCatalog.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "fleet" && args.ElementAtOrDefault(1) == "headless")
{ return await HeadlessCommands.RunAsync(arguments, Identity.DefaultRoot, () => Refused("convert a session to headless"), Console.Out, Console.Error); }
if (command == "fleet" && args.ElementAtOrDefault(1) == "flags") { return await FleetFlagsCommands.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "fleet" && args.ElementAtOrDefault(1) == "assign") { return await FleetAssignCommands.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "fleet") { return await FleetLaunchCommands.RunAsync(args, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "meter") { return await HostMeterCommands.RunAsync(arguments, Identity.DefaultRoot, Console.Out, Console.Error); }
if (command == "launches")
{
    return await LaunchStatusCommands.RunAsync(arguments, Identity.DefaultRoot, Console.Out, Console.Error);
}

if (command == "agents" && arguments.ElementAtOrDefault(1) == "claim-seat")
{
    return await SeatClaimCommands.RunAsync(arguments, Identity.DefaultRoot, Console.Out, Console.Error);
}

if (command == "sessions" && arguments.ElementAtOrDefault(1) == "find")
{
    return await SessionsFindCommands.RunAsync(arguments, Identity.DefaultRoot, Console.Out, Console.Error);
}

SessionSourceOptions? readRoots = null;
if (Flag("--read-root"))
{
    try { readRoots = ReadCommandRoots.Resolve(arguments, SessionSourceOptions.ForCurrentUser); }
    catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }
}
var isolatedRead = Flag("--read-root");
if (!isolatedRead && command is ("sessions" or "get" or "watch" or "usage" or "history" or "reply"))
{
    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        if (await SessionCommands.TryRunAsync(arguments, Identity.DefaultRoot, Console.Out, Console.Error, stop.Token) is { } code) { return code; }
    }
    finally { Console.CancelKeyPress -= cancel; }
}

if (command == "audit")
{
    if (arguments.ElementAtOrDefault(1) == "archive" && Refused("archive the audit log")) { return 4; }
    return AuditCommands.Run(arguments, Identity.DefaultRoot, Console.Out, Console.Error);
}
if (command == "sends") { return SendsCommands.Run(arguments, Identity.DefaultRoot, Console.Out, Console.Error); }
// #1528: which Slipgates scheduled tasks can open a console window; read-only.
if (command == "doctor") { return DoctorCommand.Run(arguments, Console.Out, Console.Error); }

if (command == "approve")
{
    return await ApproveCommands.RunAsync(args, Identity.DefaultRoot, () => Refused("approving a question"), Console.Out, Console.Error);
}

if (command == "devices" && arguments.ElementAtOrDefault(1) == "descriptor")
{
    // No verified reader is wired here yet; neither identity nor custody may be opened.
    Console.Error.WriteLine("no-switch");
    return 3;
}

if (command == "host-sign")
{
    if (Refused("initialize host signing", stateOnly: true)) { return 4; }
    var callers = new CallerGuard(() => KnownAgents.Running(new SystemProcessInspector()), null,
        hostImage: OperatingSystem.IsWindows() ? Environment.ProcessPath : null,
        sessionOf: OperatingSystem.IsWindows() ? CallerGuard.SessionOf : null, scheduler: CallerGuard.SchedulerProcess);
    return HostSignCommands.Run(arguments, Identity.DefaultRoot,
        () => callers.Classify(ProcessChain.Read(Environment.ProcessId)),
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN")), Console.Out, Console.Error);
}

if (command == "roster-pin")
{
    if (arguments.ElementAtOrDefault(1) != "show" && Refused("pin this host's device roster", stateOnly: true)) { return 4; }
    var callers = RosterPinCommands.Guard(() => KnownAgents.Running(new SystemProcessInspector()), () => Environment.ProcessPath);
    // The relay only supplies the chain; the person's typed fingerprint decides (HostRosterPinWriter).
    return await RosterPinCommands.RunAsync(arguments, Identity.DefaultRoot, () => callers.Classify(ProcessChain.Read(Environment.ProcessId)),
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN")), Console.IsInputRedirected ? null : Console.ReadLine,
        async (profile, ct) =>
        {
            var identity = Identity.Load(profile);
            if (identity.Account is not { } account || SavedRelay(identity) is not { } relayUri) { return new PinFetch(null, null, null); }
            var name = HostConfigFile.ReadName(identity.Folder) ?? $"{Environment.MachineName}{(profile == "default" ? "" : $"/{profile}")}";
            await using var relay = await RelayClient.ConnectAsync(relayUri, account.Token, identity.Key, name, "host", ct);
            return new PinFetch(await relay.GetRosterAsync(ct), account.AccountId, relay.AccountId);
        }, HostRoster.Now, Console.Out, Console.Error);
}

var defaults = readRoots ?? SessionSourceOptions.ForCurrentUser();
// serve reads what it may do on this machine from the profile's config.json (HostSettings), and
// so does usage, which reads what serve would (usage.*). usage only reads the file: it never makes
// the profile a device key, as loading its identity would. serve also reads whether this profile
// has taken over agent-ha-bridge's hooks (IntakeState, docs/host-hooks.md).
var serveFolder = command == "serve" ? Identity.PrepareFolder(Option("--profile") ?? "default") : null;
// A fresh install starts with lane delivery on: the default profile only, before its device key exists, so an upgrade or
// an added profile is never written (#5883).
if (command == "serve") { FreshInstallConfig.SeedForServe(Option("--profile"), serveFolder!, Log); }
// The retired Home Assistant connector's section and token go before the settings are read (#7684).
if (command == "serve") { RetiredConnector.Migrate(serveFolder!, Log); }
var (settings, settingsProblem) = serveFolder is not null
    ? HostSettings.Load(serveFolder)
    : command is "usage" or "devbox" && Identity.IsValidProfile(Option("--profile") ?? "default")
        ? HostSettings.Load(Path.Combine(Identity.DefaultRoot, Option("--profile") ?? "default"))
        // An invalid profile is refused by the usage command itself, before anything is read.
        : (HostSettings.Default, null);
// sessions, get, watch and usage read a migrated installation's registrations as serve does, from
// the same profile; they look for its folder without creating one.
var profileName = Option("--profile") ?? "default";
var intakeFolder = isolatedRead ? null : serveFolder ?? (Identity.IsValidProfile(profileName) ? Path.Combine(Identity.DefaultRoot, profileName) : null);
var (intakeState, intakeProblem) = intakeFolder is not null && Directory.Exists(intakeFolder) ? IntakeState.Load(intakeFolder) : (null, null);
// A migrated installation's registrations are read where its runtime is, wherever that is.
string[] WithIntake(IReadOnlyList<string> roots, string folder) =>
    intakeState is null ? [.. roots] : [.. roots.Prepend(Path.Combine(intakeState.RuntimeRoot, folder)).Distinct(StringComparer.OrdinalIgnoreCase)];
var agentLocator = new AgentLocator();
// Copilot's executable for sign-in from devices (#972), found once as launching finds it, and only
// where permissions.phoneSignIn asks: neither offered nor said on a session where it could not start.
var signInCopilot = settings.PhoneSignIn && OperatingSystem.IsWindows() && Launchers.Find("copilot") is { } copilotLauncher
    && agentLocator.Find(copilotLauncher, settings.Launch.Agent(copilotLauncher.Id)) is { } copilotFound && CopilotSignInAdapter.Runnable(copilotFound)
    ? copilotFound : null;
// The person pin for sign-in from devices (#972 slice 2): #55's person-device roster, of the relay
// account serve signs in with. None until Trust's roster lands, so nobody is pinned.
IPersonDeviceRoster personRoster = new NoPersonRoster();
Func<string?> rosterAccount = () => null;
// permissions.claudeApproval (#1003 C1, docs/design/claude-approval-channel.md): only a serving Windows host that takes answers holds Claude's prompts.
var claudeApprovals = command == "serve" && settings.ClaudeApproval && !settings.ReadOnly && OperatingSystem.IsWindows() ? new ClaudeApprovalBroker() : null;
var options = new SessionSourceOptions
{
    // A migrated installation's agent homes, where its hooks were re-pointed, unless told otherwise.
    CopilotHome = Option("--copilot-home") ?? intakeState?.Homes?.Copilot ?? defaults.CopilotHome,
    ClaudeHome = Option("--claude-home") ?? intakeState?.Homes?.Claude ?? defaults.ClaudeHome,
    ClaudeConfigDirExplicit = Option("--claude-home") is not null ? true
        : HookCommands.ClaudeModeFor(intakeState?.Homes, defaults, command == "hooks"),
    CodexHome = Option("--codex-home") ?? intakeState?.Homes?.Codex ?? defaults.CodexHome,
    ClaudeRegistrationRoots = WithIntake(defaults.ClaudeRegistrationRoots, SpoolContract.ClaudeFolder),
    CodexRegistrationRoots = WithIntake(defaults.CodexRegistrationRoots, SpoolContract.CodexFolder),
    UsageProbeRoots = isolatedRead ? defaults.UsageProbeRoots : [.. new[] { Identity.DefaultRoot, serveFolder is null ? null : Path.GetDirectoryName(Path.GetFullPath(serveFolder)) }
        .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)],
    CopilotRemoteApproval = settings.RemoteApproval,
    EscapedApproval = settings.EscapedApproval,
    ClaudeApprovals = claudeApprovals is null ? null : claudeApprovals.Held,
    PhoneSignIn = PhoneSignInSetup.Agents(settings, signInCopilot is not null),
    PhoneSignInPinned = () => PersonDevices.Any(personRoster, rosterAccount()),
    Log = command == "serve" ? Log : null,
    // Serve persists process-generation resume guards, not roster membership (#147).
    StateFile = command == "serve" && serveFolder is not null ? Path.Combine(serveFolder, "sessions-listed.json") : null,
    AssistantMessageJournalFile = command == "serve" && serveFolder is not null ? Path.Combine(serveFolder, "assistant-receipts.jsonl") : null,
    // session.history's cursors outlive a restart of serve (docs/protocol/v1-history.md).
    HistoryKeyFile = command == "serve" && serveFolder is not null ? Path.Combine(serveFolder, "history-cursor.key") : null,
};
var pretty = new JsonSerializerOptions(ProtocolJson.Options) { WriteIndented = !Flag("--compact") };

switch (command)
{
    case "sessions":
        {
            await using var source = new SessionSource(options);
            await source.RefreshAsync();
            // A debug dump: question.input (sensitive) is never in it, whoever runs it.
            Console.WriteLine(JsonSerializer.Serialize(SensitiveFields.ForOthers(new SessionList(source.Snapshot(), source.Revision, null, source.Held)), pretty));
            return 0;
        }
    case "get" when arguments.Count > 1:
        {
            await using var source = new SessionSource(options);
            await source.RefreshAsync();
            var session = source.Get(arguments[1]);
            Console.WriteLine(session is null ? "{\"missing\":true}" : JsonSerializer.Serialize(SensitiveFields.ForOthers(session), pretty));
            if (session is null) { Console.Error.WriteLine("agent-bridge-host get: session not found."); }
            return session is null ? 1 : 0;
        }
    case "rename":
        {
            if (Refused("set a session's fleet name")) { return 4; }
            if (arguments.Count < 3 || !Identity.IsValidProfile(profileName))
            {
                Console.Error.WriteLine("usage: agent-bridge-host rename <session-id> \"<fleet name>\" [--profile <name>]; empty name clears");
                return 2;
            }
            try
            {
                await using var local = await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(Identity.DefaultRoot, profileName)));
                await local.HelloAsync();
                await FleetNameCommands.RenameAsync(arguments[1], arguments[2],
                    () => local.CallAsync(AgentBridge.Host.Fleet.FleetNames.Op, new { id = arguments[1], name = arguments[2] }),
                    Console.Out, Console.Error);
                return 0;
            }
            catch (Exception e) when (e is IOException or HostErrorException or InvalidDataException)
            {
                Console.Error.WriteLine($"agent-bridge-host rename: {e.Message}");
                return 1;
            }
        }
    case "agents":
        {
            return await AgentCommands.RunWithProfileAsync(arguments, Identity.DefaultRoot,
                () => Refused(arguments.ElementAtOrDefault(1) == "lite" ? "kill own-agents messaging" : "adopt a session or end its adoption"), Console.Out, Console.Error);
        }
    case "watch":
        {
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            await using var source = new SessionSource(options);
            await source.StartAsync(stop.Token);
            using var subscription = source.Subscribe();
            var json = Flag("--json");
            try
            {
                await foreach (var raw in subscription.Events.ReadAllAsync(stop.Token))
                {
                    // A debug stream, as `sessions` and `get`: question.input (sensitive) is never in it, whoever runs it.
                    var ev = raw.Data is Session session ? raw with { Data = SensitiveFields.ForOthers(session) } : raw;
                    Console.WriteLine(json ? SessionCommands.OfflineWatchJson(ev) : SessionCommands.Describe(ev));
                }
            }
            catch (OperationCanceledException) { }
            return 0;
        }
    case "sign-in":
        {
            if (Refused("sign in")) { return 4; }
            var identity = LoadIdentity();
            var relay = RelayUri(identity) ?? throw new ArgumentException("--relay is required");
            using var http = new HttpClient();
            var result = await SignIn.DeviceFlowAsync(http, relay, (code, uri) => Console.WriteLine($"Open {uri} and enter the code {code}"));
            identity.Save(result);
            File.WriteAllText(Path.Combine(identity.Folder, "relay.txt"), relay.ToString());
            Console.WriteLine($"signed in as {result.Login}; device {Wire.DeviceId(identity.Key.Public)}, key in {identity.Storage}");
            return 0;
        }
    case "roster":
        return await RosterStatsCommands.RunAsync(arguments.Skip(1).ToArray(), Identity.DefaultRoot, Console.Out, Console.Error);
    case "whoami":
        {
            var identity = LoadIdentity();
            Console.WriteLine($"device {Wire.DeviceId(identity.Key.Public)}  account {identity.Account?.Login ?? "(not signed in)"}  relay {RelayUri(identity)?.ToString() ?? "(none)"}  key in {identity.Storage}  folder {identity.Folder}");
            return 0;
        }
    case "usage":
        {
            // A profile is a folder name, never a path, as Identity.Load has it; read as the default
            // profile instead, a mistyped one would ask vendors with settings nobody wrote.
            if (!Identity.IsValidProfile(Option("--profile") ?? "default"))
            {
                Console.Error.WriteLine($"\"{Option("--profile")}\" is not a profile name: use letters, digits, '-', '_' and '.'");
                return 2;
            }
            // One ask of every agent, whatever the pace: what serve would report right now. What it
            // notices goes to stderr: stdout is the report, for whatever parses it.
            Action<string> note = m => Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");
            if (settingsProblem is not null) { note(settingsProblem); }
            foreach (var p in settings.UsageProblems) { note($"config.json: {p}"); }
            foreach (var p in settings.SecurityProblems) { note($"config.json: {p}"); }
            if (!settings.Usage.Publish)
            {
                note("usage is not read on this machine (usage.publish is off)");
                Console.WriteLine(JsonSerializer.Serialize(UsageReport.Empty, pretty));
                return 0;
            }
            await using var source = new SessionSource(options);
            await source.RefreshAsync();
            using var http = new UsageHttp(TimeSpan.FromSeconds(15));
            await using var monitor = NewUsageMonitor(source, http, note);
            // Every further account too: a pass reads one, so as many passes as there are.
            await monitor.PassAsync();
            for (var i = 1; i < settings.Usage.CopilotAccounts.Count; i++) { await monitor.PassAsync(); }
            Console.WriteLine(JsonSerializer.Serialize(monitor.Current.Report, pretty));
            return 0;
        }
    case "serve":
        {
            // Started by the logon task's launcher (#106), which then starts the replacement after
            // host.restart; and told by it to look for the app's stop itself when the app's Stop
            // might not reach it otherwise (#420). Cleared, so nothing this host starts inherits them.
            var supervised = Environment.GetEnvironmentVariable(HostLauncherContract.Variable) == "1";
            var checkStop = Environment.GetEnvironmentVariable(HostLauncherContract.CheckStopVariable) == "1";
            Environment.SetEnvironmentVariable(HostLauncherContract.Variable, null);
            Environment.SetEnvironmentVariable(HostLauncherContract.CheckStopVariable, null);
            return await HostHandover.RunAsync(ServeAsync, RestartSelf, supervised, checkStop);
        }
    case "shadow":
        return await AgentBridge.Host.Shadow.ShadowCommand.RunAsync(arguments, options, HostVersion(), IsDevBuild(), Console.Out, Console.Error);
    case "workspace" or "config":
        {
            // At the machine only: this is how a person approves where sessions may be launched.
            var rest = new List<string>(arguments);
            var p = rest.IndexOf("--profile");
            if (p >= 0) { rest.RemoveRange(p, Math.Min(2, rest.Count - p)); }
            if (ConfigCommands.Writes(rest) && Refused("change the host's config")) { return 4; }
            return ConfigCommands.Run(rest, LoadIdentity().Folder, Console.Out, Console.Error);
        }
    case "mcp":
        // The MCP server, started by the agent CLI as a stdio child of the session: it acts as that agent and nothing more.
        return await AgentBridge.Host.Mcp.McpServer.RunStdioAsync(k => Environment.GetEnvironmentVariable(k), Console.OpenStandardInput(), Console.OpenStandardOutput());
    case "scripts":
        if (Refused("change script credentials")) { return 4; }
        return await AgentBridge.Host.Cli.ScriptCredentialCommands.RunAsync(arguments, Identity.DefaultRoot, Console.Out, Console.Error);
    case "peers":
        {
            // AP5-lite pinned own-peers: at the machine only, never from an agent session.
            var rest = new List<string>(arguments);
            var p = rest.IndexOf("--profile");
            if (p >= 0) { rest.RemoveRange(p, Math.Min(2, rest.Count - p)); }
            if (OwnPeerCommands.Writes(rest) && Refused("change the pinned own-peers")) { return 4; }
            var identity = LoadIdentity();
            var local = new OwnPeerCommands.Local(Wire.DeviceId(identity.Key.Public), identity.Account?.AccountId);
            return OwnPeerCommands.Run(rest, identity.Folder, local, Console.In.ReadLine, Console.Out, Console.Error);
        }
    case "feedback-check":
        // #7456: the feedback triage's fail-closed check on its exact final public text. Read only: no identity, no host.
        return PublicFeedbackCheckCommand.Run(arguments, Console.Out, Console.Error);
    case "hooks" when arguments.ElementAtOrDefault(1) == "status":
        // Read only: the profile's folder is looked in, never created, and no identity is loaded.
        if (intakeFolder is null) { Console.Error.WriteLine("agent-bridge-host: --profile is not a valid profile name"); return 2; }
        return HookCommands.Status(intakeFolder, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agent-ha-bridge", "runtime"), Console.Out, DateTimeOffset.Now);
    case "hooks":
        return await HookCommands.SetupAsync(arguments, Identity.DefaultRoot, options, Console.Out, Console.Error,
            () => Refused("change agent hook registrations"));
    case "migrate" or "rollback" or "migration":
        if (MigrateCommands.Writes(arguments) && Refused("migrate this machine or roll it back")) { return 4; }
        {
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            return await MigrateCommands.RunAsync(arguments, Identity.DefaultRoot, Console.Out, Console.Error, o => OperatingSystem.IsWindows()
                ? new AgentBridge.Host.Migration.Migrator(o, new AgentBridge.Host.Migration.WindowsAgentHaBridgeRuntime(), new AgentBridge.Host.Migration.LocalMigrationHost(o.ProfileFolder), new AgentBridge.Host.Migration.ProcessHookRunner())
                : throw new PlatformNotSupportedException(), stop.Token);
        }
    case "setup-unattended" or "disable-unattended":
        {
            if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("agent-bridge-host: unattended start is for Windows machines"); return 2; }
            if (Refused("change unattended start")) { return 4; }
            return UnattendedCommands.Run(arguments, new WindowsUnattendedSystem(), ReadMaskedPassword, Console.Out, Console.Error);
        }
    case "devbox":
        {
            if (!Identity.IsValidProfile(profileName)) { Console.Error.WriteLine($"\"{profileName}\" is not a profile name: use letters, digits, '-', '_' and '.'"); return 2; }
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            using var devCenter = new AgentBridge.Host.Core.DevBox.DevCenterHttp(TimeSpan.FromSeconds(30));
            return await DevBoxCommands.RunAsync(arguments, settings, settingsProblem, Path.Combine(Identity.DefaultRoot, profileName, "logs", "host.log"),
                FindDevBox, AgentHaBridgeKeepAwakeOwner, () => NewKeepAwake(devCenter), Console.Out, Console.Error, stop.Token);
        }
    default:
        Console.Error.WriteLine("usage: agent-bridge-host sessions [--compact] | get <id> | watch [--json] | usage | history <id> [--before <cursor>] [--limit <n>] | reply <id> <request-uuid> \"<text>\" | sign-in --relay <url> | serve [--relay <url>] [--name <name>] [--local-only] | whoami");
        Console.Error.WriteLine(SendCommands.Usage);
        Console.Error.WriteLine("       " + SendStatusCommands.Usage);
        Console.Error.WriteLine("       " + OutboxCommands.Usage);
        Console.Error.WriteLine("       agent-bridge-host approve <session> <question> <request-uuid> <approve|deny> [--profile <name>]");
        Console.Error.WriteLine("       agent-bridge-host rename <session-id> \"<fleet name>\" [--profile <name>] (empty name clears)");
        Console.Error.WriteLine("       agent-bridge-host host-sign init [--profile <name>]");
        Console.Error.WriteLine("       " + PublicFeedbackCheckCommand.Usage);
        Console.Error.WriteLine("       agent-bridge-host roster-pin set|show [--profile <name>] (set: a person types the genesis fingerprint)");
        Console.Error.WriteLine("       agent-bridge-host workspace list | workspace add <folder> [--label <label>] [--isolate] | workspace remove <label or folder> | config show | config set <key> <value> | config unset <key>");
        Console.Error.WriteLine("       " + OwnPeerCommands.Usage);
        Console.Error.WriteLine("       " + AgentBridge.Host.Cli.ScriptCredentialCommands.Usage);
        Console.Error.WriteLine("       " + AgentCommands.Usage);
        Console.Error.WriteLine("       " + SeatClaimCommands.Usage);
        Console.Error.WriteLine("       " + SessionsFindCommands.Usage);
        Console.Error.WriteLine("       " + FleetListCommands.Usage);
        Console.Error.WriteLine("       " + StopCommands.Usage);
        Console.Error.WriteLine("       " + HeadlessCommands.Usage);
        Console.Error.WriteLine("       " + InboxCommands.Usage);
        Console.Error.WriteLine("       " + InboxWaitCommand.Usage);
        Console.Error.WriteLine("       " + InboxCommands.ClearEndedUsage);
        Console.Error.WriteLine("       " + AgentBridge.Host.Shadow.ShadowCommand.Usage);
        Console.Error.WriteLine("       agent-bridge-host hooks status | hooks install|remove <copilot|claude|codex> [...] [--dry-run]");
        Console.Error.WriteLine("       agent-bridge-host hooks cleanup [--profile <name>]");
        Console.Error.WriteLine("       agent-bridge-host migrate [--dry-run] [--bridge-home <dir>] [--hook <file>] | rollback [--dry-run] | migration status");
        Console.Error.WriteLine("       agent-bridge-host devbox status | devbox dry-run");
        Console.Error.WriteLine("       " + UnattendedCommands.Usage);
        Console.Error.WriteLine("       [--copilot-home <dir>] [--claude-home <dir>] [--codex-home <dir>] [--profile <name>]");
        return command == "help" ? 0 : 2;
}

Identity LoadIdentity() => Identity.Load(Option("--profile") ?? "default");

// The password is typed or piped in, never an argument, which a process list or history would keep.
static string? ReadMaskedPassword() => SecretInput.Read(Console.Error);

// What may only be done by a person never runs inside an agent session (§6.3 invariant 13): the
// host's own command line refuses it there, as the pipe does.
static bool Refused(string what, bool stateOnly = false)
{
    var inside = AgentAncestry.Inside(Environment.GetEnvironmentVariable(Launchers.SessionVariable), ProcessChain.Read(Environment.ProcessId), () => KnownAgents.Running(new SystemProcessInspector()));
    if (inside is null) { return false; }
    Console.Error.WriteLine(stateOnly ? "{\"state\":\"refused\"}" : $"agent-bridge-host: refused to {what}: this is running {inside}. That is for a person to do, in a terminal of their own or from the {Product.App}.");
    return true;
}

// The relay used: on a release host always the one relay (HostRelayChoice.ForBuild).
Uri? RelayUri(Identity identity) => !IsDevBuild() ? HostRelayChoice.Production : ConfiguredRelayText(identity) is { Length: > 0 } url ? new Uri(url) : null;

string? ConfiguredRelayText(Identity identity)
{
    var saved = Path.Combine(identity.Folder, "relay.txt");
    return Option("--relay") ?? Environment.GetEnvironmentVariable("AGENT_BRIDGE_RELAY") ?? (File.Exists(saved) ? File.ReadAllText(saved).Trim() : null);
}

// The relay the profile last signed in to, as a release host uses it.
static Uri? SavedRelay(Identity identity) => SavedRelayAsWritten(identity) is { } u ? HostRelayChoice.ForBuild(u, !IsDevBuild()) : null;

static Uri? SavedRelayAsWritten(Identity identity)
{
    var saved = Path.Combine(identity.Folder, "relay.txt");
    return File.Exists(saved) && Uri.TryCreate(File.ReadAllText(saved).Trim(), UriKind.Absolute, out var u) ? u : null;
}

async Task<int> ServeAsync(HostHandover handover)
{
    var profile = Option("--profile") ?? "default";
    var folder = serveFolder!;
    var localOnly = Flag("--local-only");
    // One host per profile on this machine. A host restarting itself (host.restart) starts its
    // replacement once it has let go of this (HostHandover); the wait covers a host something else
    // started just before.
    using var hostLock = HostLock.TryAcquire(folder, TimeSpan.FromSeconds(15));
    if (hostLock is null)
    {
        Log($"another host is already serving profile \"{profile}\" ({folder})");
        return 3;
    }
    // Started at logon there is no console; the app shows the end of this file.
    HostLog.OpenFile(Path.Combine(folder, "logs", "host.log"));
    // #8398, dark until update-owner.json names the supervisor: this host's own record of its stop and start (HostSwitch).
    var switches = AgentBridge.Local.Updates.UpdateOwner.RootOf(AppContext.BaseDirectory) is { } installRoot && AgentBridge.Local.Updates.UpdateOwner.Supervisor(installRoot)
        && AgentBridge.Local.Updates.InstallStateFile.ProfilePath(installRoot, "host-switch", profile, ".host") is { } switchPath
        ? new AgentBridge.Local.Updates.HostSwitch(new AgentBridge.Local.Updates.SwitchFile(switchPath), HostVersion(), Log,
            AgentBridge.Local.Updates.SwitchRecord.LayoutOf(AgentBridge.Local.Updates.InstallStateFile.FolderOf(AppContext.BaseDirectory)))
        : null;
    // Disposed after everything declared below and before hostLock: the exit is marked while the profile is still this host's.
    using var exited = new Released(() => switches?.Exited());
    var pathHealth = PathHealth.Capture();
    if (pathHealth.Warning is { } pathWarning) { Log(pathWarning); }
    using var stop = new CancellationTokenSource();
    void CancelStarting(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; stop.Cancel(); }
    Console.CancelKeyPress += CancelStarting;
    Identity identity;
    try
    {
        identity = await TpmStartup.LoadAsync(profile, folder, problem =>
        {
            Log(problem);
            if (handover.StoppedFromTheApp(folder)) { stop.Cancel(); }
        }, stop.Token, pathHealth.Warning ?? pathHealth.Summary);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
    catch (EndpointInUseException e) { Log(e.Message); return 3; }
    finally { Console.CancelKeyPress -= CancelStarting; }
    var replyClaims = new ReplyClaimLedger(identity.Folder, identity.Key, Log);
    if (!replyClaims.Initialize()) { return 3; }
    var name = Option("--name") ?? HostConfigFile.ReadName(identity.Folder) ?? $"{Environment.MachineName}{(profile == "default" ? "" : $"/{profile}")}";
    // Instance: this run's own id. A client that lost an outcome sends the request again only to
    // the run that may have acted on it, which remembers the request; never to a fresh one.
    var machine = new MachineInfo(Wire.DeviceId(identity.Key.Public), name, OsName(), HostVersion(), Dev: IsDevBuild() ? true : null, Instance: Guid.NewGuid().ToString("N"));
    // B1 (#7696): counts this run's calls by verb and the timers made on the clocks it hands out; read with `agent-bridge-host meter`.
    var hostMeter = new HostMeter();
    using var trustedPeers = new RemoteAuthorization(settings.TrustedPeers,
        new TrustedPeerStore(identity.Folder, identity.Key.Public, () => identity.Account?.AccountId,
            log: settings.TrustedPeers ? Log : null),
        restrictionsOff: () => HostSettings.RestrictionsOff(identity.Folder));
    if (trustedPeers.Enabled) { Log("trusted-peer enforcement is on; only explicit full-key pins grant remote authority"); }

    var deliveryGate = new DeliveryGate();
    var plannedStops = new PlannedStops(deliveryGate, TimeSpan.FromSeconds(15), Log);
    Task<IDisposable?> PrepareStop() => plannedStops.PrepareStopAsync();
    // The measurement is told of a stop only once it is admitted, with its fence held (so a restart waiting behind it is
    // not its cause, #10806 review), and told again when it is given back.
    async Task<IDisposable?> MeasuredStop(string by)
    {
        if (await PrepareStop() is not { } fence) { return null; }
        if (switches is null) { return fence; }
        switches.Asked("stop", by);
        switches.Held();
        return new Released(() => { switches.Released(); fence.Dispose(); });
    }
    // An update's stop suspends the headless keepers (HeadlessLauncher.SuspendForUpdateAsync, #9043): an unattended one only when none is in a
    // turn; a person's press first holds them as their turns end, before the fence (holdTurns, #8864), and never refuses for a turn (OverTurns; an unattended wait refuses past it, Q2). Composed
    // once they exist. Given back (the update not stopping the host after all), those are resumed.
    Func<TimeSpan, bool, CancellationToken, Task<IDisposable>>? holdTurns = null;
    Func<IDisposable?, CancellationToken, Task<IDisposable?>>? suspendKeepers = null;
    // An update's stop is told to the measurement once its fence is held and before the keepers are suspended, so the counts
    // are what there was; and told again when its lease is given back.
    async Task<IDisposable?> PrepareUpdateStop(TimeSpan? turnWait, bool overTurns, string by, CancellationToken cancellation)
    {
        var told = false;
        void Tell() { if (!told && switches is not null) { told = true; switches.Asked("update", by); switches.Held(); } }
        var suspend = suspendKeepers;
        IDisposable? fence = null;
        // Refused, or the suspension threw: a stop the measurement was told of is given back, not left as a stale ask (#10806 review).
        try
        {
            fence = await plannedStops.PrepareUpdateStopAsync(turnWait is { } wait && holdTurns is { } hold ? ct => hold(wait, overTurns, ct) : null,
                suspend is null ? null : async (held, ct) => { Tell(); return await suspend(held, ct); }, cancellation);
        }
        finally { if (fence is null && told) { switches!.Released(); } }
        if (fence is null) { return null; }
        Tell();
        return switches is null ? fence : new Released(() => { switches.Released(); fence.Dispose(); });
    }
    // Composed later (the relay's lifecycle); a Ctrl+C before then stops without an announce, as there is no socket to announce on.
    LifecycleCoordinator? consoleLifecycle = null;
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        var signal = e.SpecialKey == ConsoleSpecialKey.ControlBreak ? ConsoleSignal.ControlBreak : ConsoleSignal.ControlC;
        _ = ConsoleStop.StopAsync(signal, Volatile.Read(ref consoleLifecycle), switches is null ? PrepareStop : () => MeasuredStop("console"),
            () => { switches?.Closed(); stop.Cancel(); }, Log);
    };
    // Who drives each session (the purple edge): one record for the host's own clients and the
    // Home Assistant cards, so both show the same.
    var drivers = new SessionDrivers();
    // One source for the life of the process: reconnecting to the relay neither rescans the
    // machine nor loses a change, and every new channel subscribes to the same state.
    // One process inspector for discovery and delivery: discovery's first pass, at start, is then
    // the scan a first reply would have paid for (137 ms cold, 6 ms warm, measured in #599), and
    // its command lines are already known.
    var processes = new SystemProcessInspector();
    var attempts = new AttemptLedger(Path.Combine(identity.Folder, "answer-attempts.json"), log: Log);
    var sessionTitles = new AgentBridge.Host.Fleet.SessionTitles(identity.Folder);
    await using var source = new SessionSource(options, processes, drivers: drivers, answerAttempted: attempts.IsClaimed, hostId: machine.Id);
    source.DisplayTitle = sessionTitles.Get;
    var fleetNames = new AgentBridge.Host.Fleet.FleetNames(identity.Folder, hostMeter.Time.For("FleetNames"), Log);
    attempts.Changed += source.AnswerAttemptsChanged;
    // A prompt held or let go is listed again at once, as an answer attempt is.
    if (claudeApprovals is not null) { claudeApprovals.Changed = _ => source.AnswerAttemptsChanged(); }
    // L5 activation (session-adoption.md §4 and §9): each session's input owner is read from the account's inbox store, and every console
    // typist goes through one fence, so nothing typed or read acts on an inbox-owned session. A session is inbox-owned only once keeper.session
    // persists it (agents.headless.copilot on); until then no store exists and nothing changes.
    using var hostInbox = new HostInbox(Path.Combine(identity.Folder, "inbox"), () => identity.Account?.AccountId, () => DateTimeOffset.UtcNow, Log);
    // #8568: the host acks its settled mail and collects it past retention itself, and raises attention if the store stays at its cap.
    hostInbox.StartSweeping(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15));
    var inputOwnership = new InboxInputOwnership(hostInbox.Owns, Log);
    // A headless session's keeper raising or clearing its Error attention (keeper.attention) shows it again.
    var keeperAttentions = new KeeperAttentions { Changed = id => _ = source.KeeperAttentionChangedAsync(id).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted) };
    // Shown only while the session is inbox-owned: not once released, nor under another account's store.
    source.KeeperAttention = id => keeperAttentions.Get(id) is { } raised && Owned(id) ? raised : null;
    // #10391: a session past the compaction cap is flagged (session.compactionCap), shown at once and kept across restarts.
    var compactionCap = new CompactionCapWatch(Path.Combine(identity.Folder, CompactionCapWatch.FileName), hostMeter.Time.For("CompactionCapWatch"), Log)
    {
        Changed = source.CompactionCapChangedAsync,
        // #10484: neither tells nor alerts until Send and Remote are both wired, below.
        Ready = false,
    };
    source.CompactionCap = compactionCap.Get;
    bool Owned(string id) { try { return hostInbox.Owns(id); } catch (Exception) { return false; } }
    // Before the source starts, so a headless session listed at start already reads as its fleet name. Only a title: a store that
    // can't be read leaves it the agent's own, where typing fails closed (InboxInputOwnership).
    source.FleetTitle = fleetNames.HeadlessTitle(Owned);
    source.Headless = Owned;
    // A process is held by every session discovery binds to it, by recorded pid or tracked process, so either binding refuses.
    IEnumerable<string> InboxHolders(int pid) => source.Snapshot().Where(s => s.ProcessId == pid || source.ProcessOf(s.Id)?.Id == pid).Select(s => s.Id);
    IConsoleInjector Fenced(IConsoleInjector inner) => new InboxOwnedConsoleFence(inner, InboxHolders, inputOwnership, Log);
    // Five-second samples for sessions or feeds; otherwise only the minute host-log cadence.
    // The R5 host health watch runs whenever the session watch does (push on), and reads the samples (#6579).
    var hostWatch = settings.SessionWatch && settings.Push;
    await using var load = HostLoadSampling.Create(settings, source, new AgentBridge.Host.Core.Load.SystemProcessTable(), relay: !localOnly, watch: hostWatch);
    var lastLoadLog = DateTimeOffset.MinValue;
    load.Sampled += report =>
    {
        if (report.SampledAt - lastLoadLog < TimeSpan.FromSeconds(60)) { return; }
        lastLoadLog = report.SampledAt;
        Log(AgentBridge.Host.Core.Load.ProcessLoadSampler.Describe(report));
    };
    load.Start();
    // Writes to transcripts as the source's watcher hears them, so a delivery confirms as soon as
    // the agent records what it typed rather than at its next poll.
    var writes = new TranscriptWrites();
    source.TranscriptWritten += writes.Written;
    // The boundaries of sessions restored by an earlier run, before the first pass publishes them
    // (#780): what an interrupted run left is never shown again as asked after a host restart.
    var heldProblem = RestoreRecorder.HoldBoundaries(Path.Combine(identity.Folder, RestoreFiles.FileName), source);
    await source.StartAsync(stop.Token);
    _ = compactionCap.RunAsync(source.Snapshot, stop.Token);
    // Files over 256 KiB come from the relay's blob store, through whichever connection is up.
    using var relayBlobs = new RelayBlobs();
    // Set once the hook intake starts; until then, and until it has settled the markers, a Codex
    // approval on a migrated machine is not answered.
    HookIntake? runningIntake = null;
    var codexUnsettled = HookIntake.AnswerGate(intakeState?.RuntimeRoot, intakeProblem, () => runningIntake);
    // One G5 check for everything this host offers and does (design G5), so a hello asks it once
    // rather than once for each capability, and a burst of hellos once between them (#607). What
    // types, stops or launches still looks afresh, immediately before it acts.
    var haProbe = OperatingSystem.IsWindows() ? new AgentHaBridgeProbe() : null;
    var g5 = new SharedAgentHaBridgeProbe((IAgentHaBridgeProbe?)haProbe ?? new NoAgentHaBridge());
    // Headless launch (L3c-2, inbox-contract §6): admitted while agents.headless.copilot is on (the default; a person may state false). The keeper is this executable's
    // `keeper` verb, started with nothing inherited; its process handle is not kept (the keeper is found again by pid and start time).
    var headless = new HeadlessLauncher(() => HostSettings.CurrentAgents(identity.Folder) is { Problem: null, Policy.HeadlessCopilot: true },
        hostInbox.OrCreate, () => identity.Account?.AccountId, Path.Combine(identity.Folder, "inbox"),
        () => Launchers.Find("copilot") is { } copilot ? agentLocator.Find(copilot, settings.Launch.Agent(copilot.Id)) : null, (start, arguments) =>
        {
            // From the copied runtime, so a live keeper does not hold the installation against an app update.
            return SessionConsoleImage.Start("keeper", Environment.ProcessPath!, exe =>
            {
                using var keeper = AgentBridge.Inbox.Launch.KeeperProcesses.Start(exe, ["keeper", "--profile", profile, .. arguments],
                    start.Environment, start.Directory);
                return keeper.Process;
            }, Log);
        }, log: Log, alive: keeper => { using var open = AgentBridge.Inbox.Launch.KeeperProcesses.Open(keeper); return open is { HasExited: false }; },
        terminate: keeper => { using var open = AgentBridge.Inbox.Launch.KeeperProcesses.Open(keeper); return open?.Terminate() == true; },
        exited: keeper => AgentBridge.Inbox.Launch.KeeperProcesses.Exited(keeper), gone: keeper => AgentBridge.Inbox.Launch.KeeperProcesses.Exited(keeper) == true)
    { Profiles = Path.GetDirectoryName(identity.Folder), Gate = deliveryGate };
    // A restart's launches still starting are given up after the grace; keepers that outlived the host reconnect meanwhile (dark when off).
    headless.Recover();
    // N8 (#8288 row 8): a headless form its keeper reports not open leaves the list (and so the phones' notice is resolved); with no fresh
    // report it is unknown, and the event log's question stands. A change in the report makes the list again.
    source.KeeperFormOpen = (id, toolCall) => Owned(id)
        ? headless.Channels.FormOpenOf(id, AgentBridge.Inbox.Adapters.Copilot.CopilotAcpAdapter.FormQuestionId(id, toolCall), DateTimeOffset.UtcNow) : null;
    headless.Channels.OpenQuestionChanged = request =>
    {
        if (headless.SessionOf(request) is { } id) { _ = source.KeeperQuestionChangedAsync(id).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); }
    };
    // L5 activation cut 2: replies, lane mail and the first prompt to an inbox-owned session are inbox appends, and its keeper is woken.
    using var inboxDelivery = new HostInboxDelivery(hostInbox, () => identity.Account?.AccountId, ServeReadOnly, headless.Channels.WakeAsync, () => DateTimeOffset.UtcNow, Log)
        { OpenQuestion = headless.Questions.Find };
    headless.HoldFirstPrompt = inboxDelivery.Hold;
    headless.HoldAttachedFirstPrompt = (launch, prompt, peer, refs) => inboxDelivery.Hold(launch, prompt, peer, refs);
    headless.FirstPromptHeld = inboxDelivery.IsHeld;
    headless.ReleaseFirstPrompt = inboxDelivery.Release;
    headless.DeliverFirstPrompt = inboxDelivery.DeliverFirstPromptAsync;
    inboxDelivery.TurnAge = id => source.Get(id) is { Status: SessionStatus.Working } s && (s.TurnStartedAt ?? s.StatusSince) is { } at
        ? DateTimeOffset.UtcNow - at : null;
    inboxDelivery.PersonWrote = headless.Wake;
    // FABLE step 9: a headless turn left open with mail held and nothing running is cancelled after 10 minutes (on unless stated false).
    var stuckTime = hostMeter.Time.For("StuckTurnCancelService");
    var stuckTurns = new StuckTurnCancelService(source.ReadSnapshot, hostInbox.Owns, (session, now) => headless.Channels.TurnOf(session, now)?.Turn,
        () => HostSettings.CurrentAgents(identity.Folder) is { Problem: null, Policy.StuckTurnCancelOn: true }, inboxDelivery.Cancel,
        stuckTime, Log);
    _ = stuckTurns.RunAsync(new ChangeWake(source, stuckTime, StuckTurnCancelService.Poll, StuckTurnCancelService.Bound), stop.Token);
    var (answers, replies, attachments, stops) = Typists(source, g5, processes, writes, Path.Combine(identity.Folder, "attachments"), attempts, replyClaims, relayBlobs, codexUnsettled, deliveryGate, Fenced, inputOwnership, headless, inboxDelivery);
    using var attachmentsLifetime = attachments;
    // Notifications: the account's phones hear of questions and finished turns even with the
    // app closed. Subscriptions live in the profile's own folder, for this account only. None at
    // all when push.enabled is off (the shadow host beside agent-ha-bridge, which already notifies
    // the phones): no subscription is taken and nothing is sent.
    var agentAudit = new AgentAuditLog(identity.Folder, log: Log) { DeviceKey = identity.Key };
    // A temporary fleet raise starts its 4 hours at the host's first read of it, and its lapse is recorded, with no launch needed (#2768).
    _ = LimitRaise.WatchAsync(identity.Folder, LimitRaise.ReadEvery, hostMeter.Time.For("LimitRaise"), agentAudit, Log, stop.Token);
    await using var phoneNotices = new PhoneNoticeRecorder(agentAudit, Log);
    await using var push = settings.Push
        ? new PushNotifier(source, machine, PushStore.Load(Path.Combine(identity.Folder, "push-subscriptions.json"), identity.Account?.AccountId, Log), log: Log, trust: trustedPeers)
        : null;
    if (push is not null)
    {
        push.NoticeOutcome += phoneNotices.Record;
        trustedPeers.Changed += push.RevalidateTrust;
        push.RevalidateTrust();
    }
    push?.Start();
    // #7828: the record of answers typed was not JSON and was replaced; the log names the copy kept.
    if (attempts.SetAside() is { } aside)
    {
        _ = push?.NotifyMachine("", machine.Name, $"The record of answers already typed could not be read and was kept as {Path.GetFileName(aside)}; a new one was started. Questions asked before now can be answered only at the machine.", silent: false);
    }
    // A headless session an app update suspended and its keeper could not resume (its keeper and session are gone, so no row can show it):
    // the account's devices are told, in the host's words only; the log has its [keeper-resume-failed] line.
    var unresumed = 0;
    headless.ResumeFailed = (_, _) =>
    {
        var count = Interlocked.Increment(ref unresumed);
        // Copilot review (#8484): its ownership row stays, so Launch neither lists it nor resumes it in a console; the notice names no path it can't take.
        _ = push?.NotifyMachine("", machine.Name, count == 1 ? "A Copilot session could not be resumed after the app update."
            : $"{count} Copilot sessions could not be resumed after the app update.", silent: false);
    };
    // Session watch S3 (#6584): R2 and R3 for sessions with a durable owner record, only while sessionWatch.ownerRules is on. Off, nothing is
    // recorded or read and the watch is R1 only, as before.
    var ownerRecords = settings.SessionWatchOwnerRules ? new OwnerRecordStore(identity.Folder, identity.Key, Log) : null;
    ownerRecords?.Prune(DateTimeOffset.UtcNow);
    var watchOwners = ownerRecords is null ? null : new WatchOwners(source.ProcessOf, ownerRecords.OwnerOf,
        SessionEnds.For(options), ownerRecords.Ended, () => DateTimeOffset.UtcNow);
    // A queued R3 is withdrawn once a delayed stop or clean exit explains the vanish.
    if (push is not null && watchOwners is not null) { push.MissingExplained = watchOwners.Ended; }
    // R5 (#6579): host CPU, an update left pending and unconfirmed replies, in the same pass and the same digest. The update comes from the
    // watch's own checks of the updater (set below, no Home Assistant); the replies are counted from ReplyService.Measured.
    AgentBridge.Host.Core.Updates.UpdateChecks? updateChecks = null;
    var receiveHealth = new ReceiveHealthCounters();
    var hostHealth = new HostHealthNotices(() => load.Current, at => updateChecks?.Read(at), receiveHealth);
    if (push is not null) { push.HostStillTrue = hostHealth.StillTrue; }
    // Who launched each session, from the authenticated launch principal, for the session watch (#4262); kept 7 days past the last live look.
    // Always on: it keeps agent-launched sessions out of R4 even with sessionWatch.ownerRules off (#10326).
    var launchOwners = new LaunchOwnerLog(identity.Folder, identity.Key, Log);
    launchOwners.Prune(id => source.Get(id) is not null, DateTimeOffset.UtcNow);
    _ = SessionWatchLoop.StartIfEnabled(settings.SessionWatch, push is not null, () => source.Snapshot(),
        () => source.Held is not null, new WatchSettings { Rules = watchOwners is null ? new HashSet<WatchRule> { WatchRule.Prompt, WatchRule.Finished }
            : new HashSet<WatchRule> { WatchRule.Prompt, WatchRule.Finished, WatchRule.Idle, WatchRule.Missing } },
        (title, body, notices) => push!.NotifyWatch(title, body, notices), Log, stop.Token, owners: watchOwners, host: hostHealth.Evaluate,
        launched: id => launchOwners.OwnerOf(id) is not null);
    // FABLE-TURNS-REVIEW step 2: the phone hears once when urgent mail is held behind a headless turn past ten minutes.
    if (push is not null)
    {
        // A session with no current report is passed as unknown, not dropped, so its turn keeps what the phone was told; one whose keeper said
        // its turn ended is left out, so that turn is forgotten.
        var heldNotice = new HeldMailNotice(() => HeldMailNotice.Reports(source.Snapshot().Select(s => s.Id), headless.Channels, DateTimeOffset.UtcNow),
            push.NotifyHeld, Log);
        push.StillHeld = heldNotice.Holds;
        push.StillUrgent = heldNotice.HoldsUrgent;
        _ = heldNotice.RunAsync(() => DateTimeOffset.UtcNow, ct => Task.Delay(HeldMailNotice.Tick, ct), stop.Token);
    }
    // What a reboot or a crash took (#780, docs/host-launch.md): the sessions live now, written down
    // as they change, and those an earlier run saw that died with it, restored idle through the
    // launcher's resume path (or offered to resume from Launch). Started once the launcher exists,
    // after the first discovery pass, so what runs now is known; disposed before the source, so a
    // clean stop is written while the sessions are still live.
    await using var restore = new RestoreRecorder(source, new RestoreOptions
    {
        Path = Path.Combine(identity.Folder, RestoreFiles.FileName),
        Instance = machine.Instance!,
        Ends = SessionEnds.For(options),
        Logon = new VolatileLogonMarker(identity.Folder),
        // Claude's and Codex's endings come through the hook intake on a migrated machine: judged once
        // it has taken in what the hooks spooled while the host was down, and never while it cannot run.
        EndsSettled = HookIntake.EndingsSettled(migrated: intakeState is not null, intakeProblem, () => runningIntake),
        RestoreOnStart = settings.RestoreOnStart,
        RestoreKept = settings.RestoreKept,
        Marks = source,
        ReadOnly = () => ReadOnlyReason() ?? (settings.Launch.Enabled ? null : "launching is turned off (launch.enabled)") ?? g5.Recent(),
        Log = Log,
    });
    if (push is { } notifier) { restore.NoticeReady += n => notifier.NotifyRestore(n, restore.RestoredLosses()); }
    // Each agent's allowance, asked at the pace its sessions set, and never more often than
    // the idle pace while agent-ha-bridge is asking the same vendors for this user; further Copilot
    // accounts at the idle pace. None at all when usage.publish is off: no vendor is asked, and
    // hello leaves usage out.
    using var usageHttp = new UsageHttp(TimeSpan.FromSeconds(15));
    foreach (var problem in settings.UsageProblems) { Log($"config.json: {problem}"); }
    foreach (var problem in settings.SecurityProblems) { Log($"config.json: {problem}"); }
    // #6840: an agents problem is said; only "on" turns the Phase-2 gates on, and an unreadable or fatal section keeps the last valid setting.
    foreach (var problem in settings.AgentsProblems) { Log($"config.json: {problem}"); }
    Log(HostSettings.RestrictionsOff(identity.Folder) ? "agents restrictions are off (Phase 1)" : "agents restrictions are on: Phase-2 gates apply");
    await using var usageMonitor = settings.Usage.Publish
        ? NewUsageMonitor(source, usageHttp, Log, () => OperatingSystem.IsWindows() ? haProbe!.Active() : null, NewUsageProbes(identity.Folder))
        : null;
    Log(usageMonitor is null ? "agent usage is off (usage.publish)"
        : $"agent usage is on{(settings.Usage.CopilotAccounts.Count == 0 ? "" : $", with {settings.Usage.CopilotAccounts.Count} further Copilot account(s) (usage.copilotAccounts)")}");
    // Other machines' readings, asked of the account's other hosts and kept in the profile's own
    // private folder, so an account's allowance is still shown once the machine that read it is
    // offline (#172). Only where this machine reports usage itself.
    var peerUsage = usageMonitor is null ? null
        : PeerUsage.Load(Path.Combine(identity.Folder, "usage"), machine.Id, identity.Account?.AccountId, log: Log);
    await using var usagePeers = peerUsage is null ? null : new UsagePeers(peerUsage, machine.Id, Log) { Trust = trustedPeers };
    if (usagePeers is not null)
    {
        trustedPeers.Changed += usagePeers.RevalidateTrust;
        usagePeers.RevalidateTrust();
    }
    usagePeers?.Start();
    // The Dev Box keep-awake (docs/host-config.md, #47): on a Dev Box, a pass soon after starting and
    // then every devBox.intervalMinutes while devBox.keepAwake is on, standing back while
    // agent-ha-bridge's own keep-awake task is on. Off Windows there is no Dev Box.
    foreach (var problem in settings.DevBoxProblems) { Log($"config.json: {problem}"); }
    using var devCenter = new DevCenterHttp(TimeSpan.FromSeconds(30));
    await using var keepAwake = OperatingSystem.IsWindows() ? NewKeepAwake(devCenter) : null;
    keepAwake?.Start();
    // The Home Assistant connector (docs/ha-connector.md): this machine's sessions on the dashboard
    // agent-ha-bridge's writer generates. Off unless config.json turns it on, and paused while
    // agent-ha-bridge runs for this user (looked at every few seconds, as the app's view of it is).
    Func<string?>? haActive = haProbe is null ? null : HostControl.Cached(() => OperatingSystem.IsWindows() ? haProbe.Active() : null, () => Environment.TickCount64);
    // Ended sessions moved between the account's machines, on commands a person's device signs,
    // through the relay's blob store (docs/host-transfer.md). Bundles wait in the profile's own
    // private folder, never a shared temporary one.
    using var transfers = new SessionTransfers(identity.Key, Path.Combine(identity.Folder, "transfers"), Log) { Trust = trustedPeers };
    var agentCredentials = OperatingSystem.IsWindows() ? new AgentCredentials(identity.Folder, machine.Id, log: Log, rootAlive: AgentCredentials.SameProcessAlive, tasks: new WindowsScriptTaskReader(), jobs: new WindowsSessionJobs(), rootGone: AgentCredentials.ProcessGone,
        renewalDays: () => HostSettings.CurrentAgents(identity.Folder) is { Problem: null, Policy: var policy } ? policy.CredentialDays : null) : null;
    // Made here, not beside RemoteDiagnostics, because launches record into it too (#737).
    var diagnosticsJournal = new DiagnosticsJournal(hostMeter.Time.For("DiagnosticsJournal"), Path.Combine(identity.Folder, "diagnostics-journal.jsonl"));
    // #742: an exception nothing caught is kept as its type and frames only, for the app to offer on its next launch.
    AppDomain.CurrentDomain.UnhandledException += (_, e) => HostCrashes.RecordFatal(diagnosticsJournal, e.ExceptionObject, HostVersion());
    // Bound to the readiness scan once that exists: a launch asks the cached scan and never reads an agent's files.
    Func<string, bool> hooksNotSetUp = static _ => false;
    var launcher = Launcher(source, g5, attachments, transfers, deliveryGate, restore, agentCredentials, diagnosticsJournal, machine.Name, agentAudit, id => hooksNotSetUp(id), Fenced, inputOwnership, headless,
        ownerRecords is null ? null : (session, principal, launchedAt) => ownerRecords.Record(session, principal, launchedAt));
    // A headless launch a restart left unfinished is bound once its session registers, or given up (its audit's replay never reaches it).
    launcher.RecoverHeadless();
    _ = launcher.RetainResumableAsync(TimeSpan.FromMinutes(10), TimeSpan.FromHours(6), stop.Token);
    launcher.SessionStarted += restore.Launched;
    // S59: a Chief seat follows its session when this host's own launch record of it follows a resume or a reconnected keeper.
    ChiefSeat.Track(launcher, identity.Folder);
    // A Codex's registration that names no process is told to be a launch's by what the launch knows (#3644).
    source.PendingCodexLaunches = launcher.PendingCodexLaunches;
    source.PendingCopilotLaunches = launcher.PendingCopilotLaunches;
    source.PendingClaudeLaunches = launcher.PendingClaudeLaunches;
    // #8665: a headless keeper's `copilot --acp` runtime is its named session's process (a resume takes no lock to find it by).
    source.HeadlessSessions = headless.SessionsOf;
    launcher.SessionOwned += (session, principal) => launchOwners.Record(session, principal, DateTimeOffset.UtcNow);
    // One kill switch feeds receiving, sending and the final typing fences.
    var liteKill = new AgentBridge.Host.Lite.LiteKill(identity.Folder, Log);
    // Every messaging gate reads the kill and the fleet flags together (#6873); only the kill's own push and handler take liteKill.
    var fleetFlags = new AgentBridge.Host.Lite.FleetFlags(identity.Folder, machine.Id) { Log = Log };
    var liteMode = new AgentBridge.Host.Lite.FleetMode(liteKill, fleetFlags);
    using var replyMarkers = new AgentBridge.Host.Lite.ReplyMarkers(identity.Folder, () => identity.Account?.AccountId)
    {
        // #7509 gpt P1: a headless session's credential is rooted at its keeper; its replies are claimed against its discovered Copilot runtime.
        Incarnation = caller => AgentBridge.Host.Lite.ReplyMarkers.ProvenIncarnation(caller, source.ProcessOf, ProcessChain.Read),
    };
    // The doorbell names its senders from the fleet roster, which is built later; until then it reads the count.
    AgentBridge.Host.Fleet.RelayFleetRoster? mailboxNames = null;
    var liteDeliver = AgentBridge.Host.Lite.LiteComposition.Create(source, replies, Fenced(OperatingSystem.IsWindows() ? new WorkerInjector(log: Log) : new NoScreens()), () => HostSettings.CurrentAgentMessaging(identity.Folder), () => liteMode.On, () => identity.Account?.AccountId, launcher, identity.Folder, identity.Key, Log, drivers, deliveryGate, ServeReadOnly,
        options.CopilotHome, OperatingSystem.IsWindows() ? new TargetGuard() : null, processes, inputOwnership, inboxDelivery.ReplyAsync, diagnosticsJournal,
        senderNames: (sender, session) => mailboxNames?.PublishedName(sender, session));
    // S6: the lane pump stops draining once a stop holds the delivery fence (or a restart commits), never before: a refused stop
    // leaves the host running and the pump must go on. It and its composition end with the host run, the pump first.
    plannedStops.StopHeld = () => liteDeliver.Pump?.BeginStop();
    plannedStops.StopAborted = () => liteDeliver.Pump?.AbortStop();
    using var laneComposition = liteDeliver.Composition;
    // #10391 S2a: the cap's tell and alert are host mail (sender agent-bridge-host, never the owner, so a keeper held for a person is not
    // woken by it): an inbox append for an inbox-owned session, else the lane, as the stuck-mailbox flag reaches the Chief (LiteComposition).
    // Each attempt is a new request: the lane keeps a refusal under its request id and answers a retry of it with the same refusal.
    compactionCap.AlertRoles = () => HostSettings.Load(identity.Folder).Settings.Agents.CompactionCapAlert;
    compactionCap.Seats = role => [.. source.Snapshot().Where(s => s.Status != SessionStatus.Ending && launcher.LaunchRole(s.Id) == role).Select(s => s.Id)];
    var hostSender = new DeliverySender(ChiefWake.Sender);
    async Task<bool> HostMailAsync(string to, Guid request, string text)
    {
        if (Owned(to))
        {
            var taken = await inboxDelivery.ReplyAsync(new ReplyRequest { Id = to, Request = request.ToString(), Text = text, Sender = hostSender }, null, stop.Token);
            return taken.Outcome is AnswerOutcome.Queued or AnswerOutcome.Delivered;
        }
        if (laneComposition is null || source.ProcessOf(to) is not { } process) { return false; }
        var item = new DeliveryQueueItem(request, to, to, hostSender, text, identity.Account?.AccountId ?? "", process, DateTimeOffset.UtcNow);
        return laneComposition.Offer(request, to, hostSender, text, () => true, durable: item).State is not (DeliveryOfferState.Refused or DeliveryOfferState.Dropped);
    }
    compactionCap.Send = (to, text) => HostMailAsync(to, Guid.NewGuid(), text);
    // S59: host mail still waiting for its session to take it (ChiefWake.HostMailPending); null when that cannot be told.
    bool? HostMailPending(string to, Guid request)
    {
        try
        {
            return Owned(to) ? ChiefWake.HostMailPending(true, hostInbox.OrCreate() is { } store ? () => store.Outcome(request)?.Receipt : null, () => null)
                : ChiefWake.HostMailPending(false, null,
                () => laneComposition?.Status(request, to, hostSender));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }
    source.QueueDeferral = laneComposition is null ? null : laneComposition.ReadDeferral;
    source.MailboxStuck = laneComposition is null ? null : laneComposition.ReadStuck;
    await using var lanePump = liteDeliver.Pump;
    using var laneNotices = liteDeliver.Notices;
    launcher.SeenReadyLate += restore.SeenReadyLate;
    // Not before the app's Stop has been looked for: a host the logon task's launcher started after a
    // Stop resumed an agent before it saw the marker (#986). The first thing here that can start an
    // agent; the resumes stay held until the look with the pipe open, below, has passed too.
    var startGate = new HostStartGate(handover, identity.Folder);
    if (!startGate.StartRestore(restore, launcher))
    {
        Log($"stopped from the {Product.App} while starting; not serving");
        return 0;
    }
    transfers.Launcher = launcher;
    // No reply into a session whose launch here has not seen its window ready (a restore at folder
    // trust above all): Enter would answer the question (#780).
    if (replies is ReplyService typist)
    {
        typist.LaunchHeld = launcher.HeldForReply; typist.Stopping = stop.Token;
        // #6401: an interrupted paste's proof outlives a restart, so the lane can still take the host's own words back out.
        if (OperatingSystem.IsWindows()) { typist.Residues = new PasteResidueStore(folder, Log); }
        // #8623: so does a stopped handoff's occupied mark, so a restarted host still refuses to type on the end of its words.
        if (FragmentMarkStore.Open(folder, Log) is { } marks) { typist.UseMarks(marks); }
    }
    var ownerReplies = laneComposition is null ? null : new OwnerReplyQueue(laneComposition, source, replies,
        Fenced(OperatingSystem.IsWindows() ? new WorkerInjector(log: Log) : new NoScreens()), () => identity.Account?.AccountId,
        proof => proof.Current(trustedPeers, identity.Account?.AccountId), ServeReadOnly, launcher.HeldForReply, Log) { InputOwnership = inputOwnership };
    // Nor /exit, whose Enter would answer it the same way: such a session is terminated untyped (#855).
    if (stops is StopService stopper)
    {
        stopper.LaunchHeld = launcher.HeldForReply;
        stopper.AgentLaunched = id => launcher.IsAgentLaunched(id, source.ProcessOf(id));
        // No box a person can see: the person's End terminates it untyped, as fleet end does (#10242).
        stopper.Headless = id => Owned(id) || (settings.Launch.HiddenConsole && launcher.LaunchedSession(id, source.ProcessOf(id)));
        if (watchOwners is not null) { stopper.SessionEnded = watchOwners.Stopped; }
    }
    // A Copilot session whose host stopped taking messages (#687) is ended and resumed when that
    // costs nothing (docs/host-launch.md); never when anything is running or typed.
    if (OperatingSystem.IsWindows() && replies is ReplyService deafReplies)
    {
        var deaf = new DeafSessionWatch(source, Fenced(new WorkerInjector(log: Log)), stops, launcher, log: Log);
        deafReplies.Measured = (id, agent, working, typedAt, outcome) =>
        {
            receiveHealth.Note(DateTimeOffset.UtcNow, outcome);
            return deaf.NoteReplyAsync(id, agent, working, typedAt, outcome);
        };
        source.Changed += (_, change) => { if (change.Session is { } changed) { _ = deaf.NoteSessionAsync(changed); } };
    }
    else if (replies is ReplyService measured)
    {
        measured.Measured = (_, _, _, _, outcome) => { receiveHealth.Note(DateTimeOffset.UtcNow, outcome); return Task.CompletedTask; };
    }
    // Folder-trust questions answered by a person from their devices, where config.json allows it.
    var trustAnswers = new FolderTrustAnswers(identity.Key, launcher, Log) { Trust = trustedPeers };
    launcher.BypassPerson = device => trustedPeers.HasRole(device, TrustedPeerStore.Person);
    // Approve on an approval with escaped characters, confirmed from a person's device approved here
    // (#803): permissions.escapedApprovalDevices, or while that is absent the folder-trust devices,
    // as the app's Settings changes them.
    foreach (var problem in settings.PermissionProblems) { Log($"config.json: {problem}"); }
    var escapedApprovals = new EscapedApprovals(identity.Key, settings.EscapedApproval,
        EscapedApprovals.Devices(settings.EscapedApprovalDevices, () => launcher.RemoteFolderTrust, () => launcher.TrustDevices), Log) { Trust = trustedPeers };
    Log(settings.EscapedApproval == EscapedApproval.Confirm
        ? $"an approval with escaped characters is approved from a device by a two-step confirmation, from {(settings.EscapedApprovalDevices is null ? "the folder-trust devices while folder trust is on (launch.remoteFolderTrustDevices)" : $"{settings.EscapedApprovalDevices.Count} device(s) (permissions.escapedApprovalDevices)")}"
        : "an approval with escaped characters is approved only at the machine (permissions.escapedApproval)");
    // Clear and send (#804): the same approved devices, and off unless replies.clearAndSend is confirm.
    // #6866 step 4: a session launched into a catalog role claims its seat through this (the launch hook, LANE-NATIVE).
    using var roleSeats = new AgentBridge.Host.Fleet.RoleSeatClient(log: Log);
    var replyClear = new ReplyClearConfirmations(identity.Key, settings.ClearAndSend,
        EscapedApprovals.Devices(settings.EscapedApprovalDevices, () => launcher.RemoteFolderTrust, () => launcher.TrustDevices), Log) { Trust = trustedPeers };
    // Before the connector, which launches from the card through it.
    // The host's release check, for the session watch's update notice (R5): through the app's
    // package, which carries the host (Windows only: elsewhere nothing packages it yet). It installs
    // nothing; the app does (#8411). None on a read-only host (delivery.readOnly).
    var hostUpdates = VelopackHostUpdates.For(ReadOnlyReason(), OperatingSystem.IsWindows(),
        () => new VelopackHostUpdates(Path.GetDirectoryName(identity.Folder) ?? Identity.DefaultRoot, profile, Log));
    if (hostUpdates is not null) { updateChecks = new(hostUpdates, Log); stop.Token.Register(updateChecks.Dispose); }
    // Home Assistant's refusals of this machine, counted with every other process of this user so a
    // rejected token is never repeated into a ban (#227); the app shows what it says.
    var haAuth = new AgentBridge.HomeAssistant.HaAuthGuard(AgentBridge.HomeAssistant.HaAuthGuard.FileFor(identity.Folder), log: Log);
    await using var homeAssistant = HaRunning.Start(settings, identity.Folder, source, usageMonitor, haActive, IsDevBuild(), HostVersion(), Log,
        drivers, haAuth, () => load.Current);
    load.SetConsumerDemand(HostLoadSampling.Demand(settings, !localOnly, hostWatch));
    // What takes answering, replying, ending and launching away while it runs (design G5).
    // Asked afresh by what acts on it (updates, the readiness checks, the app's status).
    string? ServeReadOnly() => ReadOnlyReason() ?? g5.Active();
    // The same for what hello says, from the answer the delivery services offer from: a hello
    // holds one (SessionService.G5), so it never says read-only beside actions offered, or offers
    // none without saying why.
    string? OfferedReadOnly() => ReadOnlyReason() ?? g5.Recent();
    // OfferedReadOnly (what hello says) as one of MachineHealth.ViewOnlyCodes, in the same precedence; null when it is not view only.
    string? ViewOnlyCode() => settings.ReadOnly ? (settingsProblem is null ? "config" : "config-problem")
        : g5.Recent() is not null ? "agent-ha-bridge" : null;
    // Signing an agent in again from a person's pinned device (#972, sessions.signin): only where
    // permissions.phoneSignIn is on, and only for an agent with an adapter here. Never read-only.
    // The pin is a device the person-device roster pins (RosterSignInAuthority); a #402 trusted-peer
    // person pin is no longer enough, though where that enforcement is on a channel still needs one.
    rosterAccount = () => identity.Account?.AccountId;
    await using var signIn = PhoneSignInSetup.Create(settings, signInCopilot is not null, source,
        new RosterSignInAuthority(personRoster, () => ServeReadOnly() is not null, c => trustedPeers.HasRole(c, TrustedPeerStore.Person)),
        new HostSignInContextResolver(source, options.CopilotHome),
        new CopilotSignInAdapter(() => signInCopilot, options.CopilotHome),
        () => ServeReadOnly() is not null);
    Log(signIn is not null ? $"sign-in from devices is on for Copilot (permissions.phoneSignIn); {CopilotDeviceCommand.SideEffects} while it runs"
        : settings.PhoneSignIn ? "sign-in from devices is set (permissions.phoneSignIn) but off: it needs Windows and Copilot's .exe, found as launching finds it"
        : "sign-in from devices is off (permissions.phoneSignIn)");
    // host.restart's and manage.restart's one way out, also the committed-departure watchdog's (#805
    // N1): probes settled first (#238), and a stop asked for meanwhile is never turned into a restart.
    // Remote management hears of the handover (bound below, once it exists), so a remote restart a stop
    // won over is not reported done by the next host.
    Action? handingOver = null;
    // Why this host would leave for a restart, written for the next one at the point it commits (#1964). Null: nobody said why.
    DiagnosticsRestartCause? restartCause = null;
    var restart = new SettledRestart(usageMonitor is null ? null : (t, ct) => usageMonitor.SettleProbesAsync(t, ct),
        () => { RestartMarker.Write(identity.Folder, restartCause, TimeProvider.System.GetUtcNow()); handingOver?.Invoke(); handover.Request(); switches?.Closed(); }, stop.Cancel, stop.Token,
        ct => deliveryGate.PrepareStopAsync(TimeSpan.FromSeconds(15), ct), plannedStops.TryCommitRestart, Log);
    void RestartHost(DiagnosticsRestartCause? cause = null)
    {
        // Unasked: the updater, migrate or rollback (HostControl). A restart waits for a stop's fence, so asked while an
        // update's stop holds one it is not that update's cause (HostSwitch.Asked).
        switches?.Asked(cause is null ? "update" : "restart", cause?.ToString().ToLowerInvariant() ?? "app-unasked");
        restartCause = cause;
        var interrupted = plannedStops.RestartToken();
        _ = Task.Run(() => restart.RunAsync(interrupted));
    }
    using var departureWatchdog = new DepartureWatchdog(new RestartingDepartureStuckHandler(Log, () => RestartHost(DiagnosticsRestartCause.Watchdog), () => stop.IsCancellationRequested));
    // Restart from a person's device through the relay (#801, docs/protocol/v1-sessions.md, "Managing
    // a machine"), every planned departure through one quiet lease (#805). ServeReadOnly is the
    // acting answer (G5's Active). Update now (#1159) leaves through the same lease, its Update
    // conditions registered there, another profile's host among them where the host is packaged.
    var composed = ManageComposition.For(settings, identity.Key, identity.Folder, deliveryGate, ServeReadOnly, OfferedReadOnly,
        () =>
        {
            Log("restarting: asked by a person's device through the relay");
            RestartHost(DiagnosticsRestartCause.Device);
        },
        push, name, Log, watchdog: departureWatchdog, otherHosts: OperatingSystem.IsWindows() ? HostUpdateGate.OtherHosts : null);
    var (manage, lifecycle) = (composed.Manage, composed.Lifecycle);
    Volatile.Write(ref consoleLifecycle, lifecycle);
    handingOver = manage.HandingOver;
    manage.Start();
    // Updates asked for from the account's other devices, which the app beside this host installs
    // (#51, docs/protocol/v1-update.md). A read-only machine serves none, as #112 withdrew Home
    // Assistant's Install there. Update now (#1159) passes remote management's signed-command gate
    // and counts its restarts with it; busy is read from this host's own sessions.
    using var haltDiscovery = new AgentBridge.Host.Core.Updates.ReleaseDiscovery(
        Path.Combine(Path.GetDirectoryName(identity.Folder) ?? Identity.DefaultRoot, "app"), log: Log);
    using var haltHttp = new HttpClient();
    var haltSource = new GitHubHaltListSource(haltHttp, haltDiscovery);
    var updates = new UpdateService(HostVersion(), Log)
    {
        ReadHaltPolicy = haltSource.ReadSnapshotAsync,
        Stopping = stop.Token,
        ReadOnly = ServeReadOnly,
        OfferedReadOnly = OfferedReadOnly,
        Now = composed.UpdateNow(source, identity.Folder) with { HeadlessBlocker = headless.UpdateBlockerAsync },
    };
    // The content-free journal (#737), one per host, and "Diagnose this machine" (#802,
    // docs/protocol/v1-diagnostics.md): only a device pinned here as a person's reads it, with a
    // closed snapshot of this host's health, through the relay. The journal names only Host.Core's
    // and the hook contract's frames (listed by DiagnosticsJournal), which the Windows app reading a
    // snapshot lists too; this executable's own read as <external> where they are captured. G5
    // there is only reported, from the last look something else made, never a look of its own
    // (RemoteDiagnostics.AgentHaBridge).
    var diagnostics = new RemoteDiagnostics(trustedPeers.IsPinnedPerson, diagnosticsJournal, HostVersion(), IsDevBuild(),
        () => source.Held,
        () => settings.ReadOnly ? (settingsProblem is null ? DiagnosticsReadOnly.ConfigReadOnly : DiagnosticsReadOnly.ConfigProblem, null)
            : RemoteDiagnostics.AgentHaBridge(g5),
        log: Log, pathState: pathHealth.State);
    var hostRoster = new HostRosterReader(HostRosterPinWriter.PinPath(identity.Folder), HostRoster.Now);
    RelayClient? pinRelay = null;
    var samePcPin = new SamePcPinHandoff(identity.Folder, () => identity.Account?.AccountId,
        ct => Volatile.Read(ref pinRelay) is { } r ? r.GetRosterAsync(ct) : throw new InvalidOperationException("not connected"), hostRoster, HostRoster.Now, mode: () => settings.Security.Roster);
    var rosterGate = HostRosterGate.For(hostRoster, () => identity.Account?.AccountId);
    var rosterObserve = new HostRosterObserve(hostRoster, () => settings.Security.Roster, HostRoster.Now, Log);
    var fleetTrust = new AgentBridge.Host.Fleet.FleetTrust(hostRoster, identity.Folder, () => identity.Account?.AccountId);
    // Owner, Dec 15: every roster read and fleet.list/fleet.find call counted, with outcomes and latency (host.roster.stats).
    var rosterStats = new AgentBridge.Host.Fleet.RosterStats(TimeProvider.System);
    Func<object?> rosterStatsView = () => null;
    Func<DateTimeOffset, HealthObservation?> rosterBand = _ => null;
    // This host's discovery hold and when it began, for the roster (MachineHealth.DiscoveryHeld).
    HeldSince? HeldNow(DateTimeOffset now) => source.HeldSince is { } since ? new("held", since, now) : null;
    // This host's health band (ui.md §6.6.1), from the reading the load channel answers with (LoadService); none while load sharing is off.
    HealthBand? LoadBandNow(DateTimeOffset now)
    {
        if (!settings.LoadEnabled) { return null; }
        var record = AgentBridge.Host.Core.Load.MachineLoadMapper.Map(load.Current, now, TimeSpan.FromSeconds(15));
        var (band, state) = AgentBridge.Host.Core.Load.LoadBand.Of(record);
        return new(band, state, state == "unavailable" ? null : record.SampledAt, now);
    }
    // #9062 B2c: launched records whose assignment binds to the started process's activation; the agent pipe's store once open.
    AgentBridge.Host.Core.Launch.LaunchRequestStore? fleetLaunches = null;
    var fleetAssignments = new AgentBridge.Host.Fleet.FleetAssignments(identity.Folder, hostMeter.Time.For("FleetAssignments"), Log);
    var fleetActivations = new AgentBridge.Host.Fleet.FleetActivations(identity.Folder, hostMeter.Time.For("FleetActivations"), Log);
    var fleetPublication = new AgentBridge.Host.Fleet.FleetPublication(source, machine.Id, share: settings.FleetShare,
        name: fleetNames.Get, log: Log, sign: fleetTrust.Sign, sessionRole: launcher.SessionRoleOf, launchOffers: launcher.RegistryLaunchOffers, displayRole: launcher.DisplayRoleOf, replaces: launcher.ReplacesOf, doorbell: (id, _) => { try { return laneComposition?.DoorbellOff(id); } catch (Exception) { return null; } },
        // #4972 R4a: read fresh for each publish; only a person sets it (config set), so turning it off withdraws the next record.
        launchOrigin: launcher.LaunchOf, shareMetadata: () => HostSettings.CurrentAgents(identity.Folder) is { Problem: null, Policy.RosterShareMetadata: true },
        // #4972 R4b: the row activation's held assignment, under the same consent.
        assignmentOf: fleetAssignments.Read,
        // #4971 R3b-2: the name the row carries, with who set it, under the same consent.
        nameOf: fleetNames.Source,
        // Audit item 5: a lane that stopped delivering rides the signed health until it resumes (published at the next 20 s heartbeat).
        health: now => updates.RosterHealth(now) with
        {
            LaneDelivery = laneComposition?.DeliveryStopped is { } stop ? new(stop.Reason, stop.Since, now) : null,
            DevBoxKeepAwake = DevBoxCommands.RosterHealth(keepAwake?.State, now),
            // The owner's fleet view: this host's channel and architecture ride the roster beside its version (rosterHostBuildV1).
            HostChannel = new(AgentBridge.Host.Fleet.FleetHostBuild.LocalDev ? "dev" : "release", now),
            HostArch = AgentBridge.Host.Fleet.FleetHostBuild.LocalArch is { } arch ? new(arch, now) : null,
            // The Fleet page (owner, Dec 15): why this host is view only, and since when its discovery is held, as fixed words.
            ViewOnly = ViewOnlyCode() is { } code ? new(code, now) : null,
            DiscoveryHeld = HeldNow(now),
            // The roster's own performance on this host as a band word (owner, Dec 15); not computed while it is dark.
            RosterStats = MachineHealth.PublishRosterStats ? rosterBand(now) : null,
            Load = LoadBandNow(now),
        },
        // Cut 22: the lane's own fresh screen reads ride the row; each read that changes them wakes the publication.
        screen: (id, process) => laneComposition?.Screens.Proof(id, process),
        // #6398: the activation and durable-error stores; used only with a relay advertising rosterDurableErrorV1, and they
        // write nothing until then.
        activations: fleetActivations,
        errors: new AgentBridge.Host.Fleet.DurableSessionErrors(identity.Folder, hostMeter.Time.For("DurableSessionErrors"), Log),
        // Roster cut 7b (#6122): a Copilot execution's CLI version, used only with rosterExecutionIdentityV1 (off today).
        cliVersion: new AgentBridge.Host.Fleet.FleetCliVersions(options.CopilotHome, hostMeter.Time.For("FleetCliVersions")).Of,
        // FABLE-TURNS-REVIEW step 2: mail a headless keeper holds behind its open turn, from its fresh turn report.
        turnHold: id => headless.Channels.TurnOf(id, DateTimeOffset.UtcNow) is { Turn: var t } ? (t.Since, t.Held, t.Urgent) : null,
        // Roster cut 16a (#5743): each session's stop intent from the verified stop journal, used only with rosterStopIntentV1 (off today).
        stopIntents: AgentBridge.Host.Reaping.SessionReaperStopIntents.Cached(agentAudit, TimeProvider.System),
        // #9062 B2c: bound when the activation is minted, so only with rosterDurableErrorV1 (off today); read by nothing yet.
        activated: (id, process, activation) =>
            fleetLaunches is not { } launches || AgentBridge.Host.Fleet.FleetLaunchBinding.Settle(fleetAssignments, launches.All(), launches.OwnProcess, id, process, activation),
        // N10b (#9758): a headless session's context use, from its keeper's fresh usage report.
        contextUse: id => headless.Channels.ContextOf(id, DateTimeOffset.UtcNow));
    if (laneComposition is not null) { laneComposition.Screens.Observed += fleetPublication.MetadataCommitted; }
    fleetPublication.Published = rosterStats.Published;
    fleetNames.Committed += fleetPublication.MetadataCommitted;
    // lastActivityAt and a person's title move with no upsert; the roster is woken for them, not left to its 20 s heartbeat (#5728).
    source.RosterOnlyChanged += fleetPublication.MetadataCommitted;
    launcher.RegistryMetadataCommitted += fleetPublication.MetadataCommitted;
    var loadService = new LoadService(source, () => load.Current, () => settings.LoadEnabled, Log);
    var machineLoads = new MachineLoadReads(machine.Id, () => settings.LoadEnabled ? loadService.Record() : null) { Trust = trustedPeers };
    var recentFleetActivity = new AgentBridge.Host.Fleet.RecentFleetActivity(() => identity.Account?.AccountId, samePcPin.AccountGate);
    // Owner P0 (Dec 14): the person's remote clear of a Copilot input box. Its own composer (the mailbox's opens with the lane), under the
    // inbox fence, the delivery gate and a reply's final fences: not read-only, no launch holding the window, the same live incarnation.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    Func<ClearInputRequest, Task<ClearInputResult>> InputClearer()
    {
        var guard = new TargetGuard();
        var composer = new CopilotDoorbellComposer(s => ServeReadOnly() is null && source.GetForDelivery(s) is { Agent: AgentKind.Copilot, ProcessId: not null } live ? live : null,
            source.ProcessOf, new GateTrackedInjector(Fenced(new WorkerInjector(log: Log)), deliveryGate),
            effect: (s, p, _) => launcher.HeldForReply(s) is null && guard.Refuse(p.Id) is null
                && processes.GetAgentProcesses(AgentKind.Copilot).Any(a => a.Id == p.Id && a.StartedAt == p.StartedAt));
        return new SessionInputClear(composer, deliveryGate, Log).ClearAsync;
    }
    var service = new SessionService(source, machine, Log, answers, replies, push, attachments, stops, usageMonitor is null ? null : new UsageService(usageMonitor, Log, peerUsage), launcher, transfers)
    {
        FleetLaunchSwitch = () => HostSettings.CurrentAgents(identity.Folder) is { Problem: null } fleet && fleet.Policy.FleetLaunchEnabled,
        RestrictionsOff = () => HostSettings.RestrictionsOff(identity.Folder),
        LoadEnabled = () => settings.LoadEnabled,
        Load = loadService,
        ShowSessionWindow = OperatingSystem.IsWindows() ? new SessionWindowControl(Log).ShowAsync : null,
        ClearInput = OperatingSystem.IsWindows() ? InputClearer() : null,
        // Allow all only as this host launched the session with it; a session started by hand asks.
        ToHeadless = OperatingSystem.IsWindows() && stops is StopService exits
            ? id => launcher.ToHeadlessAsync(id, restore.RecordedLaunch(id)?.Permissions == LaunchProtocol.AllowAll,
                (key, adopt) => exits.ExitToHeadlessAsync(id, key, adopt, StopService.HeadlessExitWait), CancellationToken.None,
                laneComposition is null ? null : laneComposition.HoldForHeadless)
            : null,
        PendingQueue = laneComposition is null ? null : laneComposition.ReadQueue,
        QueueAction = laneComposition is null ? null : laneComposition.ActOnQueue,
        // A session not yet kept (its keeper predates its transcript) falls back to the session's own history.
        HeadlessHistory = (id, before, limit) => Owned(id)
            && AgentBridge.Inbox.Keeper.KeeperTranscript.Read(Path.Combine(identity.Folder, "inbox", AgentBridge.Inbox.Keeper.KeeperTranscript.Folder), id, before, limit) is { Missing: not true } kept ? kept : null,
        OwnerReplies = ownerReplies,
        OwnerAuthority = (channel, intent) => OwnerReplyAuthority.Capture(channel, intent, trustedPeers),
        Drivers = drivers,
        ClientOf = channel => PersonDevices.Client(personRoster, channel),
        FleetNames = fleetNames,
        SessionTitles = sessionTitles,
        Paused = new PausedSessions(identity.Folder, source, Log),
        // Said in hello so a phone shows the machine read-only and why.
        ReadOnly = OfferedReadOnly,
        ReadOnlyNow = ServeReadOnly,
        G5 = g5,
        TrustAnswers = trustAnswers,
        EscapedApprovals = escapedApprovals,
        ClaudeApprovals = claudeApprovals,
        ReplyClear = replyClear,
        Updates = updates,
        Restore = () => restore.Notice,
        SignIn = signIn,
        SignInEntrypointApproved = signIn is not null,
        SignInDevices = self => PersonDevices.View(personRoster, rosterAccount(), self),
        Manage = manage,
        Diagnostics = diagnostics,
        Thumbnails = OperatingSystem.IsWindows() && attachments is { } staged ? new AttachmentThumbnails(staged.StagingRoot, new WicThumbnailCodec(), Log) : null,
        LiteReceiver = new AgentBridge.Host.Lite.LiteReceiver(liteMode, liteDeliver, log: Log)
        { ClaimReply = (reply, marker, replay) => replyMarkers.Claim(marker, reply, source.ProcessOf, replay),
            AuthenticatedActivity = recentFleetActivity.Observe },
        LiteKill = liteKill,
        FleetFlags = fleetFlags,
        LiteAttach = new AgentBridge.Host.Lite.LiteAttachments.Receiver(liteMode, () => attachments),
    };
    loadService.Pausable = service.Pausable;
    // S59 (owner, Jan 1, 2027): agents.chiefWake, the host's own wake of the seated Chief, from host start.
    var chiefWake = new ChiefWake(TimeProvider.System, Log)
    {
        Minutes = () => HostSettings.Load(identity.Folder).Settings.Agents.ChiefWake,
        Problem = () => HostSettings.Load(identity.Folder).Settings.Agents.ChiefWakeProblem,
        Holder = () => ChiefWake.Seated(identity.Folder, HostSettings.Load(identity.Folder) is ({ } wakeSettings, null) ? wakeSettings.Agents.ChiefRole : null, service.SeatLive),
        Send = HostMailAsync,
        Pending = HostMailPending,
    };
    // #10771: the Chief wakes still queued in a session's inbox are held behind its turn, but never make it stuck.
    stuckTurns.HostWakesHeld = session =>
    {
        // Uncounted (no store, or a read failed) is null: no cancel then.
        try { return hostInbox.OrCreate() is { } store ? ChiefWake.WakesHeld(store, session) : null; }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    };
    _ = chiefWake.RunAsync(stop.Token);
    Log(settings.LoadStatus);
    // Who is on the other end of the pipe: the app beside this host, or something inside an
    // agent session, which may not manage it (§6.3 invariant 13).
    var inspector = new SystemProcessInspector();
    // Why a slot's app is not trusted (#8485), logged once per distinct reason rather than on every connection.
    var slotNotes = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
    var callers = new CallerGuard(() => KnownAgents.Of(source, launcher, inspector), OperatingSystem.IsWindows() ? Path.Combine(AppContext.BaseDirectory, CallerGuard.AppExecutable) : null,
        hostImage: OperatingSystem.IsWindows() ? Environment.ProcessPath : null,
        namedApps: OperatingSystem.IsWindows() ? () => SlotLayout.NamedEntries(AppContext.BaseDirectory, CallerGuard.AppExecutable,
            note => { if (slotNotes.Count < 64 && slotNotes.TryAdd(note, 0)) { Log(note); } }) : null,
        sessionOf: OperatingSystem.IsWindows() ? CallerGuard.SessionOf : null, scheduler: CallerGuard.SchedulerProcess,
        observerImage: OperatingSystem.IsWindows() && SwitchBaseline.InstallRoot(AppContext.BaseDirectory) is { } installation ? Path.Combine(installation, "agent-bridge-hostw.exe") : null);
    // On a machine migrated from agent-ha-bridge, the hooks hand their events to this host
    // (docs/host-hooks.md). Its notices are there for the Home Assistant connector to subscribe to.
    // Migrated agents run a copy of the hook beside this host; an app update brings a new one.
    if (intakeState is { Standalone: true } && OperatingSystem.IsWindows())
    {
        try { StandaloneHooks.Refresh(serveFolder!, Path.Combine(AppContext.BaseDirectory, "agent-bridge-host-hook.exe")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log($"the fresh installation's hook could not be refreshed: {e.Message}"); }
    }
    else if (intakeState is not null && OperatingSystem.IsWindows()
        && AgentBridge.Host.Migration.Migrator.RefreshHook(serveFolder!, Path.Combine(AppContext.BaseDirectory, "agent-bridge-host-hook.exe")) is { } refreshed)
    {
        Log(refreshed);
    }
    await using var intake = StartIntake(haProbe, () => restore.JudgingEndings, diagnosticsJournal, stop.Token, watchOwners is null ? null : watchOwners.EndedPruned);
    runningIntake = intake;

    // The desktop app's way in (docs/protocol/local-pipe.md): the same sessions ops, and the
    // host's management, which only the pipe reaches. It runs whether or not this profile has
    // signed in to the relay.
    var wake = new SemaphoreSlim(0);
    CancellationTokenSource? connection = null;
    // The relay that issued the account in use: a sign-in during this run (the app's, or the
    // CLI's in another process) decides it, over --relay and AGENT_BRIDGE_RELAY, so a token
    // is never sent to a relay other than the one that gave it.
    // At start too (#7608, one VM's 4001 after the 14021 update): the account read at start goes with the relay it was saved with,
    // read together once, so --relay or AGENT_BRIDGE_RELAY never takes its token elsewhere (HostRelayChoice).
    Uri? signedInRelay = HostRelayChoice.AccountRelay(identity.Account is not null, () => SavedRelay(identity));
    Uri? ServeRelay() => signedInRelay ?? RelayUri(identity);
    if (!IsDevBuild() && ConfiguredRelayText(identity) is { Length: > 0 } other
        && (!Uri.TryCreate(other, UriKind.Absolute, out var otherUri) || HostRelayChoice.ForBuild(otherUri, release: true) != otherUri))
    { Log("relay: this release host uses relay.slipgates.com only; the relay set by relay.txt, --relay or AGENT_BRIDGE_RELAY is not used"); }
    if (IsDevBuild() && signedInRelay is { } issuedBy && (Option("--relay") ?? Environment.GetEnvironmentVariable("AGENT_BRIDGE_RELAY")) is { Length: > 0 } configured
        && Uri.TryCreate(configured, UriKind.Absolute, out var configuredRelay) && configuredRelay != issuedBy)
    { Log($"this profile's account is from {issuedBy.Host}; {configuredRelay.Host} (--relay or AGENT_BRIDGE_RELAY) is not used with it"); }
    // The account with the relay that issued it, replaced whole after each sign-in, so the app
    // reading it (host.relay.account) never gets a new token with the old relay's address.
    RelayAccount? credential = null;
    void PublishCredential() => Volatile.Write(ref credential,
        identity.Account is { } a && ServeRelay() is { } r ? new RelayAccount(r.ToString(), a.Token, a.AccountId, a.Login) : null);
    PublishCredential();
    // agent-ha-bridge's state for the app's status, looked for at most every few seconds.
    var agentHaCached = haProbe is null ? () => null : HostControl.Cached(() => OperatingSystem.IsWindows() ? haProbe.Active() : null, () => Environment.TickCount64);
    var agentHomes = new IntakeState.AgentHomes(options.CopilotHome, options.ClaudeHome, options.CodexHome)
    {
        ClaudeConfigDirExplicit = options.ClaudeConfigDirExplicit,
    };
    var codexEnvironment = new Dictionary<string, string> { ["CODEX_HOME"] = agentHomes.Codex };
    var standaloneHooks = OperatingSystem.IsWindows() ? new StandaloneHooks(identity.Folder,
        agentHomes, Path.Combine(AppContext.BaseDirectory, "agent-bridge-host-hook.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agent-ha-bridge"),
        ServeReadOnly, agentLocator, new BatchFileRunner(new CommandRunner(codexEnvironment), codexEnvironment)) : null;
    var agentSetup = standaloneHooks is null ? null : new AgentSetupService(standaloneHooks, ServeReadOnly, stop.Token);
    if (agentSetup is not null)
    {
        standaloneHooks!.McpLog = Log;
        try { standaloneHooks.RefreshMcpPointer(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Log($"The MCP shim's host pointer could not be refreshed: {e.Message}"); }
        // With agent messaging on and Copilot set up, the host registers slipgates itself so nobody has to press
        // anything (Chief, Dec 15); it never writes over a foreign entry or re-adds one the person removed. After it,
        // the owned refresh below keeps an existing registration current.
        try { if (agentSetup.AutoRegisterMcp() is { } line) { Log(line); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Log($"[{StandaloneHooks.AutoMcpCode}] not registered: {e.Message}"); }
        try { agentSetup.MessagingMcp(AgentBridge.Host.Lite.LiteKill.IsOn(identity.Folder), ownedOnly: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Log($"Owned Copilot MCP registration could not be refreshed: {e.Message}"); }
        // Every agent's own entry, each on its own (#8397): the refresh above is Copilot's alone and stops at its first refusal.
        try { foreach (var line in agentSetup.ReconcileMcp()) { Log(line); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Log($"[{StandaloneHooks.ReconcileMcpCode}] agents' MCP entries were not checked: {e.Message}"); }
    }
    // Slot pruning keeps every slot an agent's MCP entry still runs; Codex's is refreshed only at setup.
    if (AgentBridge.Host.Core.Updates.SlotPins.RootFor(AppContext.BaseDirectory) is { } slotRoot)
    {
        AgentBridge.Host.Core.Updates.SlotPins.Pin(slotRoot, identity.Folder, [Path.Combine(agentHomes.Copilot, "mcp-config.json"),
            UsageOptions.ClaudeAccountFor(agentHomes.Claude, agentHomes.ClaudeConfigDirExplicit), Path.Combine(agentHomes.Codex, "config.toml")], Log);
    }
    if (agentSetup is not null) { manage.Hooks = new AgentSetupHookRepair(agentSetup, agentHomes, identity.Folder); }
    // #10503 S2: Make Chief seats a session's launch-recorded incarnation, audited first in the agent audit log; S59: or, for the person's
    // press only, a live session whose launch record was lost, recorded as it is seated.
    manage.SeatProcess = service.PersonSeatableProcess;
    manage.SeatRecord = service.RecordSeat;
    manage.SeatUnrecorded = service.Unrecorded;
    manage.SeatAudit = row => agentAudit.Append(row);
    var agentProbes = new VersionCommandRunner(() => AgentEnvironment.For(agentHomes.Copilot,
        agentHomes.Claude, agentHomes.Codex, agentHomes.ClaudeConfigDirExplicit, agentLocator.ChildPath()));
    void CheckAgentMutation(string agent)
    {
        if (ServeReadOnly() is { } why) { throw new InvalidOperationException($"CLI setup is unavailable while this host is read-only: {why}"); }
        if (standaloneHooks is null) { throw new InvalidOperationException("CLI setup is not available on this platform."); }
        standaloneHooks.CheckInstall(agent);
    }
    await using var agentInstall = standaloneHooks is null ? null : new AgentInstallService(identity.Folder,
        agentLocator, agentLocator.Refresh, new VersionCommandRunner(),
        () =>
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
            return File.Exists(path) ? path : null;
        },
        CheckAgentMutation, stop.Token);
    var agentSignIn = OperatingSystem.IsWindows() && standaloneHooks is not null
        ? new AgentCliSignInService(identity.Folder, agentHomes, agentLocator, agentLocator.Refresh,
            new WindowsAgentStarter(), agentProbes, CheckAgentMutation, stop.Token) : null;
    await using var agentReadiness = new AgentReadinessService(identity.Folder, agentHomes,
        settings.Launch, agentLocator, agentProbes, ServeReadOnly, intake);
    hooksNotSetUp = id => agentReadiness.Snapshot?.Agents.FirstOrDefault(x => x.Id == id)?.HookSetup == HookSetupState.NotSetUp;
    // launch.workspaces is read live by the launcher, so only the rest of the section needs a restart to apply.
    var launchConfiguration = JsonSerializer.Serialize(settings.Launch with { Workspaces = [] }, ProtocolJson.Options);
    string? VerificationUnavailable()
    {
        if (ServeReadOnly() is { } why) { return why; }
        if (agentSetup?.RestartRequired == true) { return "Hook setup changed. Explicitly restart the host before verification."; }
        var (configured, problem) = HostSettings.Load(identity.Folder);
        if (problem is not null || configured.LaunchProblems.Count > 0) { return "Repair the profile's launch configuration and restart the host before verification."; }
        if (configured.ReadOnly || JsonSerializer.Serialize(configured.Launch with { Workspaces = [] }, ProtocolJson.Options) != launchConfiguration)
        {
            return "Launch settings changed. Explicitly restart the host before verification.";
        }
        return null;
    }
    await using var agentVerification = OperatingSystem.IsWindows()
        ? new AgentVerificationService(source, launcher, intake, VerificationUnavailable, Log, stop.Token) : null;
    // Approve-gesture enrollment (#3450, brief 184): one attempt holder per signed-in account, app-only on the pipe.
    var enrollmentGate = new object();
    HostEnrollment? enrollment = null;
    // The serving connection's roster read, for Finish: never a second connection as this device.
    var liveRoster = new LiveRosterSource();
    HostEnrollment? Enrollment()
    {
        lock (enrollmentGate)
        {
            var id = identity.Account?.AccountId;
            if (enrollment?.Account != id)
            {
                enrollment?.Dispose();
                enrollment = id is null ? null : new HostEnrollment(hostRoster, id, null, name: machine.Name);
            }
            return enrollment;
        }
    }
    var senderOutbox = OperatingSystem.IsWindows() ? new AgentBridge.Host.Lite.LiteSenderOutbox(identity.Folder) { Log = Log } : null;
    // #9847: an idle message archived unsent tells its sender session, by message id.
    if (senderOutbox is not null) { senderOutbox.Archived = item => liteDeliver.SystemNotices?.Notify(item.Sender, "custody-archived:" + item.Request.ToString("N"), $"Message {item.Request:D} to {item.Session} on {item.Peer} was archived unsent after {AgentBridge.Host.Lite.LiteSenderOutbox.IdleFor.TotalDays:0} days; send it again if it still matters."); }
    // host.status's lastSwitch (#8398): the measured switch this host's start completed, as the last notice left it.
    SwitchStatus? lastSwitch = null;
    static SwitchStatus? SwitchStatusOf(AgentBridge.Local.Updates.SwitchView? view) => view is { Entry: var last, Summary: var sum }
        ? new SwitchStatus(sum.Line, last.Cause, last.From, last.To, last.Layout, AgentBridge.Local.Updates.SwitchRecord.Back(last) is { } back ? last.Marks[back].At : null,
            (long?)sum.Away?.TotalMilliseconds, (long?)sum.Relay?.TotalMilliseconds, last.Keepers, last.KeepersBefore, view.Done, sum.Slow) : null;
    var control = new HostControl(new HostControlOptions
    {
        RosterStats = () => rosterStatsView(),
        Crashes = HostCrashes.Throttled(() => HostCrashes.From(diagnosticsJournal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries, DateTimeOffset.UtcNow), TimeProvider.System),
        Profile = profile,
        Folder = identity.Folder,
        Version = HostVersion(),
        Dev = IsDevBuild(),
        Elevated = PeerPolicy.SelfElevated(),
        Machine = machine,
        Running = HostControl.Settings(settings, HostConfigFile.ReadName(identity.Folder), identity.Folder),
        LocalOnly = localOnly,
        Log = HostLog.FilePath,
        ApplyRemoteFolderTrust = on =>
        {
            launcher.RemoteFolderTrust = on;
            Log($"folder-trust questions from devices: {(on ? "on" : "off")} (set by the app; applies now)");
        },
        ApplyRemoteFolderTrustDevices = ids => launcher.TrustDevices = ids,
        ApplyDevBoxKeepAwake = keepAwake is null ? null : on => keepAwake.Enabled = on,
        DevBox = () => DevBoxCommands.Status(keepAwake?.State),
        Updates = updates,
        Account = () => identity.Account is { } a ? new HostAccount(a.Login, a.AccountId, RelayToken.ExpiresAt(a.Token)) : null,
        Credential = () => Volatile.Read(ref credential),
        Relay = ServeRelay,
        RelayFor = named => HostRelayChoice.ForBuild(named, !IsDevBuild())!,
        AgentHaBridge = agentHaCached,
        HomeAssistant = () => haAuth.Problem,
        FleetPublication = () => fleetPublication.Status,
        ReadOnly = () => ReadOnlyReason() ?? agentHaCached(),
        ReadOnlyNow = ServeReadOnly,
        Disk = new ProfileDisk(serveFolder!, log: Log).StatusLine,
        PathWarning = () => PathHealth.Capture().Warning,
        SenderCustody = () => senderOutbox?.StatusLine(),
        InboxStore = () => hostInbox.Attention,
        UpdateTurnWait = HostTurnWait.Reader(headless),
        Agents = agentReadiness,
        AgentSetup = agentSetup,
        AgentInstall = agentInstall,
        Lifecycle = lifecycle,
        LocalAppDevice = manage.NoteLocalApp,
        // Only while this host runs sign-in from devices: a switch changed since applies at the next start.
        SignInDevices = signIn is null ? null : self => PersonDevices.View(personRoster, rosterAccount(), self),
        AgentVerification = agentVerification,
        AgentSignIn = agentSignIn,
        EnrollDescribe = () => Enrollment()?.Describe(identity.Folder, identity.Key.Public) ?? (null, "signed-out"),
        EnrollStatus = () => Enrollment()?.Status() ?? "not-enrolled",
        EnrollShown = () => Enrollment()?.Shown ?? default,
        EnrollCode = typed => Enrollment()?.EnterCode2(typed) ?? "signed-out",
        EnrollFinish = () => HostEnrollment.FinishAsync(Enrollment(), liveRoster.Reader, HostRosterPinWriter.PinPath(identity.Folder), HostRoster.Now,
            () => identity.Account?.AccountId),
        SignIn = async (relay, show, ct) =>
        {
            using var http = new HttpClient();
            return await SignIn.DeviceFlowAsync(http, relay, show, ct);
        },
        SignedIn = (result, relay) => samePcPin.AccountChanged(() =>
        {
            // Before anything says the new account: other machines' readings kept for the one before
            // are never served under it, even while the relay reconnects.
            peerUsage?.Bind(result.AccountId);
            // An enrollment attempt for the account before ends first; a Finish already writing completes before it.
            lock (enrollmentGate) { enrollment?.Dispose(); enrollment = null; }
            liveRoster.Clear();
            identity.Save(result);
            File.WriteAllText(Path.Combine(identity.Folder, "relay.txt"), relay.ToString());
            signedInRelay = relay;
            PublishCredential();
            // Whatever connection there is belongs to the account before; start over.
            connection?.Cancel();
            wake.Release();
        }),
        Stop = () => { switches?.Closed(); stop.Cancel(); },
        AbandonUsageProbes = () => usageMonitor?.AbandonProbesForUpdate(),
        PrepareStop = switches is null ? PrepareStop : () => MeasuredStop("app"),
        PrepareUpdateStop = (turnWait, overTurns, cancellation) => PrepareUpdateStop(turnWait, overTurns, "app", cancellation),
        LastSwitch = () => Volatile.Read(ref lastSwitch),
        PrepareReplacement = () => runningIntake?.PrepareForReplacement(),
        Restart = () => RestartHost(),
        RestartAsked = () => RestartHost(DiagnosticsRestartCause.App),
        // This profile's next host is the switch's successor, the one host that reports its health (SwitchHealthReport).
        SwitchBaseline = (transaction, generation) => SwitchBaseline.ForSwitch(identity.Folder, SwitchBaseline.InstallRoot(AppContext.BaseDirectory),
            transaction, generation, Wire.DeviceId(identity.Key.Public), source),
        HoldProbes = () => usageMonitor?.HoldProbes(TimeSpan.FromMinutes(15)) == true
            ? "Codex's app-server, started to read its allowance, is still answering or finishing" : null,
    }, Log);
    if (switches is not null)
    {
        // Built on the measurement's notice queue, behind it, so host.status reads one value and computes nothing under its gate.
        switches.Changed = () => { Volatile.Write(ref lastSwitch, SwitchStatusOf(switches.View)); control.Refresh(); };
    }
    diagnostics.Bind(() => control.RelayNow, () => agentReadiness.Snapshot, control.StartedAt, RestartMarker.Consume(identity.Folder, TimeProvider.System.GetUtcNow()));
    agentReadiness.Start();
    // A pass, or keep-awake turned on or off, changes what the app's Settings shows.
    if (keepAwake is not null) { keepAwake.Changed += control.Refresh; }
    haAuth.Changed += control.Refresh;
    fleetPublication.Changed += control.Refresh;
    // The roster changing changes who the app's Settings lists (#972).
    personRoster.Changed += control.Refresh;
    // An inbox store fault raised or cleared (#7788) changes the Settings host line.
    hostInbox.Changed += control.Refresh;
    HostTurnWait.Push(headless, control);
    LocalServer? local = null;
    // #8403 (epic #8397): this start's proof, for host.proof and the file beside the record. Dark: only where update-owner.json
    // names the supervisor. It runs beside the start and nothing waits for it; the host never reads it back.
    if (ProofReport.SupervisorRoot(AppContext.BaseDirectory) is { } proofRoot)
    {
        control.Proof = ProofReport.Start(new()
        {
            Version = HostVersion(), Payload = AppContext.BaseDirectory, Profile = profile, Root = proofRoot, Serving = () => startGate.IsServing,
            PipeAnswers = ct => local is null ? Task.FromResult(false) : SwitchHealthReport.PipeAnswersAsync(identity.Folder, TimeSpan.FromSeconds(5), ct),
            Pass = source.CaptureStopSafety, Fresh = source.SearchAfreshAsync, Headless = hostInbox.Owns, KeeperSessions = () => [.. headless.Channels.Connected().Select(headless.Named).OfType<string>()],
            Relay = () => control.RelayNow.State, StoreFault = () => hostInbox.Attention,
        }, Log, stop.Token);
    }
    var liteLink = new AgentBridge.Host.Lite.RelayLiteLink(service.LiteReceiver, identity.Key.Public, () => identity.Account?.AccountId ?? "");
    // Both readers count into one accumulator, so RosterStats sees every roster read once.
    var rosterReads = new AgentBridge.Host.Fleet.RosterReadMetrics(HostLog.Write);
    var fleetRoster = new AgentBridge.Host.Fleet.RelayFleetRoster(fleetTrust.Membership, accountGate: samePcPin.AccountGate, currentAccount: () => identity.Account?.AccountId) { ReadMetrics = rosterReads };
    var liteRegistry = new AgentBridge.Host.Fleet.RelayFleetRoster(accountGate: samePcPin.AccountGate, currentAccount: () => identity.Account?.AccountId,
        verifiedHealth: fleetTrust.VerifiedRoster, checkpointPath: Path.Combine(identity.Folder, "fleet-reader-checkpoint.json")) { ReadMetrics = rosterReads };
    mailboxNames = liteRegistry;
    rosterStatsView = () => rosterStats.Read(rosterReads, liteRegistry.PublishedMachines);
    rosterBand = now => new(AgentBridge.Host.Fleet.RosterStats.Band(rosterStats.Read(rosterReads, liteRegistry.PublishedMachines)), now);
    diagnostics.BindRoster(() => AgentBridge.Host.Fleet.RosterStats.Diagnostics(rosterStats.Read(rosterReads, liteRegistry.PublishedMachines)));
    // One fixed-key line every 10 minutes for the fleet telemetry collector (RosterStats.Line).
    _ = Task.Run(async () =>
    {
        using var every = new PeriodicTimer(AgentBridge.Host.Fleet.RosterStats.LineEvery);
        try { while (await every.WaitForNextTickAsync(stop.Token)) { Log(AgentBridge.Host.Fleet.RosterStats.Line(rosterStats.Read(rosterReads, liteRegistry.PublishedMachines))); liteDeliver.CheckStalls(); } }
        catch (OperationCanceledException) { }
    });
    hostRoster.Changed += fleetRoster.Refresh;
    // Its shard rows verify against the device roster at assembly, so a revocation must republish them (roster cut 6).
    hostRoster.Changed += liteRegistry.Refresh;
    var liteFleetRoster = new AgentBridge.Host.Fleet.LiteFleetRoster(liteRegistry.CaptureMessagingConnection, liteMode, () => identity.Account?.AccountId, samePcPin.AccountGate,
        recentFleetActivity, displayRoster: liteRegistry);
    // Owner S54: a lead launch takes its role seat once its session registers; the claim never fails or delays the launch.
    var seatHook = new AgentBridge.Host.Fleet.RoleSeatLaunchHook(launcher, async (role, kind, session, activation, retry, ct) =>
    { var c = await roleSeats.ClaimAsync(role, kind, session, activation, retry, ct); return (c.Error, c.Epoch); }, Log,
        end: roleSeats.EndAsync, processOf: id => AgentBridge.Host.Lite.LiteComposition.LiveProcess(source, id), processEnded: AgentBridge.Host.Lite.LiteComposition.ProcessGone,
        records: new AgentBridge.Host.Fleet.RoleSeatRecords(identity.Folder, Log), device: Wire.DeviceId(identity.Key.Public),
        scope: () => identity.Account?.AccountId is { } account && ServeRelay() is { } relay ? $"{account} {relay}" : null,
        recover: async (role, kind, session, activation, _, ct) => { var c = await roleSeats.RecoverAsync(role, kind, session, activation, ct); return (c.Error, c.Epoch); });
    // #8601: the seats this host's launches held before a restart get their renewal and exit watch back.
    _ = seatHook.RestoreAsync(stop.Token);
    var namedLaunch = new AgentBridge.Host.Fleet.FleetLaunchNames(launcher, source, fleetNames, fleetRoster, identity.Folder, Log);
    launcher.NamedLaunch = seatHook.Wrap(namedLaunch.RunAsync);
    launcher.FleetNamesOn = namedLaunch.Enabled;
    AgentPipeLaunch? grantPipe = null;
    FleetStopCommands? fleetStop = null;
    FleetResumeCommands? fleetResume = null;
    AgentBridge.Host.Lite.FleetRemoteLaunchSender? remoteLaunch = null;
    ReviewClaimHostActions? reviewActions = null;
    if (agentCredentials is { } grantCredentials)
    {
        // Gated like AgentLiteSender: ILiteMode.On (the agentMessaging.remote setting and any lite kill) before and after signing, and the source host audits its own refusals.
        // S3 row 2: answers a target's slot revalidation for a launch this host forwarded, with the same host key and kill gate.
        var hostSigner = AgentBridge.Host.Lite.AgentLiteSender.HostSigner(identity.Folder, liteMode);
        var slotResponder = new AgentBridge.Host.Lite.LaunchSlotResponder(grantCredentials, liteMode, hostSigner) { Log = Log };
        service.LaunchSlotResponder = slotResponder;
        remoteLaunch = new AgentBridge.Host.Lite.FleetRemoteLaunchSender(liteLink, grantCredentials, liteMode, hostSigner, audit: agentAudit)
            { AvailabilityRoster = liteFleetRoster, SlotResponder = slotResponder, Log = Log, RosterRefused = rosterStats.RosterRefused };
        var (grantRequests, grantRequestsProblem) = AgentBridge.Host.Core.Launch.LaunchRequestStore.Open(identity.Folder, hostMeter.Time.For("LaunchRequestStore"), Log);
        fleetLaunches = grantRequests;
        grantPipe = new AgentPipeLaunch(identity.Folder, grantCredentials, service, agentAudit, grantRequests, grantRequestsProblem,
            fleetGrants: new FleetGrantLaunch(identity.Folder, identity.Key, () => identity.Account?.AccountId,
                Wire.DeviceId(identity.Key.Public), grantCredentials, launcher) { Log = Log, Seats = roleSeats }) { Log = Log };
        // #5551 S3 row 3 (owner, Dec 12): a remote launch starts only after its source host signs, at the start slot, that the
        // original caller is still live and permitted (fleet.launch.revalidate); otherwise it is refused and nothing starts.
        grantPipe.RemoteSlotProof = new AgentBridge.Host.Lite.LaunchSlotChallenger(liteLink, liteMode, hostSigner) { Log = Log }.ProveAsync;
        var placementFolder = Path.Combine(identity.Folder, "fleet-placement");
        try { Directory.CreateDirectory(placementFolder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log($"fleet placement ledger unavailable: {e.GetType().Name}"); }
        var (placementRequests, placementProblem) = AgentBridge.Host.Core.Launch.LaunchRequestStore.Open(placementFolder, hostMeter.Time.For("LaunchRequestStore"), Log);
        try { FleetAutoLaunch.Restore(placementRequests); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { placementRequests = null; }
        if (placementProblem is not null || placementRequests is null) { Log("fleet placement ledger could not be opened; auto placement is refused"); }
        if (grantPipe.Requests is { } reviewLaunches)
        {
            // #6894: a dead reader's review claim is released; a claim this host placed on another host is never judged here. P2b: one
            // released claim is relaunched once as the reader-<family> class, as this host's review-sweeper caller; the ledger is the fence.
            // P2c: a second death is one seat-fenced send to the escalateRole holder; the sender is set once it is built below.
            var reviewHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            reviewActions = new ReviewClaimHostActions(reviewHttp, () => grantCredentials.HostCaller(ReviewClaimHostActions.Principal), grantPipe.LaunchAsync,
                identity.Folder) { Seats = roleSeats, Roster = liteFleetRoster, Log = Log };
            _ = new ReviewClaimSweeper(reviewLaunches.All, key => placementRequests?.All().Any(r => r.Claim == key) != false,
                () => source.Snapshot().Select(s => s.Id).ToList(), () => HostSettings.Load(identity.Folder) is ({ } current, null)
                    ? (TimeSpan.FromMinutes(current.Agents.ReviewClaimMinutes), current.Agents.ReviewVerdictFolder) : (TimeSpan.MaxValue, null),
                hostMeter.Time.For("ReviewClaimSweeper"), Log,
                new ReviewRelaunchLedger(Path.Combine(identity.Folder, ReviewRelaunchLedger.FileName), hostMeter.Time.For("ReviewRelaunchLedger")),
                reviewActions).RunAsync(stop.Token);
        }
        service.FleetAutoLaunch = new FleetAutoLaunch(liteLink, grantCredentials, liteMode, agentAudit, placementRequests, async (query, ct) =>
        {
            var (current, problem) = HostSettings.Load(identity.Folder);
            var offered = await launcher.NewLaunchOptionsAsync(ct);
            var (agent, workspace) = FleetAutoLaunch.Admits(query, offered, launcher.Available, current.Agents);
            var eligible = problem is null && !current.LaunchProblemsBlocking.Any() && !current.ReadOnly
                && current.Launch.Enabled && current.Agents.Enabled && current.Agents.LaunchEnabled
                && grantCredentials.FleetGrant.Disk.Refusal() is null && agent;
            var device = Wire.DeviceId(identity.Key.Public);
            var report = load.Current;
            return new(device, settings.LoadEnabled && report is not null
                ? AgentBridge.Host.Core.Load.FleetLoadRecord.From(report, "", source.Snapshot().Count) : null,
                new(device, DateTimeOffset.UtcNow, problem is null, true, source.Held is not null, eligible, workspace));
        }, (caller, input) => remoteLaunch.IsRemote(input.Target) ? remoteLaunch.SendAsync(caller, input, CancellationToken.None)
            : grantPipe.LaunchGrantedAsync(caller, JsonSerializer.SerializeToElement(input, ProtocolJson.Options)), log: Log, stopping: stop.Token)
            { BuildRoster = liteFleetRoster };
        // Serve fleet.launch from another host of this account: ONE receiver per host (shared replay cache and warm-up), gated by the same lite kill.
        grantPipe.Log = Log;
        FleetRemoteLaunch.Wire(service, grantPipe, new AgentBridge.Host.Fleet.Grants.GrantStore(identity.Folder, identity.Key, new(identity.Folder), new([], [], [], [], [], [], [], [])), liteMode);
        service.FleetRemoteLaunch!.Log = Log;
        if (stops is StopService fleetStopper)
        {
            fleetStop = new FleetStopCommands(identity.Folder, identity.Key, () => identity.Account?.AccountId,
                Wire.DeviceId(identity.Key.Public), grantCredentials, service, source, fleetStopper, log: Log)
                { IsRemote = remoteLaunch.IsRemote, RemoteEnd = (caller, input) => remoteLaunch.SendEndAsync(caller, input with { ChiefOverride = null },
                    () => fleetStop!.Chief(caller), CancellationToken.None, () => HostSettings.RestrictionsOff(identity.Folder),
                    () => fleetStop!.MachineOff() is null, input.ChiefOverride == true) };
            // #10503 S2: the Chief's launch into agents.chiefRole hands it the Chief seat at bind.
            grantPipe.IsChief = fleetStop.Chief;
            grantPipe.SeatProcess = service.SeatableProcess;
            // Serve fleet.end from another host of this account, gated by the same lite kill as remote launch.
            service.FleetRemoteEnd = new FleetRemoteEnd(fleetStop, new AgentBridge.Host.Fleet.Grants.GrantStore(identity.Folder, identity.Key, new(identity.Folder), new([], [], [], [], [], [], [], [])), liteMode);
            var idleEligible = EndWhenIdleService.Eligible(session => FleetStopCommands.EndWhenIdleRequest(grantRequests, session, (request, launched) => service.LaunchedBy(request, launched)),
                service.LaunchedBy, () => source.Held is not null, Log);
            var endWhenIdle = new EndWhenIdleService(source, session =>
                {
                    try { return idleEligible(session); }
                    catch (InvalidOperationException) { return false; }
                },
                observed => FleetStopCommands.IdleEndVeto(identity.Folder, observed),
                IdleEndOn,
                (request, dispatch) => fleetStopper.StopAuditedAsync(request, dispatch, principal: EndWhenIdleService.Principal, personConfirmation: false),
                agentAudit, hostMeter.Time.For("EndWhenIdleService"), Log,
                // As above: that agent launch request binds the current process (never a resume or a person's coordinator launch).
                idleReviewer: session =>
                {
                    try
                    {
                        return source.Held is null && FleetStopCommands.ReviewerRequest(grantRequests, session, (request, launched) => service.LaunchedBy(request, launched)) is { } record && AgentPipeLaunch.LaunchIdOfRecord(record) is { } request
                            && service.LaunchedBy(request, session) && launcher.LaunchRole(session) is null && launcher.DisplayRoleOf(session, source.ProcessOf(session)) == "reviewer";
                    }
                    catch (InvalidOperationException) { return false; }
                },
                reviewersOn: IdleEndOn);
            bool IdleEndOn() => HostSettings.CurrentAgents(identity.Folder) is { Problem: null, Policy.IdleEndOn: true };
            _ = endWhenIdle.RunAsync(stop.Token);
        }
        // Resume in place for a coordinator (#4318): the launch record decides who is a coordinator and what the session was.
        fleetResume = new FleetResumeCommands(identity.Folder, grantCredentials, launcher.LaunchRole, launcher.WasFleetLaunched,
            id => source.Get(id) is not null, restore.RecordedLaunch, (ask, ct) => launcher.ResumeFleetAsync(ask, ct));
    }
    await using var placementLifetime = service.FleetAutoLaunch;
    // relayMessages.enabled (#5671, X2): null while off, so the sender below is exactly AgentLiteSender.ForHost and no relay socket is subscribed.
    await using var relayMessages = AgentBridge.Host.Lite.RelayMessageComposition.Create(settings, new(identity.Folder, identity.Key, () => identity.Account?.AccountId,
        liteMode, source.ProcessOf, Log) { Handoff = laneComposition is null ? null : new AgentBridge.Host.Lite.LaneCompositionRelayHandoff(laneComposition), Stopping = stop.Token,
        Peers = new AgentBridge.Host.Lite.OwnLitePeers(new OwnPeers(identity.Folder, () => liteMode.On, () => identity.Account?.AccountId)) });
    var liteSender = AgentBridge.Host.Lite.RelayMessageComposition.LiteSender(relayMessages, identity.Folder, liteMode, liteLink, agentCredentials, identity.Key.Public, senderOutbox,
        files: () => attachments, blobs: relayBlobs);
    if (reviewActions is not null) { reviewActions.Sender = liteSender; }
    // #6952: held cross-machine sends proven never to have left go again, same request id, once their host is back.
    if (senderOutbox is not null)
    {
        // #6854: a held message the host stops resending is told to its sending session; Unavailable is tried again next round.
        var resendNotices = liteDeliver.SystemNotices;
        _ = new AgentBridge.Host.Lite.LiteSenderResend(liteSender, senderOutbox.Resendable, Log,
            idleSince: senderOutbox.IdleSince, reap: senderOutbox.Reap,
            notify: resendNotices is null ? null : (s, k, t) => resendNotices.Notify(s, k, t).Outcome != SystemNoticeOutcome.Unavailable)
            .RunAsync(TimeSpan.FromSeconds(5), hostMeter.Time.For("LiteSenderResend"), stop.Token);
    }
    var fleetList = new AgentBridge.Host.Fleet.FleetList(agentCredentials, fleetRoster, messagingRoster: liteFleetRoster) { Stats = rosterStats, LaunchReadReady = target => target != machine.Id || launcher.RegistryLaunchReady, LookupChanged = () => liteRegistry.Changed, Seats = roleSeats,
        SeatClaim = new AgentBridge.Host.Fleet.RoleSeatSelfClaim(agentCredentials, roleSeats, () => FleetRoleCatalog.Current(identity.Folder).Roles, agentAudit),
        Assign = new AgentBridge.Host.Fleet.FleetAssign(agentCredentials, fleetActivations, fleetAssignments, replyMarkers.Incarnation, agentAudit, source.ProcessOf) };
    // #10434 (S2b): a lead role held on no session here is alerted through its relay seat, routed as fleet.find { role } and sent as the
    // host's own read+reply principal host:compaction-cap (it can launch nothing; a session name can never contain ':'). The receiver sees
    // agent:<machine>/host:compaction-cap, never the owner, so no keeper is woken. The watch retries on its own clock, so no send limits.
    if (agentCredentials is not null)
    {
        compactionCap.Remote = async (role, capped, text) =>
        {
            (string Machine, string Session, AgentBridge.Host.Lite.RoleSeatPut Seat)? found;
            try { found = await fleetList.RouteRoleAsync(role, stop.Token); }
            catch (InvalidOperationException e) { return (false, e.Message); }
            if (found is not { } route) { return (null, $"role {role} has no live holder"); }
            if (route.Session == capped) { return (null, "its holder is the capped session"); }
            var caller = agentCredentials.HostCaller("host:compaction-cap", AgentProtocol.ScopeReadReply);
            var sent = await liteSender.SendAsync(caller, new(route.Machine, route.Session, text, Request: Guid.NewGuid().ToString("D")) { Seat = route.Seat }, stop.Token);
            return CompactionCapWatch.RemoteTaken(sent);
        };
    }
    compactionCap.Ready = true;
    try { local = LocalServer.Start(LocalEndpoint.For(identity.Folder), hostMeter.Counted(LocalApi.Handler(service, control, callers, Log, trustedPeers, agentCredentials, liteSender, fleetList, audit: agentAudit, samePcPin: samePcPin, grantLaunch: grantPipe, fleetStop: fleetStop, fleetResume: fleetResume, remoteLaunch: remoteLaunch,
        scriptAdmission: agentCredentials is null ? null : new ScriptAdmission(agentCredentials, agentAudit),
        approvalWait: claudeApprovals is null ? null : new ClaudeApprovalWait(claudeApprovals),
        priority: (op, data, current) => (laneComposition ?? throw new InvalidOperationException("refused: lane unavailable"))
            .ChangePriority(op, data, () => identity.Account?.AccountId, new(Wire.DeviceId(identity.Key.Public), profile), current), mailbox: liteDeliver.Inbox, replyMarkers: replyMarkers,
            // Headless launch (L1a-2b): admitted while agents.headless.copilot is on; the registration is composed with the launch path (L3).
            keeperRegister: new KeeperRegisterOp(() => HostSettings.CurrentAgents(identity.Folder) is { Problem: null, Policy.HeadlessCopilot: true }, headless.Registration,
                details: headless.Details, registered: (request, channel, release) => { headless.Channels.Registered(request, channel, release); switches?.Keeper(request); }, forms: () => KeeperRegisterOp.FormsOn(HostSettings.CurrentAgents(identity.Folder))),
            keeperSession: new KeeperSessionOp(() => HostSettings.CurrentAgents(identity.Folder) is { Problem: null, Policy.HeadlessCopilot: true }, headless.Launch,
                committed: headless.Committed, claim: headless.CommitClaimed, refusedNaming: (request, _) => agentCredentials?.RevokeLaunch(LaunchService.Provisional(request))),
            keeperAttention: new KeeperAttentionOp(headless.Launch, keeperAttentions),
            keeperQuestion: new KeeperQuestionOp(headless.Launch, headless.Questions), meter: hostMeter, loadReads: machineLoads, keeperTurns: headless.Channels, turnCancel: new(headless.Channels, inboxDelivery.Cancel, inboxDelivery.CancelRetry),
            clearEnded: d => source.Held is not null ? throw new InvalidOperationException("refused: discovery is held, so which sessions ended is unknown; try again shortly")
                : hostInbox.ClearEnded(d, s => source.Get(s) is not null, headless.Channels.Connected))), Log); }
    catch (EndpointInUseException e)
    {
        Log(e.Message);
        return 3;
    }
    // Anything else that keeps it from listening (a socket path too long for the OS, say)
    // costs this machine's apps their way in, not the host its relay.
    catch (Exception e) when (e is System.Net.Sockets.SocketException or ArgumentException or IOException or UnauthorizedAccessException)
    {
        Log($"the local API is off, so apps on this machine cannot reach this host: {e.Message}");
    }
    await using var localLifetime = local;
    if (local is not null) { switches?.Mark(AgentBridge.Local.Updates.SwitchRecord.Pipe); }
    // Stopped from the app while starting, where its Stop might not have reached this through the
    // pipe or the launcher (HostHandover.StoppedFromTheApp, #420): not served at all.
    if (handover.StoppedFromTheApp(identity.Folder))
    {
        Log($"stopped from the {Product.App} while starting; not serving");
        return 0;
    }
    // Only now: a host stopped while starting, whose pipe the app could not reach, must start no
    // usage probe it would cut short on its way out, past the app's probe hold (#238 review).
    // One VM (#8602): timed, and started only while the host is not stopping.
    var tail = new HostStartupTail(stop.Token, Log);
    tail.Run("usage", () => usageMonitor?.Start());
    // U4b: a switch's new host reports its health for the observer's gate once it serves (SwitchHealthReport).
    tail.Run("switch health", () =>
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        _ = SwitchHealthReport.RunAsync(AppContext.BaseDirectory, identity.Folder, self.Id, self.StartTime.ToUniversalTime().Ticks, Wire.DeviceId(identity.Key.Public), source,
            ct => SwitchHealthReport.PipeAnswersAsync(identity.Folder, TimeSpan.FromSeconds(5), ct), () => Volatile.Read(ref pinRelay)?.Completion,
            () => heldProblem is { } held ? $"the restored boundaries were not held: {held}" : restore.Unsettled, TimeProvider.System, Log, TimeSpan.FromSeconds(20), stop.Token);
    });
    await using var reaper = tail.Make("reaper", () => AgentBridge.Host.Reaping.SessionReaperHost.Create(identity.Folder, machine.Id, source, Log, stop.Token,
        credentials: agentCredentials, profile: profile));
    if (reaper is not null)
    {
        reaper.ReadStopIntents = () => AgentBridge.Host.Reaping.SessionReaperStopIntents.Read(agentAudit, Log);
        reaper.Actions = AgentBridge.Host.Reaping.SessionReaperHost.Actions(identity.Folder, agentAudit, Log, liteDeliver.SystemNotices);
        reaper.ReadBacklog = session => liteDeliver.Composition?.Built?.ReadBacklog(session);
        tail.Run("reaper start", reaper.Start);
    }
    await using var rosterSnapshotJob = tail.Make("roster job", () => new AgentBridge.Host.Fleet.RosterSnapshotJob(identity.Folder, fleetRoster, () =>
    {
        var (settings, problem) = HostSettings.Load(identity.Folder);
        if (problem is not null) { throw new InvalidDataException("host config unavailable"); }
        return settings.FleetRosterSnapshot;
    }, Log, stopping: stop.Token));
    if (rosterSnapshotJob is not null) { tail.Run("roster snapshot", rosterSnapshotJob.Start); }
    var hostVersion = HostVersion();
    diagnosticsJournal.Record(JournalEvents.HostStarted(hostVersion));
    var backoff = new ReconnectBackoff();
    // Refused tokens in a row, for HostRelayChoice.RefusedRetry.
    var refusals = 0;
    var reconnects = 0;
    var since = Stopwatch.StartNew();
    var attempt = new Stopwatch();
    // What ended serving, for the journal's HostStopped: nothing on a normal stop.
    Exception? stoppedBy = null;
    // Set before serving: an update pressed at once must know which keepers are the installation's (#9043).
    headless.InPackage = keeper => KeeperImage.InFolder(keeper, AppContext.BaseDirectory) != false;
    startGate.Serving();
    // Serving: every store this host opens before it serves is open. With the pipe, a session can receive again.
    switches?.Mark(AgentBridge.Local.Updates.SwitchRecord.Stores, source.Snapshot().Count);
    // Headless sessions an app update suspended: resumed now that their keepers can reach the pipe (none while it is off: they stay suspended).
    if (local is not null) { tail.Run("resume suspended", () => launcher.ResumeSuspended(stop.Token)); }
    // #8396: what became of the keepers the last host stopped over for an update, said once in the log and to the account's devices.
    headless.TurnsAcrossUpdate = turns =>
    {
        string Named(UpdateTurn t) => fleetNames.Get(t.Session) ?? $"session {t.Session[..Math.Min(8, t.Session.Length)]}";
        _ = push?.NotifyMachine("", machine.Name, "The host restarted for an update." + string.Concat(turns.Select(t => $" {Named(t.Turn)}: {t.What}.")),
            silent: turns.All(t => t.Fate == KeeperFate.Same));
    };
    if (local is not null) { _ = Task.Run(async () => { try { await headless.ReportUpdateTurnsAsync(stop.Token); } catch (OperationCanceledException) { } }); }
    void ResumeAfter(IReadOnlyList<AgentBridge.Inbox.Launch.KeeperProcess> ended) => _ = Task.Run(async () =>
    {
        try { await headless.KeepersEndedAsync(ended, stop.Token); }
        catch (OperationCanceledException) { return; }
        if (local is not null) { launcher.ResumeSuspended(stop.Token); }
    });
    headless.LinkLost = ResumeAfter;
    holdTurns = async (wait, overTurns, ct) => await headless.HoldTurnsAsync(wait, ct, overTurns);
    if (switches is not null) { switches.Counts = () => (headless.Channels.Connected().Count, source.Snapshot().Count); }
    suspendKeepers = async (held, ct) =>
    {
        if (await headless.SuspendForUpdateAsync(held as HeadlessLauncher.TurnHold, ct) is not { } suspension) { return null; }
        var resume = new Released(() => { headless.UpdateAbandoned(); ResumeAfter(suspension.Ended); });
        if (suspension.Complete) { return resume; }
        resume.Dispose();
        return null;
    };
    tail.Run("lane pump", () => lanePump?.Start(background: true));
    // #8439 part 2: a keeper on an older release than this host's is refreshed at idle, one at a time (HeadlessLauncher.RefreshAsync).
    if (local is not null)
    {
        tail.Run("keeper refresh", () => _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), stop.Token);
                    await headless.RefreshAsync(hostVersion, launcher.ResumeRefreshedAsync, stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception e) when (e is not OutOfMemoryException) { Log($"[keeper-release] a keeper refresh stopped: {e.GetType().Name}"); }
            }
        }));
    }
    tail.Done();
    // The try covers the loop below; its body is left at its old indent so this stays a small diff.
    try
    {
    Log($"watching {source.Snapshot().Count} live session(s) as \"{name}\" ({machine.Id[..8]}); local {(local is null ? "API off" : $"pipe {local.Endpoint.Address}")}; {(push is null ? "notifications off (push.enabled)" : $"{push.Subscribers} device(s) to notify")}");

    while (!stop.IsCancellationRequested)
    {
        var account = identity.Account;
        var relayUri = ServeRelay();
        if (localOnly || account is null || relayUri is null)
        {
            if (localOnly) { control.SetRelay(RelayState.Off, "this host serves this machine's apps only (--local-only)"); }
            else
            {
                control.SetRelay(RelayState.SignedOut);
                Log("not signed in: serving this machine's apps only until someone signs in (the app, or agent-bridge-host sign-in)");
            }
            if (!await WaitForSignInAsync()) { break; }
            continue;
        }
        using var current = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        connection = current;
        int? endedWith = null;
        string? endedWhy = null;
        try
        {
            control.SetRelay(RelayState.Connecting, reconnects > 0 ? $"reconnecting (attempt {reconnects})" : null);
            attempt.Restart();
            // Roster cut 6 (#6121): this host assembles shard pages (RelayFleetRoster.Shards), so it says so; publishing stays a separate flag.
            // #9133: this connection's LiteReceiver answers a receipt probe (refused while the mode is off), so it advertises receipt.
            await using var relay = await RelayClient.ConnectAsync(relayUri, account.Token, identity.Key, name, "host", current.Token, streamRegistry: true, registryShards: true, caps: PeerCaps.Host);
            diagnosticsJournal.Record(JournalEvents.RelayConnected(attempt.Elapsed, HostVersion()));
            var remote = hostMeter.Counted(trustedPeers.Handler(service, agentAudit));
            var hub = new ChannelHub(relay, identity.Key, name, "host", trustedPeers.Allows)
            {
                JsonOptions = ProtocolJson.Options,
                // security.roster enforce only: a device the pinned roster does not approve is told to approve this machine. Off and observe: always true.
                RosterGate = (ch, op) => settings.Security.Roster != SecuritySettings.Enforce || rosterGate.Allows(ch.PeerId, op),
                // The approver's enrollment steps reach only an attempt the person opened here, from a relay-asserted person (pinned while device pins are on).
                Handler = (ch, op, data) => op.StartsWith(HostEnrollment.StepPrefix, StringComparison.Ordinal)
                    ? Task.FromResult<object?>(HostEnrollment.Remote(trustedPeers.HasRole(ch, TrustedPeerStore.Person) ? Enrollment() : null,
                        ch.HandshakeHash, ch.PeerStatic, ch.Relay.Presence.FirstOrDefault(p => p.Id == ch.PeerId), op, data)) : remote(ch, op, data),
                // Answered from an IK first message (#603), which a relay can replay: hello only
                // reads, so running it again changes nothing.
                EarlyOps = [Ops.Hello],
            };
            trustedPeers.Attach(hub);
            hub.Accepted += ch => Log($"channel from {HostConfigFile.CleanName(ch.PeerName)} ({HostConfigFile.CleanName(ch.PeerKind)}, {ch.PeerId[..8]})");
            hub.Rejected += (peer, e) => Log($"rejected a frame from {peer[..Math.Min(8, peer.Length)]}: {e.Message}");
            hub.Log = Log;
            push?.Attach(new RelayPushSender(relay));
            relayBlobs.Attach(relay);
            transfers.Attach(relay, hub);
            liteLink.Attach(relay, hub);
            if (relayMessages is not null) { _ = relayMessages.AttachAsync(relay, current.Token); }
            // L6: tells the other pinned hosts of a newer kill, including one `agents lite kill` made in another process.
            _ = Task.Run(() => AgentBridge.Host.Lite.PushLoop.RunAsync(TimeSpan.FromSeconds(5), t => liteKill.PushAsync(relay, hub, t),
                () => relay.Completion.IsCompleted, e => Log($"lite: kill push failed ({e.GetType().Name})"), current.Token));
            // #6873: the fleet flags record on its own loop, so a slow flag peer never delays a kill; a peer that reconnects learns it.
            _ = Task.Run(() => AgentBridge.Host.Lite.PushLoop.RunAsync(TimeSpan.FromSeconds(5), t => fleetFlags.PushAsync(relay, hub, t),
                () => relay.Completion.IsCompleted, e => Log($"fleet flags: push failed ({e.GetType().Name})"), current.Token));
            fleetRoster.Attach(relay);
            liteRegistry.Attach(relay);
            Volatile.Write(ref pinRelay, relay);
            usagePeers?.Attach(relay, hub);
            machineLoads.Attach(relay, hub);
            trustAnswers.Attach(relay);
            escapedApprovals.Attach(relay);
            replyClear.Attach(relay);
            roleSeats.Attach(relay);
            updates.Attach(relay);
            manage.Attach(relay);
            Log($"connected as {relay.Login} on {relayUri.Host}{(reconnects > 0 ? $", reconnect {reconnects}" : "")}");
            control.SetRelay(RelayState.Connected, $"as {relay.Login}");
            switches?.Mark(AgentBridge.Local.Updates.SwitchRecord.Relay);
            backoff.Reset();
            refusals = 0;
            // security.roster: off reads, verifies and logs once; observe keeps the pinned reader fed, read-only.
            _ = Task.Run(() => rosterObserve.ConnectedAsync(relay.GetRosterAsync, relay.AccountId, relay.Completion, current.Token));
            since.Restart();
            await liveRoster.ServeAsync(() => relay.GetRosterAsync(current.Token), () => fleetPublication.RunAsync(relay.RegistryPutAsync, relay.Completion, current.Token,
                relaySupportsSessionId: relay.Capabilities.Contains(FleetSessionId.RelayCapability),
                relaySupportsEvidence: relay.Capabilities.Contains(SessionEvidence.RelayCapability),
                relaySupportsSessionRole: relay.Capabilities.Contains(SessionRoles.RelayCapability),
                relaySupportsLaunchOffers: relay.Capabilities.Contains(FleetLaunchOffers.RelayCapability),
                relaySupportsDisplayRole: relay.Capabilities.Contains(DisplayRoles.RelayCapability),
                relaySupportsHealth: relay.Capabilities.Contains(MachineHealth.RelayCapability), relayRecordMaxBytes: relay.RegistryRecordMaxBytes,
                relaySupportsLaneErrors: relay.Capabilities.Contains(LaneErrors.RelayCapability),
                relaySupportsFieldObservedAt: relay.Capabilities.Contains(RosterFieldObservedAt.RelayCapability),
                relaySupportsLaneDelivery: relay.Capabilities.Contains(MachineHealth.LaneDeliveryCapability),
                relaySupportsAwaitingAnswer: relay.Capabilities.Contains(RegistrySessionStates.RelayCapability),
                relaySupportsModelContext: relay.Capabilities.Contains(RosterModelContext.RelayCapability),
                relaySupportsDevBoxKeepAwake: relay.Capabilities.Contains(MachineHealth.DevBoxKeepAwakeCapability),
                relaySupportsHostBuild: MachineHealth.PublishHostBuild && relay.Capabilities.Contains(MachineHealth.HostBuildCapability),
                relaySupportsHostState: MachineHealth.PublishHostState && relay.Capabilities.Contains(MachineHealth.HostStateCapability),
                relaySupportsRosterStats: MachineHealth.PublishRosterStats && relay.Capabilities.Contains(MachineHealth.RosterStatsCapability),
                relaySupportsLoadBand: MachineHealth.PublishLoadBand && relay.Capabilities.Contains(MachineHealth.LoadBandCapability),
                // Eng flip (#6397): every online roster reader runs #6947 or later (v0.1.13043; host floors met per the owner, Dec 12), so widened stamps break none.
                relaySupportsFieldObservedAtV2: relay.Capabilities.Contains(RosterFieldObservedAt.WidenedCapability),
                // Owner flip (#6397 slice 7): every host reads the wait axis (v0.1.13138 or later; all hosts at or above 0.1.13155, Dec 12).
                relaySupportsWait: relay.Capabilities.Contains(RosterWait.RelayCapability),
                relaySupportsShards: false, // Dark until hosts read shard pages (roster cut 6, #6121); every other reader refuses them.
                // Dark (R1b): readers before FleetLaunchOffers.SeatRoles drop an offer carrying seatRoles. The seat launch hook is wired
                // (owner S54) for this host's own lead launches, which need no offer; flip to
                // relay.Capabilities.Contains(FleetLaunchOffers.SeatRolesCapability) after an SRE-confirmed reader floor.
                relaySupportsLaunchSeatRoles: false,
                // Dark (roster cut 7, #6122): hosts before it refuse shard rows with agentKind/cliVersion/hostVersion (RelayFleetRoster.Shards
                // checks members against the catalog); flip to relay.Capabilities.Contains(RosterExecutionIdentity.RelayCapability) after an
                // SRE-confirmed reader floor.
                relaySupportsExecutionIdentity: false,
                // Host readers outside the dark shard reader ignore a member they lack; the shard flip's reader floor must take this one.
                relaySupportsLaneHold: relay.Capabilities.Contains(RosterLaneHold.RelayCapability),
                // Cut 14 (#5728): same reader floor as laneHold.
                relaySupportsLastTool: relay.Capabilities.Contains(RosterLastTool.RelayCapability),
                relaySupportsTurn: relay.Capabilities.Contains(RosterTurn.RelayCapability),
                relaySupportsTurnHold: relay.Capabilities.Contains(RosterTurnHold.RelayCapability),
                relaySupportsReplaces: relay.Capabilities.Contains(RosterReplaces.RelayCapability),
                // Dark (roster cut 16a, #5743): the same reader floor as cut 7 (shard rows are checked against the catalog), then
                // relay.Capabilities.Contains(RosterStopIntent.RelayCapability).
                relaySupportsStopIntent: false,
                relaySupportsActivityTimes: relay.Capabilities.Contains(RosterActivityTimes.RelayCapability),
                // #8544: same reader floor; a doorbell row also carries agentKind, which only the dark shard reader checks.
                relaySupportsDoorbell: relay.Capabilities.Contains(RosterDoorbell.RelayCapability),
                // #4972 R4a: the envelope and its launch group, both on this connection.
                relaySupportsMetadataLaunch: AgentBridge.Host.Fleet.FleetPublisher.LaunchGroupOffered(relay.Capabilities),
                relaySupportsMetadataAssignment: AgentBridge.Host.Fleet.FleetPublisher.AssignmentGroupOffered(relay.Capabilities),
                relaySupportsMetadataName: AgentBridge.Host.Fleet.FleetPublisher.NameGroupOffered(relay.Capabilities),
                // Eng flip (#6398): readers have tolerated these members since #6092; an older relay never advertises the capability.
                relaySupportsDurableErrors: relay.Capabilities.Contains(RosterDurableError.RelayCapability),
                relaySupportsPages: relay.Capabilities.Contains(RegistryStreamProtocol.PagesCapability) && relay.Capabilities.Contains(RegistryStreamProtocol.DualViewCapability),
                relaySupportsSessionHealth: relay.Capabilities.Contains(RosterSessionHealth.RelayCapability),
                relaySupportsScreenProof: relay.Capabilities.Contains(RosterScreenProof.RelayCapability)));
            (endedWith, endedWhy) = ((int?)relay.CloseStatus, relay.CloseReason);
            diagnosticsJournal.Record(JournalEvents.RelayClosed(endedWith, since.Elapsed, HostVersion()));
            Log($"connection ended after {since.Elapsed.TotalMinutes:F1} min: {(int?)relay.CloseStatus} {relay.CloseReason}");
            if ((int?)relay.CloseStatus == CloseCodes.Replaced)
            {
                // Not an exit: this machine's apps still need the host. A new sign-in or a
                // restart tries the relay again.
                Log("another process took over this device on the relay; not reconnecting until signed in again or restarted");
                control.SetRelay(RelayState.Refused, "another process took over this device on the relay");
                if (!await WaitForSignInAsync()) { break; }
                continue;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        // A new sign-in replaced this connection's account: connect again with it now.
        catch (OperationCanceledException) when (current.IsCancellationRequested) { reconnects = 0; continue; }
        catch (RelayRefusedException e) when (e.Code is CloseCodes.AuthFailed or CloseCodes.ProofFailed)
        {
            diagnosticsJournal.Record(JournalEvents.RelayConnectFailed(e, e.Code, attempt.Elapsed, HostVersion()));
            // A sign-in lasts 30 days and is checked only as a connection opens, so a host connected past its end learns it at the
            // next reconnect (an update's, one VM at 14021): said so. Still tried again slowly: this machine's clock may be wrong, and
            // the relay, not this reading, decides.
            var retry = HostRelayChoice.RefusedRetry(refusals++);
            var ended = e.Code == CloseCodes.AuthFailed && RelayToken.ExpiresAt(account.Token) is { } end && end <= DateTimeOffset.UtcNow ? end : (DateTimeOffset?)null;
            Log(ended is { } at ? $"refused: this machine's sign-in ended {at:yyyy-MM-dd HH:mm} UTC (they last 30 days); sign in again (the relay is tried again in {retry.TotalMinutes:0} min)"
                : $"refused: {e.Message}; sign in again (the relay is tried again in {retry.TotalMinutes:0} min)");
            control.SetRelay(RelayState.Refused, ended is { } on ? $"this machine's sign-in ended on {on.ToLocalTime():d}; sign in again"
                : $"the relay refused this device's sign-in ({e.Message}); sign in again");
            if (!await WaitForSignInAsync(retry)) { break; }
            continue;
        }
        // Anything else the relay or network does to one connection is a reason to
        // reconnect, never to exit: the relay is not trusted, and a host that one bad frame
        // can stop is a denial of service. That includes a cancellation neither token above
        // asked for: the socket's own keep-alive aborts with one, and on a dev machine one
        // that got this far took the host down for good, minutes after a relay deploy (#40).
        catch (Exception e)
        {
            // A relay restarting before ready (1012) still spreads this retry, as after one.
            if (e is RelayRefusedException refused) { (endedWith, endedWhy) = (refused.Code, refused.Reason); }
            diagnosticsJournal.Record(JournalEvents.RelayConnectFailed(e, (e as RelayRefusedException)?.Code, attempt.Elapsed, HostVersion()));
            Log($"connection failed: {e.GetType().Name}: {e.Message}");
            control.SetRelay(RelayState.Connecting, $"connection failed: {e.Message}");
        }
        finally
        {
            liveRoster.Clear();
            connection = null;
            trustedPeers.Attach(null);
            relayBlobs.Attach(null);
            transfers.Attach(null, null);
            liteLink.Attach(null, null);
            fleetRoster.Attach(null);
            liteRegistry.Attach(null);
            Volatile.Write(ref pinRelay, null);
            usagePeers?.Attach(null, null);
            machineLoads.Attach(null, null);
            trustAnswers.Attach(null);
            escapedApprovals.Attach(null);
            replyClear.Attach(null);
            roleSeats.Attach(null);
            updates.Attach(null);
            manage.Attach(null);
        }
        reconnects++;
        // A sign-in during the wait goes straight to connecting.
        try { await wake.WaitAsync(backoff.Next(), stop.Token); }
        catch (OperationCanceledException) { break; }
    }
    }
    catch (Exception e) { stoppedBy = e; throw; }
    finally { await liteRegistry.FlushCheckpointAsync(); diagnosticsJournal.Record(JournalEvents.HostStopped(stoppedBy, hostVersion)); }
    Log("stopped");
    return 0;

    // Until someone signs in: the app, through the pipe, wakes this at once; the CLI's sign-in
    // in another process only writes the profile's files, so they are looked at every few
    // seconds. With retryAfter, also true once that has passed, to try the relay again. False when the host is stopping.
    async Task<bool> WaitForSignInAsync(TimeSpan? retryAfter = null)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (retryAfter is { } after && waited.Elapsed >= after) { return true; }
            try { if (await wake.WaitAsync(TimeSpan.FromSeconds(5), stop.Token)) { return true; } }
            catch (OperationCanceledException) { return false; }
            lock (samePcPin.AccountGate)
            {
                if (identity.ReloadAccount())
                {
                    samePcPin.AccountChanged(() =>
                    {
                        peerUsage?.Bind(identity.Account!.AccountId);
                        signedInRelay = SavedRelay(identity) ?? signedInRelay;
                        PublishCredential();
                        Log($"signed in as {identity.Account!.Login} by another process");
                    });
                    return true;
                }
            }
        }
    }
}

// Launching and resuming sessions from other devices (docs/host-launch.md): only in the folders
// the profile's config.json approves, and on Windows only for now. The agent starts in a console
// of its own on this desktop, so the host must run here, as the user, unelevated.
LaunchService Launcher(ISessionSource source, IAgentHaBridgeProbe g5, AttachmentStore? attachments, SessionTransfers transfers, DeliveryGate deliveryGate, IRestorePending restore, ILaunchCredentials? credentials, IDiagnosticsJournal journal, string machineName, AgentAuditLog audit, Func<string, bool> hooksNotSetUp, Func<IConsoleInjector, IConsoleInjector> fenced, IInputOwnership owners, HeadlessLauncher headless, Action<string, string, DateTimeOffset>? recordOwner)
{
    foreach (var problem in settings.LaunchProblems.Concat(settings.Launch.RetentionWarnings)) { Log($"config.json: {problem}"); }
    IAgentStarter starter = OperatingSystem.IsWindows()
        ? new WindowsAgentStarter(settings.Launch.HiddenConsole, settings.Launch.SessionCaps, Log)
        : new UnsupportedPlatformStarter();
    IAgentHaBridgeProbe probe = new ReadOnlyGate(g5, ReadOnlyReason());
    IConsoleInjector injector = fenced(OperatingSystem.IsWindows() ? new WorkerInjector(log: Log) : new NoScreens());
    // Lives as long as the launcher; the 15 s is the HTTP client's last-resort timeout for the account check.
    var launchHttp = new UsageHttp(TimeSpan.FromSeconds(15));
    var launcher = new LaunchService(deliveryGate, source, probe, injector, starter, agentLocator, new AgencyCatalog(new BatchFileRunner(new CommandRunner())), new LaunchServiceOptions
    {
        MachineName = machineName,
        CoordinatorRoles = () => HostSettings.CurrentAgents(serveFolder!).Policy.ResumeRoles,
        // Unreadable settings exclude: an agent's resume is held to the person's workspace exclusions (owner, Dec 15).
        AgentExcludedWorkspace = label => HostSettings.Load(serveFolder!) is var (s, p) && (p is not null || s.LaunchProblemsBlocking.Any() || s.Agents.ExcludedWorkspaces.Contains(label)),
        AgentExcludedSession = id => HostSettings.Load(serveFolder!) is var (s, p) && (p is not null || s.Agents.Excludes(id)),
        AgentLaunchOn = () => HostSettings.CurrentLaunchAgents(serveFolder!) is { Problem: null, Policy: { Enabled: true, LaunchEnabled: true } },
        AgentsOn = () => HostSettings.CurrentAgents(serveFolder!) is { Problem: null, Policy.Enabled: true },
        InputOwnership = owners,
        CopilotHome = options.CopilotHome,
        ClaudeHome = options.ClaudeHome,
        ClaudeConfigDirExplicit = options.ClaudeConfigDirExplicit,
        CodexHome = options.CodexHome,
        // The cached readiness scan, not the Codex home: a launch never reads the agent's files.
        HooksNotSetUp = hooksNotSetUp,
        Config = settings.Launch,
        CurrentWorkspaces = serveFolder is null ? null : new LiveWorkspaces(serveFolder, settings.Launch.Workspaces).Read,
        ConfigFolder = serveFolder,
        // The fleet route's hourly and live caps, read fresh for each launch from the owner's config.json (#2770).
        FleetAdmission = () => serveFolder is null ? null : LimitRaise.Admission(serveFolder, DateTimeOffset.UtcNow, audit),
        // messageDelivery.mailbox, read fresh for each launch (#5942).
        InboxReadAtLaunch = fleet => serveFolder is not null && MailboxRouting.CoversCopilot(HostSettings.Load(serveFolder).Settings.MessageDelivery.Mailbox, fleet),
        // The inbox read that prompt asks for must reach this host, not the default profile's (#5942).
        HostProfile = profileName,
        // Named launch tokens (launch.tokens) are read from Windows' Credential Manager; off Windows a token source refuses.
        TokenStore = OperatingSystem.IsWindows() ? new AgentBridge.Host.Core.Usage.WindowsCredentialStore() : null,
        // A session waiting to be restored keeps its worktree as a live one does (#780).
        WorktreeUsage = new RestoreWorktreeUsage(restore, new AgentWorktreeUsage(new SystemProcessInspector(), options.CopilotHome, options.ClaudeRegistrationRoots, options.CodexRegistrationRoots)),
        Transfers = transfers,
        TransferStaging = transfers.Staging,
        ProvenanceFile = Path.Combine(serveFolder!, "launch-provenance.json"),
        StatusFolder = Path.Combine(serveFolder!, "launch-status"),
        Journal = journal,
        AgentWorktreeCheck = AgentLaunchWorktreeCheck.Check,
        Headless = headless,
        // The durable owner of an agent's launch (#6584), only while sessionWatch.ownerRules is on.
        RecordOwner = recordOwner,
        HeadlessOn = () => HostSettings.CurrentAgents(serveFolder!) is { Problem: null, Policy.HeadlessCopilot: true },
        HeadlessFormsOn = () => KeeperRegisterOp.FormsOn(HostSettings.CurrentAgents(serveFolder!)),
        AgentWorktreeRefusalAudit = (request, principal, reason) => audit.Append(
            new("local", request.ToString("D"), principal, [], LaunchProtocol.Launch, "local", "refused", reason)),
    }, Log, attachments, credentials: credentials, account: new CopilotLaunchAccount(launchHttp, log: Log,
        signedIn: () => CopilotUsageCollector.LastLoggedIn(options.CopilotHome),
        stored: login => CopilotCredentials.StoredToken(OperatingSystem.IsWindows() ? new WindowsCredentialStore() : null, CopilotCredentials.GitHub, login)));
    var why = !settings.Launch.Enabled ? "turned off (launch.enabled)" : starter.Unavailable() ?? probe.Active();
    var count = settings.Launch.Workspaces.Count;
    Log(why is null
        ? $"launching sessions is on: {count} workspace(s) approved{(count == 0 ? "; approve one here with agent-bridge-host workspace add <folder>" : $" ({string.Join(", ", settings.Launch.Workspaces.Select(w => w.Label + (w.Isolate ? " [worktrees]" : "")))})")}"
        : $"launching sessions is off for now: {why}");
    return launcher;
}

// Each agent's allowance as config.json's usage section says to read it: at its pace, with its
// further Copilot accounts.
UsageMonitor NewUsageMonitor(ISessionSource source, IUsageHttp http, Action<string> log, Func<string?>? agentHaBridge = null, UsageProbes? probes = null)
{
    var usageOptions = UsageOptions.For(options, settings.Usage);
    return new UsageMonitor(UsageMonitor.Collectors(usageOptions, http, new CommandRunner(), log: log, accounts: settings.Usage.CopilotAccounts, probes: probes), source, usageOptions,
        agentHaBridge: agentHaBridge, log: log);
}

// What lets Claude Code and Codex read their own allowance (#200): only for serve, which is there
// to see a probe through. Each agent is found as a launch finds it, with the config's path for it.
UsageProbes NewUsageProbes(string folder)
{
    var locator = new AgentLocator();
    string LeaseFile(string key) => Path.Combine(Identity.DefaultRoot, "usage-probes", key + ".lock");
    if (OperatingSystem.IsWindows())
    {
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            InstallationProbeOwnership.Register(Identity.DefaultRoot, AppContext.BaseDirectory, folder, process.Id, process.StartTime);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Log($"usage: durable installation ownership unavailable ({e.GetType().Name}); updates retain probe holds"); }
    }
    return new UsageProbes
    {
        // Refresh-capable Claude and Codex probes use copied-runtime custody on Windows:
        // ending this host neither ends Codex's input nor releases either account's lease.
        Launcher = OperatingSystem.IsWindows() ? ProbeLauncher.Custodied() : new ProbeLauncher(),
        Processes = new SystemProcessInspector(),
        Find = agent => Launchers.Find(agent.ToString().ToLowerInvariant()) is { } l ? locator.Find(l, settings.Launch.Agent(l.Id)) : null,
        WorkingDirectory = Path.Combine(folder, UsageProbes.FolderName),
        ClaudeAccountSeen = Path.Combine(folder, "usage-claude-account.json"),
        ClientVersion = HostVersion(),
        // Beside every profile, so hosts serving different bridge profiles share it (#238).
        Lease = key => new FileKeepAwakeLock(LeaseFile(key)).TryTake(),
        LeaseFile = LeaseFile,
    };
}

// The Dev Box keep-awake as config.json's devBox section says to run it (docs/host-config.md): az
// through the windowless runner (az.cmd through cmd.exe), one pass at a time for this user, and
// never while agent-ha-bridge's own keep-awake is on.
KeepAwakeService NewKeepAwake(IDevCenterHttp http) => new(new KeepAwakeOptions
{
    Settings = settings.DevBox,
    FindIdentity = FindDevBox,
    Token = new AzCliToken(new BatchFileRunner(new CommandRunner()), AzCliToken.Find),
    Http = http,
    Lock = OperatingSystem.IsWindows()
        ? new KeepAwakeLocks(new FileKeepAwakeLock(Path.Combine(Identity.DefaultRoot, "devbox-keepawake.lock")),
            new DelegateKeepAwakeLock(() => OperatingSystem.IsWindows() ? new AgentHaBridgeProbe().HoldKeepAwake() : null))
        : new FileKeepAwakeLock(Path.Combine(Identity.DefaultRoot, "devbox-keepawake.lock")),
    AgentHaBridgeKeepAwake = AgentHaBridgeKeepAwakeOwner,
}, Log);

// Dev Boxes are Windows machines: anywhere else this is not one.
static (DevBoxIdentity? Identity, string? Problem) FindDevBox() =>
    OperatingSystem.IsWindows() ? DevBoxIdentity.Find() : (null, null);

static KeepAwakeOwner? AgentHaBridgeKeepAwakeOwner() => OperatingSystem.IsWindows() ? new AgentHaBridgeProbe().KeepAwakeActive() : null;

// host.restart: the same command again, without a window, started once this process has stopped
// serving and let go of the profile's lock (HostHandover). Only for a host the logon task's
// launcher does not watch; a watched one leaves this to the launcher. One whose launcher could not
// vouch for it (HostLauncherContract.CheckStopVariable) hands its look for the app's stop on to
// the replacement, which no launcher can be asked about either (#420's review).
void RestartSelf(bool checkStop)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    foreach (var a in args) { start.ArgumentList.Add(a); }
    if (checkStop) { start.Environment[HostLauncherContract.CheckStopVariable] = "1"; }
    using var _ = ProcessLaunch.Start(start);
}

// Hook intake (docs/host-hooks.md): only for a profile that has migrated from agent-ha-bridge,
// and only where agent-ha-bridge's daemon can be seen, since the intake must stand back
// whenever it runs (G5). Null when off.
HookIntake? StartIntake(AgentHaBridgeProbe? probe, Func<bool> keepEndings, IDiagnosticsJournal journal, CancellationToken cancellationToken, Action<AgentKind, string, int>? endedPruned)
{
    if (intakeProblem is not null) { Log(intakeProblem); }
    if (intakeState is null) { return null; }
    if (!OperatingSystem.IsWindows() || probe is null)
    {
        Log("hook intake is off: this platform cannot yet tell whether agent-ha-bridge is running, which it must know before touching the hook spool");
        return null;
    }
    var active = HostControl.Cached(() => OperatingSystem.IsWindows() ? probe.Active() : "not Windows", () => Environment.TickCount64, everyMs: 2000);
    var intake = new HookIntake(new HookIntakeOptions
    {
        RuntimeRoot = intakeState.RuntimeRoot,
        ClaudeHome = options.ClaudeHome,
        AgentHaBridgeActive = active,
        KeepEndings = keepEndings,
        EndedPruned = endedPruned,
        // The one journal diagnostics.get reads (#737, #802).
        Journal = journal,
    }, new SystemProcessInspector(), log: Log);
    intake.Start(cancellationToken);
    var owner = intakeState.Standalone ? "this fresh installation" : $"agent-ha-bridge installation {intakeState.InstallationId}";
    Log($"hook intake is on: taking {owner}'s hook spool in {intakeState.RuntimeRoot}{(active() is { } why ? $", once it stops ({why})" : "")}");
    return intake;
}

static string OsName() =>
    OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

// Answers and replies are typed through agent-bridge-injector beside this executable, on
// Windows only for now, and never while agent-ha-bridge runs for this user (checked again
// for every hello, answer, reply and stop; this is only the startup note). They share one
// gate, so an answer, a reply and ending a session (which types /exit) never act on one
// session at once. Files sent with replies are staged in the profile's own folder, private
// to this user (docs/host-replies.md), and the prompts already
// answered are recorded there too, so none is typed into twice.
(ISessionAnswerer, ISessionReplier, AttachmentStore?, ISessionStopper) Typists(ISessionSource source, IAgentHaBridgeProbe g5, IProcessInspector processes, TranscriptWrites writes, string staging, AttemptLedger attempts, ReplyClaimLedger replyClaims, IBlobSource blobs, Func<string, string?>? codexUnsettled, DeliveryGate gate, Func<IConsoleInjector, IConsoleInjector> fenced, IInputOwnership owners, HeadlessLauncher headless, HostInboxDelivery inbox)
{
    if (!OperatingSystem.IsWindows())
    {
        Log("answering, replying and ending sessions from other devices are not supported on this platform yet");
        return (new UnsupportedPlatformAnswerer(), new UnsupportedPlatformReplier(), null, new UnsupportedPlatformStopper());
    }
    var probe = new ReadOnlyGate(g5, ReadOnlyReason());
    var injector = fenced(new WorkerInjector(log: Log));
    var guard = new TargetGuard();
    if (!File.Exists(Path.Combine(AppContext.BaseDirectory, WorkerInjector.FileName))) { Log($"{WorkerInjector.FileName} is missing beside the host; answers and replies will be refused"); }
    Log(probe.Active() is { } active ? $"answering, replying and ending sessions are off for now: {active}" : "answering, replying and ending sessions are on");
    if (settingsProblem is not null) { Log(settingsProblem); }
    Log($"approving Copilot permission prompts from other devices is {(settings.RemoteApproval ? "on" : "off")} (permissions.remoteApproval)");
    var attachments = new AttachmentStore(new AttachmentOptions { StagingRoot = staging }, Log, blobs: blobs);
    inbox.Attachments = attachments;
    var answers = new AnswerService(gate, source, processes, probe, guard, injector, new AnswerOptions { CopilotHome = options.CopilotHome, AttemptLedger = attempts, CopilotRemoteApproval = settings.RemoteApproval, CodexApprovalsUnsettled = codexUnsettled, Writes = writes, HostVersion = HostVersion(),
        // Headless ask_user Q3: an inbox-owned session's form is answered as an inbox Answer to its keeper, never typed.
        InputOwnership = owners, InboxAnswer = inbox.AnswerAsync, InboxAnswered = inbox.Answered }, Log);
    // #9757: Ask launches headless only while this answerer approves permission prompts (permissions.remoteApproval on).
    headless.ApprovesPermissions = () => answers.ApprovesPermissions;
    return (
        answers,
        new ReplyService(gate, source, processes, probe, guard, injector, new ReplyOptions { CopilotHome = options.CopilotHome, Writes = writes, LateWatch = TimeSpan.FromMinutes(5), History = new PersonReplyHistory(replyClaims), InputOwnership = owners, InboxReply = inbox.ReplyAsync }, Log, attachments),
        attachments,
        new StopService(gate, source, processes, probe, injector, new WindowsProcessControl(), new StopOptions { CopilotHome = options.CopilotHome,
            // L4: an inbox-owned (headless) session is ended by its keeper, then waited for and terminated past the grace as after /exit.
            InputOwnership = owners, InboxEnd = headless.Channels.EndAsync,
            // Chief (Dec 15): a draft an end leaves untyped is kept beside the staged attachments, in the profile's own folder.
            DraftsFolder = Path.Combine(Path.GetDirectoryName(staging)!, "ended-drafts") }, Log));
}

// Why this host takes nothing from other devices whatever agent-ha-bridge does, or null: made
// read-only in its config (delivery.readOnly), or a config.json it could not read, which might
// have said so.
string? ReadOnlyReason() => !settings.ReadOnly ? null : settingsProblem is null ? HostSettings.ReadOnlyReason : HostSettings.ProblemReason;

static string HostVersion()
{
    var v = typeof(SessionService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
    // The SDK appends "+<commit>"; the contract's hostVersion is the version alone.
    var plus = v.IndexOf('+');
    return plus < 0 ? v : v[..plus];
}

// A release build carries AgentBridgeRelease (set by -p:AgentBridgeRelease=true). Anything
// else was built from a working copy, and says so beside its version, because the version
// only moves when a release is cut: two hosts days apart in features would read the same.
static bool IsDevBuild() =>
    AgentBridge.Host.Fleet.FleetHostBuild.LocalDev;

static void Log(string message) => HostLog.Write(message);

// Off Windows a launch is refused before anything would read a screen or ask after agent-ha-bridge.
sealed class NoAgentHaBridge : IAgentHaBridgeProbe
{
    public string? Active() => null;
}

sealed class NoScreens : IConsoleInjector
{
    public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default) =>
        Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, "not supported on this platform"));
}

sealed class Released(Action release) : IDisposable
{
    public void Dispose() => release();
}
