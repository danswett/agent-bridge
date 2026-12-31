using System.Globalization;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Host.Core.Intake;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

// session.launch and launch.options end to end: a client through the in-process relay, the
// real SessionService and LaunchService, fixture agent homes read by the real SessionSource,
// and real git for isolated workspaces. Starting an agent is the one thing faked: the fake
// starter plays the agent by writing the session folder and process an agent would have, so
// no test ever starts Copilot, Claude or Codex. Nothing here is ever typed into a console.
// Their fixture; the tests are in LaunchFlowTests and, so that xUnit runs them side by side with it
// rather than after it, in LaunchTrustFlowTests and LaunchTransferFlowTests (#479).
public abstract partial class LaunchFlowFixture : IAsyncLifetime
{
    private protected static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private protected virtual bool UsesRelay => true;

    private protected readonly Fixture f = new();
    // Time stands still for a launch unless a test gives it a short budget to run out (see PollClock).
    private protected readonly PollClock clock = new(DateTimeOffset.UtcNow, frozen: true);
    private protected readonly FakeProbe probe = new();
    private protected readonly FakeScreens screens = new();
    private protected readonly FakeStarter starter;
    private protected readonly FakeLocator locator = new();
    private protected readonly FakeRunner agency = new();
    // What the launch service logged, as the host's log would have it.
    private protected readonly System.Collections.Concurrent.ConcurrentQueue<string> logged = new();
    private protected TestRelay relay = null!;
    private protected SessionSource source = null!;
    private protected Device host = null!;
    private protected Device client = null!;
    private protected string app = "", api = "", elsewhere = "";
    private protected string machineName = "Test host";

    private protected LaunchFlowFixture() => starter = new FakeStarter(f);

    public async Task InitializeAsync()
    {
        app = Directory.CreateDirectory(Path.Combine(f.Root, "repos", "app")).FullName;
        api = Directory.CreateDirectory(Path.Combine(f.Root, "repos", "api")).FullName;
        elsewhere = Directory.CreateDirectory(Path.Combine(f.Root, "elsewhere")).FullName;
        locator.Installed["copilot"] = @"C:\fake\copilot.exe";
        var o = f.Options();
        source = new SessionSource(new SessionSourceOptions
        {
            CopilotHome = o.CopilotHome,
            ClaudeHome = o.ClaudeHome,
            CodexHome = o.CodexHome,
            ClaudeRegistrationRoots = o.ClaudeRegistrationRoots,
            CodexRegistrationRoots = o.CodexRegistrationRoots,
            UseFileSystemWatcher = false,
            CoalesceInterval = TimeSpan.Zero,
        }, f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        if (!UsesRelay) { return; }
        // With the in-process blob store, which a session transfer goes through.
        relay = await TestRelay.StartAsync(o => o.Blobs.Backend = "local");
        var token = relay.TokenFor(1, "octo");
        host = await relay.ConnectAsync(token, "Test host", "host");
        host.Hub.JsonOptions = ProtocolJson.Options;
        client = await relay.ConnectAsync(token, "Phone", "pwa");
        Serve(Config());
    }

    public async Task DisposeAsync()
    {
        if (relay is not null) { await relay.DisposeAsync(); }
        await source.DisposeAsync();
        await clock.DisposeAsync();
        ClearReadOnly(f.Root);
        f.Dispose();
    }

    // Every file normal, so the folder can be deleted. afterListed: what a test does between the listing and the clearing.
    internal static void ClearReadOnly(string root, Action<string>? afterListed = null)
    {
        // Git may still be at work in a fixture's worktree and removes its own files (`locked`) from under this: a file or a folder
        // that has gone is already as clear as it can be, so it is skipped, and a listing cut short by one is taken again.
        var files = new List<string>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { files = [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)]; break; }
            catch (DirectoryNotFoundException) { files = []; }
        }
        foreach (var file in files)
        {
            afterListed?.Invoke(file);
            try { File.SetAttributes(file, FileAttributes.Normal); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private protected LaunchConfig Config(Func<LaunchConfig, LaunchConfig>? change = null)
    {
        // Pinned to ask so argument lists stay plain; the allowAll default is checked where it is the subject.
        var config = LaunchConfig.Default with
        {
            Permissions = LaunchProtocol.Ask,
            Workspaces = [new("App", app, false), new("API", api, false)],
            WorktreeRoot = Path.Combine(f.Root, "wt"),
        };
        return change is null ? config : change(config);
    }

    private protected LaunchService Launcher(LaunchConfig config, TimeSpan? wait = null, IWorktreeUsage? usage = null, Func<DateTime>? now = null, SessionTransfers? transfers = null, ISessionFetcher? fetcher = null, AttachmentStore? attachments = null, TimeSpan? readyWait = null, IAgentHaBridgeProbe? gate = null, TimeSpan? trustConfirm = null, TimeSpan? follow = null, IntakeState.AgentHomes? homes = null, ILaunchCredentials? credentials = null, ILaunchAccount? account = null, IDiagnosticsJournal? journal = null,
        Func<WorkspaceConfig, WorktreeResult, string, string?>? agentWorktreeCheck = null, Func<Guid, string, string, bool>? agentWorktreeRefusalAudit = null, ISessionSource? discovery = null,
        string? statusFolder = null, TimeSpan? rememberFor = null, IReadOnlyList<string>? coordinatorRoles = null, Func<string, bool>? systemDirectory = null, TimeProvider? time = null, bool? agentLaunchOn = null, Func<bool>? agentLaunchCheck = null, IAgentStarter? starterOverride = null, ICommandRunner? agencyRunner = null,
        Func<bool, bool>? inboxRead = null, string? hostProfile = null, Action<string, string, DateTimeOffset>? recordOwner = null, IHeadlessLauncher? headless = null, IInputOwnership? inputOwnership = null, Func<bool>? headlessOn = null, Func<bool>? agentsOn = null,
        Func<IReadOnlyList<WorkspaceConfig>>? currentWorkspaces = null, Func<bool>? headlessFormsOn = null, Func<string, bool>? agentExcludedWorkspace = null, AgentBridge.Host.Core.Usage.ICredentialStore? tokenStore = null, string? configFolder = null,
        Func<string?>? gitStamp = null, Action<string?>? folderCheck = null, Func<string, bool>? agentExcludedSession = null)
    {
        // A test that names a budget is about it running out.
        if (wait is not null || readyWait is not null || trustConfirm is not null || follow is not null) { clock.Run(); }
        return new(discovery ?? source, gate ?? probe, screens, starterOverride ?? starter, locator, new AgencyCatalog(agencyRunner ?? agency), new LaunchServiceOptions
        {
            MachineName = machineName,
            CoordinatorRoles = coordinatorRoles is null ? null : () => coordinatorRoles,
            AgentExcludedWorkspace = agentExcludedWorkspace,
            AgentExcludedSession = agentExcludedSession,
            AgentLaunchOn = agentLaunchCheck ?? (agentLaunchOn is null ? null : () => agentLaunchOn.Value),
            AgentsOn = agentsOn,
            Time = time ?? clock,
            CopilotHome = homes?.Copilot ?? f.CopilotHome,
            ClaudeHome = homes?.Claude ?? f.ClaudeHome,
            ClaudeConfigDirExplicit = homes?.ClaudeConfigDirExplicit,
            CodexHome = homes?.Codex ?? f.CodexHome,
            Config = config,
            PlatformSupported = true,
            TokenStore = tokenStore,
            RegistrationWait = wait ?? TimeSpan.FromSeconds(5),
            PollInterval = TimeSpan.FromMilliseconds(25),
            ScreenAfter = TimeSpan.Zero,
            ScreenEvery = TimeSpan.Zero,
            ReadyWait = readyWait ?? TimeSpan.FromSeconds(5),
            TrustConfirmWait = trustConfirm ?? TimeSpan.FromSeconds(5),
            FollowFor = follow ?? TimeSpan.FromMinutes(10),
            TrustFollowFor = follow ?? TimeSpan.FromMinutes(30),
            ExitGrace = TimeSpan.FromMilliseconds(100),
            // The fixture's folders are under temp, which is a system folder to a real launch.
            IsSystemDirectory = systemDirectory ?? (_ => false),
            WorktreeUsage = usage,
            LocalNow = now ?? (() => DateTime.Now),
            Transfers = fetcher ?? transfers,
            TransferStaging = transfers?.Staging ?? Path.Combine(f.Root, "profile", "transfers"),
            ProvenanceFile = Path.Combine(f.Root, "profile", "launch-provenance.json"),
            StatusFolder = statusFolder,
            RememberFor = rememberFor ?? TimeSpan.FromMinutes(25),
            Journal = journal,
            AgentWorktreeCheck = agentWorktreeCheck,
            AgentWorktreeRefusalAudit = agentWorktreeRefusalAudit,
            FleetAdmission = () => new AgentBridge.Host.Delivery.Launch.FleetLimits(8, 6), // the host's defaults (#2770)
            GitStamp = gitStamp,
            BeforeFolderCheck = folderCheck is null ? null : (folder, _) => folderCheck(folder),
            InboxReadAtLaunch = inboxRead,
            HostProfile = hostProfile ?? "default",
            RecordOwner = recordOwner,
            Headless = headless,
            HeadlessOn = headlessOn,
            HeadlessFormsOn = headlessFormsOn,
            InputOwnership = inputOwnership,
            CurrentWorkspaces = currentWorkspaces,
            ConfigFolder = configFolder,
        }, log: Log, attachments: attachments, credentials: credentials, account: account);
    }

    private protected void Serve(LaunchConfig config, TimeSpan? wait = null, IWorktreeUsage? usage = null, Func<DateTime>? now = null, TimeSpan? readyWait = null) =>
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"), launcher: Launcher(config, wait, usage, now, readyWait: readyWait)).HandleAsync;

    private protected async Task<SecureChannel> OpenAsync()
    {
        await client.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        return await client.Hub.OpenAsync(host.Id);
    }

    private protected static async Task<JsonElement> RequestAsync(SecureChannel ch, string op, object data)
    {
        // A launch runs git (worktree remove, add) inside the request; on a loaded Arm runner that
        // outran the channel's 15 s default (run 42518861981).
        var response = await ch.RequestAsync(op, data, TimeSpan.FromSeconds(60));
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        return response.GetProperty("result");
    }

    private protected sealed record Outcome(string Outcome_, string? Reason, string? Session, JsonElement Launched, string? Code = null);

    private protected static async Task<Outcome> LaunchAsync(SecureChannel ch, object? settings = null, string? request = null)
    {
        var data = JsonSerializer.SerializeToNode(settings ?? new { }, ProtocolJson.Options)!.AsObject();
        data["request"] = request ?? Guid.NewGuid().ToString();
        var r = await RequestAsync(ch, LaunchProtocol.Launch, data);
        string? S(string name) => r.TryGetProperty(name, out var v) ? v.GetString() : null;
        return new Outcome(S("outcome")!, S("reason"), S("session"), r.TryGetProperty("launched", out var l) ? l.Clone() : default, S("code"));
    }

    private protected static async Task<string[]> CapabilitiesAsync(SecureChannel ch) =>
        [.. (await RequestAsync(ch, Ops.Hello, new { })).GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()!)];
}

[Trait("Category", "Network")]
public sealed partial class LaunchFlowTests : LaunchFlowFixture
{
    [Fact]
    public async Task A_stalled_console_handshake_does_not_hold_discovery_or_existing_session_state()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100));
        // The console's connection, which the real starter waits on before it takes the creation fence (SessionConsole.ExchangeAsync).
        starter.Connecting = _ =>
        {
            Assert.True(Task.Run(() =>
            {
                Assert.Empty(launcher.LaunchedProcesses());
                Assert.Empty(launcher.PendingCopilotLaunches());
                Assert.Empty(launcher.PendingCodexLaunches());
                Assert.Null(launcher.HeldForReply("existing"));
            }).Wait(Patience));
        };
        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "claude", Workspace = "App" }, "phone");
        Assert.NotEqual(LaunchOutcome.Failed, result.Outcome);
        Assert.Single(starter.Specs);
    }

    // #9142 (#9968 CCR P1): a Claude start is fenced as a Copilot one is: discovery reading the launches still starting waits from the
    // client's creation through its register, so it never sees the suspended Claude before the launch follows it.
    [Fact]
    public async Task Discovery_inside_a_claude_start_waits_for_its_register_and_then_sees_the_launch()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100));
        Task<IReadOnlyList<PendingClaudeLaunch>>? read = null;
        starter.BeforeStart = () =>
        {
            read = Task.Run(launcher.PendingClaudeLaunches);
            Assert.False(read.Wait(TimeSpan.FromMilliseconds(200)));
        };
        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "claude", Workspace = "App" }, "phone");
        Assert.NotEqual(LaunchOutcome.Failed, result.Outcome);
        Assert.Equal(starter.Pids[0], Assert.Single(await read!.WaitAsync(Patience)).ProcessId);
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("agency")]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task An_app_style_launch_uses_the_agent_homes_saved_by_fresh_hook_setup(string agent)
    {
        var profile = Path.Combine(f.Root, "fresh-profile");
        var hook = Path.Combine(f.Root, "native-hook.exe");
        File.WriteAllText(hook, "hook fixture");
        var homes = new IntakeState.AgentHomes(f.CopilotHome, f.ClaudeHome, f.CodexHome);
        await new StandaloneHooks(profile, homes, hook, Path.Combine(f.Root, "absent-legacy"), () => null, locator, agency)
            .InstallAsync("copilot", false, TextWriter.Null);
        var saved = IntakeState.Load(profile).State!.Homes!;
        locator.Installed[agent] = @"C:\fake\" + agent + ".exe";
        locator.PathEnvironment = Path.Combine(f.Root, "new-runtime");
        starter.Registers = false;
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), homes: saved);

        await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = agent, Prompt = "go" }, "fixture");

        var environment = Assert.Single(starter.Specs).Environment!;
        Assert.Equal(saved.Copilot, environment["COPILOT_HOME"]);
        Assert.Equal(saved.Claude, environment["CLAUDE_CONFIG_DIR"]);
        Assert.Equal(saved.Codex, environment["CODEX_HOME"]);
        Assert.Equal(locator.PathEnvironment, environment["PATH"]);
        Assert.False(string.IsNullOrEmpty(environment[Launchers.SessionVariable]));
    }

    sealed class RecordedCredentials : ILaunchCredentials
    {
        public readonly List<string> Calls = [];
        public string? Prepare(string session, string launchId, int depth) { Calls.Add($"prepare {session} {launchId}"); return "tok-" + launchId; }
        public void Bind(string launchId, int processId, DateTimeOffset startedAt) => Calls.Add($"bind {launchId} {processId}");
        public void Abandon(string launchId) => Calls.Add($"abandon {launchId}");
    }

    [Fact]
    public async Task A_launch_hands_the_agent_its_credential_in_its_environment_and_binds_it_to_the_started_process()
    {
        var credentials = new RecordedCredentials();
        var launcher = Launcher(Config(), credentials: credentials);

        await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

        var environment = Assert.Single(starter.Specs).Environment!;
        var session = environment[Launchers.SessionVariable]!;
        var launchId = credentials.Calls[0].Split(' ')[2];
        Assert.Equal("tok-" + launchId, environment[Launchers.TokenVariable]);
        Assert.Equal([$"prepare {session} {launchId}", $"bind {launchId} {Assert.Single(starter.Pids)}"], credentials.Calls);
    }

    [Fact]
    public async Task A_launch_that_could_not_start_abandons_its_credential_and_one_without_a_service_inherits_no_token()
    {
        var credentials = new RecordedCredentials();
        starter.Throws = new IOException("no such file");

        var result = await Launcher(Config(), credentials: credentials).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

        Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.Equal(2, credentials.Calls.Count);
        Assert.Equal("abandon " + credentials.Calls[0].Split(' ')[2], credentials.Calls[1]);

        starter.Throws = null;
        await Launcher(Config()).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");
        Assert.Null(Assert.Single(starter.Specs).Environment![Launchers.TokenVariable]);
    }

    sealed class FakeAccount(LaunchAccount answer) : ILaunchAccount
    {
        public readonly List<string?> Asked = [];
        public readonly List<CopilotAuth> Auths = [];
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken) { Asked.Add(expectedLogin); return Task.FromResult(answer); }
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CopilotAuth auth, CancellationToken cancellationToken) { Auths.Add(auth); return CheckAsync(expectedLogin, cancellationToken); }
        public readonly List<(string Name, string Token, string? ExpectedLogin)> Named = [];
        public Task<LaunchAccount> CheckTokenAsync(string name, string token, string? expectedLogin, CancellationToken cancellationToken)
        { Named.Add((name, token, expectedLogin)); return Task.FromResult(answer.Refusal is null ? LaunchAccount.Allowed(token) : answer); }
    }

    sealed class FakeTokenStore(Dictionary<string, string> values) : AgentBridge.Host.Core.Usage.ICredentialStore
    {
        public readonly List<string> Reads = [];
        public string? Read(string target) { Reads.Add(target); return values.GetValueOrDefault(target); }
    }

    LaunchConfig WithAccount(string agent, AgentAccount account, params AgentToken[] tokens) => Config(c => c with
    {
        CopilotAccount = "octo-pat",
        Tokens = tokens,
        Agents = new Dictionary<string, AgentConfig>(c.Agents) { [agent] = c.Agent(agent) with { Account = account } },
    });

    static LaunchRequest LaunchOf(string agent = "copilot") => new() { Request = Guid.NewGuid().ToString(), Agent = agent, Workspace = "App" };

    [Fact]
    public async Task A_Copilot_named_token_is_read_at_launch_checked_against_its_expected_login_and_handed_only_to_the_child()
    {
        var account = new FakeAccount(LaunchAccount.Allowed("unused"));
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/work"] = "fake-work-pat" });

        await Launcher(WithAccount("copilot", new(false, "work"), new AgentToken("work", "copilot", "dswett")), account: account, tokenStore: store).LaunchAsync(LaunchOf(), "phone");

        var environment = Assert.Single(starter.Specs).Environment!;
        Assert.Equal("fake-work-pat", environment["COPILOT_GITHUB_TOKEN"]);
        Assert.Equal([("work", "fake-work-pat", (string?)"dswett")], account.Named);
        Assert.Empty(account.Asked);
        Assert.Equal(["AgentBridge/agent-token/work"], store.Reads);
        Assert.DoesNotContain(logged, l => l.Contains("fake-work-pat"));
    }

    [Fact]
    public async Task A_Copilot_named_token_with_no_expected_login_is_checked_against_launch_copilotAccount_and_a_wrong_login_starts_nothing()
    {
        var account = new FakeAccount(LaunchAccount.Refuse("token 'work' belongs to danswett, not octo-pat"));
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/work"] = "fake-work-pat" });

        var result = await Launcher(WithAccount("copilot", new(false, "work"), new AgentToken("work", "copilot", null)), account: account, tokenStore: store).LaunchAsync(LaunchOf(), "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("belongs to danswett", result.Reason);
        Assert.Equal([("work", "fake-work-pat", (string?)"octo-pat")], account.Named);
        Assert.Empty(starter.Specs);
    }

    sealed class ThrowingAccount : ILaunchAccount
    {
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<LaunchAccount> CheckTokenAsync(string name, string token, string? expectedLogin, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task A_named_token_check_that_throws_names_the_token_and_starts_nothing()
    {
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/work"] = "fake-work-pat" });

        var result = await Launcher(WithAccount("copilot", new(false, "work"), new AgentToken("work", "copilot", null)), account: new ThrowingAccount(), tokenStore: store).LaunchAsync(LaunchOf(), "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.StartsWith("could not check the account for token 'work'", result.Reason);
        Assert.DoesNotContain("fake-work-pat", result.Reason);
        Assert.Empty(starter.Specs);
    }

    // The workspace is isolated and a repository (#8449, #7183 CCR), so a refusal made after the worktree would leave one under wt.
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("nope")]
    [InlineData("claude-key")]
    public async Task A_Copilot_token_name_that_is_unknown_or_listed_for_another_agent_refuses_before_any_worktree_or_store_read(string name)
    {
        Git(f.Root, "init", "-q", "-b", "main", app);
        File.WriteAllText(Path.Combine(app, "README.md"), "hi\n");
        Git(app, "add", ".");
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "one");
        var account = new FakeAccount(LaunchAccount.Allowed("unused"));
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/" + name] = "fake-pat" });
        var config = WithAccount("copilot", new(false, name), new AgentToken("claude-key", "claude", null)) with { Workspaces = [new("App", app, true)] };

        var result = await Launcher(config, account: account, tokenStore: store).LaunchAsync(LaunchOf(), "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains($"token '{name}'", result.Reason);
        Assert.Contains("not a token listed for copilot", result.Reason);
        Assert.Empty(store.Reads);
        Assert.Empty(account.Named);
        Assert.Empty(starter.Specs);
        Assert.False(Directory.Exists(Path.Combine(f.Root, "wt")) && Directory.EnumerateFileSystemEntries(Path.Combine(f.Root, "wt")).Any());
    }

    // Q35 P1 on #9624: a token-shaped account name is never repeated in the refusal or written to host.log, only withheld.
    [Theory]
    [InlineData("ghp_0123456789abcdefghijklmnopqrstuvwxyzAB")]
    [InlineData("sk-short1")]
    public async Task A_token_shaped_account_name_is_withheld_from_the_refusal_and_the_host_log(string name)
    {
        var result = await Launcher(WithAccount("copilot", new(false, name)), account: new FakeAccount(LaunchAccount.Allowed("unused"))).LaunchAsync(LaunchOf(), "phone");
        Assert.Equal((LaunchOutcome.Refused, "copilot-account"), (result.Outcome, result.Code));
        Assert.Contains("(withheld: not a token name)", result.Reason);
        Assert.DoesNotContain(name, result.Reason);
        Assert.Contains(logged, l => l.Contains("reason=copilot-account cause=", StringComparison.Ordinal));
        Assert.DoesNotContain(logged, l => l.Contains(name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_token_shaped_token_name_is_withheld_from_the_refusal_and_host_log()
    {
        var pasted = "ghp_" + new string('a', 18) + new string('1', 18);
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/" + pasted] = "fake-pat" });

        var unknown = await Launcher(WithAccount("copilot", new(false, pasted)), account: new FakeAccount(LaunchAccount.Allowed("unused")), tokenStore: store).LaunchAsync(LaunchOf(), "phone");
        var unsaved = await Launcher(WithAccount("copilot", new(false, pasted), new AgentToken(pasted, "copilot", null)), account: new FakeAccount(LaunchAccount.Allowed("unused")), tokenStore: new FakeTokenStore([])).LaunchAsync(LaunchOf(), "phone");
        var broken = await Launcher(WithAccount("copilot", new(false, pasted), new AgentToken(pasted, "copilot", null)), account: new FakeAccount(LaunchAccount.Allowed("unused")), tokenStore: new ThrowingTokenStore()).LaunchAsync(LaunchOf(), "phone");

        Assert.All(new[] { unknown, unsaved, broken }, r => Assert.Equal(LaunchOutcome.Refused, r.Outcome));
        Assert.All(new[] { unknown, unsaved, broken }, r => Assert.DoesNotContain(pasted, r.Reason));
        Assert.DoesNotContain(logged, l => l.Contains(pasted));
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task A_Copilot_token_that_is_listed_but_not_saved_or_a_host_with_no_credential_store_refuses_and_starts_nothing()
    {
        var config = WithAccount("copilot", new(false, "work"), new AgentToken("work", "copilot", null));

        var unsaved = await Launcher(config, account: new FakeAccount(LaunchAccount.Allowed("unused")), tokenStore: new FakeTokenStore([])).LaunchAsync(LaunchOf(), "phone");
        var noStore = await Launcher(config, account: new FakeAccount(LaunchAccount.Allowed("unused"))).LaunchAsync(LaunchOf(), "phone");

        Assert.Contains("missing or not a valid token", unsaved.Reason);
        Assert.Contains("credential store", noStore.Reason);
        Assert.Equal(LaunchOutcome.Refused, unsaved.Outcome);
        Assert.Equal(LaunchOutcome.Refused, noStore.Outcome);
        Assert.Empty(starter.Specs);
    }

    sealed class ThrowingTokenStore : AgentBridge.Host.Core.Usage.ICredentialStore
    {
        public string? Read(string target) => throw new InvalidOperationException("store broke near fake-leaked-pat");
    }

    [Fact]
    public async Task A_token_store_that_throws_names_the_token_logs_no_value_and_starts_nothing()
    {
        var account = new FakeAccount(LaunchAccount.Allowed("unused"));
        var worktrees = Directory.Exists(f.Root) ? Directory.GetDirectories(f.Root, "*", SearchOption.AllDirectories).Length : 0;

        var result = await Launcher(WithAccount("copilot", new(false, "work"), new AgentToken("work", "copilot", null)), account: account, tokenStore: new ThrowingTokenStore()).LaunchAsync(LaunchOf(), "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.StartsWith("could not read token 'work'", result.Reason);
        Assert.DoesNotContain("fake-leaked-pat", result.Reason);
        Assert.DoesNotContain(logged, l => l.Contains("fake-leaked-pat"));
        Assert.Contains(logged, l => l.Contains("reading token 'work' failed: InvalidOperationException"));
        Assert.Empty(account.Named);
        Assert.Empty(starter.Specs);
        Assert.Equal(worktrees, Directory.Exists(f.Root) ? Directory.GetDirectories(f.Root, "*", SearchOption.AllDirectories).Length : 0);
    }

    [Fact]
    public async Task A_Copilot_login_source_skips_the_check_and_clears_every_token_override_in_the_child()
    {
        var account = new FakeAccount(LaunchAccount.Refuse("should not be asked"));
        await Launcher(WithAccount("copilot", AgentAccount.StoredLogin), account: account).LaunchAsync(LaunchOf(), "phone");
        var environment = Assert.Single(starter.Specs).Environment!;
        foreach (var name in new[] { "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" }) { Assert.True(environment.TryGetValue(name, out var v) && v is null, name); }
        Assert.Empty(account.Asked);
        Assert.Empty(account.Named);
    }

    [Fact]
    public async Task A_token_source_on_an_agent_other_than_Copilot_refuses_in_this_release()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/claude-key"] = "fake-pat" });

        var result = await Launcher(WithAccount("claude", new(false, "claude-key"), new AgentToken("claude-key", "claude", null)), account: new FakeAccount(LaunchAccount.Allowed("unused")), tokenStore: store).LaunchAsync(LaunchOf("claude"), "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("only Copilot and Agency take a token", result.Reason);
        Assert.Empty(store.Reads);
        Assert.Empty(starter.Specs);
    }

    // Owner, Dec 13 13:42: Agency wraps the Copilot CLI, so it takes the same account sources as copilot.
    [Theory]
    [InlineData("agency")]
    [InlineData("copilot")]
    public async Task An_Agency_named_token_listed_for_either_Copilot_launcher_is_checked_like_copilots_and_handed_to_the_child(string listedFor)
    {
        locator.Installed["agency"] = @"C:\fake\agency.exe";
        var account = new FakeAccount(LaunchAccount.Allowed("unused"));
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/work"] = "fake-work-pat" });

        var result = await Launcher(WithAccount("agency", new(false, "work"), new AgentToken("work", listedFor, null)), account: account, tokenStore: store).LaunchAsync(LaunchOf("agency"), "phone");

        Assert.NotEqual(LaunchOutcome.Refused, result.Outcome);
        Assert.Equal("fake-work-pat", Assert.Single(starter.Specs).Environment!["COPILOT_GITHUB_TOKEN"]);
        // With no expectedLogin, launch.copilotAccount ("octo-pat") applies to Agency as to copilot: a profile is not an account.
        Assert.Equal([("work", "fake-work-pat", (string?)"octo-pat")], account.Named);
        Assert.Empty(account.Asked);
    }

    [Fact]
    public async Task An_Agency_named_token_with_the_wrong_login_refuses_and_starts_nothing()
    {
        locator.Installed["agency"] = @"C:\fake\agency.exe";
        var account = new FakeAccount(LaunchAccount.Refuse("token 'work' belongs to danswett, not dswett"));
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/work"] = "fake-work-pat" });

        var result = await Launcher(WithAccount("agency", new(false, "work"), new AgentToken("work", "agency", "dswett")), account: account, tokenStore: store).LaunchAsync(LaunchOf("agency"), "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Equal([("work", "fake-work-pat", (string?)"dswett")], account.Named);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task An_Agency_login_source_clears_every_token_override_in_the_child()
    {
        locator.Installed["agency"] = @"C:\fake\agency.exe";
        await Launcher(WithAccount("agency", AgentAccount.StoredLogin), account: new FakeAccount(LaunchAccount.Refuse("never"))).LaunchAsync(LaunchOf("agency"), "phone");
        var environment = Assert.Single(starter.Specs).Environment!;
        foreach (var name in new[] { "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" }) { Assert.True(environment.TryGetValue(name, out var v) && v is null, name); }
    }

    // An explicit login on Claude or Codex clears the variables each reads ahead of its stored login, so an inherited API key
    // never bills instead; with no account set, nothing changes.
    [Theory]
    [InlineData("claude", true)]
    [InlineData("claude", false)]
    [InlineData("codex", true)]
    [InlineData("codex", false)]
    public async Task A_Claude_or_Codex_login_source_clears_its_api_key_overrides_in_the_child(string agent, bool explicitLogin)
    {
        locator.Installed[agent] = agent == "codex" ? @"C:\fake\codex.cmd" : @"C:\fake\claude.exe";
        var config = explicitLogin ? WithAccount(agent, AgentAccount.StoredLogin) : Config();
        await Launcher(config, account: new FakeAccount(LaunchAccount.Refuse("never"))).LaunchAsync(LaunchOf(agent) with { Prompt = "go" }, "phone");
        var environment = Assert.Single(starter.Specs).Environment!;
        var names = agent == "claude"
            ? new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY" }
            : new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN", "OPENAI_FEDERATION_RULE_ID", "OPENAI_IDENTITY_TOKEN_FILE",
                "OPENAI_IDENTITY_TOKEN_SOURCE", "OPENAI_SPIFFE_AUDIENCE", "OPENAI_SPIFFE_ID" };
        foreach (var name in names)
        {
            Assert.Equal(explicitLogin, environment.ContainsKey(name));
            if (explicitLogin) { Assert.Null(environment[name]); }
        }
        // Q16 on #10114: a configured provider's env_key would bill ahead of the stored login, so Codex is held to its built-in one.
        var args = string.Join(" ", starter.Specs[0].Arguments);
        Assert.Equal(explicitLogin && agent == "codex", args.Contains("-c model_provider=openai", StringComparison.Ordinal));
    }

    // Copilot review on #10114: -c overrides apply in order and --oss outranks them, so a provider switch in extraArgs is refused.
    [Theory]
    [InlineData("-c|model_provider=team")]
    [InlineData("--oss")]
    [InlineData("--local-provider|ollama")]
    public async Task A_Codex_login_source_refuses_extraArgs_that_switch_the_provider(string extras)
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        var config = Config(c => c with { Agents = new Dictionary<string, AgentConfig>(c.Agents) { ["codex"] = c.Agent("codex") with { Account = AgentAccount.StoredLogin, ExtraArgs = extras.Split('|') } } });
        var result = await Launcher(config, account: new FakeAccount(LaunchAccount.Refuse("never"))).LaunchAsync(LaunchOf("codex") with { Prompt = "go" }, "phone");
        Assert.Equal((LaunchOutcome.Refused, true), (result.Outcome, result.Reason?.Contains("provider") == true));
        Assert.Empty(starter.Specs);
    }

    // Q23 on #10114: Claude reads settings.json env and apiKeyHelper ahead of its stored login, so a login launch refuses them.
    [Theory]
    [InlineData("""{"env":{"ANTHROPIC_API_KEY":"x"}}""")]
    [InlineData("""{"apiKeyHelper":"x"}""")]
    [InlineData("{not json")]
    public async Task A_Claude_login_source_refuses_settings_that_bill_ahead_of_it(string settings)
    {
        Directory.CreateDirectory(f.ClaudeHome);
        File.WriteAllText(Path.Combine(f.ClaudeHome, "settings.json"), settings);
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var result = await Launcher(WithAccount("claude", AgentAccount.StoredLogin), account: new FakeAccount(LaunchAccount.Refuse("never"))).LaunchAsync(LaunchOf("claude") with { Prompt = "go" }, "phone");
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task A_Copilot_launch_hands_the_child_the_checked_token_and_leaves_GH_TOKEN_and_GITHUB_TOKEN_alone()
    {
        var account = new FakeAccount(LaunchAccount.Allowed("fake-pat-1518"));

        await Launcher(Config(c => c with { CopilotAccount = "octo-pat", CopilotAuth = CopilotAuth.Cli }), account: account).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

        var environment = Assert.Single(starter.Specs).Environment!;
        Assert.Equal("fake-pat-1518", environment["COPILOT_GITHUB_TOKEN"]);
        Assert.DoesNotContain("GH_TOKEN", environment.Keys);
        Assert.DoesNotContain("GITHUB_TOKEN", environment.Keys);
        Assert.Equal(["octo-pat"], account.Asked);
        Assert.Equal([CopilotAuth.Cli], account.Auths);
    }

    [Fact]
    public async Task A_Copilot_launch_the_account_check_refuses_starts_nothing_and_says_why()
    {
        var result = await Launcher(Config(), account: new FakeAccount(LaunchAccount.Refuse("octo has no premium interactions left"))).LaunchAsync(
            new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("no premium interactions", result.Reason);
        Assert.Empty(starter.Specs);
        // #9088: its own code, not the fleet's catch-all policy, and the host log says the cause.
        Assert.Equal("copilot-account", result.Code);
        Assert.Contains(logged, l => l.Contains("reason=copilot-account cause=octo has no premium interactions left", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Copilot_launch_with_no_account_checker_wired_is_refused_rather_than_left_to_a_stored_login()
    {
        var launcher = new LaunchService(new DeliveryGate(), source, probe, screens, starter, locator, new AgencyCatalog(agency), new LaunchServiceOptions { Time = clock, CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome, Config = Config(), PlatformSupported = true, IsSystemDirectory = _ => false });

        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(starter.Specs);
    }

    void OwnerMcp(params string[] names)
    {
        Directory.CreateDirectory(f.CopilotHome);
        File.WriteAllText(Path.Combine(f.CopilotHome, "mcp-config.json"), "{\"mcpServers\":{" + string.Join(",", names.Select(n => $"\"{n}\":{{\"command\":\"fake\"}}")) + "}}");
    }

    static string[] Denied(IReadOnlyList<string> args) => [.. args.Select((a, i) => (a, i)).Where(x => x.a == "--disable-mcp-server").Select(x => args[x.i + 1])];

    [Fact]
    public async Task A_launch_with_a_role_disables_every_owner_server_the_role_does_not_list_and_the_built_ins()
    {
        OwnerMcp("alpha", "beta", "gamma");
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Role = "review" };

        await Launcher(Config(c => c with { WorkerMcp = new Dictionary<string, IReadOnlyList<string>> { ["review"] = ["beta"] } })).LaunchAsync(request, "phone");

        var args = Assert.Single(starter.Specs).Arguments;
        Assert.Equal(["alpha", "gamma"], Denied(args));
        Assert.Contains("--disable-builtin-mcps", args);
    }

    [Fact]
    public async Task A_role_that_lists_a_built_in_keeps_it()
    {
        OwnerMcp("alpha");
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Role = "ops" };

        await Launcher(Config(c => c with { WorkerMcp = new Dictionary<string, IReadOnlyList<string>> { ["ops"] = ["github-mcp-server"] } })).LaunchAsync(request, "phone");

        var args = Assert.Single(starter.Specs).Arguments;
        Assert.DoesNotContain("--disable-builtin-mcps", args);
        Assert.Equal(["alpha", "githubiq"], Denied(args));
    }

    [Theory]
    [InlineData("review-2")]
    [InlineData("default")]
    public async Task A_role_not_in_the_map_gets_no_servers_and_a_similar_role_name_is_not_matched(string role)
    {
        OwnerMcp("alpha");
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Role = role };

        Assert.Null(LaunchProtocol.Check(request));
        await Launcher(Config(c => c with { WorkerMcp = new Dictionary<string, IReadOnlyList<string>> { ["review"] = ["alpha"] } })).LaunchAsync(request, "phone");

        var args = Assert.Single(starter.Specs).Arguments;
        Assert.Equal(["alpha"], Denied(args));
        Assert.Contains("--disable-builtin-mcps", args);
    }

    [Fact]
    public async Task A_worker_for_any_role_keeps_the_slipgates_messaging_server_so_it_can_send_and_reply()
    {
        OwnerMcp("alpha", "slipgates");
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Role = "default" };

        await Launcher(Config(c => c with { WorkerMcp = new Dictionary<string, IReadOnlyList<string>> { ["default"] = [] } })).LaunchAsync(request, "phone");

        var args = Assert.Single(starter.Specs).Arguments;
        Assert.Equal(["alpha"], Denied(args));
    }

    [Fact]
    public async Task A_launch_without_a_role_keeps_the_owner_s_MCP_servers()
    {
        OwnerMcp("alpha");

        await Launcher(Config(c => c with { WorkerMcp = new Dictionary<string, IReadOnlyList<string>> { ["review"] = [] } })).LaunchAsync(
            new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

        var args = Assert.Single(starter.Specs).Arguments;
        Assert.DoesNotContain("--disable-mcp-server", args);
        Assert.DoesNotContain("--disable-builtin-mcps", args);
    }

    [Fact]
    public async Task The_owner_s_server_list_is_read_again_at_every_launch_and_the_log_holds_counts_only()
    {
        var launcher = Launcher(Config());
        OwnerMcp("first-secret-name");
        await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Role = "review" }, "phone");
        OwnerMcp("second-secret-name");
        await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Role = "review" }, "phone");

        Assert.Equal(["first-secret-name"], Denied(starter.Specs[0].Arguments));
        Assert.Equal(["second-secret-name"], Denied(starter.Specs[1].Arguments));
        Assert.DoesNotContain(logged, l => l.Contains("secret-name"));
    }

    [Fact]
    public async Task A_role_launch_whose_server_list_cannot_be_read_is_refused_and_starts_nothing()
    {
        Directory.CreateDirectory(f.CopilotHome);
        File.WriteAllText(Path.Combine(f.CopilotHome, "mcp-config.json"), "{ not json");

        var result = await Launcher(Config()).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Role = "review" }, "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task A_role_does_not_change_an_Agency_launch()
    {
        OwnerMcp("alpha");
        locator.Installed["agency"] = @"C:\fake\agency.exe";

        await Launcher(Config()).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "agency", Workspace = "App", Role = "review" }, "phone");

        Assert.DoesNotContain("--disable-mcp-server", Assert.Single(starter.Specs).Arguments);
    }

    [Fact]
    public async Task A_Claude_launch_is_not_asked_about_a_Copilot_account()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var account = new FakeAccount(LaunchAccount.Refuse("never"));

        await Launcher(Config(), account: account).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "claude", Workspace = "App" }, "phone");

        Assert.Empty(account.Asked);
        Assert.DoesNotContain("COPILOT_GITHUB_TOKEN", Assert.Single(starter.Specs).Environment!.Keys);
    }

    // Owner P0, Dec 13 19:33: a profile is not an account. Agency wraps the Copilot CLI, so it is checked against and handed the
    // same configured account as copilot, whatever profile is chosen, and a wrong account refuses it too.
    [Fact]
    public async Task An_Agency_launch_gets_the_configured_Copilot_account_whatever_its_profile()
    {
        locator.Installed["agency"] = @"C:\fake\agency.exe";
        agency.Profiles = "Profiles:\n  fleet-base\n    MCPs: none\n";
        var account = new FakeAccount(LaunchAccount.Allowed("fake-pat-1518"));

        var result = await Launcher(Config(c => c with { CopilotAccount = "octo-pat" }), account: account).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "agency", Workspace = "App", Profile = "fleet-base" }, "phone");

        Assert.NotEqual(LaunchOutcome.Refused, result.Outcome);

        Assert.Equal(["octo-pat"], account.Asked);
        Assert.Equal("fake-pat-1518", Assert.Single(starter.Specs).Environment!["COPILOT_GITHUB_TOKEN"]);

        var wrong = new FakeAccount(LaunchAccount.Refuse("COPILOT_GITHUB_TOKEN belongs to someone-else"));
        var refused = await Launcher(Config(), account: wrong).LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "agency", Workspace = "App" }, "phone");
        Assert.Equal(LaunchOutcome.Refused, refused.Outcome);
        Assert.Single(starter.Specs);
    }

    [Fact]
    public async Task A_launch_keeps_matching_profile_homes_inherited_without_relocating_Claude_s_account_file()
    {
        var defaults = SessionSourceOptions.ForCurrentUser();
        var homes = new IntakeState.AgentHomes(defaults.CopilotHome, defaults.ClaudeHome, defaults.CodexHome);
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), homes: homes);

        await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "claude", Prompt = "go" }, "fixture");

        var environment = Assert.Single(starter.Specs).Environment!;
        Assert.False(environment.ContainsKey("COPILOT_HOME"));
        Assert.False(environment.ContainsKey("CLAUDE_CONFIG_DIR"));
        Assert.False(environment.ContainsKey("CODEX_HOME"));
        Assert.False(string.IsNullOrEmpty(environment[Launchers.SessionVariable]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task A_restarted_launch_keeps_the_saved_Claude_configuration_mode_even_when_home_paths_match(bool? explicitConfigDir)
    {
        var defaults = SessionSourceOptions.ForCurrentUser();
        var profile = Path.Combine(f.Root, "saved-mode-profile");
        new IntakeState(Path.Combine(profile, "runtime"), profile, "fixture", DateTimeOffset.UtcNow)
        {
            Standalone = true,
            Homes = new(defaults.CopilotHome, defaults.ClaudeHome, defaults.CodexHome) { ClaudeConfigDirExplicit = explicitConfigDir },
        }.Save(profile);
        var saved = IntakeState.Load(profile).State!.Homes!;
        Assert.Equal(explicitConfigDir, saved.ClaudeConfigDirExplicit);
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        starter.Registers = false;
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), homes: saved);

        await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "claude", Prompt = "go" }, "fixture");

        var environment = Assert.Single(starter.Specs).Environment!;
        if (explicitConfigDir is true) { Assert.Equal(saved.Claude, environment["CLAUDE_CONFIG_DIR"]); }
        else if (explicitConfigDir is false) { Assert.Null(environment["CLAUDE_CONFIG_DIR"]); }
        else { Assert.False(environment.ContainsKey("CLAUDE_CONFIG_DIR")); }
    }

    [Fact]
    public async Task Hello_offers_launching_only_while_agent_ha_bridge_is_not_running_and_the_host_can_start_agents_here()
    {
        var ch = await OpenAsync();
        Assert.Contains(LaunchProtocol.Capability, await CapabilitiesAsync(ch));

        probe.Reason = "agent-ha-bridge is running for this user";
        Assert.DoesNotContain(LaunchProtocol.Capability, await CapabilitiesAsync(ch));
        probe.Reason = null;

        starter.Unavailable_ = "the host is running as administrator";
        Assert.DoesNotContain(LaunchProtocol.Capability, await CapabilitiesAsync(ch));
        starter.Unavailable_ = null;

        Serve(Config(c => c with { Enabled = false }));
        Assert.DoesNotContain(LaunchProtocol.Capability, await CapabilitiesAsync(ch));
    }

    [Fact]
    public async Task The_options_list_installed_agents_approved_workspaces_and_only_resumable_sessions_in_them()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        Resumable("11111111-1111-4111-8111-111111111111", app, "Fix the flaky test");
        Resumable("22222222-2222-4222-8222-222222222222", elsewhere, "Somewhere nobody approved");
        // Running now: never offered, since two agents on one transcript would corrupt it.
        Resumable("33333333-3333-4333-8333-333333333333", api, "Still running");
        Live("33333333-3333-4333-8333-333333333333", 900);
        Serve(Config(c => c with { Agents = new Dictionary<string, AgentConfig> { ["copilot"] = new() { Model = "gpt-6.1-sol" } } }));
        var ch = await OpenAsync();
        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });

        Assert.Equal(["copilot", "claude"], options.GetProperty("agents").EnumerateArray().Select(a => a.GetProperty("id").GetString()));
        var copilot = options.GetProperty("agents")[0];
        Assert.Equal(["gpt-6.1-sol", "auto"], copilot.GetProperty("models").EnumerateArray().Select(m => m.GetString()));
        Assert.Contains("xhigh", copilot.GetProperty("efforts").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("gpt-6.1-sol", copilot.GetProperty("defaults").GetProperty("model").GetString());
        Assert.Equal(["App", "API"], options.GetProperty("workspaces").EnumerateArray().Select(w => w.GetProperty("label").GetString()));
        var resumable = Assert.Single(options.GetProperty("resumable").EnumerateArray());
        Assert.Equal(("11111111-1111-4111-8111-111111111111", "copilot", "Fix the flaky test - app", "App"),
            (resumable.GetProperty("id").GetString(), resumable.GetProperty("launcher").GetString(), resumable.GetProperty("title").GetString(), resumable.GetProperty("workspace").GetString()));
        Assert.Equal(("copilot", "App", "ask"), (options.GetProperty("defaults").GetProperty("agent").GetString(), options.GetProperty("defaults").GetProperty("workspace").GetString(), options.GetProperty("defaults").GetProperty("permissions").GetString()));
    }

    // Found by the shadow comparison (#40): approving ~\repos offered every session in every
    // repository under it, where agent-ha-bridge resumes only a session that ran in an
    // approved folder itself (Test-BridgeWorkspacePathApproved).
    [Fact]
    public async Task A_session_is_resumable_only_from_an_approved_folder_itself_not_one_below_it()
    {
        var below = Directory.CreateDirectory(Path.Combine(app, "src")).FullName;
        Resumable("11111111-1111-4111-8111-111111111111", app, "At the top");
        Resumable("66666666-6666-4666-8666-666666666666", below, "Further down");
        var ch = await OpenAsync();

        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });

        Assert.Equal(["At the top - app"], options.GetProperty("resumable").EnumerateArray().Select(r => r.GetProperty("title").GetString()));
        Assert.Equal("refused", (await LaunchAsync(ch, new { resume = "66666666-6666-4666-8666-666666666666" })).Outcome_);
        Assert.Empty(starter.Specs);
    }

    // Found by the shadow comparison (#40): a Claude session in a folder nobody approved put
    // "Copilot: " on every label of a list that offers only Copilot sessions, where
    // agent-ha-bridge names the agent only when what it could offer is of more than one kind.
    [Fact]
    public async Task Resumable_sessions_name_their_agent_only_when_the_approved_folders_hold_more_than_one_kind()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        Resumable("11111111-1111-4111-8111-111111111111", app, "Fix the flaky test");
        ClaudeResumable("44444444-4444-4444-8444-444444444444", elsewhere, "Somewhere nobody approved");
        var ch = await OpenAsync();

        string[] Titles(JsonElement options) => [.. options.GetProperty("resumable").EnumerateArray().Select(r => r.GetProperty("title").GetString()!)];
        Assert.Equal(["Fix the flaky test - app"], Titles(await RequestAsync(ch, LaunchProtocol.Options, new { })));

        ClaudeResumable("55555555-5555-4555-8555-555555555555", api, "Plan the release");
        // A fresh service: each keeps what it read of the stores for a minute.
        Serve(Config());
        Assert.Equal(["Claude: Plan the release - api", "Copilot: Fix the flaky test - app"], Titles(await RequestAsync(ch, LaunchProtocol.Options, new { })).Order());
    }

    // Found by the shadow comparison (#40): agent-ha-bridge tells repeated labels apart before it
    // leaves out the running sessions, ignoring case, so an older namesake of a running session
    // carries its id there even though the running one is not offered.
    [Fact]
    public async Task A_resumable_session_named_like_a_newer_or_running_one_carries_its_id_as_agent_ha_bridge_labels_it()
    {
        Resumable("11111111-1111-4111-8111-111111111111", app, "Fix the login page", DateTimeOffset.UtcNow.AddDays(-1));
        Resumable("22222222-2222-4222-8222-222222222222", app, "FIX THE LOGIN PAGE", DateTimeOffset.UtcNow.AddDays(-2));
        // Running, and the newest: its own record names it as the others are named.
        Live("33333333-3333-4333-8333-333333333333", 900);
        Resumable("33333333-3333-4333-8333-333333333333", app, "Fix the login page");
        var ch = await OpenAsync();

        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });

        Assert.Equal(["Fix the login page - app (11111111)", "FIX THE LOGIN PAGE - app (22222222)"],
            options.GetProperty("resumable").EnumerateArray().Select(r => r.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task A_new_session_starts_in_its_workspace_with_the_whole_prompt_and_the_answer_names_the_session_it_became()
    {
        var ch = await OpenAsync();
        var prompt = "Read the design doc,\nthen open a PR — “carefully” & quickly. 🚀 " + new string('x', 4000);
        var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "API", prompt });

        Assert.Equal("started", o.Outcome_);
        var spec = Assert.Single(starter.Specs);
        Assert.Equal((@"C:\fake\copilot.exe", api), (spec.Executable, spec.WorkingDirectory));
        Assert.Equal(["--session-id", o.Session!, "--banner", "-i", LaunchProtocol.Flatten(prompt)], spec.Arguments);
        // Everything it runs knows it is inside a launched session, and so may not manage the host.
        Assert.Equal(o.Session, spec.Environment![Launchers.SessionVariable]);
        Assert.True(Guid.TryParseExact(o.Session, "D", out _));
        Assert.NotNull(source.Get(o.Session!));
        Assert.Equal(("copilot", "API", api, "ask"), (o.Launched.GetProperty("agent").GetString(), o.Launched.GetProperty("workspace").GetString(), o.Launched.GetProperty("cwd").GetString(), o.Launched.GetProperty("permissions").GetString()));
        Assert.Empty(screens.Typed);
    }

    // 2026-12-10: Copilot started in ~/repos listed every repository's AGENTS.md and CLAUDE.md, and
    // with about 2,200 of them every turn of every new session failed for want of context.
    [Fact]
    public async Task A_copilot_session_launched_into_a_folder_of_repositories_starts_in_an_empty_folder_inside_it_and_resumes_there()
    {
        Directory.CreateDirectory(Path.Combine(api, "one", ".git"));
        Directory.CreateDirectory(Path.Combine(app, ".git"));
        Directory.CreateDirectory(Path.Combine(app, "vendored", ".git"));
        var ch = await OpenAsync();

        var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "API", prompt = "hello" });

        var start = Path.Combine(api, ".agent-bridge-workspace");
        Assert.Equal(("started", start), (o.Outcome_, starter.Specs[0].WorkingDirectory));
        Assert.Equal(("API", start), (o.Launched.GetProperty("workspace").GetString(), o.Launched.GetProperty("cwd").GetString()));
        Assert.Empty(Directory.EnumerateFileSystemEntries(start));
        // A workspace that is itself a repository starts in itself, whatever it holds.
        Assert.Equal("started", (await LaunchAsync(ch, new { agent = "copilot", workspace = "App", prompt = "hello" })).Outcome_);
        Assert.Equal(app, starter.Specs[1].WorkingDirectory);

        const string Id = "77777777-7777-4777-8777-777777777777";
        Resumable(Id, start, "Started in the start folder");
        Serve(Config());
        var resumable = (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("resumable").EnumerateArray()
            .Single(r => r.GetProperty("id").GetString() == Id);
        Assert.Equal("API", resumable.GetProperty("workspace").GetString());
        Assert.Equal("started", (await LaunchAsync(ch, new { resume = Id })).Outcome_);
        Assert.Equal(start, starter.Specs[2].WorkingDirectory);
    }

    // #780: the host's restore record keeps what a launch started a session with, so restoring it
    // after a reboot resumes it as it was launched.
    [Fact]
    public async Task A_started_session_is_told_to_the_restore_record_with_what_it_was_launched_with()
    {
        var launcher = Launcher(Config(c => c with { Permissions = LaunchConfig.Default.Permissions }));
        var told = new List<(string Id, LaunchedWith Launched)>();
        launcher.SessionStarted += (id, launched) => { lock (told) { told.Add((id, launched)); } };
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: launcher).HandleAsync;
        var ch = await OpenAsync();

        var o = await LaunchAsync(ch, new { agent = "copilot", workspace = "API", prompt = "go" });

        Assert.Equal("started", o.Outcome_);
        var (id, launched) = Assert.Single(told);
        Assert.Equal((o.Session, "copilot", "API", "allowAll"), (id, launched.Agent, launched.Workspace, launched.Permissions));
    }

    // Session watch S1b (#4262): the owner is the AUTHENTICATED principal of the launch call, told once per session, never a request field.
    [Fact]
    public async Task A_started_session_is_told_to_the_owner_record_with_the_principal_that_launched_it()
    {
        var launcher = Launcher(Config());
        var owned = new List<(string Session, string Principal)>();
        launcher.SessionOwned += (session, principal) => { lock (owned) { owned.Add((session, principal)); } };

        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal((result.Session, "phone"), Assert.Single(owned));
    }

    // #780 Host B: a restore is a resume through the same path as one from Launch, with nothing typed
    // (so the session opens idle), found past the resume list's length, with what the machine no
    // longer offers left to its defaults, and never Allow all for a session started by hand, whatever
    // the machine's default.
    [Fact]
    public async Task A_restore_resumes_idle_with_no_prompt_and_never_gives_a_session_started_by_hand_allow_all()
    {
        const string Hand = "77777777-7777-4777-8777-777777777777";
        const string Ours = "78787878-7878-4878-8878-787878787878";
        Resumable(Hand, app, "By hand");
        Resumable(Ours, app, "Launched here");
        var launcher = Launcher(Config(c => c with { Permissions = LaunchProtocol.AllowAll, ResumeCount = 0 }));

        var hand = await launcher.ResumeAsync(new ResumeAsk(Hand, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal));
        var ours = await launcher.ResumeAsync(new ResumeAsk(Ours, AgentKind.Copilot,
            new RestoreLaunch("copilot", "App", null, null, "gpt-9-retired", null, null, LaunchProtocol.AllowAll), RestoreRecorder.RestorePrincipal));

        Assert.Equal((LaunchOutcome.Started, Hand), (hand.Outcome, hand.Session));
        Assert.Equal(["--session-id", Hand, "--banner"], starter.Specs[0].Arguments);
        Assert.Equal(LaunchProtocol.Ask, hand.Launched!.Permissions);
        Assert.Equal((LaunchOutcome.Started, Ours), (ours.Outcome, ours.Session));
        Assert.Equal(["--session-id", Ours, "--banner", "--allow-all"], starter.Specs[1].Arguments);
        Assert.Empty(screens.Typed);
        // Live now: a second restore is refused, as a second resume from Launch is.
        Assert.Equal(LaunchOutcome.Refused, (await launcher.ResumeAsync(new ResumeAsk(Hand, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal))).Outcome);
        Assert.Equal(2, starter.Specs.Count);

        // Copilot on #837: extra arguments from the config that carry a prompt (-i) would make the
        // restore submit one. Refused by the prompt-flag check before anything starts, and it stays
        // offered for Launch.
        const string Prompted = "76767676-7676-4676-8676-767676767676";
        Resumable(Prompted, app, "Extra prompt");
        var prompted = await Launcher(Config(c => c with
        {
            ResumeCount = 0,
            Agents = new Dictionary<string, AgentConfig> { ["copilot"] = new() { ExtraArgs = ["-i", "continue the work"] } },
        })).ResumeAsync(new ResumeAsk(Prompted, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal));
        Assert.Equal(LaunchOutcome.Refused, prompted.Outcome);
        Assert.Contains("extraArgs", prompted.Reason, StringComparison.Ordinal);
        Assert.Equal(2, starter.Specs.Count);
    }

    // Engineering's ruling on #837 (r4487705409): a restore passes on only options on the agent's
    // allowlist, each value in its expected form. --allow-all would give a session started by hand,
    // restored asking permission, Allow all it never had; Claude takes a bare argument as its prompt;
    // -- puts what follows past the options; a value that is not a path could be read as a prompt. Each
    // is refused, nothing starts, and the reason (logged) names the option, never a value. --add-dir
    // with a full path (Copilot's own --help) is passed on.
    [Fact]
    public async Task A_restore_passes_on_only_allowlisted_options_with_values_in_their_expected_form_and_says_which_by_name()
    {
        const string Widened = "75757575-7575-4575-8575-757575757575";
        const string Talk = "74747474-7474-4474-8474-747474747474";
        const string Unknown = "73737373-7373-4373-8373-737373737373";
        const string Separated = "72727272-7272-4272-8272-727272727272";
        const string Worded = "71717171-7171-4171-8171-717171717171";
        const string Good = "70707070-7070-4070-8070-707070707070";
        const string Prompt = "carry on where you left off";
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        foreach (var id in new[] { Widened, Unknown, Separated, Worded, Good }) { Resumable(id, app, "By hand"); }
        ClaudeResumable(Talk, app, "Plan the release");
        var folder = Path.Combine(Path.GetTempPath(), "notes");
        Task<LaunchResult> Restore(string id, AgentKind agent, string launcher, params string[] extras) =>
            Launcher(Config(c => c with
            {
                Permissions = LaunchProtocol.Ask,
                ResumeCount = 0,
                Agents = new Dictionary<string, AgentConfig> { [launcher] = new() { ExtraArgs = extras } },
            })).ResumeAsync(new ResumeAsk(id, agent, null, RestoreRecorder.RestorePrincipal));

        var widened = await Restore(Widened, AgentKind.Copilot, "copilot", "--allow-all");
        var positional = await Restore(Talk, AgentKind.Claude, "claude", Prompt);
        var unknown = await Restore(Unknown, AgentKind.Copilot, "copilot", "--yolo");
        var separated = await Restore(Separated, AgentKind.Copilot, "copilot", "--", Prompt);
        var worded = await Restore(Worded, AgentKind.Copilot, "copilot", "--add-dir", Prompt);

        Assert.All(new[] { widened, positional, unknown, separated, worded }, r => Assert.Equal(LaunchOutcome.Refused, r.Outcome));
        Assert.Contains("the option --allow-all", widened.Reason, StringComparison.Ordinal);
        Assert.Contains("a positional argument", positional.Reason, StringComparison.Ordinal);
        Assert.Contains("the option --yolo", unknown.Reason, StringComparison.Ordinal);
        Assert.Contains("the -- separator", separated.Reason, StringComparison.Ordinal);
        Assert.Contains("a value for --add-dir", worded.Reason, StringComparison.Ordinal);
        Assert.All(new[] { positional, separated, worded }, r => Assert.DoesNotContain(Prompt, r.Reason, StringComparison.Ordinal));
        Assert.Empty(starter.Specs);

        var good = await Restore(Good, AgentKind.Copilot, "copilot", "--add-dir", folder);
        Assert.Equal((LaunchOutcome.Started, Good), (good.Outcome, good.Session));
        Assert.Equal(["--session-id", Good, "--banner", "--add-dir", folder], Assert.Single(starter.Specs).Arguments);
    }

    [Fact]
    public async Task A_restore_starts_nothing_while_agent_ha_bridge_runs_or_launching_is_off()
    {
        const string Id = "79797979-7979-4979-8979-797979797979";
        Resumable(Id, app, "Waiting");
        probe.Reason = "agent-ha-bridge is running for this user";
        var g5 = await Launcher(Config()).ResumeAsync(new ResumeAsk(Id, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal));
        probe.Reason = null;
        var off = await Launcher(Config(c => c with { Enabled = false })).ResumeAsync(new ResumeAsk(Id, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal));

        Assert.Equal((LaunchOutcome.Refused, "agent-ha-bridge is running for this user"), (g5.Outcome, g5.Reason));
        Assert.Equal(LaunchOutcome.Refused, off.Outcome);
        Assert.Empty(starter.Specs);
    }

    // The host stopping (or a caller withdrawing) before the agent is started: nothing is started,
    // and the restore is refused, so its stamp is taken back.
    [Fact]
    public async Task A_restore_withdrawn_before_its_launch_starts_nothing()
    {
        const string Id = "7d7d7d7d-7d7d-4d7d-8d7d-7d7d7d7d7d7d";
        Resumable(Id, app, "Stopping");
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();

        var o = await Launcher(Config()).ResumeAsync(new ResumeAsk(Id, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal), stopping.Token);

        Assert.Equal(LaunchOutcome.Refused, o.Outcome);
        Assert.Empty(starter.Specs);
    }

    // A restore whose Copilot registers and then asks whether to trust its folder: replies are held
    // while it asks (Enter would answer it), and let through once its window is seen ready.
    [Fact]
    public async Task A_reply_is_held_while_a_restored_Copilot_asks_whether_to_trust_its_folder()
    {
        const string Id = "7e7e7e7e-7e7e-4e7e-8e7e-7e7e7e7e7e7e";
        Resumable(Id, app, "At trust");
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?", "❯ 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];
        var launcher = Launcher(Config());

        var o = await launcher.ResumeAsync(new ResumeAsk(Id, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal));

        Assert.Equal(LaunchOutcome.Unconfirmed, o.Outcome);
        Assert.Equal("Copilot is asking whether to trust its folder, and a reply would answer it. Answer it on that machine", launcher.HeldForReply(Id));
        Assert.Null(launcher.HeldForReply("7f7f7f7f-7f7f-4f7f-8f7f-7f7f7f7f7f7f"));
        Assert.Empty(screens.Typed);
        screens.Rows = CopilotReady;
        await WaitAsync(() => Task.FromResult(launcher.HeldForReply(Id) is null));
    }

    // Followed no longer (its window never seen ready), the agent still running: replies stay held,
    // until a turn has run there, which a person got past the question to give.
    [Fact]
    public async Task A_reply_stays_held_after_following_ends_unready_until_a_turn_runs_at_the_machine()
    {
        const string Id = "7e7e7e7e-7e7e-4e7e-8e7e-7e7e7e7e7e7f";
        Resumable(Id, app, "Left at trust");
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?", "❯ 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];
        var launcher = Launcher(Config(), follow: TimeSpan.FromSeconds(1));

        Assert.Equal(LaunchOutcome.Unconfirmed, (await launcher.ResumeAsync(new ResumeAsk(Id, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal))).Outcome);
        await WaitWhileClockRunsAsync(() => Task.FromResult(logged.Any(l => l.Contains("wait for its own transcript activity", StringComparison.Ordinal))));
        Assert.NotNull(launcher.HeldForReply(Id));

        Fixture.Append(Path.Combine(f.CopilotHome, "session-state", Id, "events.jsonl"),
            Copilot.User("trusted it, then this", 1).Replace(Copilot.At(1), DateTimeOffset.UtcNow.ToString("O")), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        await source.RefreshAsync();
        Assert.Null(launcher.HeldForReply(Id));
    }

    // #855 L1: a new CLI's session.resume ends the killed turn, which counts a turn, with nobody having
    // typed: replies stay held. Activity after this process started lets them through.
    [Fact]
    public async Task A_resume_that_ends_a_killed_turn_does_not_lift_the_hold_but_a_prompt_typed_at_the_machine_does()
    {
        const string Id = "7e7e7e7e-7e7e-4e7e-8e7e-7e7e7e7e7e80";
        Resumable(Id, app, "Killed mid-turn");
        var events = Path.Combine(f.CopilotHome, "session-state", Id, "events.jsonl");
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?", "❯ 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];
        var launcher = Launcher(Config(), follow: TimeSpan.FromSeconds(1));

        Assert.Equal(LaunchOutcome.Unconfirmed, (await launcher.ResumeAsync(new ResumeAsk(Id, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal))).Outcome);
        await WaitWhileClockRunsAsync(() => Task.FromResult(logged.Any(l => l.Contains("wait for its own transcript activity", StringComparison.Ordinal))));
        Fixture.Append(events, Copilot.Event("session.resume", new { }, 30));
        await source.RefreshAsync();
        Assert.NotNull(launcher.HeldForReply(Id));

        // A prompt and the turn it starts, not yet ended: the turn count is the same as before.
        Fixture.Append(events, Copilot.User("trusted it, then this", 40).Replace(Copilot.At(40), DateTimeOffset.UtcNow.ToString("O")), Copilot.TurnStart(41));
        await source.RefreshAsync();
        Assert.Null(launcher.HeldForReply(Id));
    }

    // A launcher that hands its session on and exits (#780): with following ended unready, replies stay
    // held while the process it handed the session to runs, and go through once that has gone.
    [Fact]
    public async Task A_reply_stays_held_after_following_ends_unready_while_the_process_a_launcher_handed_on_to_runs()
    {
        starter.ExitsAtOnce = true;
        starter.HandsOn = true;
        // Only the session's own window can be read; the launcher's went with it.
        screens.Unreadable = pid => starter.Pids.Contains(pid);
        screens.Rows = ["Confirm folder trust", "Do you trust the files in this folder?", "❯ 1. Yes"];
        var launcher = Launcher(Config(), follow: TimeSpan.FromSeconds(1));

        var o = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, o.Outcome);
        var id = o.Session!;
        await WaitAsync(() => Task.FromResult(launcher.HeldForReply(id) is not null));

        // Following may end after this exit and read the session's process from the source as it last
        // looked: look again on each wait, so a slow runner cannot leave the hold on a gone process.
        starter.Exit(starter.Pids[0] + 3000);
        await WaitAsync(async () => { await source.RefreshAsync(); return launcher.HeldForReply(id) is null; });
        Assert.Empty(screens.Typed);
    }

    // Session c77c98a8 (Dec 12): a Copilot window first seen ready only after ReadyWait was still drawing its start, and a reply typed at
    // that moment was cut partway by the next redraw and left in the box, holding every later message. Replies to such a launch wait
    // LateReadySettle after it shows ready; nothing is typed meanwhile.
    [Fact]
    public async Task A_reply_waits_for_a_Copilot_window_seen_ready_late_to_settle()
    {
        screens.Rows = null;
        var launcher = Launcher(Config(), readyWait: TimeSpan.FromMilliseconds(50));
        var o = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, o.Outcome);
        var id = o.Session!;
        await WaitWhileClockRunsAsync(() => Task.FromResult(logged.Any(l => l.Contains("but its window was not seen ready within", StringComparison.Ordinal))));
        screens.Rows = CopilotReady;
        await WaitWhileClockRunsAsync(() => Task.FromResult(logged.Any(l => l.Contains($"registered as session {id[..8]} after", StringComparison.Ordinal))));
        clock.Freeze();

        Assert.Equal(FirstReplyWords.StillStarting("Copilot", false), launcher.HeldForReply(id));
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.NotNull(launcher.HeldForReply(id));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(launcher.HeldForReply(id));
        Assert.Empty(screens.Typed);
    }

    // Session c1ed40b3 (Dec 12): a Copilot window never seen ready released its hold the moment its first turn showed in the
    // transcript, and the reply typed into that turn was never recorded. With no question seen, that release settles too.
    [Fact]
    public async Task A_reply_waits_to_settle_when_a_never_seen_ready_Copilot_first_shows_a_turn()
    {
        screens.Rows = null;
        var launcher = Launcher(Config(), readyWait: TimeSpan.FromMilliseconds(50));
        var o = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, o.Outcome);
        var id = o.Session!;
        await WaitWhileClockRunsAsync(() => Task.FromResult(logged.Any(l => l.Contains("but its window was not seen ready within", StringComparison.Ordinal))));
        Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"),
            Copilot.User("the launch prompt", 1).Replace(Copilot.At(1), DateTimeOffset.UtcNow.ToString("O")), Copilot.TurnStart(2));
        await source.RefreshAsync();
        clock.Freeze();

        Assert.Equal(FirstReplyWords.StillStarting("Copilot", false), launcher.HeldForReply(id));
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.NotNull(launcher.HeldForReply(id));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(launcher.HeldForReply(id));
        Assert.Empty(screens.Typed);
    }

    // #7036 review P1: every overlapping look while the first turn releases the hold (pending removed, status published) still
    // finds it held: the settle replaces the pending hold in the same lock, and a look that loses the release reads it again.
    [Fact]
    public async Task An_overlapping_look_never_finds_a_never_seen_ready_launch_unheld_while_its_first_turn_releases_it()
    {
        screens.Rows = null;
        var peek = new PeekClock(clock);
        var launcher = Launcher(Config(), readyWait: TimeSpan.FromMilliseconds(50), time: peek);
        var o = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture");
        var id = o.Session!;
        await WaitWhileClockRunsAsync(() => Task.FromResult(logged.Any(l => l.Contains("but its window was not seen ready within", StringComparison.Ordinal))));
        Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"),
            Copilot.User("the launch prompt", 1).Replace(Copilot.At(1), DateTimeOffset.UtcNow.ToString("O")), Copilot.TurnStart(2));
        await source.RefreshAsync();
        clock.Freeze();
        List<string?> seen = [];
        peek.Arm(() => seen.Add(launcher.HeldForReply(id)));
        var released = launcher.HeldForReply(id);
        peek.Arm(null);
        Assert.NotEmpty(seen);
        Assert.All(seen.Append(released), hold => Assert.Equal(FirstReplyWords.StillStarting("Copilot", false), hold));
        Assert.Empty(screens.Typed);
    }

    // #7036 review P2: the same settle once following has ended unready (neverReady); a startup question's contrast is
    // A_reply_stays_held_after_following_ends_unready_until_a_turn_runs_at_the_machine, which still releases at once.
    [Fact]
    public async Task A_never_seen_ready_launch_settles_when_its_first_turn_shows_after_following_ended()
    {
        screens.Rows = null;
        var launcher = Launcher(Config(), readyWait: TimeSpan.FromMilliseconds(50), follow: TimeSpan.FromSeconds(1));
        var id = (await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture")).Session!;
        await WaitWhileClockRunsAsync(() => Task.FromResult(logged.Any(l => l.Contains("wait for its own transcript activity", StringComparison.Ordinal))));
        Assert.Equal(FirstReplyWords.NotSeenReady("Copilot"), launcher.HeldForReply(id));
        Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"),
            Copilot.User("the launch prompt", 1).Replace(Copilot.At(1), DateTimeOffset.UtcNow.ToString("O")), Copilot.TurnStart(2));
        await source.RefreshAsync();
        clock.Freeze();
        Assert.Equal(FirstReplyWords.StillStarting("Copilot", false), launcher.HeldForReply(id));
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.NotNull(launcher.HeldForReply(id));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(launcher.HeldForReply(id));
        Assert.Empty(screens.Typed);
    }

    // Runs Look, not nested, each time the launch service reads the time on the arming thread (never the follower's): a
    // deterministic overlapping caller at every step of the release.
    sealed class PeekClock(TimeProvider inner) : TimeProvider
    {
        Action? look;
        int thread;
        bool looking;
        public void Arm(Action? action) { (look, thread) = (action, Environment.CurrentManagedThreadId); }
        public override DateTimeOffset GetUtcNow()
        {
            if (look is { } l && Environment.CurrentManagedThreadId == thread && !looking) { looking = true; try { l(); } finally { looking = false; } }
            return inner.GetUtcNow();
        }
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => inner.CreateTimer(callback, state, dueTime, period);
    }

    // A launch answered Unconfirmed (its window at folder trust) whose window is then seen ready while it
    // is still followed says so, once, for the restore record to count and show it restored then (#780).
    [Fact]
    public async Task A_launch_answered_unconfirmed_whose_window_is_seen_ready_later_says_so_once()
    {
        const string Id = "7e7e7e7e-7e7e-4e7e-8e7e-7e7e7e7e7e82";
        Resumable(Id, app, "Ready after trust");
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?", "❯ 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];
        var launcher = Launcher(Config());
        var ready = new List<string>();
        launcher.SeenReadyLate += id => { lock (ready) { ready.Add(id); } };

        Assert.Equal(LaunchOutcome.Unconfirmed, (await launcher.ResumeAsync(new ResumeAsk(Id, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal))).Outcome);
        Assert.Empty(ready);
        screens.Rows = CopilotReady;
        await WaitAsync(() => Task.FromResult(launcher.HeldForReply(Id) is null));

        lock (ready) { Assert.Equal([Id], ready); }
    }

    // The resume list reads only the newest 200 sessions of each agent; a restore names its session,
    // and finds it whatever its age.
    [Fact]
    public async Task A_restore_finds_its_session_past_the_newest_two_hundred()
    {
        const string Old = "7a7a7a7a-7a7a-4a7a-8a7a-7a7a7a7a7a7a";
        Resumable(Old, app, "Long ago");
        Directory.SetLastWriteTimeUtc(Path.Combine(f.CopilotHome, "session-state", Old), DateTime.UtcNow.AddYears(-1));
        for (var i = 0; i < ResumableStore.ScanLimit; i++) { Resumable(Guid.NewGuid().ToString(), app, $"Newer {i}"); }

        var o = await Launcher(Config()).ResumeAsync(new ResumeAsk(Old, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal));

        Assert.Equal((LaunchOutcome.Started, Old), (o.Outcome, o.Session));
    }

    // A setting a launch left to the agent is left to it on restore, though the machine has a default
    // of its own now; a session started by hand gets the machine's.
    [Fact]
    public async Task A_restore_leaves_to_the_agent_what_its_launch_left_to_the_agent()
    {
        const string Ours = "7b7b7b7b-7b7b-4b7b-8b7b-7b7b7b7b7b7b";
        const string Hand = "7c7c7c7c-7c7c-4c7c-8c7c-7c7c7c7c7c7c";
        Resumable(Ours, app, "Launched here");
        Resumable(Hand, app, "By hand");
        var launcher = Launcher(Config(c => c with { Agents = new Dictionary<string, AgentConfig> { ["copilot"] = new() { Model = "gpt-6.1-sol" } } }));

        await launcher.ResumeAsync(new ResumeAsk(Ours, AgentKind.Copilot, new RestoreLaunch("copilot", "App", null, null, null, null, null, LaunchProtocol.Ask), RestoreRecorder.RestorePrincipal));
        await launcher.ResumeAsync(new ResumeAsk(Hand, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal));

        Assert.Equal(["--session-id", Ours, "--banner"], starter.Specs[0].Arguments);
        Assert.Equal(["--session-id", Hand, "--banner", "--model", "gpt-6.1-sol"], starter.Specs[1].Arguments);
    }

    [Fact]
    public async Task A_resent_launch_gets_the_first_outcome_and_starts_nothing_more()
    {
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();
        var first = await LaunchAsync(ch, new { prompt = "go" }, request);
        var again = await LaunchAsync(ch, new { prompt = "go" }, request);

        Assert.Equal(first, again with { Launched = first.Launched });
        Assert.Single(starter.Specs);
    }

    [Fact]
    public async Task Settings_this_machine_does_not_offer_are_refused_before_anything_starts()
    {
        var ch = await OpenAsync();
        Assert.Equal(("refused", "workspace not offered by Test host; it offers App, API"), Pair(await LaunchAsync(ch, new { workspace = "Secret" })));
        Assert.Equal(("refused", "agent not offered by Test host: 'codex'; it offers copilot"), Pair(await LaunchAsync(ch, new { agent = "codex", prompt = "x" })));
        Assert.StartsWith("model not offered by Test host: 'gpt-9' for Copilot; it offers auto", (await LaunchAsync(ch, new { model = "gpt-9" })).Reason);
        Assert.StartsWith("Unknown effort 'ultra' for Copilot", (await LaunchAsync(ch, new { effort = "ultra" })).Reason);
        Assert.StartsWith("a prompt cannot start with /", (await LaunchAsync(ch, new { prompt = "/allow-all" })).Reason);
        Assert.StartsWith("No resumable session", (await LaunchAsync(ch, new { resume = "44444444-4444-4444-8444-444444444444" })).Reason);

        Serve(Config(c => c with { Workspaces = [] }));
        Assert.Equal(("refused", "no workspace is approved on this machine yet; approve one at the machine (agent-bridge-host workspace add <folder>)"), Pair(await LaunchAsync(ch)));
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task The_machines_defaults_fill_what_a_launch_leaves_out_and_an_empty_value_asks_for_the_agents_own()
    {
        Serve(Config(c => c with
        {
            DefaultWorkspace = "API",
            Permissions = LaunchProtocol.AllowAll,
            Agents = new Dictionary<string, AgentConfig> { ["copilot"] = new() { Model = "gpt-6.1-sol", Effort = "high", ExtraArgs = ["--no-auto-update"] } },
        }));
        var ch = await OpenAsync();
        var defaults = await LaunchAsync(ch);
        Assert.Equal("started", defaults.Outcome_);
        Assert.Equal(api, starter.Specs[0].WorkingDirectory);
        Assert.Equal(["--session-id", defaults.Session!, "--banner", "--model", "gpt-6.1-sol", "--reasoning-effort", "high", "--allow-all", "--no-auto-update"], starter.Specs[0].Arguments);

        var own = await LaunchAsync(ch, new { model = "", effort = "", permissions = "ask" });
        Assert.Equal(["--session-id", own.Session!, "--banner", "--no-auto-update"], starter.Specs[1].Arguments);
    }

    [Fact]
    public async Task A_launch_starts_with_the_chosen_model_effort_and_context_and_reads_back_what_started()
    {
        Serve(Config(c => c with
        {
            Agents = new Dictionary<string, AgentConfig>
            {
                ["copilot"] = new() { Model = "gpt-6.1-sol", Models = ["gpt-6.1-sol", "claude-opus-5.5"], Efforts = ["low", "high"], Contexts = ["default", "long_context"] },
            },
        }));
        var ch = await OpenAsync();
        var o = await LaunchAsync(ch, new { model = "claude-opus-5.5", effort = "low", context = "long_context" });

        Assert.Equal("started", o.Outcome_);
        Assert.Equal(("claude-opus-5.5", "low", "long_context"), (o.Launched.GetProperty("model").GetString(), o.Launched.GetProperty("effort").GetString(), o.Launched.GetProperty("context").GetString()));
        Assert.Equal(["--session-id", o.Session!, "--banner", "--model", "claude-opus-5.5", "--reasoning-effort", "low", "--context", "long_context"], starter.Specs[0].Arguments);
    }

    [Fact]
    public async Task Agency_starts_with_the_chosen_profile_and_a_profile_it_does_not_list_is_refused()
    {
        locator.Installed["agency"] = @"C:\fake\agency.exe";
        agency.Profiles = "Profiles:\n  home\n    MCPs: none\n  work\n    MCPs: github\n";
        var ch = await OpenAsync();
        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.Equal("agency", options.GetProperty("defaults").GetProperty("agent").GetString());
        Assert.Equal(["home", "work"], options.GetProperty("agents")[0].GetProperty("profiles").EnumerateArray().Select(p => p.GetString()));

        var o = await LaunchAsync(ch, new { agent = "agency", profile = "work", prompt = "go" });
        Assert.Equal("started", o.Outcome_);
        Assert.Equal(["copilot", "--profile-only", "work", "--session-id", o.Session!, "--banner", "-i", "go"], starter.Specs[0].Arguments);
        Assert.StartsWith("Unknown profile 'play'; this machine has home, work", (await LaunchAsync(ch, new { agent = "agency", profile = "play" })).Reason);
    }

    [Theory]
    [InlineData("copilot", "--allow-all")]
    [InlineData("agency", "--allow-all")]
    [InlineData("claude", "--dangerously-skip-permissions")]
    [InlineData("codex", "--ask-for-approval=never")]
    [InlineData("codex", "--config=approval_policy=\"never\"")]
    [InlineData("copilot", "--no-auto-update")]
    public async Task Verification_refuses_configured_extra_arguments_before_starting_any_process(string agent, string extra)
    {
        locator.Installed[agent] = @"C:\fake\" + agent + ".exe";
        var config = Config(c => c with
        {
            Agents = new Dictionary<string, AgentConfig> { [agent] = new() { ExtraArgs = [extra] } },
        });
        var launcher = Launcher(config);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = agent, Workspace = "App", Prompt = "connection test" };

        var result = await launcher.LaunchVerificationAsync(request, "local app verification");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("cannot guarantee standard permissions", result.Reason);
        Assert.Empty(starter.Specs);
        Assert.Equal(extra, Assert.Single(config.Agent(agent).ExtraArgs));
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("agency")]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task The_real_verification_launcher_keeps_standard_permissions_despite_allow_all_defaults(string agent)
    {
        locator.Installed[agent] = @"C:\fake\" + agent + ".exe";
        starter.Registers = false;
        var launcher = Launcher(Config(c => c with { Permissions = LaunchProtocol.AllowAll }),
            wait: TimeSpan.FromMilliseconds(50), follow: TimeSpan.FromMilliseconds(100));
        var result = await launcher.LaunchVerificationAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString("D"), Agent = agent, Workspace = "App",
            Permissions = LaunchProtocol.AllowAll, Prompt = "connection test",
        }, "local app verification");

        var spec = Assert.Single(starter.Specs);
        Assert.Equal(LaunchProtocol.Ask, result.Launched?.Permissions);
        Assert.DoesNotContain("--allow-all", spec.Arguments);
        Assert.DoesNotContain("--dangerously-skip-permissions", spec.Arguments);
        Assert.DoesNotContain("--ask-for-approval", spec.Arguments);
        Assert.Equal("connection test", spec.Arguments[^1]);
    }

    [Fact]
    public async Task A_folder_trust_question_is_left_for_the_machine_and_other_launches_are_busy_meanwhile()
    {
        starter.Registers = false;
        var launcher = Launcher(Config());
        var registered = new TaskCompletionSource<(Guid Request, string Session)>(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.RequestRegistered += (key, id) => registered.TrySetResult((key, id));
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: launcher).HandleAsync;
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?", "❯ 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString("D");
        var first = await LaunchAsync(ch, new { workspace = "App", prompt = "go" }, request);
        Assert.Equal("unconfirmed", first.Outcome_);
        Assert.Contains("is asking whether to trust App. Only a person at the machine can answer that", first.Reason);
        Assert.NotNull(first.Session);
        Assert.False(registered.Task.IsCompleted);

        var second = await LaunchAsync(ch, new { workspace = "API" });
        Assert.Equal(("busy", "Busy: Copilot in App is waiting for a person to answer whether to trust that folder, so nothing was launched. Try again in a couple of minutes."), Pair(second));
        // Listed as what the machine is waiting on, not as a launch turned away: the first one
        // did start, and its person may be the one reading it (#122).
        Assert.Equal("Copilot in App is asking whether to trust its folder. New launches wait until it's answered.",
            (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("busy").GetString());
        Assert.Single(starter.Specs);
        // Read, never typed into.
        Assert.Empty(screens.Typed);
        Assert.True(screens.Reads > 0);

        // Answered at the machine: the session registers, and launching is open again.
        screens.Rows = CopilotReady;
        starter.Register(starter.Specs[0]);
        await WaitAsync(async () => (await RequestAsync(ch, LaunchProtocol.Options, new { })).TryGetProperty("busy", out _) == false);
        Assert.Equal((Guid.Parse(request), first.Session), await registered.Task.WaitAsync(Patience));
        starter.Registers = true;
        Assert.Equal("started", (await LaunchAsync(ch, new { workspace = "API" })).Outcome_);
    }

    [Fact]
    public async Task A_Copilot_that_registers_and_then_asks_whether_to_trust_its_folder_is_left_for_the_machine_and_other_launches_are_busy()
    {
        // Copilot writes its lock before its window is ready, and asks about the folder after.
        screens.Rows = ["  Current   Sessions   Issues   Pull requests   Gists"];
        var ch = await OpenAsync();
        var asking = Task.Run(() => LaunchAsync(ch, new { workspace = "App" }));
        await WaitAsync(() => Task.FromResult(screens.Reads > 2));
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?", "❯ 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];

        var first = await asking;
        Assert.Equal("unconfirmed", first.Outcome_);
        Assert.Contains("is asking whether to trust App. Only a person at the machine can answer that", first.Reason);
        Assert.Equal(("busy", "Busy: Copilot in App is waiting for a person to answer whether to trust that folder, so nothing was launched. Try again in a couple of minutes."),
            Pair(await LaunchAsync(ch, new { workspace = "API" })));
        Assert.Empty(screens.Typed);

        // Answered at the machine: its window shows it ready, and launching is open again.
        screens.Rows = CopilotReady;
        await WaitAsync(async () => (await RequestAsync(ch, LaunchProtocol.Options, new { })).TryGetProperty("busy", out _) == false);
        Assert.Equal("started", (await LaunchAsync(ch, new { workspace = "API" })).Outcome_);
    }

    [Fact]
    public async Task A_Copilot_that_registers_but_whose_window_is_never_seen_ready_is_unconfirmed_and_still_named()
    {
        var quietTime = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var polling = new PollClock(frozen: true, activityTime: quietTime);
        polling.Run();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        starter.Registers = false;
        screens.Reading = () => { reading.TrySetResult(); return release.Task; };
        screens.Rows = null;
        var launcher = Launcher(Config(), readyWait: TimeSpan.FromMilliseconds(300), time: polling);
        launcher.SessionStarted += (_, _) => registered.TrySetResult();
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"), launcher: launcher).HandleAsync;
        var ch = await OpenAsync();

        Outcome o;
        try
        {
            var launch = LaunchAsync(ch, new { workspace = "App" });
            await reading.Task.WaitAsync(Patience);
            Assert.False(launch.IsCompleted);
            starter.Register(Assert.Single(starter.Specs));
            await source.RefreshAsync();
            release.TrySetResult();
            await registered.Task.WaitAsync(Patience);

            // Discovery and the first registered poll must finish before a quiet window can
            // expire the registration budget; the clock's quiet time is not wall time.
            quietTime.Advance(TimeSpan.FromMilliseconds(201));
            o = await launch.WaitAsync(Patience);
        }
        finally { release.TrySetResult(); }

        Assert.Equal(("unconfirmed", "Copilot started in App, but its window was not seen ready, so whether it is waiting on a question there is not known; check its window"), Pair(o));
        Assert.Equal("target-not-ready", o.Code);
        Assert.Equal(starter.Specs[0].Arguments[1], o.Session);
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task Unconfirmed_launch_logs_exact_counters()
    {
        screens.Unreadable = _ => screens.Reads == 4;
        var line = await UnconfirmedLogAsync([["working"], ["working"], ["working"], null, null]);

        Assert.Equal("launch unconfirmed: reads=5 unreadable=2 lastReadAgeMs=15000 everReady=False footer=False inputBox=False", line);
    }

    [Fact]
    public async Task Unconfirmed_launch_without_a_readable_screen_logs_an_invariant_age()
    {
        var previous = CultureInfo.CurrentCulture;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "\u2212";
        try
        {
            CultureInfo.CurrentCulture = culture;
            var line = await UnconfirmedLogAsync([null, null, null, null]);

            Assert.Equal("launch unconfirmed: reads=4 unreadable=4 lastReadAgeMs=-1 everReady=False footer=False inputBox=False", line);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public async Task The_log_distinguishes_a_footer_seen_on_a_later_row()
    {
        var line = await UnconfirmedLogAsync([["", "", "", "", "", "", "", "  footer / commands "], null, null, null, null]);

        Assert.Equal("launch unconfirmed: reads=5 unreadable=4 lastReadAgeMs=20000 everReady=True footer=True inputBox=False", line);
    }

    [Fact]
    public async Task The_log_distinguishes_an_input_box_seen_on_later_adjacent_rows()
    {
        var line = await UnconfirmedLogAsync([["", "", "", "", "", "", "", "  \u257B", "  \u2503"], null, null, null, null]);

        Assert.EndsWith("everReady=True footer=False inputBox=True", line);
    }

    [Fact]
    public async Task Ready_seen_then_lost_logs_everReady_true()
    {
        var line = await UnconfirmedLogAsync([CopilotReady, ["\u257B", "not adjacent", "\u2503"], null, null, null]);

        Assert.EndsWith("everReady=True footer=False inputBox=False", line);
    }

    [Fact]
    public async Task The_log_line_contains_no_screen_text()
    {
        const string sentinel = "private-screen-sentinel-6239";
        await UnconfirmedLogAsync([[sentinel], [sentinel], [sentinel], null, null]);

        Assert.DoesNotContain(logged, line => line.Contains(sentinel, StringComparison.Ordinal));
    }

    async Task<string> UnconfirmedLogAsync(IReadOnlyList<string>?[] frames)
    {
        var time = new LaunchLogClock();
        screens.Screen = () => new ConsoleScreen(frames.ElementAtOrDefault(screens.Reads - 1), null);
        var launcher = Launcher(Config(), wait: TimeSpan.FromMinutes(1), readyWait: TimeSpan.FromSeconds(20),
            follow: TimeSpan.FromSeconds(20), time: time);
        var launch = launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Workspace = "App" }, "phone");

        for (var i = 0; i < 4; i++) { await time.TickAsync(); }
        Assert.Equal(LaunchOutcome.Unconfirmed, (await launch.WaitAsync(Patience)).Outcome);
        await WaitForLogAsync("stopped watching");
        Assert.Empty(screens.Typed);
        return Assert.Single(logged, line => line.StartsWith("launch unconfirmed:", StringComparison.Ordinal));
    }

    sealed class LaunchLogClock : TimeProvider
    {
        readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider time = new(DateTimeOffset.UtcNow);
        readonly SemaphoreSlim polls = new(0);

        public override DateTimeOffset GetUtcNow() => time.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = time.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromMilliseconds(25)) { polls.Release(); }
            return timer;
        }

        public async Task TickAsync()
        {
            Assert.True(await polls.WaitAsync(TimeSpan.FromSeconds(60)), "the launch never armed its next poll");
            time.Advance(TimeSpan.FromSeconds(5));
        }
    }

    // #780: registered is started, as far as the restore record goes, whether or not its window is
    // ever seen ready: what it was launched with is kept for it.
    [Fact]
    public async Task A_session_whose_window_is_never_seen_ready_is_still_told_to_the_restore_record()
    {
        screens.Rows = null;
        var launcher = Launcher(Config(), readyWait: TimeSpan.FromMilliseconds(300));
        var told = new List<string>();
        launcher.SessionStarted += (id, _) => { lock (told) { told.Add(id); } };
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), launcher: launcher).HandleAsync;
        var ch = await OpenAsync();

        var o = await LaunchAsync(ch, new { workspace = "App" });

        Assert.Equal("unconfirmed", o.Outcome_);
        // Under load the clock can run out the registration wait before the host's first look, so the
        // outcome returns first and the session is told to the restore record when that look sees it.
        await source.RefreshAsync();
        await WaitAsync(() => { lock (told) { return Task.FromResult(told.Count > 0); } });
        lock (told) { Assert.Equal([o.Session!], told); }
    }
    [Fact]
    public async Task A_Copilot_that_registers_but_whose_window_is_not_ready_when_the_wait_ends_is_said_to_have_appeared()
    {
        screens.Rows = null;
        Serve(Config(), wait: TimeSpan.FromMilliseconds(400));
        var ch = await OpenAsync();

        var o = await LaunchAsync(ch, new { workspace = "App" });

        Assert.Equal(("unconfirmed", "Copilot started in App, but its window was not seen ready, so whether it is waiting on a question there is not known; check its window"), Pair(o));
        Assert.Equal("target-not-ready", o.Code);
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task A_Copilot_launch_answered_before_its_window_was_seen_ready_is_still_followed_and_unlocks_its_worktree_once_it_ends()
    {
        Git(f.Root, "init", "-q", "-b", "main", app);
        File.WriteAllText(Path.Combine(app, "README.md"), "hi\n");
        Git(app, "add", ".");
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "one");
        screens.Rows = null;
        Serve(Config(c => c with { Workspaces = [new("App", app, true), new("API", api, false)] }), readyWait: TimeSpan.FromMilliseconds(300));
        var ch = await OpenAsync();
        Assert.Equal("unconfirmed", (await LaunchAsync(ch, new { workspace = "App" })).Outcome_);
        var cwd = starter.Specs[0].WorkingDirectory;
        Assert.True(File.Exists(Path.Combine(Worktrees.AdminFolder(cwd)!, "locked")));

        // A trust question drawn after that is still seen, and turns other launches away.
        screens.Rows = ["Confirm folder trust", "Do you trust the files in this folder?", "❯ 1. Yes"];
        await WaitAsync(async () => (await RequestAsync(ch, LaunchProtocol.Options, new { })).TryGetProperty("busy", out _));
        Assert.Equal("busy", (await LaunchAsync(ch, new { workspace = "API" })).Outcome_);

        // Declined at the machine, it closes: its worktree is unlocked, since it did register.
        starter.Exit(starter.Pids[0]);
        f.Processes.Exit(AgentKind.Copilot, starter.Pids[0]);
        await WaitAsync(() => Task.FromResult(!File.Exists(Path.Combine(Worktrees.AdminFolder(cwd)!, "locked"))));
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task A_Copilot_launcher_that_hands_its_session_on_and_exits_is_not_started_while_the_session_asks_whether_to_trust_its_folder()
    {
        starter.ExitsAtOnce = true;
        starter.HandsOn = true;
        // Only the session's own window can be read; the launcher's went with it.
        screens.Unreadable = pid => starter.Pids.Contains(pid);
        screens.Rows = ["Confirm folder trust", "Do you trust the files in this folder?", "❯ 1. Yes"];
        var ch = await OpenAsync();

        var first = await LaunchAsync(ch, new { workspace = "App" });

        Assert.Equal("unconfirmed", first.Outcome_);
        Assert.Contains("is asking whether to trust App", first.Reason);
        Assert.Equal("busy", (await LaunchAsync(ch, new { workspace = "API" })).Outcome_);

        // Answered at the machine: the session's window shows it ready, and launching is open again.
        screens.Rows = CopilotReady;
        await WaitAsync(async () => (await RequestAsync(ch, LaunchProtocol.Options, new { })).TryGetProperty("busy", out _) == false);
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task A_launch_whose_agent_exits_before_its_session_registers_has_failed()
    {
        starter.Registers = false;
        starter.ExitsAtOnce = true;
        // Its window went with it: there is nothing to quote.
        screens.Unreadable = pid => starter.Pids.Contains(pid);
        var ch = await OpenAsync();
        var o = await LaunchAsync(ch, new { prompt = "go" });
        Assert.Equal(("failed", "Copilot in App closed before it started; start it at the machine to see why"), Pair(o));
    }

    [Fact]
    public async Task A_launch_whose_agent_exits_with_an_error_on_screen_says_what_its_window_last_showed()
    {
        starter.Registers = false;
        starter.ExitsAtOnce = true;
        screens.Rows = ["", "error: unknown option '--bogus'", "", "Run 'copilot --help' for usage.", "", ""];
        var ch = await OpenAsync();
        var o = await LaunchAsync(ch, new { prompt = "go" });
        Assert.Equal(("failed", "Copilot in App closed before it started; its window last showed: error: unknown option '--bogus' | Run 'copilot --help' for usage."), Pair(o));
    }

    [Fact]
    public async Task A_session_that_has_not_registered_when_the_wait_ends_is_unconfirmed_and_still_named()
    {
        starter.Registers = false;
        Serve(Config(), wait: TimeSpan.FromMilliseconds(400));
        var ch = await OpenAsync();
        var o = await LaunchAsync(ch, new { prompt = "go" });
        Assert.Equal("unconfirmed", o.Outcome_);
        Assert.Contains("had not appeared after 0 s", o.Reason);
        Assert.Equal("target-not-registered", o.Code);
        Assert.Equal(starter.Specs[0].Arguments[1], o.Session);
    }

    [Fact]
    public async Task A_resume_reopens_the_session_in_its_own_folder_with_its_own_id()
    {
        const string Id = "55555555-5555-4555-8555-555555555555";
        Resumable(Id, app, "Ship the release");
        var ch = await OpenAsync();
        Assert.StartsWith("a resumed session reopens in its own folder", (await LaunchAsync(ch, new { resume = Id, workspace = "App" })).Reason);

        var o = await LaunchAsync(ch, new { resume = Id, prompt = "carry on", model = "auto" });
        Assert.Equal(("started", Id), (o.Outcome_, o.Session));
        Assert.Equal(app, starter.Specs[0].WorkingDirectory);
        Assert.Equal(["--session-id", Id, "--banner", "--model", "auto", "-i", "carry on"], starter.Specs[0].Arguments);
        Assert.Equal(Id, o.Launched.GetProperty("resume").GetString());

        // Live now: not on the list, and not resumed on top of itself.
        Assert.Equal(("refused", "that session is already running; two agents on one session would corrupt it"), Pair(await LaunchAsync(ch, new { resume = Id })));
        Assert.Single(starter.Specs);
    }

    // Owner (Dec 15, Phase 1): an agent's ungranted fleet launch reopens a stored session in its own folder, as a person's resume does (no fresh
    // worktree is asked for); one that is live is refused, saying so.
    [Fact]
    public async Task An_agents_fleet_launch_resumes_a_stored_session_in_place_and_never_a_live_one()
    {
        const string Id = "57575757-5757-4575-8575-575757575757";
        Resumable(Id, app, "Ship the release");
        var launcher = Launcher(Config());
        LaunchRequest Resume() => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Id, Permissions = "ask" };
        var started = await launcher.LaunchWorkerAuditedAsync(Resume(), "agent:worker", _ => _ => { }, () => null);
        Assert.Equal((LaunchOutcome.Started, Id), (started.Outcome, started.Session));
        Assert.Equal((app, Id), (starter.Specs[0].WorkingDirectory, starter.Specs[0].Arguments[1]));
        var again = await launcher.LaunchWorkerAuditedAsync(Resume(), "agent:worker", _ => _ => { }, () => null);
        Assert.Equal((LaunchOutcome.Refused, "that session is already running; two agents on one session would corrupt it"), (again.Outcome, again.Reason));
        Assert.Single(starter.Specs);
    }

    // #8616, since main's #8176: a session another profile's host archived after this one listed it is moved back and started in its own
    // folder, never on one that has gone.
    [Fact]
    public async Task A_resume_of_a_session_archived_since_it_was_listed_is_restored_and_started()
    {
        const string Id = "57575757-5757-4575-8575-575757575760";
        Resumable(Id, app, "Moved meanwhile");
        var launcher = Launcher(Config());
        Assert.Contains((await launcher.OptionsAsync()).Resumable, e => e.Id == Id);
        var archive = Directory.CreateDirectory(Path.Combine(f.CopilotHome, "session-state-archive")).FullName;
        Directory.Move(Path.Combine(f.CopilotHome, "session-state", Id), Path.Combine(archive, Id));

        var started = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Id, Permissions = "ask" }, "phone");

        Assert.Equal((LaunchOutcome.Started, Id), (started.Outcome, started.Session));
        Assert.Equal((app, Id), (starter.Specs[0].WorkingDirectory, starter.Specs[0].Arguments[1]));
        Assert.True(Directory.Exists(Path.Combine(f.CopilotHome, "session-state", Id)));
        Assert.False(Directory.Exists(Path.Combine(archive, Id)));
    }

    // #8678 review (fail closed): a resume of a session retention is archiving, whose hold cannot be taken, is refused with why and nothing starts.
    [Fact]
    public async Task A_resume_whose_hold_cannot_be_taken_is_refused_and_nothing_starts()
    {
        const string Id = "57575757-5757-4575-8575-575757575761";
        Resumable(Id, app, "Being archived");
        var launcher = Launcher(Config());
        launcher.ResumeHoldWait = TimeSpan.FromMilliseconds(100);

        using (ResumableHold.Alone(f.CopilotHome, Id))
        {
            var refused = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Id, Permissions = "ask" }, "phone");
            Assert.Equal((LaunchOutcome.Refused, LaunchService.HoldRefused(Id)), (refused.Outcome, refused.Reason));
        }
        Assert.Empty(starter.Specs);
        Assert.False(launcher.LaunchHolds(Id));
    }

    // #9067 (owner u74 C1): an agent's ungranted launch starts in an existing folder named by full path, outside every listed workspace;
    // a name that is neither listed nor an existing folder is refused "workspace-unknown"; one inside an agent-excluded workspace stays "scope".
    [Fact]
    public async Task An_agents_ungranted_launch_starts_in_an_unlisted_folder_by_path_and_refuses_an_unknown_name()
    {
        var excluded = false;
        var launcher = Launcher(Config(), agentExcludedWorkspace: _ => excluded);
        LaunchRequest New(string workspace) => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = workspace, Permissions = "ask", Prompt = "go" };
        var started = await launcher.LaunchWorkerAuditedAsync(New(elsewhere), "agent:worker", _ => _ => { }, () => null);
        Assert.Equal(LaunchOutcome.Started, started.Outcome);
        Assert.Equal(elsewhere, starter.Specs[0].WorkingDirectory);
        foreach (var unknown in new[] { "nowhere", Path.Combine(elsewhere, "missing") })
        {
            var refused = await launcher.LaunchWorkerAuditedAsync(New(unknown), "agent:worker", _ => _ => { }, () => null);
            Assert.Equal((LaunchOutcome.Refused, LaunchService.WorkspaceUnknownCode), (refused.Outcome, refused.Code));
        }
        excluded = true;
        var inside = Directory.CreateDirectory(Path.Combine(app, "sub")).FullName;
        Assert.Equal((LaunchOutcome.Refused, "scope"), Outcome(await launcher.LaunchWorkerAuditedAsync(New(inside), "agent:worker", _ => _ => { }, () => null)));
        Assert.Single(starter.Specs);
        static (LaunchOutcome, string?) Outcome(LaunchResult r) => (r.Outcome, r.Reason);
    }

    // #9075 review: a folder by path is held to every workspace holding it (a nested one listed after its parent too), now and at dispatch.
    [Fact]
    public async Task An_agents_launch_by_path_is_refused_scope_for_any_excluded_workspace_holding_it_now_and_at_dispatch()
    {
        var nested = Directory.CreateDirectory(Path.Combine(app, "nested")).FullName;
        var inside = Directory.CreateDirectory(Path.Combine(nested, "sub")).FullName;
        var excluded = new HashSet<string> { "Nested" };
        var launcher = Launcher(Config(c => c with { Workspaces = [.. c.Workspaces, new("Nested", nested, false)] }), agentExcludedWorkspace: excluded.Contains);
        LaunchRequest New() => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = inside, Permissions = "ask", Prompt = "go" };
        Assert.Equal((LaunchOutcome.Refused, "scope"), Outcome(await launcher.LaunchWorkerAuditedAsync(New(), "agent:worker", _ => _ => { }, () => null)));
        excluded.Clear();
        Assert.Equal((LaunchOutcome.Refused, "scope"), Outcome(await launcher.LaunchWorkerAuditedAsync(New(), "agent:worker", _ => _ => { },
            () => { excluded.Add("App"); return null; })));
        Assert.Empty(starter.Specs);
        static (LaunchOutcome, string?) Outcome(LaunchResult r) => (r.Outcome, r.Reason);
    }

    // Self-review (Dec 15): an agent's resume still honours the person's agent workspace exclusions, for the workspace its folder is in.
    [Fact]
    public async Task An_agents_resume_into_a_workspace_excluded_for_agents_is_refused_scope()
    {
        const string Id = "58585858-5858-4585-8585-585858585858";
        Resumable(Id, app, "Ship the release");
        var launcher = Launcher(Config(), agentExcludedWorkspace: _ => true);
        var refused = await launcher.LaunchWorkerAuditedAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Id, Permissions = "ask" },
            "agent:worker", _ => _ => { }, () => null);
        Assert.Equal((LaunchOutcome.Refused, "scope"), (refused.Outcome, refused.Reason));
        Assert.Empty(starter.Specs);
    }

    // Self-review (Dec 15): a resume names no workspace, so its folder's approval is asked again at dispatch; one removed while it waited starts nothing.
    [Fact]
    public async Task An_agents_resume_whose_workspace_is_removed_before_dispatch_is_refused()
    {
        const string Id = "59595959-5959-4595-8595-595959595959";
        Resumable(Id, app, "Ship the release");
        var workspaces = Config().Workspaces;
        var removed = false;
        var launcher = Launcher(Config(), currentWorkspaces: () => removed ? [] : workspaces);
        var refused = await launcher.LaunchWorkerAuditedAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Id, Permissions = "ask" },
            "agent:worker", _ => _ => { }, () => { removed = true; return null; });
        Assert.Equal((LaunchOutcome.Refused, "workspace"), (refused.Outcome, refused.Reason));
        Assert.Empty(starter.Specs);
    }

    // Self-review (Dec 15): an agent's resume is audited (intent before start, terminal on registration) and fails closed as its new launch does.
    [Fact]
    public async Task An_agents_resume_is_audited_and_an_unwritable_audit_starts_nothing()
    {
        const string Id = "60606060-6060-4606-8606-606060606060";
        Resumable(Id, app, "Ship the release");
        var launcher = Launcher(Config());
        LaunchRequest Resume() => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Id, Permissions = "ask" };
        var refused = await launcher.LaunchWorkerAuditedAsync(Resume(), "agent:worker", _ => null, () => null);
        Assert.Equal((LaunchOutcome.Refused, "the launch audit could not be written durably"), (refused.Outcome, refused.Reason));
        Assert.Empty(starter.Specs);
        var intents = 0;
        var started = await launcher.LaunchWorkerAuditedAsync(Resume(), "agent:worker", _ => { intents++; return _ => { }; }, () => null);
        Assert.Equal((LaunchOutcome.Started, 1), (started.Outcome, intents));
    }

    // Self-review (Dec 15): a fleet worker an agent resumes in place stays a fleet worker (its earlier records superseded); a session a person
    // ever launched keeps that history and is never taken over.
    [Theory]
    [InlineData("fleet", true)]
    [InlineData(null, false)]
    public async Task An_agents_resume_of_a_fleet_worker_keeps_it_a_fleet_worker_and_never_takes_over_a_persons(string? earlier, bool fleetWorker)
    {
        Resumable(FleetId, app, "A builder");
        Earlier(earlier);
        var launcher = Launcher(Config());
        var started = await launcher.LaunchWorkerAuditedAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = FleetId, Permissions = "ask" },
            "agent:worker", _ => _ => { }, () => null);
        Assert.Equal((LaunchOutcome.Started, FleetId), (started.Outcome, started.Session));
        Assert.Equal(fleetWorker, launcher.IsFleetWorker(FleetId, source.ProcessOf(FleetId)));
    }

    [Fact]
    public async Task An_inbox_owned_session_is_not_resumed_into_a_console()
    {
        // inbox-contract §9: its keeper may still hold it; a console agent on the same transcript would be a second writer.
        // Chief S54 (Dec 18, owner P1): said in plain words, naming the session so the form can open it, and not offered under Resume.
        const string Id = "5a5a5a5a-5a5a-4a5a-8a5a-5a5a5a5a5a5a";
        Live(Id, 5656);
        Resumable("11111111-1111-4111-8111-111111111111", app, "Fix the flaky test");
        var launcher = Launcher(Config(), inputOwnership: new OwnedByInbox(Id));
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"), launcher: launcher).HandleAsync;
        var ch = await OpenAsync();

        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.Equal(["11111111-1111-4111-8111-111111111111"], options.GetProperty("resumable").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        var refused = await LaunchAsync(ch, new { resume = Id, prompt = "carry on" });
        Assert.Equal(("refused", LaunchService.StillHeadlessReason, IInputOwnership.ConsoleRetired, Id), (refused.Outcome_, refused.Reason, refused.Code, refused.Session));
        // #8484 review: a resume id is matched without regard to case, so an uppercase one finds the keeper too.
        var upper = await LaunchAsync(ch, new { resume = Id.ToUpperInvariant(), prompt = "carry on" });
        Assert.Equal(("refused", IInputOwnership.ConsoleRetired, Id), (upper.Outcome_, upper.Code, upper.Session));
        Assert.Empty(starter.Specs);
        // Copilot review (#8484): the session named is one to open, not one these launches registered, so launch.status never reports it registered.
        var statuses = launcher.LaunchStatuses();
        Assert.NotEmpty(statuses);
        Assert.All(statuses, s => Assert.Equal(("refused", (string?)null), (s.Outcome, s.Session)));
    }

    // #8484 review: while discovery is held, whether the keeper's session still runs cannot be told, so the resume waits as any held one does.
    [Fact]
    public async Task An_inbox_owned_session_waits_while_discovery_is_held()
    {
        const string Id = "59595959-5959-4595-8595-595959595959";
        Live(Id, 5959);
        await source.RefreshAsync();
        var held = new HeldSource(source, new DiscoveryHeld("an unrecognised copilot process", [AgentKind.Copilot]));
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"),
            launcher: Launcher(Config(), inputOwnership: new OwnedByInbox(Id), discovery: held)).HandleAsync;
        var ch = await OpenAsync();

        var waited = await LaunchAsync(ch, new { resume = Id, prompt = "carry on" });
        Assert.Equal(("busy", (string?)null), (waited.Outcome_, waited.Session));
        Assert.StartsWith("Held: session discovery is waiting on an unrecognised copilot process", waited.Reason);
        Assert.Empty(starter.Specs);
    }

    sealed class HeldSource(ISessionSource inner, DiscoveryHeld held) : ISessionSource
    {
        public long Revision => inner.Revision;
        public event EventHandler<SessionChange>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public IReadOnlyList<Session> Snapshot() => inner.Snapshot();
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) => inner.Get(id);
        public SessionSubscription Subscribe() => inner.Subscribe();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => inner.RefreshAsync(cancellationToken);
        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public DiscoveryHeld? Held => held;
    }

    // Copilot review (#8484): a keeper suspended or not restarted leaves its ownership row; still no console, but no Open to a session that is not there.
    [Fact]
    public async Task An_inbox_owned_session_with_no_live_keeper_is_refused_without_an_open_target()
    {
        const string Id = "58585858-5858-4585-8585-585858585858";
        Resumable(Id, app, "Ship the release");
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"),
            launcher: Launcher(Config(), inputOwnership: new OwnedByInbox(Id))).HandleAsync;
        var ch = await OpenAsync();

        var refused = await LaunchAsync(ch, new { resume = Id, prompt = "carry on" });
        Assert.Equal(("refused", LaunchService.HeadlessUnavailableReason, (string?)null, (string?)null), (refused.Outcome_, refused.Reason, refused.Code, refused.Session));
        Assert.Empty(starter.Specs);
    }

    sealed class OwnedByInbox(string id) : IInputOwnership
    {
        public bool InboxOwns(string sessionId) => sessionId == id;
    }

    sealed class AskedOwnership : IInputOwnership
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Asked = new();
        public bool InboxOwns(string sessionId) { Asked.Enqueue(sessionId); return false; }
    }

    // #8484 review: a resume by id reads the ownership of the session it names only, so another's stuck read cannot hold it unbounded.
    [Fact]
    public async Task A_resume_reads_the_ownership_of_the_session_it_names_only()
    {
        const string Id = "56565656-5656-4565-8565-565656565656";
        Resumable("11111111-1111-4111-8111-111111111111", app, "Fix the flaky test", DateTimeOffset.UtcNow.AddMinutes(-1));
        Resumable(Id, app, "Ship the release", DateTimeOffset.UtcNow.AddHours(-1));
        var ownership = new AskedOwnership();
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"), launcher: Launcher(Config(), inputOwnership: ownership)).HandleAsync;
        var ch = await OpenAsync();

        var o = await LaunchAsync(ch, new { resume = Id, prompt = "carry on" });

        Assert.Equal(("started", Id), (o.Outcome_, o.Session));
        Assert.NotEmpty(ownership.Asked);
        Assert.All(ownership.Asked, id => Assert.Equal(Id, id));
    }

    // Eng R5 (Dec 18): an unreadable ownership store fails closed and says so, instead of a quietly short Resume list.
    // Q13 P1: through the real gate over a store that throws, so unreadable never passes for owned ("still running headless").
    [Fact]
    public async Task An_unreadable_ownership_store_says_running_sessions_could_not_be_checked()
    {
        const string Id = "57575757-5757-4575-8575-575757575757";
        Resumable(Id, app, "Ship the release");
        var throwing = new InboxInputOwnership(() => throw new IOException("locked"), _ => { });
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"),
            launcher: Launcher(Config(), inputOwnership: throwing)).HandleAsync;
        var ch = await OpenAsync();

        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.Empty(options.GetProperty("resumable").EnumerateArray());
        var incomplete = options.GetProperty("resumableIncomplete");
        Assert.Equal((1, "unreadable: IOException"), (incomplete.GetProperty("omitted").GetInt32(), incomplete.GetProperty("reason").GetString()));
        var refused = await LaunchAsync(ch, new { resume = Id, prompt = "carry on" });
        Assert.Equal(("refused", "Can't check running sessions: IOException", (string?)null, (string?)null), (refused.Outcome_, refused.Reason, refused.Code, refused.Session));
        Assert.Empty(starter.Specs);
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task An_isolated_workspace_starts_each_session_in_a_worktree_of_its_own_and_unlocks_it_once_it_registers()
    {
        Git(f.Root, "init", "-q", "-b", "main", app);
        File.WriteAllText(Path.Combine(app, "README.md"), "hi\n");
        Git(app, "add", ".");
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "one");
        Serve(Config(c => c with { Workspaces = [new("App", app, true)] }));
        var ch = await OpenAsync();

        var o = await LaunchAsync(ch, new { prompt = "go" });
        Assert.Equal("started", o.Outcome_);
        var cwd = starter.Specs[0].WorkingDirectory;
        Assert.StartsWith(Path.Combine(f.Root, "wt", "app-"), cwd);
        Assert.True(Worktrees.IsManaged(cwd));
        Assert.True(o.Launched.GetProperty("worktree").GetBoolean());
        Assert.Equal(cwd, o.Launched.GetProperty("cwd").GetString());
        await WaitAsync(() => Task.FromResult(!File.Exists(Path.Combine(Worktrees.AdminFolder(cwd)!, "locked"))));

        // Not a repository: no worktree, so no launch, never the folder itself.
        Serve(Config(c => c with { Workspaces = [new("API", api, true)] }));
        var refused = await LaunchAsync(ch, new { prompt = "go" });
        Assert.StartsWith("Launch refused: requested isolation failed. Cannot establish the repository for isolation", refused.Reason);
        Assert.Equal("workspace", refused.Code);
        Assert.Single(starter.Specs);
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task A_finished_worktree_is_removed_before_the_cap_is_counted_so_the_next_isolated_launch_goes_ahead()
    {
        Git(f.Root, "init", "-q", "-b", "main", app);
        File.WriteAllText(Path.Combine(app, "README.md"), "hi\n");
        Git(app, "add", ".");
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "one");
        Serve(Config(c => c with { Workspaces = [new("App", app, true)], WorktreeLimit = 1 }), usage: new NoSessions());
        var ch = await OpenAsync();

        var firstLaunch = await LaunchAsync(ch, new { prompt = "go" });
        try { Assert.Equal("started", firstLaunch.Outcome_); }
        catch (Xunit.Sdk.EqualException failure)
        {
            throw new Xunit.Sdk.XunitException(
                $"{failure.Message}{Environment.NewLine}First launch reason: {firstLaunch.Reason}{Environment.NewLine}"
                + $"Fixture log:{Environment.NewLine}{string.Join(Environment.NewLine, logged)}");
        }
        var first = starter.Specs[0].WorkingDirectory;
        await WaitAsync(() => Task.FromResult(!File.Exists(Path.Combine(Worktrees.AdminFolder(first)!, "locked"))));
        // Its session has ended and it has sat idle past launch.worktrees.idleHours.
        File.WriteAllText(Path.Combine(Worktrees.AdminFolder(first)!, Worktrees.Marker), DateTimeOffset.Now.AddHours(-13).ToString("o"));

        Assert.Equal("started", (await LaunchAsync(ch, new { prompt = "again" })).Outcome_);
        Assert.False(Directory.Exists(first));
        Assert.True(Worktrees.IsManaged(starter.Specs[1].WorkingDirectory));
        // Unlocked once it registers, as the first was. Until then git is still at work in the
        // fixture, and its lock file went from under DisposeAsync's sweep (#101).
        await WaitAsync(() => Task.FromResult(!File.Exists(Path.Combine(Worktrees.AdminFolder(starter.Specs[1].WorkingDirectory)!, "locked"))));
    }

    sealed class NoSessions : IWorktreeUsage
    {
        public WorktreeUsage Read() => new(true, [], "");
    }

    [Fact]
    public async Task Nothing_is_launched_while_agent_ha_bridge_runs_for_this_user()
    {
        var ch = await OpenAsync();
        probe.Reason = "agent-ha-bridge is running for this user (AgentBridgeDaemon); answer at the machine or through it";
        Assert.Equal("refused", (await LaunchAsync(ch, new { prompt = "go" })).Outcome_);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task Codex_is_launched_only_with_a_first_message_and_its_launch_is_bound_to_the_session_it_chose()
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        starter.Registers = false;
        var launcher = Launcher(Config());
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"), launcher: launcher).HandleAsync;
        var ch = await OpenAsync();
        Assert.Equal(("refused", "Codex starts its session only on a first message; give it a prompt"), Pair(await LaunchAsync(ch, new { agent = "codex" })));

        var launching = LaunchAsync(ch, new { agent = "codex", prompt = "add pagination" });
        await WaitAsync(() => Task.FromResult(starter.Pids.Count == 1));
        starter.RegisterCodex(starter.Specs[0], starter.Pids[0], 7001, starter.CodexId);
        var o = await launching;
        Assert.Equal("started", o.Outcome_);
        Assert.Equal(starter.CodexId, o.Session);
        Assert.Equal(["--no-daemon", "-c", "model_reasoning_summary=detailed", "--", "add pagination"], starter.Specs[0].Arguments);
        Assert.NotEqual(starter.Pids[0], source.ProcessOf(starter.CodexId)!.Id);
        Assert.True(launcher.LaunchedSession(starter.CodexId, source.ProcessOf(starter.CodexId)));
        starter.Exit(starter.Pids[0]);
        starter.Registers = true;
        Assert.Equal("started", (await LaunchAsync(ch, new { prompt = "another session" })).Outcome_);
        Assert.True(launcher.LaunchedSession(starter.CodexId, source.ProcessOf(starter.CodexId)));
        Assert.True(Launcher(Config()).LaunchedSession(starter.CodexId, source.ProcessOf(starter.CodexId)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restart_keeps_a_surviving_launch_unadoptable_without_credentials(bool revoked)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(f.Root, "profile");
        var credentials = new AgentCredentials(folder, "host-id", rootAlive: (_, _) => true);
        var launcher = Launcher(Config(), credentials: revoked ? credentials : null);
        var machine = new MachineInfo("host-id", machineName, "windows", "0.1.0");
        host.Hub.Handler = new SessionService(source, machine, launcher: launcher).HandleAsync;
        var ch = await OpenAsync();
        var launched = await LaunchAsync(ch, new { prompt = "go" });
        Assert.Equal("started", launched.Outcome_);
        var session = launched.Session!;
        if (revoked) { Assert.True(credentials.Revoke(session, "fixture")); }
        else { Assert.False(File.Exists(Path.Combine(folder, AgentCredentials.FileName))); }
        var reopened = new AgentCredentials(folder, "host-id", rootAlive: (_, _) => true);
        Assert.Equal(0, reopened.Count);
        await using var rediscovered = new SessionSource(f.Options(), f.Processes);
        await rediscovered.RefreshAsync();
        var restarted = new SessionService(rediscovered, machine, launcher: Launcher(Config(), credentials: reopened, discovery: rediscovered));
        var refusal = Assert.Throws<InvalidOperationException>(() => restarted.ProcessForAdoption(session));
        Assert.Contains("host launched", refusal.Message);
        var process = rediscovered.ProcessOf(session)!;
        var provenance = new LaunchProvenance(Path.Combine(folder, "launch-provenance.json"), logged.Enqueue);
        Assert.True(provenance.Contains(session.ToUpperInvariant(), process));
        Assert.False(provenance.Contains(session, process with { Id = process.Id + 1 }));
        Assert.False(provenance.Contains(session, process with { StartedAt = process.StartedAt!.Value.AddHours(1) }));
    }

    [Theory]
    [InlineData("not-json", true)]
    [InlineData("null", true)]
    [InlineData("{\"11111111-1111-4111-8111-111111111111\":{\"session\":null,\"process\":null}}", true)]
    [InlineData("oversized", true)]
    [InlineData("{\"11111111-1111-4111-8111-111111111111\":{\"session\":\"\",\"process\":null}}", false)]
    public void Corrupt_or_unfinished_launch_provenance_never_allows_adoption(string json, bool corrupt)
    {
        var folder = Directory.CreateDirectory(Path.Combine(f.Root, "profile")).FullName;
        File.WriteAllText(Path.Combine(folder, "launch-provenance.json"), json == "oversized" ? new string(' ', 4 * 1024 * 1024 + 1) : json);
        var restarted = Launcher(Config());
        Assert.Throws<InvalidOperationException>(() => restarted.LaunchedSession(starter.CodexId, null));
        if (corrupt) { Assert.Contains(logged, line => line.Contains("launch provenance could not be read")); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_provenance_write_failure_preserves_credential_cleanup_or_the_registered_session(bool cannotStart)
    {
        var file = Path.Combine(f.Root, "profile", "launch-provenance.json");
        var saved = file + ".saved";
        starter.BeforeStart = () => { File.Move(file, saved); Directory.CreateDirectory(file); };
        starter.Throws = cannotStart ? new IOException("start failed") : null;
        var credentials = new RecordedCredentials();
        var launcher = Launcher(Config(), credentials: credentials);
        var noted = false;
        launcher.SessionStarted += (_, _) => noted = true;

        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

        if (cannotStart) { Assert.Contains(credentials.Calls, call => call.StartsWith("abandon ", StringComparison.Ordinal)); }
        else { Assert.Equal(LaunchOutcome.Started, result.Outcome); Assert.True(noted); }
        Assert.Contains(logged, line => line.Contains("launch provenance could not be saved"));
        Assert.Throws<InvalidOperationException>(() => launcher.LaunchedSession(starter.CodexId, null));
        Directory.Delete(file);
        File.Move(saved, file);
        var restarted = new LaunchProvenance(file, logged.Enqueue);
        Assert.Throws<InvalidOperationException>(() => restarted.Contains(credentials.Calls[0].Split(' ')[1], null));
    }

    [Fact]
    public void A_failed_process_binding_keeps_the_durable_launch_intent_after_restart()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var file = Path.Combine(f.Root, "profile", "launch-provenance.json");
        var provenance = new LaunchProvenance(file, logged.Enqueue);
        var request = Guid.NewGuid();
        provenance.Preparing(request);
        using (var locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Throws<InvalidOperationException>(() => provenance.Bound(request, starter.CodexId, new SessionProcess(1234, DateTimeOffset.UtcNow)));
        }
        var restarted = new LaunchProvenance(file, logged.Enqueue);
        Assert.Throws<InvalidOperationException>(() => restarted.Contains(starter.CodexId, new SessionProcess(1234, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public async Task A_Codex_asking_whether_to_trust_its_folder_is_left_for_the_machine_and_other_launches_are_busy_meanwhile()
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        starter.Registers = false;
        screens.Rows = ["  Folder access", $"  {app}", "  Trust this folder? Codex can read, edit, and run files here, subject to your permission settings.", "› 1. Trust and continue", "  2. Quit"];
        var ch = await OpenAsync();

        var first = await LaunchAsync(ch, new { agent = "codex", workspace = "App", prompt = "add pagination" });

        Assert.Equal("unconfirmed", first.Outcome_);
        Assert.Contains("Codex started, and is asking whether to trust App. Only a person at the machine can answer that", first.Reason);
        Assert.Equal(("busy", "Busy: Codex in App is waiting for a person to answer whether to trust that folder, so nothing was launched. Try again in a couple of minutes."),
            Pair(await LaunchAsync(ch, new { agent = "codex", workspace = "API", prompt = "two" })));
        Assert.Single(starter.Specs);
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task Two_codex_launches_at_once_each_get_the_session_their_own_agent_chose()
    {
        const string First = "71111111-1111-4111-8111-111111111111", Second = "72222222-2222-4222-8222-222222222222";
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        starter.Registers = false;
        // The first's wait spans both launches and the second's registration: the clock stands still until it is told to run, so it cannot run out (5 s did on a slow runner, main e50ec8e7).
        Serve(Config());
        var ch = await OpenAsync();
        var first = LaunchAsync(ch, new { agent = "codex", prompt = "one" });
        await WaitAsync(() => Task.FromResult(starter.Pids.Count == 1));
        var second = LaunchAsync(ch, new { agent = "codex", prompt = "two" });
        await WaitAsync(() => Task.FromResult(starter.Pids.Count == 2));

        // The second's agent registers first: it is the second's, and the first goes on waiting.
        starter.RegisterCodex(starter.Specs[1], starter.Pids[1], 7002, Second);
        Assert.Equal(("started", Second), ((await second).Outcome_, (await second).Session));
        Assert.False(first.IsCompleted);

        starter.RegisterCodex(starter.Specs[0], starter.Pids[0], 7001, First);
        Assert.Equal(("started", First), ((await first).Outcome_, (await first).Session));
    }

    [Fact]
    public async Task A_session_being_resumed_is_not_resumed_again_by_another_press_until_its_agent_has_gone()
    {
        const string Id = "77777777-7777-4777-8777-777777777777";
        Resumable(Id, app, "Ship it");
        starter.Registers = false;
        Serve(Config(), wait: TimeSpan.FromMilliseconds(400));
        var ch = await OpenAsync();

        // Two presses at once, from two devices, say: one agent starts, the other is turned away.
        var a = LaunchAsync(ch, new { resume = Id });
        var b = LaunchAsync(ch, new { resume = Id });
        Assert.Equal(["refused", "unconfirmed"], new[] { (await a).Outcome_, (await b).Outcome_ }.Order());
        Assert.Single(starter.Specs);

        // Still starting after its launch has answered: not offered, and not started again.
        var options = await RequestAsync(ch, LaunchProtocol.Options, new { });
        Assert.DoesNotContain(options.GetProperty("resumable").EnumerateArray(), r => r.GetProperty("id").GetString() == Id);
        Assert.Equal(("refused", "that session is already running; two agents on one session would corrupt it"), Pair(await LaunchAsync(ch, new { resume = Id })));
        Assert.Single(starter.Specs);

        // Once its agent has gone, it can be resumed again.
        starter.Exit(starter.Pids[0]);
        Assert.Equal("unconfirmed", (await LaunchAsync(ch, new { resume = Id })).Outcome_);
        Assert.Equal(2, starter.Specs.Count);
    }

    static (string, string?) Pair(Outcome o) => (o.Outcome_, o.Reason);

    [Fact]
    public async Task While_Copilot_discovery_is_held_none_of_its_sessions_is_offered_for_resume_and_resuming_one_is_busy()
    {
        const string Id = "88888888-8888-4888-8888-888888888888";
        Resumable(Id, app, "Ship it");
        // A Copilot no session accounts for: it may be that very session, running unseen.
        f.Processes.Run(AgentKind.Copilot, 950, "copilot", DateTimeOffset.UtcNow);
        await source.RefreshAsync();
        var ch = await OpenAsync();

        Assert.Empty((await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("resumable").EnumerateArray());
        var held = await LaunchAsync(ch, new { resume = Id });
        Assert.Equal("busy", held.Outcome_);
        Assert.Contains("an unrecognised copilot process (pid 950)", held.Reason);
        Assert.Empty(starter.Specs);
        // A new session decides nothing from an absence, so it still starts.
        Assert.Equal("started", (await LaunchAsync(ch, new { prompt = "go" })).Outcome_);

        f.Processes.Exit(AgentKind.Copilot, 950);
        await source.RefreshAsync();
        Assert.Contains((await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("resumable").EnumerateArray(), r => r.GetProperty("id").GetString() == Id);
        Assert.Equal("started", (await LaunchAsync(ch, new { resume = Id })).Outcome_);
    }

    [Fact]
    public async Task A_new_Codex_session_is_not_launched_while_Codex_discovery_is_held_since_it_is_bound_by_appearing_first()
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        Directory.CreateDirectory(f.CodexRegistrations);
        f.Processes.Run(AgentKind.Codex, 960, "codex", DateTimeOffset.UtcNow);
        await source.RefreshAsync();
        var ch = await OpenAsync();

        var o = await LaunchAsync(ch, new { agent = "codex", prompt = "add pagination" });

        Assert.Equal("busy", o.Outcome_);
        Assert.Contains("an unrecognised codex process (pid 960)", o.Reason);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task A_hold_that_begins_while_the_worktree_is_made_stops_the_launch_before_anything_starts()
    {
        Git(f.Root, "init", "-q", "-b", "main", app);
        File.WriteAllText(Path.Combine(app, "README.md"), "hi\n");
        Git(app, "add", ".");
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "one");
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        Directory.CreateDirectory(f.CodexRegistrations);
        // The worktree's name is the moment it is made; a Codex nothing accounts for appears then.
        Serve(Config(c => c with { Workspaces = [new("App", app, true)] }), now: () =>
        {
            f.Processes.Run(AgentKind.Codex, 970, "codex", DateTimeOffset.UtcNow);
            source.RefreshAsync().GetAwaiter().GetResult();
            return DateTime.Now;
        });
        var ch = await OpenAsync();

        var o = await LaunchAsync(ch, new { agent = "codex", prompt = "add pagination" });

        Assert.Equal("busy", o.Outcome_);
        Assert.Contains("an unrecognised codex process (pid 970)", o.Reason);
        Assert.Empty(starter.Specs);
    }
}

public abstract partial class LaunchFlowFixture
{
    private protected void Resumable(string id, string cwd, string summary, DateTimeOffset? updated = null)
    {
        var dir = Directory.CreateDirectory(Path.Combine(f.CopilotHome, "session-state", id)).FullName;
        File.WriteAllText(Path.Combine(dir, "workspace.yaml"), $"id: {id}\ncwd: '{cwd}'\nsummary: {summary}\n"
            + (updated is { } u ? $"updated_at: {u.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\n" : ""));
    }

    // A Claude session as its own store keeps it: a project folder's transcript, named by its
    // first prompt's AI title.
    private protected void ClaudeResumable(string id, string cwd, string title)
    {
        var project = Directory.CreateDirectory(Path.Combine(f.ClaudeHome, "projects", "-" + Path.GetFileName(cwd))).FullName;
        File.WriteAllText(Path.Combine(project, id + ".jsonl"),
            JsonSerializer.Serialize(new { type = "user", cwd, message = new { content = new[] { new { type = "text", text = title } } } }) + "\n"
            + JsonSerializer.Serialize(new { type = "ai-title", aiTitle = title }) + "\n");
    }

    private protected void Live(string id, int pid)
    {
        f.CopilotSession(id, pid, lockWrite: DateTimeOffset.UtcNow);
        f.Processes.Run(AgentKind.Copilot, pid, $"copilot --session-id {id}", DateTimeOffset.UtcNow.AddSeconds(-5));
        source.RefreshAsync().GetAwaiter().GetResult();
    }

    private protected static void Git(string dir, params string[] args)
    {
        var r = AgentBridge.Host.Delivery.Launch.Git.Run(dir, args);
        Assert.True(r.Ok, $"git {string.Join(' ', args)}: {r.Said}");
    }

    // The launch service's log, as the host's log would have it, and a wait for one of its lines (#4229). The wait is driven by the line being logged,
    // not polled on the wall clock: the host logs it from the launch's follow, which a loaded machine can be slow to get round to, and a 10 s poll could
    // run out before it did. The backstop only ends a wait that can never be answered, and the failure says what the host did log.
    readonly List<(string Fragment, TaskCompletionSource Done)> logWaits = [];
    static readonly TimeSpan LogBackstop = TimeSpan.FromSeconds(60);

    private protected void Log(string line)
    {
        logged.Enqueue(line);
        lock (logWaits)
        {
            foreach (var wait in logWaits.Where(w => line.Contains(w.Fragment, StringComparison.Ordinal)).ToList())
            {
                wait.Done.TrySetResult();
                logWaits.Remove(wait);
            }
        }
    }

    private protected async Task WaitForLogAsync(string fragment, TimeSpan? backstop = null)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (logWaits)
        {
            // Checked and registered together with Log's look at the waiters, so a line logged in between is never missed.
            if (logged.Any(l => l.Contains(fragment, StringComparison.Ordinal))) { return; }
            logWaits.Add((fragment, done));
        }
        try { await done.Task.WaitAsync(backstop ?? LogBackstop); }
        catch (TimeoutException)
        {
            lock (logWaits) { logWaits.RemoveAll(w => w.Done == done); }
            Assert.Fail($"the host never logged \"{fragment}\"; it logged: {string.Join(" | ", logged)}");
        }
    }

    // A folder-trust answer given straight to FolderTrustAnswers, bounded as one through the relay is. Time stands still here, so a
    // confirmation that never sees its session waits for ever: that hung the test host until the 5-minute watchdog killed it, with
    // no word of what the launch had done (#9331, #10426).
    private protected async Task<TrustAnswerResult> AnswerTrustAsync(FolderTrustAnswers answers, string peer, object request, TimeSpan? backstop = null)
    {
        var bound = backstop ?? LogBackstop;
        try { return await answers.AnswerAsync(peer, JsonSerializer.SerializeToElement(request, ProtocolJson.Options)).WaitAsync(bound); }
        catch (TimeoutException) { throw new Xunit.Sdk.XunitException($"the folder-trust answer did not return within {bound.TotalSeconds:0.#} s; the host logged: {string.Join(" | ", logged)}"); }
    }

    private protected static async Task WaitAsync(Func<Task<bool>> done)
    {
        var until = DateTime.UtcNow + Patience;
        while (!await done())
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            await Task.Delay(25);
        }
    }

    // For what waits on the launch's follow, which runs on the clock's time: one look every 25 ms of it
    // for the whole follow, each real work, so how long it takes on the wall clock grows with the load
    // (#1563: 1 in 300 runs with the cores busy ran out the 10 s before the follow ended). It is
    // patient while the clock moves on, and gives up only once it has stood still for Patience.
    private protected async Task WaitWhileClockRunsAsync(Func<Task<bool>> done)
    {
        var seen = clock.GetTimestamp();
        var until = DateTime.UtcNow + Patience;
        while (!await done())
        {
            var at = clock.GetTimestamp();
            if (at != seen) { (seen, until) = (at, DateTime.UtcNow + Patience); }
            Assert.True(DateTime.UtcNow < until, "timed out: the clock stood still");
            await Task.Delay(25);
        }
    }

    private protected sealed class FakeProbe : IAgentHaBridgeProbe
    {
        public string? Reason;

        public string? Active() => Reason;
    }

    // Copilot's window ready for a prompt, as 1.0.105 draws it: its input box and key footer.
    private protected static readonly IReadOnlyList<string> CopilotReady = ["╻▄▄▄▄▄▄▄▄", "┃", "╹▀▀▀▀▀▀▀▀", " ← open sidebar · Interactive · Allow All · / commands · ? help · tab next tab"];

    // Shows the rows it is given as every session's screen, and records anything typed, which
    // a launch must never do.
    private protected sealed class FakeScreens : IConsoleInjector
    {
        public volatile IReadOnlyList<string>? Rows = CopilotReady;
        public readonly List<int> Typed = [];
        public readonly List<KeyPlan> Plans = [];
        public int Reads;
        public readonly List<(int Process, DateTimeOffset Created, int Columns)> Sizes = [];
        public Func<Task<ConsoleWidth>>? Size;
        public Task<ConsoleWidth> SizeForLaunchAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default)
        {
            lock (Sizes) { Sizes.Add((processId, createdAt, columns)); }
            return Size?.Invoke() ?? Task.FromResult(new ConsoleWidth(columns, null, false));
        }
        // What the agent does with keys that reached it (a folder-trust answer).
        public Action<KeyPlan>? OnTyped;
        public InjectionResult? Fails;
        public Exception? Throws;
        // Runs while a plan waits for the typing slot: what changes at the machine meanwhile.
        public Action? BeforeTyping;
        // What the worker says once the keys went, when not "typed": an Esc that closed the
        // agent can end its attach first (interrupted).
        public InjectionResult? Then;

        // As the worker does: nothing is typed unless the rows a send expects are still there.
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            lock (Typed) { Typed.Add(processId); Plans.Add(plan); }
            if (Throws is { } broken) { throw broken; }
            if (Fails is { } failed) { return Task.FromResult(failed); }
            // As the worker asks once it holds the typing slot.
            BeforeTyping?.Invoke();
            if (plan.Proceed?.Invoke() is { } stop) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, $"stopped before typing: {stop}")); }
            var rows = Rows ?? [];
            foreach (var expect in plan.Sends.SelectMany(s => s.Expect ?? []))
            {
                if (expect.Row >= rows.Count || rows[expect.Row].TrimEnd(' ') != expect.Text.TrimEnd(' ')) { return Task.FromResult(new InjectionResult(InjectionStatus.NothingTyped, "fail screen 0")); }
            }
            OnTyped?.Invoke(plan);
            return Task.FromResult(Then ?? new InjectionResult(InjectionStatus.Typed, "ok"));
        }

        // A window that cannot be read: one whose process has gone.
        public Func<int, bool>? Unreadable;
        public Func<ConsoleScreen>? Screen;

        public async Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            if (Unreadable?.Invoke(processId) == true) { throw new IOException($"no console for pid {processId}"); }
            if (Screen is { } screen) { return screen(); }
            // The window as it is when the read begins, returned once the read is done.
            var rows = Rows ?? [];
            if (Reading is { } reading) { await reading(); }
            return new ConsoleScreen([.. rows.Select(Worker.Read)], null);
        }

        // Awaited while a read is on its way: where a test holds one.
        public Func<Task>? Reading;
    }

    private protected sealed class FakeLocator : IAgentLocator
    {
        public readonly Dictionary<string, string> Installed = [];
        public string? PathEnvironment;
        public Action? Finding;

        public string? Find(Launcher launcher, AgentConfig config) { Finding?.Invoke(); return Installed.GetValueOrDefault(launcher.Id); }
        public string? ChildPath() => PathEnvironment;
    }

    private protected sealed class FakeRunner : ICommandRunner
    {
        public string Profiles = "No profiles configured.\n";
        // Runs while the host waits for Agency's session list.
        public Action? OnSessions;

        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (arguments[0] == "config") { return Task.FromResult(new CommandResult(true, false, 0, Profiles)); }
            OnSessions?.Invoke();
            return Task.FromResult(new CommandResult(true, false, 0, """{"sessions":[]}"""));
        }
    }

    // Plays the agent: on start, it writes the session an agent would register (a Copilot
    // session folder and its process; for Codex, a registration under a session id of its own),
    // unless told it does not register.
    private protected sealed class FakeStarter(Fixture f) : IAgentStarter
    {
        public readonly List<StartSpec> Specs = [];
        public string? Unavailable_;
        public Func<string>? ConsoleRuntime;
        public volatile bool Registers = true;
        public bool ExitsAtOnce;
        // Starting the agent fails with this.
        public Exception? Throws;
        public Action? BeforeStart;
        public Action<StartSpec>? Connecting;
        public Action<Started>? AfterStart;
        // The launcher hands its session to a process of its own (its pid + 3000) and exits.
        public bool HandsOn;
        public readonly string CodexId = "66666666-6666-4666-8666-666666666666";
        public readonly List<int> Pids = [];
        readonly HashSet<int> running = [];
        readonly Dictionary<int, int> parents = [];
        int next = 4000;

        public string? Unavailable() => Unavailable_;

        public string? CommandLine(StartSpec spec, out string? problem) => ConsoleStartup.Command(spec, "fixture-pipe", false, out problem, ConsoleRuntime is null ? null : new SessionJobCaps(), ConsoleRuntime)?.Console.CommandLine;

        public async Task<Started> StartAsync(StartSpec spec, Action<Started> register, SemaphoreSlim? creation = null)
        {
            Connecting?.Invoke(spec);
            creation?.Wait();
            try { if (await spec.LapsedAsync(CancellationToken.None) is { } lapsed) { throw new StartLapsedException(lapsed); } var started = Start(spec); register(started); return started; }
            finally { creation?.Release(); }
        }

        public Started Start(StartSpec spec)
        {
            BeforeStart?.Invoke();
            if (Throws is { } broken) { throw broken; }
            int pid;
            lock (Specs) { Specs.Add(spec); pid = ++next; Pids.Add(pid); if (!ExitsAtOnce) { running.Add(pid); } if (HandsOn) { running.Add(pid + 3000); } }
            if (Registers) { Register(spec, HandsOn ? pid + 3000 : pid); }
            var started = new Started(pid, DateTimeOffset.UtcNow);
            AfterStart?.Invoke(started);
            return started;
        }

        public bool Running(Started started)
        {
            Looking?.Invoke();
            lock (Specs) { return running.Contains(started.ProcessId); }
        }

        // Runs as the host asks whether a process still runs: where a test holds the host's
        // following of a launch between two of its looks.
        public Action? Looking;

        // As the process tree does: the process started, or one under it.
        public bool? Owns(Started started, int processId)
        {
            lock (Specs)
            {
                if (!running.Contains(started.ProcessId)) { return null; }
                return processId == started.ProcessId || parents.GetValueOrDefault(processId) == started.ProcessId;
            }
        }

        // As the process goes: for the host's discovery too, which lists the agent's processes. It
        // was only forgotten here, so discovery still listed the "closed" agent's process: the
        // host took the launcher to have handed its session on, read the question again from that
        // session's window, and was busy once more after a Quit had closed the agent (#416).
        public void Exit(int pid)
        {
            lock (Specs) { running.Remove(pid); }
            foreach (var agent in Enum.GetValues<AgentKind>()) { f.Processes.Exit(agent, pid); }
        }

        public void Register(StartSpec spec) => Register(spec, 9000 + Specs.IndexOf(spec));

        // Codex's own process, under the launcher started for it, registering the session it chose.
        public void RegisterCodex(StartSpec spec, int launcher, int pid, string id)
        {
            lock (Specs) { parents[pid] = launcher; }
            RegisterCodex(spec, pid, id);
        }

        void RegisterCodex(StartSpec spec, int pid, string id)
        {
            var transcript = f.CodexTranscript(id);
            Fixture.Append(transcript, Codex.Line("session_meta", new { id, cwd = spec.WorkingDirectory }, 0));
            f.CodexRegistration(id, pid, transcript, updated: DateTimeOffset.UtcNow);
            f.Processes.Run(AgentKind.Codex, pid, "codex", DateTimeOffset.UtcNow);
        }

        public void Register(StartSpec spec, int pid)
        {
            if (spec.Executable.EndsWith("codex.cmd", StringComparison.Ordinal))
            {
                RegisterCodex(spec, pid, CodexId);
                return;
            }
            var args = spec.Arguments.ToList();
            var id = args[args.IndexOf("--session-id") + 1];
            var started = DateTimeOffset.UtcNow;
            f.CopilotSession(id, pid, lockWrite: started.AddSeconds(1));
            f.Processes.Run(AgentKind.Copilot, pid, $"copilot --session-id {id}", started);
        }
    }
}
