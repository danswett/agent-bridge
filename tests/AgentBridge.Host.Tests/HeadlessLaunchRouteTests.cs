using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// L3 of headless launch (inbox-contract §6): a headless request never reaches the console launcher. It is settled as a console launch is
// (workspace, model, permissions, the launch's Copilot account) and the host's headless path takes the result, or it is refused. Its requests
// ask for Allow all: a headless session cannot answer permission prompts yet (#8539), and the fixture's config asks.
public sealed class HeadlessLaunchRouteTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    static LaunchRequest Request() => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Headless = true, Prompt = "go", Permissions = LaunchProtocol.AllowAll };

    sealed class Taken : IHeadlessLauncher
    {
        public readonly List<HeadlessStart> Seen = [];
        public bool Composed { get; init; } = true;
        // What the headless side would refuse a new launch for (its account, its launch store's room).
        public string? Refuses { get; init; }
        public string? Admits() => Refuses;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct)
        {
            Seen.Add(start);
            return Task.FromResult(new LaunchResult(LaunchOutcome.Unconfirmed, "keeper starting"));
        }
    }

    sealed class Account(LaunchAccount answer) : ILaunchAccount
    {
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken) => Task.FromResult(answer);
    }

    [Fact]
    public async Task A_headless_request_is_settled_with_its_account_then_goes_to_the_headless_path_and_never_starts_a_console()
    {
        var taken = new Taken();
        var request = Request() with { Model = "auto", Permissions = LaunchProtocol.AllowAll };
        var result = await Launcher(Config(), headless: taken, account: new Account(LaunchAccount.Allowed("fake-pat-headless")))
            .LaunchAsync(request, "phone");

        Assert.Equal((LaunchOutcome.Unconfirmed, "keeper starting"), (result.Outcome, result.Reason));
        var start = Assert.Single(taken.Seen);
        Assert.Equal(("phone", Guid.Parse(request.Request), Config().Workspaces[0].Path, @"C:\fake\copilot.exe", "auto", true),
            (start.Peer, start.Key, start.Directory, start.Copilot, start.Model, start.AllowAll));
        Assert.Equal("fake-pat-headless", start.Environment["COPILOT_GITHUB_TOKEN"]);
        Assert.Null(start.Environment[Launchers.TokenVariable]);
        Assert.Empty(starter.Specs);
    }

    // The launch form offers its Headless tick only while the host has its headless path, composed, and the person's switch is on; and (#8558)
    // only with permissions Allow all, which the options say beside it.
    [Fact]
    public async Task Launch_options_offer_headless_only_with_the_path_composed_and_the_switch_on()
    {
        var offered = await Launcher(Config(), headless: new Taken(), headlessOn: () => true).OptionsAsync();
        Assert.True(offered.Headless);
        Assert.Equal(LaunchProtocol.AllowAll, offered.HeadlessPermissions);
        var off = await Launcher(Config(), headless: new Taken(), headlessOn: () => false).OptionsAsync();
        Assert.Null(off.Headless);
        Assert.Null(off.HeadlessPermissions);
        Assert.Null((await Launcher(Config(), headlessOn: () => true).OptionsAsync()).Headless);
        Assert.Null((await Launcher(Config(), headless: new Taken { Composed = false }, headlessOn: () => true).OptionsAsync()).Headless);
        Assert.Null((await Launcher(Config(), headless: new Taken { Refuses = "the headless launch store has no room (backpressure: launches)" }, headlessOn: () => true).OptionsAsync()).Headless);
    }

    [Fact]
    public async Task A_headless_request_the_account_check_refuses_reaches_nothing()
    {
        var taken = new Taken();
        var result = await Launcher(Config(), headless: taken, account: new Account(LaunchAccount.Refuse("no premium interactions left"))).LaunchAsync(Request(), "phone");
        Assert.Equal((LaunchOutcome.Refused, "no premium interactions left"), (result.Outcome, result.Reason));
        Assert.Empty(taken.Seen);
        Assert.Empty(starter.Specs);
    }

    // The pilot runs a new Copilot session in a plain approved workspace; an isolated workspace, a resume or another agent is refused.
    [Theory]
    [InlineData("isolated")]
    [InlineData("agency")]
    // X4: the protocol lets a headless Codex launch, with or without Plan mode, through its own check; the route takes Codex only
    // with agents.headless.codex on (below), so with it unset the host refuses it here, and nothing starts.
    [InlineData("codex")]
    [InlineData("codex-plan")]
    public async Task The_pilot_takes_only_a_new_copilot_session_in_a_plain_workspace(string which)
    {
        locator.Installed["codex"] = @"C:\fake\codex.exe";
        var taken = new Taken();
        var config = which == "isolated" ? Config(c => c with { Workspaces = [c.Workspaces[0] with { Isolate = true }] }) : Config();
        var asked = Request() with { Agent = which switch { "agency" => "agency", "codex" or "codex-plan" => "codex", _ => "copilot" }, Plan = which == "codex-plan" ? true : null };
        var codex = which.StartsWith("codex", StringComparison.Ordinal);
        if (codex) { Assert.Null(LaunchProtocol.Check(asked)); }
        var result = await Launcher(config, headless: taken).LaunchAsync(asked, "phone");
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        // Codex installed (above), so the launch passes "offered" and is refused by the route's own Codex switch, not before it.
        if (codex) { Assert.Equal("agents.headless.codex is off on this host", result.Reason); }
        Assert.Empty(taken.Seen);
        Assert.Empty(starter.Specs);
    }

    // X4 (K3d): with the person's agents.headless.codex stated on, a headless Codex launch goes to the headless path as Codex:
    // Codex's executable, Plan mode only when asked, and nothing of Copilot's account.
    static LaunchRequest CodexRequest(bool plan = false) => Request() with { Agent = "codex", Permissions = LaunchProtocol.AllowAll, Plan = plan ? true : null };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_its_switch_on_a_headless_Codex_launch_goes_to_the_headless_path_as_Codex_and_never_starts_a_console(bool planning)
    {
        locator.Installed["codex"] = @"C:\fake\codex.exe";
        var taken = new Taken();
        // An account check that would refuse: it is Copilot's, and a Codex launch is not put to it.
        var result = await Launcher(Config(), headless: taken, headlessCodexOn: () => true, account: new Account(LaunchAccount.Refuse("no premium interactions left")))
            .LaunchAsync(CodexRequest(planning), "phone");

        Assert.Equal((LaunchOutcome.Unconfirmed, "keeper starting"), (result.Outcome, result.Reason));
        var start = Assert.Single(taken.Seen);
        Assert.Equal(("codex", planning, true, Config().Workspaces[0].Path), (start.Agent, start.Plan, start.AllowAll, start.Directory));
        Assert.EndsWith("codex.exe", start.Copilot, StringComparison.OrdinalIgnoreCase);
        // Removed, not just left unset: the keeper inherits the host's environment, which may carry a Copilot token of its own.
        Assert.True(start.Environment.TryGetValue("COPILOT_GITHUB_TOKEN", out var token) && token is null);
        Assert.Empty(starter.Specs);
    }

    public static TheoryData<string, string> CodexRefused => new()
    {
        { "off", "agents.headless.codex is off on this host" },
        { "copilot-on-only", "agents.headless.codex is off on this host" },
        { "ask", "nothing answers its approval requests yet" },
        { "isolated", "plain approved workspace" },
    };

    [Theory, MemberData(nameof(CodexRefused))]
    public async Task A_headless_Codex_launch_is_refused_by_name_before_anything_is_prepared(string how, string why)
    {
        locator.Installed["codex"] = @"C:\fake\codex.exe";
        var taken = new Taken();
        var config = how == "isolated" ? Config(c => c with { Workspaces = [c.Workspaces[0] with { Isolate = true }] }) : Config();
        var request = how == "ask" ? CodexRequest() with { Permissions = LaunchProtocol.Ask } : CodexRequest(plan: true);
        var result = await Launcher(config, headless: taken, headlessOn: () => true, headlessCodexOn: how is "off" or "copilot-on-only" ? (how == "off" ? null : () => false) : () => true)
            .LaunchAsync(request, "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains(why, result.Reason);
        Assert.Empty(taken.Seen);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task Launch_options_say_which_agents_are_offered_headless_each_by_its_own_switch()
    {
        locator.Installed["codex"] = @"C:\fake\codex.exe";
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        async Task<(bool? Top, bool? Copilot, bool? Codex, bool? Plan, bool? Claude)> Offered(Func<bool>? copilot, Func<bool>? codex, IHeadlessLauncher? headless)
        {
            var o = await Launcher(Config(), headless: headless, headlessOn: copilot, headlessCodexOn: codex).OptionsAsync();
            LaunchAgent A(string id) => o.Agents.Single(a => a.Id == id);
            return (o.Headless, A("copilot").Headless, A("codex").Headless, A("codex").Plan, A("claude").Headless ?? A("claude").Plan);
        }
        Assert.Equal((true, true, true, true, (bool?)null), await Offered(() => true, () => true, new Taken()));
        Assert.Equal((true, true, (bool?)null, (bool?)null, (bool?)null), await Offered(() => true, null, new Taken()));
        Assert.Equal(((bool?)null, (bool?)null, true, true, (bool?)null), await Offered(() => false, () => true, new Taken()));
        // No headless path, or one not composed: nothing is offered whatever the switches say.
        Assert.Equal(((bool?)null, (bool?)null, (bool?)null, (bool?)null, (bool?)null), await Offered(() => true, () => true, null));
        Assert.Equal(((bool?)null, (bool?)null, (bool?)null, (bool?)null, (bool?)null), await Offered(() => true, () => true, new Taken { Composed = false }));
        // A launch store with no room admits no headless launch, so no agent is offered one (#7634's backpressure).
        Assert.Equal(((bool?)null, (bool?)null, (bool?)null, (bool?)null, (bool?)null),
            await Offered(() => true, () => true, new Taken { Refuses = "the headless launch store has no room (backpressure: launches)" }));
    }

    // Owner decision (Dec 15, headless by default): an agent's ungranted fleet launch that leaves headless unset is headless whenever this host
    // takes it, and typed otherwise, the reason logged and never a refusal; false (--typed) is typed; a person's unset launch stays typed.
    [Theory]
    [InlineData("default", true, null)]
    [InlineData("switch off", false, "agents.headless.copilot is off")]
    [InlineData("worktree", false, "a new worktree runs typed")]
    // #7634 P1 (both families): the launch store's 128 rows are never reclaimed; a full store is typed, never a refusal.
    [InlineData("store full", false, "the headless launch store has no room (backpressure: launches)")]
    [InlineData("typed", false, null)]
    [InlineData("person", false, null)]
    public async Task An_agents_launch_is_headless_by_default_where_this_host_takes_it_and_typed_otherwise(string which, bool headless, string? why)
    {
        var taken = new Taken { Refuses = which is "store full" or "worktree" ? "the headless launch store has no room (backpressure: launches)" : null };
        var config = which switch
        {
            "worktree" => Config(c => c with { Workspaces = [c.Workspaces[0] with { Isolate = true }] }),
            _ => Config(),
        };
        var request = Request() with { Headless = which == "typed" ? false : null };
        var launcher = Launcher(config, headless: taken, headlessOn: () => which != "switch off", wait: TimeSpan.FromMilliseconds(200));

        var result = which == "person" ? await launcher.LaunchAsync(request, "phone")
            : await launcher.LaunchWorkerAuditedAsync(request, "agent:worker", _ => _ => { }, () => null);

        // A worktree's typed agent launch needs the host's agent worktree check, which this fixture has not: refused for that, never for headless.
        if (which == "worktree") { Assert.DoesNotContain("headless", result.Reason ?? ""); }
        else { Assert.True(result.Outcome != LaunchOutcome.Refused, result.Reason + " | " + string.Join(" | ", logged)); }
        Assert.Equal((headless ? 1 : 0, headless || which == "worktree" ? 0 : 1), (taken.Seen.Count, starter.Specs.Count));
        Assert.Equal(why is not null, logged.Any(l => l.Contains("typed, not headless by default", StringComparison.Ordinal)));
        if (why is not null) { Assert.Contains(logged, l => l.Contains(why, StringComparison.Ordinal)); }
        // A launch that is typed anyway is typed for that reason, before the headless store is asked.
        if (which == "worktree") { Assert.DoesNotContain(logged, l => l.Contains("no room", StringComparison.Ordinal)); }
    }

    // Chief ruling (Dec 15, the owner's full default): an effort the host's own defaults give is not applied and the launch is headless, said in
    // one log line; an effort the launcher asked for keeps it typed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_default_effort_is_dropped_for_headless_and_an_asked_for_one_keeps_the_launch_typed(bool asked)
    {
        var taken = new Taken();
        var config = Config(c => c with { Agents = new Dictionary<string, AgentConfig> { ["copilot"] = new() { Effort = "high", Efforts = ["low", "high"] } } });
        var request = Request() with { Headless = null, Effort = asked ? "low" : null };
        var launcher = Launcher(config, headless: taken, headlessOn: () => true, wait: TimeSpan.FromMilliseconds(200));

        var result = await launcher.LaunchWorkerAuditedAsync(request, "agent:worker", _ => _ => { }, () => null);

        Assert.NotEqual(LaunchOutcome.Refused, result.Outcome);
        Assert.Equal((asked ? 0 : 1, asked ? 1 : 0), (taken.Seen.Count, starter.Specs.Count));
        Assert.Equal(!asked, logged.Any(l => l.Contains("headless by default; the host's default effort 'high' and context '' are not applied", StringComparison.Ordinal)));
        Assert.Equal(asked, logged.Any(l => l.Contains("typed, not headless by default: an effort or context was asked for", StringComparison.Ordinal)));
    }

    sealed class Excluding(HashSet<string> excluded) : ILaunchAccount
    {
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken)
        { excluded.Add("App"); return Task.FromResult(LaunchAccount.Allowed("fake-pat-headless")); }
    }

    sealed class Spawning(HashSet<string> excluded) : IHeadlessLauncher
    {
        public bool Composed => true;
        public string? Admits() => null;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct)
        {
            excluded.Add("App");
            return Task.FromResult(start.StillFresh?.Invoke() is { } stale ? new LaunchResult(LaunchOutcome.Refused, stale) : new(LaunchOutcome.Unconfirmed, "keeper starting"));
        }
    }

    // #9075 review: an agent's headless launch by path is held to the person's agent exclusions after its awaited checks and at the keeper's spawn.
    [Theory]
    [InlineData("account")]
    [InlineData("spawn")]
    public async Task An_agents_headless_launch_by_path_is_refused_scope_for_an_exclusion_made_while_it_waited(string when)
    {
        var excluded = new HashSet<string>();
        var inside = Directory.CreateDirectory(Path.Combine(app, "sub")).FullName;
        var launcher = when == "account"
            ? Launcher(Config(), headless: new Taken(), account: new Excluding(excluded), agentExcludedWorkspace: excluded.Contains)
            : Launcher(Config(), headless: new Spawning(excluded), agentExcludedWorkspace: excluded.Contains);
        var result = await launcher.LaunchWorkerAuditedAsync(Request() with { Workspace = inside }, "agent:worker", _ => _ => { }, () => null);
        Assert.Equal((LaunchOutcome.Refused, "scope"), (result.Outcome, result.Reason));
        Assert.Empty(starter.Specs);
    }

    // #8539: a headless session cannot answer permission prompts yet, so Ask runs typed by default and an asked-for headless Ask launch is
    // refused before anything starts; allowAll stays headless.
    [Theory]
    [InlineData("asked", LaunchProtocol.Ask)]
    [InlineData("default", LaunchProtocol.Ask)]
    [InlineData("default config", null)]
    [InlineData("asked", LaunchProtocol.AllowAll)]
    public async Task A_headless_launch_that_would_ask_for_permissions_is_refused_or_typed(string which, string? permissions)
    {
        var taken = new Taken();
        var config = which == "default config" ? Config(c => c with { Permissions = LaunchProtocol.Ask }) : Config();
        var request = Request() with { Headless = which == "asked" ? true : null, Permissions = permissions };
        var launcher = Launcher(config, headless: taken, headlessOn: () => true, wait: TimeSpan.FromMilliseconds(200));

        var result = which == "asked" ? await launcher.LaunchAsync(request, "phone")
            : await launcher.LaunchWorkerAuditedAsync(request, "agent:worker", _ => _ => { }, () => null);

        if (which == "asked" && permissions == LaunchProtocol.Ask)
        {
            Assert.Equal(LaunchOutcome.Refused, result.Outcome);
            Assert.Contains("cannot answer permission prompts", result.Reason);
            Assert.Equal((0, 0), (taken.Seen.Count, starter.Specs.Count));
        }
        else if (which == "asked")
        {
            Assert.Equal((1, 0), (taken.Seen.Count, starter.Specs.Count));
            Assert.True(Assert.Single(taken.Seen).AllowAll);
        }
        else
        {
            Assert.True(result.Outcome != LaunchOutcome.Refused, result.Reason);
            Assert.Equal((0, 1), (taken.Seen.Count, starter.Specs.Count));
            Assert.Contains(logged, l => l.Contains("typed, not headless by default: permissions are ask", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Without_a_headless_path_it_is_refused_and_never_starts_a_console()
    {
        var result = await Launcher(Config()).LaunchAsync(Request(), "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("headless", result.Reason);
        Assert.Empty(starter.Specs);
    }

    const string Session = "7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";

    sealed class Converting : IHeadlessLauncher
    {
        public bool Composed => true;
        public readonly List<HeadlessSuspended> Adopted = [];
        public readonly List<(HeadlessStart Start, string Session)> Resumed = [];
        public string? AdoptAnswer, ResumeAnswer;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("no launch here");
        public string? Adopt(HeadlessSuspended s) { Adopted.Add(s); return AdoptAnswer; }
        public Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct) { Resumed.Add((start, session)); return Task.FromResult(ResumeAnswer); }
    }

    // Convert to headless: a typed session is resumed by a keeper in its own folder, with its model, Allow all only as asked, at the depth
    // it keeps (unknown, so 1). Nothing reaches its console unless headless and launching are on the account passes and no mail waits for it; the exit adopts it; a console that stays is not resumed.
    // A session that asks for permissions is refused before /exit (#8539): a headless session cannot answer its permission prompts yet.
    [Theory]
    [InlineData("resumed", null)]
    [InlineData("ask", "a headless session cannot answer permission prompts yet; this session asks for permissions, so it was left as it is")]
    [InlineData("account", "no premium interactions left")]
    [InlineData("off", "headless-unavailable")]
    [InlineData("disabled", "kill-switch")]
    [InlineData("stays", "console-did-not-exit")]
    [InlineData("not-adopted", "its console exited but it was not adopted (backpressure: launches); resume it at the machine")]
    [InlineData("resume-fails", "its keeper ended without loading the session")]
    [InlineData("held-at-load", "its console exited but another process may hold it (other-holder); resume it at the machine")]
    [InlineData("mail-waits", "the session still has 2 message(s) waiting for its console; try again once they are delivered")]
    public async Task A_typed_session_converts_to_headless_through_its_console_exit_and_a_resume(string how, string? expected)
    {
        const string Typed = "5b6c7d8e-9f0a-4b1c-8d2e-3f4a5b6c7d8e";
        var started = DateTimeOffset.UtcNow;
        var events = f.CopilotSession(Typed, 7200, lockWrite: started.AddSeconds(1));
        Resumable(Typed, app, "typed");
        Fixture.Append(events, Copilot.Event("session.start", new { sessionId = Typed, selectedModel = "gpt-6.1-sol" }, 0));
        f.Processes.Run(AgentKind.Copilot, 7200, "copilot", started);
        await source.RefreshAsync();
        Assert.Equal(app, source.Get(Typed)?.Cwd);
        var converting = new Converting { AdoptAnswer = how == "not-adopted" ? "backpressure: launches" : null, ResumeAnswer = how == "resume-fails" ? expected : null };
        var launcher = Launcher(how == "disabled" ? Config(c => c with { Enabled = false }) : Config(), headless: converting, headlessOn: () => how != "off",
            account: new Account(how == "account" ? LaunchAccount.Refuse("no premium interactions left") : LaunchAccount.Allowed("fake-pat-headless")));
        var exits = new List<Guid>();
        var hold = new Hold();

        var result = await launcher.ToHeadlessAsync(Typed, allowAll: how != "ask", (key, adopt) =>
        {
            exits.Add(key);
            Assert.False(hold.Disposed); // new console mail is held off across the exit and the adopt
            if (how == "stays") { return Task.FromResult(new HeadlessExit(false, "console-did-not-exit")); }
            f.Processes.Exit(AgentKind.Copilot, 7200);
            // A runtime that resumed it after the exit check is fenced off from the keeper's load.
            if (how == "held-at-load") { f.Processes.Run(AgentKind.Copilot, 7300, $"copilot --session-id {Typed}", DateTimeOffset.UtcNow); }
            return Task.FromResult(new HeadlessExit(true, adopt()));
        }, CancellationToken.None, session => how == "mail-waits" ? (expected, null) : (null, hold));

        Assert.Equal(expected, result);
        Assert.Equal(how is "account" or "off" or "disabled" or "ask" or "mail-waits" ? 0 : 1, exits.Count);
        Assert.Equal(how is "account" or "off" or "disabled" or "stays" or "ask" or "mail-waits" ? 0 : 1, converting.Adopted.Count);
        Assert.Equal(exits.Count == 1, hold.Disposed);
        if (converting.Adopted is [var adopted]) { Assert.Equal(new HeadlessSuspended(exits[0], Typed, app, "gpt-6.1-sol", true, 1), adopted); }
        var resumes = how is "resumed" or "resume-fails" ? 1 : 0;
        Assert.Equal(resumes, converting.Resumed.Count);
        if (converting.Resumed is [var (start, session)])
        {
            Assert.Equal((exits[0], Typed, app, "gpt-6.1-sol", true, 1), (start.Key, session, start.Directory, start.Model, start.AllowAll, start.Depth));
            Assert.Equal("fake-pat-headless", start.Environment["COPILOT_GITHUB_TOKEN"]);
        }
        Assert.Empty(starter.Specs);
    }

    sealed class Hold : IDisposable { public bool Disposed; public void Dispose() => Disposed = true; }

    // Plays the keeper and its Copilot: the session registers as Copilot's hooks register it (a live `copilot --acp` does), then is named.
    sealed class Playing(Fixture f) : IHeadlessLauncher
    {
        public bool Composed => true;
        public readonly List<HeadlessStart> Seen = [];
        public LaunchOutcome Answer = LaunchOutcome.Started;
        public bool KeeperEnds;
        public string? NamedBefore;
        public bool OwnsIt = true;
        // The keeper path answers Started with the session but never commits (it found the session already named).
        public bool NoCommit;

        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct)
        {
            Seen.Add(start);
            if (KeeperEnds) { start.Ended?.Invoke(); }
            if (Answer != LaunchOutcome.Started) { return Task.FromResult(new LaunchResult(Answer, "the headless launch was refused (test)")); }
            start.Spawned?.Invoke(7000, DateTimeOffset.UtcNow);
            // One instant for the lock and its process. Read twice, a runner stalled over 2 s between them left the lock older than its
            // process (Discovery's OfGeneration), so the session never registered and the frozen clock's follow polled forever.
            var started = DateTimeOffset.UtcNow;
            f.CopilotSession(Session, 7100, lockWrite: started.AddSeconds(1));
            f.Processes.Run(AgentKind.Copilot, 7100, "copilot --acp", started);
            if (!NoCommit) { start.Committed?.Invoke(Session); }
            return Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session });
        }

        public string? Named(Guid key) => NamedBefore;

        public bool Owns(Guid key, SessionProcess process) => OwnsIt && process.Id == 7100;
    }

    // A Started answer with no commit (the keeper path found the session named after this launch's own Named check) is followed all the same.
    [Fact]
    public async Task A_started_answer_without_a_commit_is_still_bound_and_registered()
    {
        var playing = new Playing(f) { NoCommit = true };
        var launcher = Launcher(Config(), headless: playing);
        var registered = new List<string>();
        launcher.RequestRegistered += (_, s) => registered.Add(s);
        var result = await launcher.LaunchWorkerAuditedAsync(Request(), "agent:worker", _ => _ => { }, () => null);
        Assert.Equal((LaunchOutcome.Started, Session), (result.Outcome, result.Session));
        Assert.Equal([Session], registered);
        Assert.True(launcher.LaunchedSession(Session, source.ProcessOf(Session)));
    }

    // At host start a headless launch a restart left unfinished is finished: one its keeper named is bound once the session registers under
    // that keeper; one never named is given up. A console launch's unfinished record is not this path's.
    [Fact]
    public void At_host_start_an_unfinished_headless_launch_is_bound_or_given_up()
    {
        var named = Guid.NewGuid();
        var unnamed = Guid.NewGuid();
        var console = Guid.NewGuid();
        var file = new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { });
        foreach (var key in new[] { named, unnamed }) { file.Preparing(key, "", "fleet", headless: true); }
        file.Preparing(console, "", "fleet");
        var started = DateTimeOffset.UtcNow;
        f.CopilotSession(Session, 7100, lockWrite: started.AddSeconds(1));
        f.Processes.Run(AgentKind.Copilot, 7100, "copilot --acp", started);
        var launcher = Launcher(Config(), headless: new Recovering(new Playing(f) { NamedBefore = Session }, named));

        launcher.RecoverHeadless();

        // Read once, after the recovery logged (a reader holding the file while the launcher saves would fault the launcher's record).
        Assert.True(SpinWait.SpinUntil(() => logged.Any(l => l.Contains("recovered after a restart")), TimeSpan.FromSeconds(10)), string.Join(" | ", logged));
        var reread = new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { });
        Assert.Empty(reread.UnfinishedHeadless());
        Assert.True(reread.Unfinished(console));
    }

    // #7424 (#7333 P2): a restart while a keeper negotiates ACP (registered, its session not named yet) does not give its launch up: the keeper
    // reconnects (#7353) and names it, and the record is followed until then and bound. A keeper that is gone is given up as before.
    sealed class NamingLater(Playing inner) : IHeadlessLauncher
    {
        public volatile string? Name;
        public volatile bool Alive = true;
        public bool Composed => true;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => inner.LaunchAsync(start, ct);
        public string? Named(Guid key) => Name;
        public bool KeeperAlive(Guid key) => Alive;
        public bool Owns(Guid key, SessionProcess process) => inner.Owns(key, process);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task At_host_start_an_unnamed_launch_whose_keeper_still_runs_is_followed_until_it_names(bool alive)
    {
        var key = Guid.NewGuid();
        new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { }).Preparing(key, "", "fleet", headless: true);
        var started = DateTimeOffset.UtcNow;
        f.CopilotSession(Session, 7100, lockWrite: started.AddSeconds(1));
        f.Processes.Run(AgentKind.Copilot, 7100, "copilot --acp", started);
        var later = new NamingLater(new Playing(f)) { Alive = alive };
        var launcher = Launcher(Config(), headless: later, follow: TimeSpan.FromSeconds(30));

        launcher.RecoverHeadless();
        await Task.Delay(200);
        later.Name = Session;

        if (alive)
        {
            Assert.True(SpinWait.SpinUntil(() => logged.Any(l => l.Contains("recovered after a restart")), TimeSpan.FromSeconds(10)), string.Join(" | ", logged));
            Assert.True(launcher.LaunchedSession(Session, source.ProcessOf(Session)));
        }
        else
        {
            Assert.True(SpinWait.SpinUntil(() => logged.Any(l => l.Contains("named no session")), TimeSpan.FromSeconds(10)), string.Join(" | ", logged));
            await Task.Delay(300);
            Assert.DoesNotContain(logged, l => l.Contains("recovered after a restart"));
        }
    }

    // H2 (Eng ruling, Dec 14): the session's agent credential is issued before the keeper starts (one per launch under the launch's
    // provisional session), bound to the keeper at spawn, named on the keeper's commit, or given up with the launch. Activation (owner,
    // pilot Dec 14): it reaches the keeper by its environment, which Copilot and its agent-bridge MCP server inherit, so the session can send.
    sealed class Issued : ILaunchCredentials
    {
        public readonly List<string> Calls = [];
        // Naming saves that fail (the credential store cannot be written for a moment) before one succeeds.
        public int FailNames;
        // A naming that throws something no store failure does (a bug): logged and given up, never left unobserved.
        public bool NameBug;
        public string? Prepare(string session, string launchId, int depth = 1) { Calls.Add("prepare (console)"); return "console-token"; }
        // How a headless mint fails: "null" (refused, e.g. the credential limit) or "throws" (the store cannot be written).
        public string? FailHeadless;
        public string? PrepareHeadless(string provisional, string launchId, int depth)
        {
            Calls.Add($"prepare {provisional} {launchId} {depth}");
            if (FailHeadless == "throws") { throw new IOException("credential store unavailable"); }
            return FailHeadless == "null" ? null : "issued-token";
        }
        public void Bind(string launchId, int processId, DateTimeOffset startedAt) => Calls.Add($"bind {launchId} {processId}");
        public void Abandon(string launchId) => Calls.Add("abandon");
        public bool NameLaunched(string provisional, string session)
        {
            lock (Calls) { Calls.Add($"name {provisional} {session}"); }
            if (NameBug) { throw new NullReferenceException("naming bug"); }
            if (Interlocked.Decrement(ref FailNames) >= 0) { throw new IOException("credential store busy"); }
            return true;
        }
        public void AbandonUnnamed(string provisional) => Calls.Add($"unnamed {provisional}");
        public void RevokeLaunch(string launchId, string why) { lock (Calls) { Calls.Add($"revoke {launchId}"); } }
    }

    [Theory]
    [InlineData("started")]
    [InlineData("refused")]
    public async Task A_headless_launchs_credential_is_issued_bound_to_the_keeper_then_named_or_given_up(string how)
    {
        var playing = how == "started" ? new Playing(f) : new Playing(f) { Answer = LaunchOutcome.Refused };
        var issued = new Issued();
        var request = Request();
        var key = LaunchService.Provisional(Guid.Parse(request.Request));
        var result = await Launcher(Config(), headless: playing, credentials: issued, agentsOn: () => true).LaunchWorkerAuditedAsync(request, "agent:worker", _ => _ => { }, () => null);
        var start = Assert.Single(playing.Seen);
        Assert.Equal("issued-token", start.Environment[Launchers.TokenVariable]);
        Assert.Equal(how == "started" ? [$"prepare {key} {key} 1", $"bind {key} 7000", $"name {key} {Session}"] : [$"prepare {key} {key} 1", $"revoke {key}"], issued.Calls);
        // Eng's #7509 (1): the token never reaches the request, its prompt (the ACP prompt, so the transcript), the launch's answer (its
        // receipt) or the host's log.
        Assert.DoesNotContain("issued-token", System.Text.Json.JsonSerializer.Serialize(start.Request));
        Assert.DoesNotContain("issued-token", start.Request.Prompt ?? "");
        Assert.DoesNotContain("issued-token", System.Text.Json.JsonSerializer.Serialize(result));
        Assert.DoesNotContain(logged, l => l.Contains("issued-token"));
    }

    // #3644 on the headless path (K3d review): an agent's Codex launch whose worker credential was not issued - the mint refused (its limit)
    // or failed, or agents off - is refused before any keeper starts, and what it prepared is given up, as the console path refuses it.
    [Theory]
    [InlineData("issued")]
    [InlineData("null")]
    [InlineData("throws")]
    [InlineData("agents-off")]
    public async Task An_agents_headless_Codex_launch_with_no_worker_credential_is_refused_before_its_keeper_starts(string how)
    {
        locator.Installed["codex"] = @"C:\fake\codex.exe";
        var playing = new Playing(f);
        var issued = new Issued { FailHeadless = how is "null" or "throws" ? how : null };
        var launcher = Launcher(Config(), headless: playing, credentials: issued, agentsOn: () => how != "agents-off", headlessCodexOn: () => true);
        var gone = new List<string>();
        launcher.RequestNotStarted += _ => gone.Add("not-started");
        var request = CodexRequest();
        var key = LaunchService.Provisional(Guid.Parse(request.Request));

        var result = await launcher.LaunchWorkerAuditedAsync(request, "agent:worker", _ => _ => { }, () => null);

        if (how == "issued")
        {
            Assert.Equal("issued-token", Assert.Single(playing.Seen).Environment[Launchers.TokenVariable]);
            Assert.Empty(gone);
            return;
        }
        Assert.Equal((LaunchOutcome.Refused, LaunchService.CredentialCode), (result.Outcome, result.Code));
        Assert.Empty(playing.Seen);
        Assert.Empty(starter.Specs);
        Assert.Equal(["not-started"], gone);
        Assert.Equal(how == "agents-off" ? [$"revoke {key}"] : [$"prepare {key} {key} 1", $"revoke {key}"], issued.Calls);
        Assert.Empty(new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { }).UnfinishedHeadless());
    }

    // #7509 gpt P2: a naming whose save fails (NameLaunched throws, leaving the token unnamed and nameable) is retried, bounded by the token's
    // commit window, rather than left unusable after the launch's one-shot commit.
    [Fact]
    public async Task A_naming_whose_save_fails_is_retried_until_it_names_the_credential()
    {
        var playing = new Playing(f);
        var issued = new Issued { FailNames = 1 }; // the fixture's frozen clock fires only the first (100 ms) back-off
        var result = await Launcher(Config(), headless: playing, credentials: issued, agentsOn: () => true).LaunchWorkerAuditedAsync(Request(), "agent:worker", _ => _ => { }, () => null);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        for (var i = 0; i < 200 && Names() < 2; i++) { await Task.Delay(25); }
        Assert.Equal(2, Names());
        await Task.Delay(300);
        Assert.Equal(2, Names()); // named: no further attempt
        int Names() { lock (issued.Calls) { return issued.Calls.Count(c => c.StartsWith("name ", StringComparison.Ordinal)); } }
    }

    // Eng's #7509 (4): with agents.enabled off on this host, a headless launch mints no agent credential (the session still starts, as a
    // console launch's session would, with no token). #7424 (#7509 P3): nor does a host with no agents switch wired (fails closed).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_agents_off_a_headless_launch_mints_no_credential(bool unwired)
    {
        var playing = new Playing(f);
        var issued = new Issued();
        var result = await Launcher(Config(), headless: playing, credentials: issued, agentsOn: unwired ? null : () => false).LaunchAsync(Request(), "phone");
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.DoesNotContain(issued.Calls, c => c.StartsWith("prepare", StringComparison.Ordinal));
        Assert.Null(Assert.Single(playing.Seen).Environment.GetValueOrDefault(Launchers.TokenVariable));
    }

    // #7424 (#7337 P2): a session the keeper named but that is never seen registering is given up, and its credential, named by then, is
    // revoked with it rather than left valid for days (an unnamed-only give-up finds nothing to drop once it is named).
    [Fact]
    public async Task A_named_credential_whose_session_is_never_seen_registering_is_revoked()
    {
        var playing = new Playing(f) { OwnsIt = false };
        var issued = new Issued();
        var request = Request();
        var key = LaunchService.Provisional(Guid.Parse(request.Request));
        var result = await Launcher(Config(), headless: playing, credentials: issued, follow: TimeSpan.FromMilliseconds(300), agentsOn: () => true)
            .LaunchWorkerAuditedAsync(request, "agent:worker", _ => _ => { }, () => null);

        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        lock (issued.Calls) { Assert.Contains($"revoke {key}", issued.Calls); }
    }

    // #7424 (#7509 P3): the naming retry runs unawaited; an exception it does not expect is logged and ends it, never left unobserved.
    [Fact]
    public async Task A_naming_that_throws_unexpectedly_is_logged_not_left_unobserved()
    {
        var issued = new Issued { NameBug = true };
        var result = await Launcher(Config(), headless: new Playing(f), credentials: issued, agentsOn: () => true)
            .LaunchWorkerAuditedAsync(Request(), "agent:worker", _ => _ => { }, () => null);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.True(SpinWait.SpinUntil(() => logged.Any(l => l.Contains("could not be named") && l.Contains(nameof(NullReferenceException))), TimeSpan.FromSeconds(10)));
    }

    sealed class Recovering(Playing inner, Guid named) : IHeadlessLauncher
    {
        public bool Composed => true;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => inner.LaunchAsync(start, ct);
        public string? Named(Guid key) => key == named ? inner.NamedBefore : null;
        public bool Owns(Guid key, SessionProcess process) => key == named && inner.Owns(key, process);
    }

    // A process the keeper does not run, registered under the session the keeper named, is never taken for it: the launch's record is
    // given up once FollowFor runs out, nothing is registered and no terminal row is written.
    [Fact]
    public async Task A_session_registered_by_a_process_the_keeper_does_not_run_is_never_bound()
    {
        var playing = new Playing(f) { OwnsIt = false };
        var launcher = Launcher(Config(), headless: playing, follow: TimeSpan.FromMilliseconds(300));
        var steps = new List<string>();
        launcher.RequestRegistered += (_, s) => steps.Add($"registered {s}");

        var result = await launcher.LaunchWorkerAuditedAsync(Request(), "agent:worker", _ => s => steps.Add($"terminal {s}"), () => null);

        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Empty(steps);
        Assert.False(launcher.LaunchedSession(Session, source.ProcessOf(Session)));
    }

    // A worker role's MCP narrowing (launch.workerMcp) rides Copilot's command line, which the keeper's ACP runtime does not take yet.
    [Fact]
    public async Task A_headless_launch_with_a_worker_role_is_refused_before_anything_is_prepared()
    {
        var playing = new Playing(f);
        var prepared = 0;
        var result = await Launcher(Config(), headless: playing)
            .LaunchWorkerAuditedAsync(Request() with { Role = "builder" }, "agent:worker", _ => { prepared++; return _ => { }; }, () => null);
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("worker role", result.Reason);
        Assert.Equal(0, prepared);
        Assert.Empty(playing.Seen);
    }

    // MESSAGING's m144: an audited headless launch, an ungranted fleet worker's or a person's, is held to what a console launch is: the audit's
    // intent before anything starts, then, once its session registers, the launch's record bound to the session's process, the audit's
    // terminal row and RequestRegistered (the fleet name, the role seat), in that order.
    [Theory]
    [InlineData("worker")]
    [InlineData("person")]
    public async Task An_audited_headless_launch_is_prepared_bound_and_registered_as_a_console_launch_is(string who)
    {
        var playing = new Playing(f);
        var launcher = Launcher(Config(), headless: playing);
        var steps = new List<string>();
        launcher.RequestRegistered += (_, s) => steps.Add($"registered {s}");
        Action<string>? Prepare(Guid _) { steps.Add($"intent {playing.Seen.Count}"); return s => steps.Add($"terminal {s}"); }
        var request = Request();

        var result = who == "worker" ? await launcher.LaunchWorkerAuditedAsync(request, "agent:worker", Prepare, () => null)
            : await launcher.LaunchAuditedAsync(request, "phone", Prepare);

        Assert.Equal((LaunchOutcome.Started, Session), (result.Outcome, result.Session));
        Assert.Equal(["intent 0", $"terminal {Session}", $"registered {Session}"], steps);
        var process = source.ProcessOf(Session);
        Assert.True(launcher.LaunchedSession(Session, process));
        Assert.Equal(who == "worker", launcher.LaunchedBy(Guid.Parse(request.Request), Session, process));
        Assert.Empty(starter.Specs);
    }

    // #7338 follow-up (Chief S54, Dec 14): a remote caller's headless launch runs its source's slot proof once, before anything is prepared or
    // started, as a console launch does; its freshness is checked again at the keeper's spawn. A refused proof starts nothing; a proof gone
    // stale by the spawn starts no keeper. A local headless launch (no proof) starts as before.
    [Theory]
    [InlineData("none")]
    [InlineData("proved")]
    [InlineData("refused")]
    [InlineData("throws")]
    [InlineData("stale")]
    public async Task A_remote_headless_launch_runs_its_sources_slot_proof_before_anything_starts(string proof)
    {
        var playing = new Playing(f);
        var launcher = Launcher(Config(), headless: playing);
        var request = Request();
        var key = Guid.Parse(request.Request!);
        var asked = 0;
        if (proof != "none")
        {
            Assert.True(launcher.RequireSlotProof(key, _ =>
            {
                asked++;
                return proof switch
                {
                    "refused" => Task.FromResult(new SlotProof("refused: the source's slot is gone")),
                    "throws" => Task.FromException<SlotProof>(new IOException("source unreachable")),
                    "stale" => Task.FromResult(new SlotProof(null, () => "refused: the source's slot went stale")),
                    _ => Task.FromResult(new SlotProof(null, () => null)),
                };
            }));
        }
        var prepared = 0;

        var result = await launcher.LaunchWorkerAuditedAsync(request, "agent:worker", _ => { prepared++; return _ => { }; }, () => null);

        Assert.Equal(proof == "none" ? 0 : 1, asked);
        Assert.Empty(starter.Specs);
        Assert.True(launcher.RequireSlotProof(key, _ => Task.FromResult(new SlotProof(null)))); // the proof was taken: none is left registered
        switch (proof)
        {
            case "none" or "proved":
                Assert.Equal((LaunchOutcome.Started, Session), (result.Outcome, result.Session));
                var start = Assert.Single(playing.Seen);
                // #9075: the spawn re-runs the dispatch check too, so StillFresh is set even with no proof; it reports fresh.
                Assert.NotNull(start.StillFresh);
                Assert.Null(start.StillFresh!());
                break;
            case "refused" or "throws":
                Assert.Equal(LaunchOutcome.Refused, result.Outcome);
                Assert.Contains(proof == "refused" ? "slot is gone" : "unavailable", result.Reason);
                Assert.Equal(0, prepared);
                Assert.Empty(playing.Seen);
                break;
            case "stale":
                // The launch got as far as the keeper's spawn, which checks the proof again and starts nothing.
                var stale = Assert.Single(playing.Seen);
                Assert.Equal("refused: the source's slot went stale", stale.StillFresh!());
                break;
        }
    }

    // The pilot's agent launch is the plain ungranted worker's (the owner's Dec 13 16:24 rule); a grant's or a script's fleet launch needs an
    // isolated worktree, which a headless session does not take yet. Refused before anything is prepared.
    [Fact]
    public async Task An_agents_granted_or_a_scripts_fleet_headless_launch_is_refused_before_anything_is_prepared()
    {
        var playing = new Playing(f);
        var launcher = Launcher(Config(), headless: playing);
        var prepared = 0;
        Action<string>? Prepare(Guid _) { prepared++; return _ => { }; }

        var granted = await launcher.LaunchAuditedAsync(Request(), "agent:worker", Prepare, () => null);
        var fleet = await launcher.LaunchFleetAsync(Request(), "agent:script", Prepare);

        Assert.Equal((LaunchOutcome.Refused, LaunchOutcome.Refused), (granted.Outcome, fleet.Outcome));
        Assert.Equal(0, prepared);
        Assert.Empty(playing.Seen);
    }

    // A refusal from the keeper path, or the keeper gone before it named a session, leaves no unfinished launch record behind (one would
    // refuse every by-record check: "an unfinished launch has no durable process binding"), and nothing is registered.
    [Theory]
    [InlineData("refused")]
    [InlineData("keeper-ended")]
    public async Task A_headless_launch_that_starts_nothing_gives_up_what_it_prepared(string how)
    {
        var playing = how == "refused" ? new Playing(f) { Answer = LaunchOutcome.Refused } : new Playing(f) { Answer = LaunchOutcome.Unconfirmed, KeeperEnds = true };
        var launcher = Launcher(Config(), headless: playing);
        var gone = new List<string>();
        launcher.RequestNotStarted += _ => gone.Add("not-started");
        launcher.RequestFailed += _ => gone.Add("failed");
        var terminal = 0;

        var result = await launcher.LaunchWorkerAuditedAsync(Request(), "agent:worker", _ => _ => terminal++, () => null);

        Assert.NotEqual(LaunchOutcome.Started, result.Outcome);
        Assert.Equal([how == "refused" ? "not-started" : "failed"], gone);
        Assert.Equal(0, terminal);
        Assert.False(launcher.LaunchedSession(Session, null));
    }

    // A replay of a launch whose keeper already named its session (after a host restart) answers with it; nothing is prepared again. Its
    // record left unfinished by the restart is bound once the session registers under the keeper.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replayed_headless_launch_answers_with_its_named_session_and_prepares_nothing(bool unfinished)
    {
        var playing = new Playing(f) { NamedBefore = Session };
        var key = Guid.NewGuid();
        if (unfinished)
        {
            new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { }).Preparing(key, "", "fleet", headless: true);
            var started = DateTimeOffset.UtcNow;
            f.CopilotSession(Session, 7100, lockWrite: started.AddSeconds(1));
            f.Processes.Run(AgentKind.Copilot, 7100, "copilot --acp", started);
        }
        var launcher = Launcher(Config(), headless: playing);
        var registered = new List<string>();
        launcher.RequestRegistered += (_, s) => registered.Add(s);
        var prepared = 0;
        var result = await launcher.LaunchWorkerAuditedAsync(Request() with { Request = key.ToString("D") }, "agent:worker", _ => { prepared++; return _ => { }; }, () => null);

        Assert.Equal((LaunchOutcome.Started, Session), (result.Outcome, result.Session));
        Assert.Equal(0, prepared);
        Assert.Empty(playing.Seen);
        Assert.Equal(unfinished ? [Session] : [], registered);
        if (unfinished) { Assert.True(launcher.LaunchedSession(Session, source.ProcessOf(Session))); }
    }
}