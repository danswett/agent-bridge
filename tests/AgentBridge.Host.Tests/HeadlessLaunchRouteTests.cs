using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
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
        // A session the keeper names at once (a Started answer), so the launch follows its registration and reports what it launched with.
        public string? Names { get; init; }
        public string? Admits() => Refuses;
        public bool AnswersPermissions { get; init; }
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct)
        {
            Seen.Add(start);
            return Task.FromResult(Names is { } session ? new LaunchResult(LaunchOutcome.Started) { Session = session }
                : new LaunchResult(LaunchOutcome.Unconfirmed, "keeper starting"));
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
        // N7c2: a path whose keepers answer permission prompts offers the tick with either permission.
        var capable = await Launcher(Config(), headless: new Taken { AnswersPermissions = true }, headlessOn: () => true).OptionsAsync();
        Assert.Equal((true, null), (capable.Headless, capable.HeadlessPermissions));
    }

    // L1b: with the Headless tick offered, the options say false only while the person turned agents.headless.forms off; absent means on.
    [Fact]
    public async Task Launch_options_say_headless_forms_are_off_only_beside_an_offered_headless_tick()
    {
        var off = await Launcher(Config(), headless: new Taken(), headlessOn: () => true, headlessFormsOn: () => false).OptionsAsync();
        Assert.Equal((true, false), (off.Headless, off.HeadlessForms));
        Assert.Null((await Launcher(Config(), headless: new Taken(), headlessOn: () => true, headlessFormsOn: () => true).OptionsAsync()).HeadlessForms);
        Assert.Null((await Launcher(Config(), headless: new Taken(), headlessOn: () => true).OptionsAsync()).HeadlessForms);
        Assert.Null((await Launcher(Config(), headless: new Taken(), headlessOn: () => false, headlessFormsOn: () => false).OptionsAsync()).HeadlessForms);
        Assert.Contains("\"headlessForms\":false", System.Text.Json.JsonSerializer.Serialize(off, ProtocolJson.Options));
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
    public async Task The_pilot_takes_only_a_new_copilot_session_in_a_plain_workspace(string which)
    {
        var taken = new Taken();
        var config = which == "isolated" ? Config(c => c with { Workspaces = [c.Workspaces[0] with { Isolate = true }] }) : Config();
        var result = await Launcher(config, headless: taken).LaunchAsync(Request() with { Agent = which == "agency" ? "agency" : "copilot" }, "phone");
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(taken.Seen);
        Assert.Empty(starter.Specs);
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

    // Owner P1 (#8288 headless parity): the keeper's runtime applies effort and context (session/set_config_option), so an agent's launch that
    // asks for either, any offered value included, stays headless and the keeper is started with exactly what it named. The host's own
    // defaults are not forwarded (#8308 review, v1-launch.md).
    [Theory]
    [InlineData("low", "default", "low", "default")]
    [InlineData("low", null, "low", null)]
    [InlineData(null, "tier[1m]", null, "tier[1m]")]
    public async Task Asked_for_tuning_goes_to_the_headless_keeper_as_named(string? effort, string? context, string? sentEffort, string? sentContext)
    {
        var taken = new Taken();
        var config = Config(c => c with { Agents = new Dictionary<string, AgentConfig>
            { ["copilot"] = new() { Effort = "high", Efforts = ["low", "high"], Context = "long_context", Contexts = ["long_context", "default", "tier[1m]"] } } });
        var request = Request() with { Headless = null, Effort = effort, Context = context };
        var launcher = Launcher(config, headless: taken, headlessOn: () => true, wait: TimeSpan.FromMilliseconds(200));

        var result = await launcher.LaunchWorkerAuditedAsync(request, "agent:worker", _ => _ => { }, () => null);

        Assert.NotEqual(LaunchOutcome.Refused, result.Outcome);
        Assert.Equal((1, 0), (taken.Seen.Count, starter.Specs.Count));
        Assert.Equal((sentEffort, sentContext), (taken.Seen[0].Effort, taken.Seen[0].Context));
        Assert.DoesNotContain(logged, l => l.Contains("not applied", StringComparison.Ordinal));
    }

    // A person's explicit headless launch hands the keeper the effort and context it named, and never the host's default for one it left
    // out; the launch result (and so SessionStarted) reports what was forwarded, not the default (#8447 review).
    [Theory]
    [InlineData(null, null)]
    [InlineData("low", null)]
    [InlineData(null, "default")]
    public async Task A_headless_start_gets_only_the_effort_the_request_named(string? effort, string? context)
    {
        var taken = new Taken { Names = "copilot-1" };
        var config = Config(c => c with { Agents = new Dictionary<string, AgentConfig>
            { ["copilot"] = new() { Effort = "high", Efforts = ["low", "high"], Context = "long_context", Contexts = ["long_context", "default"] } } });
        var launcher = Launcher(config, headless: taken, headlessOn: () => true, wait: TimeSpan.FromMilliseconds(200));

        var result = await launcher.LaunchAsync(Request() with { Effort = effort, Context = context }, "phone");

        var seen = Assert.Single(taken.Seen);
        Assert.Equal((effort, context), (seen.Effort, seen.Context));
        Assert.NotNull(result.Launched);
        Assert.Equal((effort, context), (result.Launched.Effort, result.Launched.Context));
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

    // #8539: on a headless path whose keepers cannot answer permission prompts, Ask runs typed by default and an asked-for headless Ask
    // launch is refused before anything starts; allowAll stays headless. N7c2: where they can (AnswersPermissions), Ask runs headless, asking.
    [Theory]
    [InlineData("asked", LaunchProtocol.Ask, false)]
    [InlineData("default", LaunchProtocol.Ask, false)]
    [InlineData("default config", null, false)]
    [InlineData("asked", LaunchProtocol.AllowAll, false)]
    [InlineData("asked", LaunchProtocol.Ask, true)]
    [InlineData("default", LaunchProtocol.Ask, true)]
    [InlineData("default config", null, true)]
    public async Task A_headless_launch_that_would_ask_for_permissions_is_refused_or_typed(string which, string? permissions, bool answers)
    {
        var taken = new Taken { AnswersPermissions = answers };
        var config = which == "default config" ? Config(c => c with { Permissions = LaunchProtocol.Ask }) : Config();
        var request = Request() with { Headless = which == "asked" ? true : null, Permissions = permissions };
        var launcher = Launcher(config, headless: taken, headlessOn: () => true, wait: TimeSpan.FromMilliseconds(200));

        var result = which == "asked" ? await launcher.LaunchAsync(request, "phone")
            : await launcher.LaunchWorkerAuditedAsync(request, "agent:worker", _ => _ => { }, () => null);

        if (answers)
        {
            Assert.True(result.Outcome != LaunchOutcome.Refused, result.Reason);
            Assert.Equal((1, 0), (taken.Seen.Count, starter.Specs.Count));
            Assert.False(Assert.Single(taken.Seen).AllowAll);
        }
        else if (which == "asked" && permissions == LaunchProtocol.Ask)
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
        public bool AnswersPermissions { get; init; }
        public readonly List<HeadlessSuspended> Adopted = [];
        public readonly List<(HeadlessStart Start, string Session)> Resumed = [];
        public string? AdoptAnswer, ResumeAnswer;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("no launch here");
        public string? Adopt(HeadlessSuspended s) { Adopted.Add(s); return AdoptAnswer; }
        public Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct) { Resumed.Add((start, session)); return Task.FromResult(ResumeAnswer); }
        public readonly List<string> GivenUp = [];
        public void GiveUpResume(Guid key, string session, string reason) => GivenUp.Add(reason);
    }

    // Eng R5 (18:53): a stuck turn's resume (retry) the account refuses is never a remembered give-up: it stays suspended for the watch's next
    // try (an account out of interactions comes back). Not a retry, it is given up as before.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stuck_turns_resume_the_account_refuses_is_tried_again(bool retry)
    {
        var converting = new Converting();
        var launcher = Launcher(Config(), headless: converting, account: new Account(LaunchAccount.Refuse("no premium interactions left")));
        var why = await launcher.ResumeStuckAsync(new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", false, 1), retry, CancellationToken.None);
        Assert.Equal((retry ? HeadlessStart.RetryPrefix : "") + "no premium interactions left", why);
        Assert.Equal(retry ? [] : ["no premium interactions left"], converting.GivenUp);
        Assert.Empty(converting.Resumed);
    }

    // #8458 review: the host turning read-only (an app update starting, say) while a stuck turn's resume waits on its account check keeps the
    // launch suspended, a retry for the watch's next try: no keeper is spawned, nothing given up. Serving still, it resumes.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stuck_turns_resume_spawns_no_keeper_once_the_host_turned_read_only(bool readOnly)
    {
        var converting = new Converting();
        var account = new TurnsReadOnly();
        var launcher = Launcher(Config(), headless: converting, account: account);
        var why = await launcher.ResumeStuckAsync(new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", false, 1), true, CancellationToken.None,
            readOnly: () => account.Checked && readOnly ? "an app update" : null);
        Assert.Equal(readOnly ? HeadlessStart.RetryPrefix + "the host serves read-only (an app update)" : null, why);
        Assert.Equal(readOnly ? 0 : 1, converting.Resumed.Count);
        Assert.Empty(converting.GivenUp);
    }

    sealed class TurnsReadOnly : ILaunchAccount
    {
        public bool Checked { get; private set; }
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken) { Checked = true; return Task.FromResult(LaunchAccount.Allowed("token")); }
    }

    // Convert to headless: a typed session is resumed by a keeper in its own folder, with its model, effort, context, Allow all only as asked, at the depth
    // it keeps (unknown, so 1). Nothing reaches its console unless headless and launching are on, the account passes and no mail waits for it; the exit adopts it; a console that stays is not resumed.
    // A session that asks for permissions is refused before /exit where the headless path cannot answer its permission prompts (#8539),
    // and converts, still asking, where it can (N7c2).
    [Theory]
    [InlineData("resumed", null)]
    [InlineData("ask-answered", null)]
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
        Fixture.Append(events, Copilot.Event("session.start", new { sessionId = Typed, selectedModel = "gpt-6.1-sol" }, 0),
            Copilot.Event("session.model_change", new { reasoningEffort = "xhigh", contextTier = "long_context" }, 1));
        f.Processes.Run(AgentKind.Copilot, 7200, "copilot", started);
        await source.RefreshAsync();
        Assert.Equal((app, "xhigh", "long_context"), (source.Get(Typed)?.Cwd, source.Get(Typed)?.Effort, source.Get(Typed)?.Context));
        var converting = new Converting { AnswersPermissions = how == "ask-answered", AdoptAnswer = how == "not-adopted" ? "backpressure: launches" : null, ResumeAnswer = how == "resume-fails" ? expected : null };
        var launcher = Launcher(how == "disabled" ? Config(c => c with { Enabled = false }) : Config(), headless: converting, headlessOn: () => how != "off",
            account: new Account(how == "account" ? LaunchAccount.Refuse("no premium interactions left") : LaunchAccount.Allowed("fake-pat-headless")));
        var exits = new List<Guid>();
        var hold = new Hold();

        var result = await launcher.ToHeadlessAsync(Typed, allowAll: how is not ("ask" or "ask-answered"), (key, adopt) =>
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
        if (converting.Adopted is [var adopted]) { Assert.Equal(new HeadlessSuspended(exits[0], Typed, app, "gpt-6.1-sol", how != "ask-answered", 1, "xhigh", "long_context"), adopted); }
        var resumes = how is "resumed" or "resume-fails" or "ask-answered" ? 1 : 0;
        Assert.Equal(resumes, converting.Resumed.Count);
        if (converting.Resumed is [var (start, session)])
        {
            Assert.Equal((exits[0], Typed, app, "gpt-6.1-sol", how != "ask-answered", 1, "xhigh", "long_context"),
                (start.Key, session, start.Directory, start.Model, start.AllowAll, start.Depth, start.Effort, start.Context));
            Assert.Equal("fake-pat-headless", start.Environment["COPILOT_GITHUB_TOKEN"]);
        }
        Assert.Empty(starter.Specs);
    }

    // Quality P1 on #7183: every headless path starts under copilot's configured account, never the user-level COPILOT_GITHUB_TOKEN.
    sealed class AgentAccounts : ILaunchAccount
    {
        public readonly List<string> Asked = [];
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken ct) { lock (Asked) { Asked.Add("user-level"); } return Task.FromResult(LaunchAccount.Allowed("fake-pat-user")); }
        public Task<LaunchAccount> CheckTokenAsync(string name, string token, string? expectedLogin, CancellationToken ct) { lock (Asked) { Asked.Add(name); } return Task.FromResult(LaunchAccount.Allowed(token)); }
    }

    sealed class Tokens : AgentBridge.Host.Core.Usage.ICredentialStore { public string? Read(string target) => target == "AgentBridge/agent-token/work" ? "fake-work-pat" : null; }

    sealed class ResumingSuspended(HeadlessSuspended suspended) : IHeadlessLauncher
    {
        public bool Composed => true;
        public readonly List<HeadlessStart> Resumed = [];
        public readonly List<string> GivenUp = [];
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("no launch here");
        public IReadOnlyList<HeadlessSuspended> Suspended() => [suspended];
        public Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct) { lock (Resumed) { Resumed.Add(start); } return Task.FromResult<string?>(null); }
        public void GiveUpResume(Guid key, string session, string reason) { lock (GivenUp) { GivenUp.Add(reason); } }
    }

    LaunchConfig CopilotAccount(string source) => Config(c => c with
    {
        Tokens = [new AgentToken("work", "copilot", null)],
        Agents = new Dictionary<string, AgentConfig>(c.Agents)
        { ["copilot"] = c.Agent("copilot") with { Account = source == "login" ? AgentAccount.StoredLogin : new(false, source == "named" ? "work" : "nope") } },
    });

    // A named token hands the child its value, checked `checks` times; a `login` source clears every token override in the child.
    static void AssertAccount(string source, IReadOnlyDictionary<string, string?> environment, AgentAccounts accounts, int checks = 1)
    {
        Assert.Equal(Enumerable.Repeat("work", source == "named" ? checks : 0), accounts.Asked);
        if (source == "named") { Assert.Equal("fake-work-pat", environment["COPILOT_GITHUB_TOKEN"]); return; }
        foreach (var name in new[] { "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" }) { Assert.True(environment.TryGetValue(name, out var v) && v is null, name); }
    }

    [Theory]
    [InlineData("named")]
    [InlineData("login")]
    [InlineData("unlisted")]
    public async Task A_headless_launch_starts_under_copilots_configured_account(string source)
    {
        var taken = new Taken();
        var accounts = new AgentAccounts();
        var result = await Launcher(CopilotAccount(source), headless: taken, account: accounts, tokenStore: new Tokens()).LaunchAsync(Request(), "phone");
        if (source == "unlisted")
        {
            Assert.Contains("not a token listed for copilot", result.Reason);
            Assert.Equal((LaunchOutcome.Refused, 0, 0), (result.Outcome, taken.Seen.Count, accounts.Asked.Count));
            return;
        }
        AssertAccount(source, Assert.Single(taken.Seen).Environment, accounts);
        Assert.Empty(starter.Specs);
    }

    [Theory]
    [InlineData("named")]
    [InlineData("login")]
    [InlineData("unlisted")]
    public void A_headless_session_resumed_after_an_update_starts_under_copilots_configured_account(string source)
    {
        var resuming = new ResumingSuspended(new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", false, 1));
        var accounts = new AgentAccounts();
        Launcher(CopilotAccount(source), headless: resuming, account: accounts, tokenStore: new Tokens()).ResumeSuspended(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => { lock (resuming.Resumed) lock (resuming.GivenUp) { return resuming.Resumed.Count + resuming.GivenUp.Count > 0; } }, TimeSpan.FromSeconds(10)));
        if (source == "unlisted")
        {
            Assert.Contains("not a token listed for copilot", Assert.Single(resuming.GivenUp));
            Assert.Equal((0, 0), (resuming.Resumed.Count, accounts.Asked.Count));
            return;
        }
        AssertAccount(source, Assert.Single(resuming.Resumed).Environment, accounts);
    }

    // Q16 P1 on #10114: a launch section refused for any problem loses its account choice, so a suspended or refreshed resume
    // is refused too, never resumed under the user-level token. A repeated account, agent or agents member is such a problem
    // (Q16 FULL re-read of #10114): a later null or empty one must not hide the account the first one chose.
    public static TheoryData<string, bool> RefusedSections => new()
    {
        { """{ "tokens": [{ "name": "bad/name", "agent": "copilot" }], "agents": { "copilot": { "account": { "source": "login" } } } }""", false },
        { """{ "tokens": [{ "name": "bad/name", "agent": "copilot" }], "agents": { "copilot": { "account": { "source": "login" } } } }""", true },
        { """{ "agents": { "copilot": { "account": { "source": "token", "name": "work" }, "account": null } } }""", false },
        { """{ "agents": { "copilot": { "account": { "source": "token", "name": "work" }, "account": null } } }""", true },
        { """{ "agents": { "copilot": { "account": { "source": "token", "name": "work" } }, "copilot": {} } }""", false },
        { """{ "agents": { "copilot": { "account": { "source": "token", "name": "work" } } }, "agents": null }""", true },
    };

    [Theory]
    [MemberData(nameof(RefusedSections))]
    public async Task A_refused_launch_section_refuses_a_suspended_or_refreshed_resume_before_any_account(string launch, bool refreshed)
    {
        var (config, problems) = LaunchConfig.Read(System.Text.Json.JsonDocument.Parse(launch).RootElement);
        Assert.True(LaunchConfig.SectionUnread(problems));
        var suspended = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", false, 1);
        var resuming = new ResumingSuspended(suspended);
        var accounts = new AgentAccounts();
        var launcher = Launcher(config, headless: resuming, account: accounts);

        if (refreshed) { await launcher.ResumeRefreshedAsync(suspended.Key, CancellationToken.None); }
        else { launcher.ResumeSuspended(CancellationToken.None); }

        Assert.True(SpinWait.SpinUntil(() => { lock (resuming.Resumed) lock (resuming.GivenUp) { return resuming.Resumed.Count + resuming.GivenUp.Count > 0; } }, TimeSpan.FromSeconds(10)));
        Assert.Contains("launch settings", Assert.Single(resuming.GivenUp));
        Assert.Equal((0, 0), (resuming.Resumed.Count, accounts.Asked.Count));
    }

    [Theory]
    [InlineData("named")]
    [InlineData("login")]
    [InlineData("unlisted")]
    public async Task A_typed_session_converted_to_headless_resumes_under_copilots_configured_account(string kind)
    {
        const string Typed = "5b6c7d8e-9f0a-4b1c-8d2e-3f4a5b6c7d8e";
        var events = f.CopilotSession(Typed, 7200, lockWrite: DateTimeOffset.UtcNow.AddSeconds(1));
        Resumable(Typed, app, "typed");
        Fixture.Append(events, Copilot.Event("session.start", new { sessionId = Typed, selectedModel = "gpt-6.1-sol" }, 0));
        f.Processes.Run(AgentKind.Copilot, 7200, "copilot", DateTimeOffset.UtcNow);
        await source.RefreshAsync();
        var converting = new Converting();
        var accounts = new AgentAccounts();
        var exits = 0;
        var result = await Launcher(CopilotAccount(kind), headless: converting, headlessOn: () => true, account: accounts, tokenStore: new Tokens())
            .ToHeadlessAsync(Typed, allowAll: true, (key, adopt) =>
            {
                exits++;
                f.Processes.Exit(AgentKind.Copilot, 7200);
                return Task.FromResult(new HeadlessExit(true, adopt()));
            }, CancellationToken.None);
        if (kind == "unlisted")
        {
            Assert.Contains("not a token listed for copilot", result);
            Assert.Equal((0, 0), (exits, converting.Resumed.Count));
            return;
        }
        Assert.Null(result);
        // Checked before /exit and again at the resume, both under the configured source.
        AssertAccount(kind, Assert.Single(converting.Resumed).Start.Environment, accounts, checks: 2);
    }

    sealed class Hold : IDisposable { public bool Disposed; public void Dispose() => Disposed = true; }

    sealed class OwnedByInbox(string id) : IInputOwnership { public bool InboxOwns(string sessionId) => sessionId == id; }
    static List<(Guid, string)> Registered(LaunchService launcher) { List<(Guid, string)> r = []; launcher.RequestRegistered += (k, s) => r.Add((k, s)); return r; }

    // Plays HeadlessLauncher for a session whose keeper ended: its kept launch, and the adopt and resume it is reopened through.
    sealed class Reopening(HeadlessSuspended kept, Fixture f) : IHeadlessLauncher
    {
        public bool Composed => true; public bool AnswersPermissions { get; init; }
        public string? Refusal, ReopenAnswer, ResumeAnswer; public Action? AtReopen, AtResume; public bool ResumeThrows, Stale, Commits, DeferCommit; public HeadlessSuspended? Source;
        public HeadlessStart? Deferred; public SessionProcess? Ran;
        public readonly List<string> Asked = [], GivenUp = []; public readonly List<(Guid Key, HeadlessSuspended Kept)> Reopened = [];
        public readonly List<(HeadlessStart Start, string Session)> Resumed = [];
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("no launch here");
        public (HeadlessSuspended? Kept, string? Refusal) Reopenable(string session) { Asked.Add(session); return Refusal is null ? (Source ?? kept, null) : (null, Refusal); }
        public string? Reopen(Guid key, HeadlessSuspended k, Func<string?>? holder = null) { Reopened.Add((key, k)); AtReopen?.Invoke(); return holder?.Invoke() ?? ReopenAnswer; }
        public void GiveUpResume(Guid key, string session, string reason) => GivenUp.Add(reason);
        public Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct)
        {
            Resumed.Add((start, session)); AtResume?.Invoke();
            if (ResumeThrows) { throw new InvalidOperationException("resume threw (test)"); }
            if ((start.Holder?.Invoke() ?? (Stale ? start.StillFresh?.Invoke() : null)) is { } refused) { return Task.FromResult<string?>(refused); }
            if (ResumeAnswer is null) { var started = DateTimeOffset.UtcNow; f.CopilotSession(session, 7100, lockWrite: started.AddSeconds(1)); f.Processes.Run(AgentKind.Copilot, 7100, "copilot --acp", started); Ran = new(7100, started); if (Commits) { start.Committed?.Invoke(session); } if (DeferCommit) { Deferred = start; } }
            return Task.FromResult(ResumeAnswer);
        }
        public bool Owns(Guid key, SessionProcess process) => Resumed is [.., var (start, _)] && start.Key == key && process.Id == 7100;
        public List<HeadlessSuspended> Rows = []; public IReadOnlyList<HeadlessSuspended> Suspended() => Rows;
    }

    // #10076 (owner P1): an update, a crash or a reboot ended a headless session's keeper; its input is still the inbox's. A resume from
    [Theory]
    [InlineData("launch", null)] [InlineData("restore", null)] [InlineData("ask-answered", null)]
    [InlineData("live", LaunchService.HeadlessUnavailableReason)] [InlineData("off", LaunchService.HeadlessUnavailableReason)]
    [InlineData("not-adopted", LaunchService.HeadlessUnavailableReason)] [InlineData("ask", "a headless session cannot answer permission prompts yet")]
    [InlineData("unapproved", "workspace")] [InlineData("resume-fails", "its keeper ended without loading the session")]
    [InlineData("running", LaunchService.StillHeadlessReason)] [InlineData("no-account", "no account (test)")]
    [InlineData("listed-live", LaunchService.StillHeadlessReason)] [InlineData("listed-stale", null)] [InlineData("listed-stale-restore", null)]
    [InlineData("held", "held: ")] [InlineData("held-at-adopt", "held: ")] [InlineData("held-at-resume", "held: ")]
    [InlineData("input", "a headless reopen carries")]
    public async Task A_headless_session_whose_keeper_ended_is_reopened_headless(string how, string? expected)
    {
        // S2: discovery still lists it, its keeper proven gone (listed-*) or not (running); listed-stale: its process ended unseen.
        if (how is "running" or "listed-live" or "listed-stale" or "listed-stale-restore") { Live(Session, 7400); await source.RefreshAsync(); }
        if (how.StartsWith("listed-stale", StringComparison.Ordinal)) { f.Processes.Exit(AgentKind.Copilot, 7400); }
        void Hold() => f.Processes.Run(AgentKind.Copilot, 7300, $"copilot --session-id {Session}", DateTimeOffset.UtcNow); if (how == "held") { Hold(); }
        var ended = Guid.NewGuid();
        var kept = new HeadlessSuspended(ended, Session, how == "unapproved" ? @"C:\elsewhere" : app, "gpt-6.1-sol", how is not ("ask" or "ask-answered"), 2, "xhigh");
        var reopening = new Reopening(kept, f)
        {
            AnswersPermissions = how == "ask-answered",
            Refusal = how is "live" or "running" ? "live" : null,
            ReopenAnswer = how == "not-adopted" ? "stale-source" : null,
            ResumeAnswer = how == "resume-fails" ? expected : null,
            AtReopen = how == "held-at-adopt" ? Hold : null,
            AtResume = how == "held-at-resume" ? Hold : null,
        };
        var launcher = Launcher(Config(), headless: reopening, headlessOn: () => how != "off", inputOwnership: new OwnedByInbox(Session), account: new Account(how == "no-account" ? LaunchAccount.Refuse("no account (test)") : LaunchAccount.Allowed("fake-pat-headless")));
        var registered = Registered(launcher);

        var result = how is "restore" or "listed-stale-restore"
            ? await launcher.ResumeAsync(new ResumeAsk(Session, AgentKind.Copilot, null, RestoreRecorder.RestorePrincipal))
            : await launcher.LaunchAsync(new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session, Prompt = how == "input" ? "carry on" : null }, "phone");

        Assert.Empty(starter.Specs);
        Assert.Equal(how is "off" ? 0 : how.StartsWith("listed-stale", StringComparison.Ordinal) ? 2 : 1, reopening.Asked.Count);
        Assert.Equal(how is "launch" or "restore" or "ask-answered" or "not-adopted" or "resume-fails" or "listed-stale" or "listed-stale-restore" or "held-at-adopt" or "held-at-resume" ? 1 : 0, reopening.Reopened.Count);
        if (how.StartsWith("held", StringComparison.Ordinal)) { Assert.Empty(reopening.GivenUp); }
        if (expected is null) { Assert.Equal((LaunchOutcome.Started, Session), (result.Outcome, result.Session)); Assert.Equal(("copilot", Session, app, "gpt-6.1-sol", kept.AllowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask),
            (result.Launched?.Agent, result.Launched?.Resume, result.Launched?.Cwd, result.Launched?.Model, result.Launched?.Permissions)); }
        else { Assert.Equal(how == "resume-fails" ? LaunchOutcome.Failed : LaunchOutcome.Refused, result.Outcome); Assert.StartsWith(expected, result.Reason); if (how == "no-account") { Assert.Equal("copilot-account", result.Code); } }
        if (reopening.Reopened is [var (key, reopened)])
        {
            Assert.Equal(kept, reopened);
            Assert.NotEqual(ended, key);
            Assert.Equal(how is "not-adopted" or "held-at-adopt" ? 0 : 1, reopening.Resumed.Count);
        }
        if (reopening.Resumed is [var (start, session)])
        {
            Assert.Equal((reopening.Reopened[0].Key, Session, app, "gpt-6.1-sol", kept.AllowAll, 2, "xhigh"),
                (start.Key, session, start.Directory, start.Model, start.AllowAll, start.Depth, start.Effort));
            Assert.Equal("fake-pat-headless", start.Environment["COPILOT_GITHUB_TOKEN"]);
            var bound = new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { });
            Assert.Equal(expected is null, bound.BoundTo(start.Key, Session));
            Assert.Equal(expected is null ? [(start.Key, Session)] : [], registered);
            Assert.Equal(how == "held-at-resume", bound.Unfinished(start.Key));
        }
        else { Assert.True(how is "live" or "off" or "not-adopted" or "ask" or "unapproved" or "running" or "listed-live" or "no-account" or "held" or "held-at-adopt" or "input", how); }
    }

    // #10078 review: a reopen whose resume throws leaves its launch suspended, so its launch record stays unfinished and a later start
    [Fact]
    public async Task A_reopen_whose_resume_throws_keeps_its_record_unfinished()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var reopening = new Reopening(kept, f) { ResumeThrows = true };
        var launcher = Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        try { await launcher.LaunchAsync(new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session }, "phone"); } catch (InvalidOperationException) { }
        var key = reopening.Reopened[0].Key;
        Assert.True(new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { }).Unfinished(key));
        Assert.Empty(reopening.GivenUp);
    }

    // #9858 review (Q33 R3): a live reopen's keeper commits mid-resume while its launch record is still preparing; the recovery follow
    // must not bind first and drop the reopen's own follow, its owner and its registration.
    [Fact]
    public async Task A_reopen_whose_keeper_commits_mid_resume_keeps_its_own_follow()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var reopening = new Reopening(kept, f) { Commits = true };
        var launcher = Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        var registered = Registered(launcher);
        var result = await launcher.LaunchAsync(new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session }, "phone");
        Assert.Equal((LaunchOutcome.Started, Session), (result.Outcome, result.Session));
        Assert.Equal([(reopening.Reopened[0].Key, Session)], registered);
    }

    // #10078 review (r5059932119): a reopen whose slot proof goes stale before the keeper spawns leaves the launch suspended, with its
    [Fact]
    public async Task A_reopen_whose_slot_proof_went_stale_keeps_its_record_and_settings()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var reopening = new Reopening(kept, f) { Stale = true };
        var launcher = Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        var request = Guid.NewGuid();
        Assert.True(launcher.RequireSlotProof(request, _ => Task.FromResult(new SlotProof(null, () => "refused: the source's slot went stale"))));
        var result = await launcher.LaunchAsync(new() { Request = request.ToString("D"), Agent = "copilot", Resume = Session }, "phone");
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("went stale", result.Reason);
        Assert.Single(reopening.Resumed);
        Assert.Empty(reopening.GivenUp);
        Assert.True(new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { }).Unfinished(reopening.Reopened[0].Key));

        // #10367 (PRRT_kwDOVZt1Uc7JVhFa): a host restart cannot get the refused caller's dispatch or slot proof again, so recovery leaves it suspended.
        (reopening.Stale, reopening.Rows) = (false, [kept with { Key = reopening.Reopened[0].Key }]);
        logged.Clear();
        Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless"))).ResumeSuspended(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => reopening.Resumed.Count > 1 || logged.ToArray().Any(l => l.Contains("stays suspended")), TimeSpan.FromSeconds(10)), string.Join(" | ", logged.ToArray()));
        Assert.Single(reopening.Resumed);
        Assert.Empty(reopening.GivenUp);

        // #10372 review (PRRT_kwDOVZt1Uc7Jvzvx): a live retry takes the stranded launch over, and its abandoned record reaches no later adopt.
        var first = reopening.Reopened[0].Key;
        reopening.Source = kept with { Key = first };
        var retried = await Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")))
            .LaunchAsync(new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session }, "phone");
        Assert.Equal(LaunchOutcome.Started, retried.Outcome);
        Assert.Equal(first, reopening.Reopened[1].Kept.Key);
        var records = new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { });
        Assert.False(records.Unfinished(first));
        Assert.True(records.BoundTo(reopening.Reopened[1].Key, Session));
    }

    // #10372 review (Jvzvx, N5): a retry for a reopen its live caller still owns is refused, never adopted again under it.
    [Fact]
    public async Task A_reopen_in_progress_is_not_taken_over_by_a_retry()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var reopening = new Reopening(kept, f);
        var launcher = Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        var retrying = false; LaunchResult? retry = null;
        reopening.AtResume = () =>
        {
            if (retrying) { return; }
            retrying = true;
            reopening.Source = kept with { Key = reopening.Reopened[0].Key };
            var task = Task.Run(() => launcher.LaunchAsync(new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session }, "phone"));
            if (task.Wait(TimeSpan.FromSeconds(20))) { retry = task.Result; }
        };
        var first = await launcher.LaunchAsync(new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session }, "phone");
        Assert.Equal(LaunchOutcome.Started, first.Outcome);
        Assert.NotNull(retry);
        Assert.NotEqual(LaunchOutcome.Started, retry.Outcome);
        Assert.Single(reopening.Reopened);
    }

    // #10078 review: with its launch records unreadable a host start cannot tell a held reopen from an update's suspension, so it resumes
    [Fact]
    public async Task A_suspended_launch_is_not_resumed_while_launch_provenance_is_unreadable()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var reopening = new Reopening(kept, f) { Rows = [kept] };
        var records = Path.Combine(f.Root, "profile", "launch-provenance.json");
        Directory.CreateDirectory(Path.GetDirectoryName(records)!);
        File.WriteAllText(records, "{ not json");
        var later = Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        later.ResumeSuspended(CancellationToken.None);
        await WaitForLogAsync("stay suspended");
        Assert.Empty(reopening.Resumed);
        Assert.Empty(reopening.GivenUp);
    }

    // #10078 review (PRRT_kwDOVZt1Uc7JIUjl): recovery leaves a reopen a live caller owns to that caller, so it registers and is audited.
    [Fact]
    public async Task A_recovery_does_not_resume_a_reopen_a_live_caller_owns()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var reopening = new Reopening(kept, f);
        var launcher = Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        var registered = Registered(launcher);
        reopening.AtReopen = () => { reopening.Rows = [kept with { Key = reopening.Reopened[0].Key }]; launcher.ResumeSuspended(CancellationToken.None);
            SpinWait.SpinUntil(() => reopening.Resumed.Count > 0 || logged.ToArray().Any(l => l.Contains("not resumed")), 5000); };
        var result = await launcher.LaunchAsync(new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session }, "phone");
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Single(reopening.Resumed);
        Assert.Equal([(reopening.Reopened[0].Key, Session)], registered);
        Assert.Empty(reopening.GivenUp);
    }

    // #10367: recovery reopens a held launch only into a workspace that is still approved and not excluded, as a live reopen would.
    [Fact]
    public async Task A_recovery_does_not_reopen_a_launch_whose_workspace_is_not_approved()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, @"C:\elsewhere", "gpt-6.1-sol", true, 2, "xhigh");
        // #10372 review (PRRT_kwDOVZt1Uc7JvzwY): an update's suspension, not an unfinished reopen, so the refusal is the workspace check's.
        var reopening = new Reopening(kept, f) { Rows = [kept] };
        var later = Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        later.ResumeSuspended(CancellationToken.None);
        await WaitForLogAsync("its workspace is not approved");
        Assert.Empty(reopening.Resumed);
        Assert.Empty(reopening.GivenUp);
    }

    // #10367: a reopen whose request key another launch already recorded refuses, and leaves that launch's record in place.
    [Fact]
    public async Task A_reopen_whose_request_key_is_taken_refuses_and_keeps_the_other_record()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var reopening = new Reopening(kept, f);
        var records = Path.Combine(f.Root, "profile", "launch-provenance.json");
        Directory.CreateDirectory(Path.GetDirectoryName(records)!);
        var request = Guid.NewGuid();
        new LaunchProvenance(records, _ => { }).Preparing(request, "other-session", role: "x");
        var launcher = Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        var result = await launcher.LaunchAsync(new() { Request = request.ToString("D"), Agent = "copilot", Resume = Session }, "phone");
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(reopening.Resumed);
        Assert.True(new LaunchProvenance(records, _ => { }).Unfinished(request));
    }

    // #10372 (Eng R8 ruling A) converts #9858's recovery tests: a host start cannot get an unfinished reopen's caller's slot proof again, so
    // it leaves the reopen suspended with its record kept, and a live retry takes it over (#10372 Jvzvx) and finishes it. Nothing is lost.

    // #9858 review (PRRT_kwDOVZt1Uc7JNzpZ): a holder that cannot yet be named does not give the reopen up; a live retry then finishes it.
    [Fact]
    public async Task A_recovered_reopen_whose_holder_cannot_yet_be_named_is_kept_for_a_live_retry()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var key = await UnfinishedPersonReopenAsync(kept, agentLineage: false);
        var r2 = await RecoverAsync(kept, key, () => true, agentLaunchOn: null, discovery: new FlakyHolder(source));
        Assert.Equal(LaunchOutcome.Started, (await RetryAsync(r2, kept, key, () => true, agentLaunchOn: null)).Outcome);
        AssertTakenOver(r2, key);
    }

    // #9858 review (PRRT_kwDOVZt1Uc7JNzpN): a reopen whose launch is no longer allowed is not given up at startup; a live retry is refused
    // while it stays off, losing nothing, and finishes it once it is on again.
    [Fact]
    public Task A_recovered_reopen_whose_launch_is_no_longer_allowed_is_kept_and_refused_until_it_is() => KeptWhileHeadlessIsOffAsync(() => false);

    // #9858 review (PRRT_kwDOVZt1Uc7JQiZg): an unset headless switch is off (AgentLaunchOn and HeadlessOn define null as off), so neither
    // startup nor a live retry resumes the reopen while it is unset; it is kept for when the switch is on.
    [Fact]
    public Task A_recovered_reopen_is_kept_and_not_resumed_while_the_headless_switch_is_unset() => KeptWhileHeadlessIsOffAsync(null);

    async Task KeptWhileHeadlessIsOffAsync(Func<bool>? headlessOn)
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var key = await UnfinishedPersonReopenAsync(kept, agentLineage: false);
        var r2 = await RecoverAsync(kept, key, headlessOn, agentLaunchOn: true);
        var refused = await RetryAsync(r2, kept, key, headlessOn, agentLaunchOn: true);
        Assert.Equal(LaunchOutcome.Refused, refused.Outcome);
        Assert.Empty(r2.Resumed);
        Assert.Empty(r2.GivenUp);
        Assert.True(Records().Unfinished(key));
        Assert.Equal(LaunchOutcome.Started, (await RetryAsync(r2, kept, key, () => true, agentLaunchOn: true)).Outcome);
        AssertTakenOver(r2, key);
    }

    // #9858 review (PRRT_kwDOVZt1Uc7JQiZz): an unfinished reopen is judged by who asked for it, not by the session's lineage: a person's
    // reopen of an agent-launched session, kept at startup, is finished by their live retry without the agent launch switch.
    [Theory, InlineData(false), InlineData(null)]
    public async Task A_persons_recovered_reopen_of_an_agent_launched_session_is_not_held_to_the_agent_switch(bool? agentLaunchOn)
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var key = await UnfinishedPersonReopenAsync(kept, agentLineage: true);
        var r2 = await RecoverAsync(kept, key, () => true, agentLaunchOn);
        Assert.Equal(LaunchOutcome.Started, (await RetryAsync(r2, kept, key, () => true, agentLaunchOn)).Outcome);
        AssertTakenOver(r2, key);
        // #10372 review (r5081532952): the retry keeps the agent lineage the stranded reopen recorded.
        Assert.True(Records().AgentOriginKept(Session));
    }

    // #9858 review (Q33): the live retry that finishes an interrupted reopen tells its new process as resumed, so the delivery grant
    // (LiteReplyGate) is restored for it; the host start that kept it tells nothing.
    [Fact]
    public async Task A_reopen_finished_by_a_live_retry_after_an_interruption_restores_its_delivery_grant()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var key = await UnfinishedPersonReopenAsync(kept, agentLineage: false);
        var resumed = new List<string>();
        void Wire(LaunchService l) => l.SessionResumed += (s, _) => { lock (resumed) { resumed.Add(s); } };
        var r2 = await RecoverAsync(kept, key, () => true, agentLaunchOn: null, wire: Wire);
        lock (resumed) { Assert.Empty(resumed); }
        Assert.Equal(LaunchOutcome.Started, (await RetryAsync(r2, kept, key, () => true, agentLaunchOn: null, wire: Wire)).Outcome);
        Assert.True(SpinWait.SpinUntil(() => { lock (resumed) { return resumed.Count > 0; } }, TimeSpan.FromSeconds(10)), string.Join(" | ", logged.ToArray()));
        lock (resumed) { Assert.Equal(Session, Assert.Single(resumed)); }
    }

    // #10372 review (r5081532952, r5081532972): a live retry taking over a stranded reopen keeps what the session's records said, as #9858's
    // resume of that reopen did: a person's coordinator keeps its role and display role, and a fleet worker's retry supersedes its earlier
    // fleet record, so the resumed process is a fleet worker.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_live_retry_of_a_stranded_reopen_keeps_the_sessions_recorded_role_and_fleet_lineage(bool worker)
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var key = await UnfinishedReopenAsync(kept, worker ? (s, k) => s.Preparing(k, Session, grant: "fleet") : (s, k) => s.Preparing(k, Session, role: "coord", displayRole: "lead"), worker);
        var r2 = await RecoverAsync(kept, key, () => true, agentLaunchOn: true);
        Assert.Equal(LaunchOutcome.Started, (await RetryAsync(r2, kept, key, () => true, agentLaunchOn: true, worker: worker)).Outcome);
        AssertTakenOver(r2, key);
        var records = Records();
        if (worker) { Assert.True(records.IsFleetWorker(Session, r2.Ran)); Assert.True(records.IsAgentLaunched(Session, r2.Ran)); }
        else { Assert.Equal(("coord", "lead"), (records.RoleKept(Session), records.DisplayRoleKept(Session))); }
    }

    // Leaves a person's reopen of Session unfinished (its slot went stale), and returns its launch key. agentLineage: Session was first
    // launched by an agent, so its kept lineage is agent-origin.
    Task<Guid> UnfinishedPersonReopenAsync(HeadlessSuspended kept, bool agentLineage) =>
        UnfinishedReopenAsync(kept, agentLineage ? (s, k) => s.Preparing(k, Session, agentOrigin: true) : null);

    // seed: Session's first launch record, bound to an ended process before the reopen; worker: a fleet worker's reopen, not a person's.
    async Task<Guid> UnfinishedReopenAsync(HeadlessSuspended kept, Action<LaunchProvenance, Guid>? seed, bool worker = false)
    {
        var records = Path.Combine(f.Root, "profile", "launch-provenance.json");
        if (seed is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(records)!);
            var seeded = new LaunchProvenance(records, _ => { });
            var first = Guid.NewGuid();
            seed(seeded, first);
            seeded.Bound(first, Session, new SessionProcess(4100, DateTimeOffset.UtcNow.AddHours(-1)));
        }
        var reopening = new Reopening(kept, f) { Stale = true };
        var launcher = Launcher(Config(), headless: reopening, headlessOn: () => true, agentLaunchOn: true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        var request = Guid.NewGuid();
        Assert.True(launcher.RequireSlotProof(request, _ => Task.FromResult(new SlotProof(null, () => "refused: the source's slot went stale"))));
        var ask = new LaunchRequest { Request = request.ToString("D"), Agent = "copilot", Resume = Session };
        await (worker ? launcher.LaunchWorkerAuditedAsync(ask, "agent:worker", _ => _ => { }, () => null) : launcher.LaunchAsync(ask, "phone"));
        var key = Assert.Single(reopening.Reopened).Key;
        Assert.True(new LaunchProvenance(records, _ => { }).Unfinished(key));
        return key;
    }

    // A host start with key's unfinished reopen suspended: it is neither resumed nor given up, and its record is kept.
    async Task<Reopening> RecoverAsync(HeadlessSuspended kept, Guid key, Func<bool>? headlessOn, bool? agentLaunchOn, ISessionSource? discovery = null, Action<LaunchService>? wire = null)
    {
        var r2 = new Reopening(kept, f) { Rows = [kept with { Key = key }] };
        var later = Launcher(Config(), headless: r2, headlessOn: headlessOn, agentLaunchOn: agentLaunchOn, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")), discovery: discovery);
        wire?.Invoke(later);
        var seen = logged.Count;
        later.ResumeSuspended(CancellationToken.None);
        Assert.True(await Task.Run(() => SpinWait.SpinUntil(() => r2.Resumed.Count > 0 || r2.GivenUp.Count > 0 || logged.ToArray().Skip(seen).Any(l => l.Contains("stays suspended")), 5000)), string.Join(" | ", logged.ToArray()));
        Assert.Empty(r2.Resumed);
        Assert.Empty(r2.GivenUp);
        Assert.True(Records().Unfinished(key));
        return r2;
    }

    // A live caller's retry of Session, offered the stranded row as Reopenable offers it (#10372 Jvzvx).
    async Task<LaunchResult> RetryAsync(Reopening r, HeadlessSuspended kept, Guid key, Func<bool>? headlessOn, bool? agentLaunchOn, Action<LaunchService>? wire = null, bool worker = false)
    {
        r.Source = kept with { Key = key };
        var live = Launcher(Config(), headless: r, headlessOn: headlessOn, agentLaunchOn: agentLaunchOn, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        wire?.Invoke(live);
        var ask = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session };
        return await (worker ? live.LaunchWorkerAuditedAsync(ask, "agent:worker", _ => _ => { }, () => null) : live.LaunchAsync(ask, "phone"));
    }

    // The retry adopted the stranded row and bound its own record; the stranded record is abandoned, so it reaches no later adopt.
    void AssertTakenOver(Reopening r, Guid key)
    {
        var (retry, taken) = Assert.Single(r.Reopened);
        Assert.Equal(key, taken.Key);
        var records = Records();
        Assert.False(records.Unfinished(key));
        Assert.True(records.BoundTo(retry, Session));
    }

    LaunchProvenance Records() => new(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { });

    // #9858 review (PRRT_kwDOVZt1Uc7JQiZw): the real keeper completes the resume before it calls Committed, so that call can land after the
    // live caller let go of its reopen and before it follows its session; it still starts no follow of its own, so the caller's registers and audits it.
    [Fact]
    public async Task A_live_reopens_late_commit_does_not_take_its_follow()
    {
        var kept = new HeadlessSuspended(Guid.NewGuid(), Session, app, "gpt-6.1-sol", true, 2, "xhigh");
        var reopening = new Reopening(kept, f) { DeferCommit = true };
        var launcher = Launcher(Config(), headless: reopening, headlessOn: () => true, inputOwnership: new OwnedByInbox(Session), account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        launcher.AfterReopenReleased = _ => reopening.Deferred!.Committed!.Invoke(Session);
        var registered = Registered(launcher);
        var audited = new List<string>();
        var result = await launcher.LaunchAuditedAsync(new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session }, "phone",
            _ => s => audited.Add(s), () => null);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal([(reopening.Deferred!.Key, Session)], registered);
        Assert.Equal([Session], audited);
        Assert.DoesNotContain(logged, l => l.Contains("recovered after a restart"));
    }

    // Names no holder the first time it is asked, then answers as the real source does.
    sealed class FlakyHolder(ISessionSource inner) : ISessionSource
    {
        int calls;
        public SessionProcess? ProcessOf(string id) => inner.ProcessOf(id);
        public long Revision => inner.Revision;
        public event EventHandler<SessionChange>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public IReadOnlyList<Session> Snapshot() => inner.Snapshot();
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) => inner.Get(id);
        public Session? GetForDelivery(string id) => inner.GetForDelivery(id);
        public Session? GetForStop(string id) => inner.GetForStop(id);
        public (Session Budgeted, Session Unbudgeted)? GetForms(string id) => inner.GetForms(id);
        public SessionFiles? Files(string id) => inner.Files(id);
        public DiscoveryHeld? Held => inner.Held;
        public string? OtherHolder(string id, ISet<SessionProcess> console) => Interlocked.Increment(ref calls) == 1 ? "holders-unknown" : inner.OtherHolder(id, console);
        public SessionSubscription Subscribe() => inner.Subscribe();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => inner.RefreshAsync(cancellationToken);
        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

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
        public string? PrepareHeadless(string provisional, string launchId, int depth) { Calls.Add($"prepare {provisional} {launchId} {depth}"); return "issued-token"; }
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

    // #6209 review: a headless launch's terminal audit row keeps the process its keeper bound, as a console launch's does, so an
    // ungranted worker's audit is not left pending and a grant's process exit is tracked.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_headless_launch_through_the_gate_audits_its_bound_process(bool ungranted)
    {
        var launcher = Launcher(Config(), headless: new Playing(f));
        var service = new SessionService(source, new("host-id", machineName, "windows", "0.1.0"), launcher: launcher);
        var ingress = new GateLaunchIngress("local", "agent", "fixture", null, ungranted ? GateLaunchAudit.Ungranted : Guid.NewGuid().ToString("D"));
        var profile = Path.Combine(f.Root, "profile");

        var result = await GateLaunchAudit.LaunchAsync(launcher, Request(), ingress.Principal, new AgentAuditLog(profile), ingress,
            registeredTarget: service.GrantTarget);

        Assert.Equal((LaunchOutcome.Started, Session), (result.Outcome, result.Session));
        var terminal = Assert.Single(GateAuditProjection.Load(profile).Rows, row => row.Gate?.Phase == "terminal");
        Assert.Equal(7100, terminal.Gate!.LaunchProcess!.Pid);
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

    // #10373 review: a keeper that could not be spawned leaves the adopted resume suspended; a retry of the same request runs again and
    // starts it, never answered with the remembered failure.
    [Fact]
    public async Task A_retry_of_a_suspended_resume_whose_keeper_could_not_be_spawned_starts_it()
    {
        Resumable(Session, app, "Ended headless");
        var spawning = new SpawnFailsOnce(new Playing(f));
        var launcher = Launcher(Config(), headless: spawning, headlessOn: () => true,
            account: new Account(LaunchAccount.Allowed("fake-pat-headless")));
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session, Headless = true, Permissions = LaunchProtocol.AllowAll };

        var first = await launcher.LaunchAuditedAsync(request, "phone", _ => _ => { }, () => null);
        Assert.Equal(LaunchOutcome.Failed, first.Outcome);

        var retried = await launcher.ReconcileHeadlessAsync(request, "phone")!;
        Assert.Equal((LaunchOutcome.Started, Session), (retried.Outcome, retried.Session));
        Assert.Equal(2, spawning.Spawns);
    }

    // #10373 review: a retry answered Busy (discovery held) while the resume stays suspended is not that answer's for good: once the hold
    // clears, the next retry starts it.
    [Fact]
    public async Task A_retry_of_a_suspended_resume_answered_busy_starts_it_once_the_hold_clears()
    {
        Resumable(Session, app, "Ended headless");
        var spawning = new SpawnFailsOnce(new Playing(f));
        var holding = new Holding(source);
        var launcher = Launcher(Config(), headless: spawning, headlessOn: () => true,
            account: new Account(LaunchAccount.Allowed("fake-pat-headless")), discovery: holding);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Session, Headless = true, Permissions = LaunchProtocol.AllowAll };
        Assert.Equal(LaunchOutcome.Failed, (await launcher.LaunchAuditedAsync(request, "phone", _ => _ => { }, () => null)).Outcome);

        holding.Held = new DiscoveryHeld("an unrecognised copilot process", [AgentKind.Copilot]);
        Assert.Equal(LaunchOutcome.Busy, (await launcher.ReconcileHeadlessAsync(request, "phone")!).Outcome);
        holding.Held = null;

        var retried = await launcher.ReconcileHeadlessAsync(request, "phone")!;
        Assert.Equal((LaunchOutcome.Started, Session), (retried.Outcome, retried.Session));
        Assert.Equal(2, spawning.Spawns);
    }

    sealed class Holding(ISessionSource inner) : ISessionSource
    {
        public DiscoveryHeld? Held { get; set; }
        public SessionProcess? ProcessOf(string id) => inner.ProcessOf(id);
        public long Revision => inner.Revision;
        public event EventHandler<SessionChange>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public IReadOnlyList<Session> Snapshot() => inner.Snapshot();
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) => inner.Get(id);
        public Session? GetForDelivery(string id) => inner.GetForDelivery(id);
        public Session? GetForStop(string id) => inner.GetForStop(id);
        public (Session Budgeted, Session Unbudgeted)? GetForms(string id) => inner.GetForms(id);
        public SessionFiles? Files(string id) => inner.Files(id);
        public string? OtherHolder(string id, ISet<SessionProcess> console) => inner.OtherHolder(id, console);
        public SessionSubscription Subscribe() => inner.Subscribe();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => inner.RefreshAsync(cancellationToken);
        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class SpawnFailsOnce(Playing inner) : IHeadlessLauncher
    {
        public int Spawns;
        bool started;
        public bool Composed => true;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Spawns) > 1) { started = true; return inner.LaunchAsync(start, ct); }
            start.Ended?.Invoke();
            return Task.FromResult(new LaunchResult(LaunchOutcome.Failed, "the headless keeper could not be started"));
        }
        public bool HasLaunch(Guid key) => Spawns > 0;
        public bool ResumeOwned(Guid key) => !started;
        public string? Named(Guid key) => null;
        public bool Owns(Guid key, SessionProcess process) => inner.Owns(key, process);
    }

    // #9135: a session an app update's resume loads into a new keeper is a launch of this host again once that keeper's runtime
    // registers (SessionResumed, with the permissions it was launched with), so deliveries to it are not refused for want of a launch record.
    // A runtime the keeper does not run is never taken for it.
    sealed class Resuming(Fixture f, Guid key, bool allowAll, int pid = 7100, DateTimeOffset? at = null, string? dir = null) : IHeadlessLauncher
    {
        public bool Composed => true;
        public bool OwnsIt = true;
        public Action? OnSuspended;
        // #10126: a slow hosted runner sees the keeper's runtime register only after the resume is committed.
        public TimeSpan RegisterAfter = TimeSpan.Zero;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("no launch here");
        public IReadOnlyList<HeadlessSuspended> Suspended() { OnSuspended?.Invoke(); return [new(key, Session, dir ?? Directory.CreateDirectory(Path.Combine(f.Root, "repos", "app")).FullName, "gpt-6.1-sol", allowAll, 1)]; }
        public Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct)
        {
            var started = at ?? DateTimeOffset.UtcNow;
            void Register()
            {
                f.CopilotSession(Session, pid, lockWrite: DateTimeOffset.UtcNow.AddSeconds(1));
                f.Processes.Run(AgentKind.Copilot, pid, "copilot --acp", started);
            }
            if (RegisterAfter <= TimeSpan.Zero) { Register(); }
            else { _ = Task.Delay(RegisterAfter, CancellationToken.None).ContinueWith(_ => Register(), TaskScheduler.Default); }
            start.Committed?.Invoke(session);
            return Task.FromResult<string?>(null);
        }
        public bool Owns(Guid k, SessionProcess process) => OwnsIt && k == key && process.Id == pid;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_session_resumed_after_an_update_is_a_launch_of_this_host_once_its_keeper_registers(bool allowAll, bool owned)
    {
        // #10126: only the owned resume registers late; the unowned one registers at once so the follow reaches Owns and rejects it.
        var resuming = new Resuming(f, Guid.NewGuid(), allowAll) { OwnsIt = owned, RegisterAfter = owned ? TimeSpan.FromMilliseconds(600) : TimeSpan.Zero };
        // An owned resume waits as long as its keeper takes to register: a frozen clock never runs its follow out, so the test timeout bounds it.
        var launcher = Launcher(Config(), headless: resuming, follow: owned ? null : TimeSpan.FromMilliseconds(300));
        var resumed = new List<(string Session, LaunchedWith With)>();
        var started = 0;
        launcher.SessionResumed += (s, w) => { lock (resumed) { resumed.Add((s, w)); } };
        launcher.SessionStarted += (_, _) => Interlocked.Increment(ref started);

        launcher.ResumeSuspended(CancellationToken.None);

        var settled = owned ? "resumed session" : "was not seen registering";
        Assert.True(SpinWait.SpinUntil(() => logged.ToArray().Any(l => l.Contains(settled) && (owned ? l.Contains("registered (pid 7100)") : true)), TimeSpan.FromSeconds(10)), string.Join(" | ", logged.ToArray()));
        await Task.Delay(50);
        lock (resumed)
        {
            if (!owned) { Assert.Empty(resumed); return; }
            var (session, with) = Assert.Single(resumed);
            Assert.Equal((Session, "copilot", Session, allowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask), (session, with.Agent, with.Resume, with.Permissions));
        }
        // The restore record keeps its first launch's settings: a resume is not told to it as a start.
        Assert.Equal(0, started);
    }

    // #10078 review (r5060602358): a reopen accepted while recovery runs is fenced, not resumed as an update's.
    [Fact]
    public void A_reopen_recorded_after_recovery_starts_is_not_resumed_as_an_update()
    {
        var key = Guid.NewGuid();
        var resuming = new Resuming(f, key, true);
        var launcher = Launcher(Config(), headless: resuming, headlessOn: () => true, agentLaunchOn: true, follow: TimeSpan.FromMilliseconds(300));
        resuming.OnSuspended = () => launcher.Provenance.Preparing(key, "", "fleet", headless: true);
        launcher.ResumeSuspended(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => logged.ToArray().Any(l => l.Contains("reopened after its keeper ended") || l.Contains("not resumed")), TimeSpan.FromSeconds(10)), string.Join(" | ", logged.ToArray()));
        Assert.DoesNotContain(logged.ToArray(), l => l.Contains("after an app update"));
    }

    // #9502: the same resume through the host's own composition (LiteComposition.Create's SessionResumed subscription), not a test
    // handler. The old process ends with the update and the keeper's runtime takes its place: delivery to it is allowed by the
    // launch grant itself, with restrictions on and off, and the signed launch record keeps the suspended record's permission mode.
    sealed class Typist : ISessionReplier, IConsoleInjector
    {
        public readonly List<ReplyRequest> Typed = [];
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken ct = default, DeliveryWatch? watch = null)
        { lock (Typed) { Typed.Add(request); } return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered, "typed")); }
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken ct = default) => throw new InvalidOperationException("keys");
        // An idle Copilot with an empty composer.
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken ct = default) => Task.FromResult(new ConsoleScreen(["\u25CF Done.", "",
            "\u257B" + new string('\u2584', 199), "\u2503", "\u2579" + new string('\u2580', 199), " \u2190 open sidebar \u00B7 Interactive \u00B7 / commands \u00B7 ? help"], null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_resumed_session_receives_through_the_composed_launch_grant_in_its_kept_mode(bool allowAll, bool restrictionsOff)
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var live = new DateTimeOffset(self.StartTime.ToUniversalTime());
        f.CopilotSession(Session, 7099, lockWrite: DateTimeOffset.UtcNow.AddMinutes(-5));
        f.Processes.Run(AgentKind.Copilot, 7099, "copilot --acp", DateTimeOffset.UtcNow.AddMinutes(-10));
        await source.RefreshAsync();
        var launcher = Launcher(Config(), headless: new Resuming(f, Guid.NewGuid(), allowAll, self.Id, live), follow: TimeSpan.FromSeconds(30));
        var folder = Directory.CreateDirectory(Path.Combine(f.Root, "lite")).FullName;
        using var key = P256KeyPair.Generate();
        var typist = new Typist();
        var settings = new AgentMessagingSettings { Remote = AgentMessagingSettings.OwnAccount, RemoteSet = true, AllowAllLaunchedTargets = true, RestrictionsOff = restrictionsOff };
        var lite = LiteComposition.Create(source, typist, typist, () => settings, () => true, () => "acct", launcher, folder, key, logged.Enqueue);
        Task<LiteDelivery> Send(string text) => lite.DeliverAsync(new VerifiedEnvelope(new EnvelopeBody(Guid.NewGuid().ToString("D"), "acct", "g", [],
            new AgentPrincipal("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher"), new AgentChain("root", 0, null, 0, 1, []),
            new AgentProvenance(null, default, null), "message", new AgentTarget("acct", "HOST", Session, null),
            EnvelopeBody.HashOf(System.Text.Encoding.UTF8.GetBytes(text)), 0, 0), []), text, default);
        const string grant = "gate AllowlistedAllTargetsGate: ";

        await Send("before");
        Assert.Contains(logged, l => l.Contains(grant + "refused"));
        Assert.DoesNotContain(logged, l => l.Contains(grant + "allowed"));

        f.Processes.Exit(AgentKind.Copilot, 7099);
        // #8257: the resume's holder fence reads the roster, so the old process's exit is seen first.
        await source.RefreshAsync();
        launcher.ResumeSuspended(CancellationToken.None);
        await WaitForLogAsync($" registered (pid {self.Id})");
        Assert.Contains(logged, l => l.Contains("resumed session") && l.Contains($" registered (pid {self.Id})"));
        await source.RefreshAsync();
        lock (typist.Typed) { typist.Typed.Clear(); }

        var result = await Send("after");
        Assert.True(result.Typed, $"{result}: {string.Join(" | ", logged)}");
        Assert.Contains(logged, l => l.Contains(grant + "allowed"));
        Assert.Equal(self.Id, source.ProcessOf(Session)!.Id);
        Assert.Contains(typist.Typed, r => r.Id == Session);
        Assert.Equal(allowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask, new LiteLaunchLog(source.ProcessOf, folder, key).PermissionsOf(Session));
    }
}
