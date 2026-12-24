using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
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

    // Its check awaited, during which the session to resume is started at a console (Live): the holder a resume must read again after it.
    sealed class AccountWhile(Action meanwhile) : ILaunchAccount
    {
        public async Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken)
        {
            await Task.Yield();
            meanwhile();
            return LaunchAccount.Allowed("fake-pat-headless");
        }
    }

    // P1 (#8257): an ended headless session resumed at its console while the resume's account check is awaited is refused as a live
    // session is, before anything is prepared or adopted: the headless path never sees it, so no keeper loads it beside the console.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_headless_resume_reads_its_sessions_holders_again_after_the_account_check(bool resumedMeanwhile)
    {
        const string Ended = "3c4d5e6f-7a8b-4c9d-8e0f-1a2b3c4d5e6f";
        Resumable(Ended, app, "ended headless");
        var taken = new Taken();
        var launcher = Launcher(Config(), headless: taken, account: new AccountWhile(() => { if (resumedMeanwhile) { Live(Ended, 7400); } }));

        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Ended, Headless = true, Permissions = LaunchProtocol.AllowAll }, "phone");

        if (resumedMeanwhile)
        {
            Assert.Equal((LaunchOutcome.Refused, "that session is already running; two agents on one session would corrupt it"), (result.Outcome, result.Reason));
            Assert.Empty(taken.Seen);
        }
        else
        {
            var start = Assert.Single(taken.Seen);
            Assert.Equal(Ended, start.Request.Resume);
            Assert.Null(start.Holder!());
        }
        Assert.Empty(starter.Specs);
    }

    // #8257 review: a person's headless resume whose workspace is unapproved while its account check is awaited is refused at dispatch,
    // as an agent's is, before anything is prepared.
    [Fact]
    public async Task A_persons_headless_resume_is_refused_when_its_workspace_is_unapproved_during_the_account_check()
    {
        const string Ended = "4d5e6f7a-8b9c-4dae-8f0a-1b2c3d4e5f6a";
        Resumable(Ended, app, "ended headless");
        var taken = new Taken();
        var removed = false;
        var workspaces = Config().Workspaces;
        var launcher = Launcher(Config(), headless: taken, account: new AccountWhile(() => removed = true), currentWorkspaces: () => removed ? [] : workspaces);

        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Ended, Headless = true, Permissions = LaunchProtocol.AllowAll }, "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(taken.Seen);
        Assert.Empty(starter.Specs);
    }

    // #8257 review: a headless resume is never started in the own folder of a workspace made isolated (here during the account check).
    [Fact]
    public async Task A_headless_resume_in_a_workspace_made_isolated_during_the_account_check_is_refused()
    {
        const string Ended = "8b9c0d1e-2f3a-4b4c-8d5e-6f7a8b9c0d1e";
        Resumable(Ended, app, "ended headless");
        var taken = new Taken();
        var isolated = false;
        var workspaces = Config().Workspaces;
        var launcher = Launcher(Config(), headless: taken, account: new AccountWhile(() => isolated = true),
            currentWorkspaces: () => isolated ? [workspaces[0] with { Isolate = true }, .. workspaces.Skip(1)] : workspaces);

        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Ended, Headless = true, Permissions = LaunchProtocol.AllowAll }, "phone");

        Assert.Equal((LaunchOutcome.Refused, "workspace"), (result.Outcome, result.Reason));
        Assert.Empty(taken.Seen);
    }

    // #8257 review: a person reopening a fleet-started headless session keeps its recorded depth and roles (DepthKept, SessionRoleKept,
    // DisplayRoleKept), as a typed resume does, not depth 0 and the request's empty roles.
    [Fact]
    public async Task A_persons_headless_resume_keeps_the_sessions_recorded_depth_and_roles()
    {
        const string Ended = "6e7f8a9b-0c1d-4e2f-8a3b-4c5d6e7f8a9b";
        Resumable(Ended, app, "fleet headless");
        var path = Path.Combine(f.Root, "profile", "launch-provenance.json");
        var first = Guid.NewGuid();
        var record = new LaunchProvenance(path, _ => { });
        record.Preparing(first, Ended, "fleet", depth: 1, sessionRole: SessionRoles.Lead, displayRole: "reviewer", headless: true);
        record.Bound(first, Ended, new SessionProcess(7100, DateTimeOffset.UtcNow.AddHours(-1)));
        var taken = new Taken();
        var launcher = Launcher(Config(), headless: taken);
        var key = Guid.NewGuid();

        await launcher.LaunchAsync(new LaunchRequest { Request = key.ToString("D"), Agent = "copilot", Resume = Ended, Headless = true, Permissions = LaunchProtocol.AllowAll }, "phone");

        Assert.Equal(1, Assert.Single(taken.Seen).Depth);
        var reread = new LaunchProvenance(path, _ => { });
        reread.Bound(key, Ended, new SessionProcess(7101, DateTimeOffset.UtcNow));
        Assert.Equal((1, SessionRoles.Lead, "reviewer"), (reread.DepthKept(Ended), reread.SessionRoleKept(Ended), reread.DisplayRoleKept(Ended)));
    }

    // #8257 review: after a host restart, a person's retry of a headless resume its keeper already named answers with that session, not
    // "already running": the replay is read before the resume is settled against the session now live under that keeper.
    [Fact]
    public async Task A_persons_replayed_headless_resume_answers_with_its_session_not_already_running()
    {
        const string Ended = "7f8a9b0c-1d2e-4f3a-8b4c-5d6e7f8a9b0c";
        Resumable(Ended, app, "ended headless");
        Live(Ended, 7400);
        var playing = new Playing(f) { NamedBefore = Ended };
        var launcher = Launcher(Config(), headless: playing);

        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Ended, Headless = true, Permissions = LaunchProtocol.AllowAll }, "phone");

        Assert.Equal((LaunchOutcome.Started, Ended), (result.Outcome, result.Session));
        Assert.Empty(playing.Seen);
        Assert.Empty(starter.Specs);
    }

    // #8257 review: a retry of a resume whose adoption is still suspended, refused or ended by the keeper path, keeps that adoption's own launch
    // record (its roles) for recovery to bind or give up, rather than overwriting or deleting it.
    [Theory]
    [InlineData("refused")]
    [InlineData("keeper-ended")]
    [InlineData("lost to recovery")]
    public async Task A_retry_of_a_suspended_adoption_keeps_its_launch_record(string how)
    {
        const string Ended = "0d1e2f3a-4b5c-4d6e-8f7a-8b9c0d1e2f3a";
        Resumable(Ended, app, "suspended headless");
        var key = Guid.NewGuid();
        var path = Path.Combine(f.Root, "profile", "launch-provenance.json");
        new LaunchProvenance(path, _ => { }).Preparing(key, "", null, displayRole: "reviewer", headless: true, resumes: Ended);
        // Lost to recovery: recovery claimed the row first and its keeper is loading, so the row is no longer suspended but still owned.
        var playing = how == "refused" ? new Playing(f) { Answer = LaunchOutcome.Refused, AdoptingIt = true }
            : how == "keeper-ended" ? new Playing(f) { Answer = LaunchOutcome.Unconfirmed, KeeperEnds = true, AdoptingIt = true }
            : new Playing(f) { Answer = LaunchOutcome.Refused, OwnedIt = true };
        var launcher = Launcher(Config(), headless: playing);

        var result = await launcher.LaunchAsync(new LaunchRequest { Request = key.ToString("D"), Agent = "copilot", Resume = Ended, Headless = true, Permissions = LaunchProtocol.AllowAll }, "phone");

        Assert.NotEqual(LaunchOutcome.Started, result.Outcome);
        var reread = new LaunchProvenance(path, _ => { });
        Assert.True(reread.Unfinished(key));
        reread.Bound(key, Ended, new SessionProcess(7101, DateTimeOffset.UtcNow));
        Assert.Equal("reviewer", reread.DisplayRoleKept(Ended));
    }

    sealed class Suspending(HeadlessSuspended suspended) : IHeadlessLauncher
    {
        public bool Composed => true;
        public readonly List<string> Resumed = [];
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> GivenUp = new();
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("no launch here");
        public IReadOnlyList<HeadlessSuspended> Suspended() => [suspended, .. Also];
        public HeadlessSuspended[] Also = [];
        // Runs inside the nonce update, before its holder read (a console taking the session during the store wait).
        public Action? DuringUpdate;
        public Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct)
        {
            DuringUpdate?.Invoke();
            if (start.Holder?.Invoke() is { } held) { return Task.FromResult<string?>(held); }
            if (LostClaim) { Lost++; return Task.FromResult<string?>("another attempt is resuming that session"); }
            Resumed.Add(session);
            return Task.FromResult<string?>(null);
        }
        public void GiveUpResume(Guid key, string session, string reason) => GivenUp.Enqueue(reason);
        public bool Adopting(Guid key) => key == suspended.Key && GivenUp.IsEmpty && Resumed.Count == 0 && !LostClaim;
        // Another attempt (a person's replay) claimed the row first and its keeper is loading: this resume is refused, nothing given up.
        public bool LostClaim;
        public volatile int Lost;
        public bool ResumeOwned(Guid key) => key == suspended.Key && GivenUp.IsEmpty;
    }

    // The record is dropped just after its resume is given up; wait for it rather than racing the drop.
    static async Task<bool> Dropped(string path, Guid key)
    {
        for (var i = 0; i < 200 && new LaunchProvenance(path, _ => { }).Unfinished(key); i++) { await Task.Delay(25); }
        return new LaunchProvenance(path, _ => { }).Unfinished(key);
    }

    // #8257 review: an unfinished adoption's policy is read again inside the nonce update with its holders: an agent excluded from the session
    // (or the headless switch turned off) while its resume waited gives it up, and the unbound record with it.
    [Theory]
    [InlineData("session excluded during the update")]
    [InlineData("headless switch off")]
    [InlineData("workspace unapproved during the account check")]
    [InlineData("agent-ha-bridge started during the update")]
    [InlineData("agent launch turned off during the update")]
    public async Task An_unfinished_adoption_is_held_to_the_launch_switches_and_session_exclusions(string how)
    {
        const string Suspended = "8b9c0d1e-2f3a-4b4c-8d5e-6f7a8b9c0d1e";
        Resumable(Suspended, app, "suspended headless");
        var key = Guid.NewGuid();
        var path = Path.Combine(f.Root, "profile", "launch-provenance.json");
        new LaunchProvenance(path, _ => { }).Preparing(key, "", "fleet", headless: true, resumes: Suspended, agentOrigin: true);
        var suspending = new Suspending(new HeadlessSuspended(key, Suspended, app, null, true, 0));
        var excluded = false;
        var agentLaunch = true;
        suspending.DuringUpdate = () =>
        {
            excluded = how.StartsWith("session");
            agentLaunch = !how.StartsWith("agent launch");
            if (how.StartsWith("agent-ha-bridge")) { probe.Reason = "agent-ha-bridge is running for this user"; }
        };
        var unapproved = false;
        var workspaces = Config().Workspaces;
        var launcher = Launcher(Config(), headless: suspending, headlessOn: () => !how.StartsWith("headless"), agentExcludedSession: s => excluded && s == Suspended,
            account: new AccountWhile(() => unapproved = how.StartsWith("workspace")), currentWorkspaces: () => unapproved ? [] : workspaces,
            agentLaunchCheck: () => agentLaunch);

        try
        {
            launcher.ResumeSuspended(CancellationToken.None);
            for (var i = 0; i < 200 && suspending.GivenUp.IsEmpty && suspending.Resumed.Count == 0; i++) { await Task.Delay(25); }
        }
        finally { probe.Reason = null; }

        Assert.Empty(suspending.Resumed);
        Assert.Equal(how.StartsWith("session") ? "scope" : how.StartsWith("workspace") ? "workspace" : how.StartsWith("agent-ha-bridge") ? "agent-ha-bridge"
            : how.StartsWith("agent launch") ? LaunchService.KillSwitchCode : "headless-unavailable", Assert.Single(suspending.GivenUp));
        Assert.False(await Dropped(path, key));
    }

    // #8257 review (HwXlj): an unfinished adoption whose policy read throws stops only its own resume; the pass goes on to the next row.
    [Fact]
    public async Task An_unfinished_adoption_whose_policy_read_throws_does_not_stop_the_next_rows_resume()
    {
        const string Throwing = "2f3a4b5c-6d7e-4f8a-9b0c-1d2e3f4a5b6c";
        const string Bound = "3a4b5c6d-7e8f-4a9b-8c0d-2e3f4a5b6c7d";
        Resumable(Throwing, app, "suspended headless");
        Resumable(Bound, app, "suspended headless");
        var key = Guid.NewGuid();
        new LaunchProvenance(Path.Combine(f.Root, "profile", "launch-provenance.json"), _ => { })
            .Preparing(key, "", "fleet", headless: true, resumes: Throwing, agentOrigin: true);
        var suspending = new Suspending(new HeadlessSuspended(key, Throwing, app, null, true, 0))
        { Also = [new HeadlessSuspended(Guid.NewGuid(), Bound, app, null, true, 0)] };
        var launcher = Launcher(Config(), headless: suspending,
            agentExcludedSession: s => s == Throwing ? throw new IOException("exclusions unreadable") : false);

        launcher.ResumeSuspended(CancellationToken.None);
        for (var i = 0; i < 200 && suspending.Resumed.Count == 0; i++) { await Task.Delay(25); }

        Assert.Equal(Bound, Assert.Single(suspending.Resumed));
        Assert.Empty(suspending.GivenUp);
    }

    // #8257 review: an update's bound keeper is not a new launch: it resumes while agent-ha-bridge runs or agent launch is off.
    [Fact]
    public async Task A_bound_keeper_resumes_after_an_update_while_agent_ha_bridge_runs_and_agent_launch_is_off()
    {
        const string Suspended = "0d1e2f3a-4b5c-4d6e-8f7a-8b9c0d1e2f3a";
        Resumable(Suspended, app, "suspended headless");
        var suspending = new Suspending(new HeadlessSuspended(Guid.NewGuid(), Suspended, app, null, true, 0));
        var launcher = Launcher(Config(), headless: suspending, agentLaunchCheck: () => false);
        probe.Reason = "agent-ha-bridge is running for this user";
        try
        {
            launcher.ResumeSuspended(CancellationToken.None);
            for (var i = 0; i < 200 && suspending.GivenUp.IsEmpty && suspending.Resumed.Count == 0; i++) { await Task.Delay(25); }
        }
        finally { probe.Reason = null; }

        Assert.Equal(Suspended, Assert.Single(suspending.Resumed));
        Assert.Empty(suspending.GivenUp);
    }

    // #8257 review: startup recovery that loses the row's claim to a person's replay (its keeper now loading the session) leaves the winner's
    // launch record for it to bind, rather than dropping it: only a row that recorded a terminal failure drops its record.
    [Fact]
    public async Task Recovery_that_loses_the_claim_to_a_loading_replay_keeps_its_launch_record()
    {
        const string Suspended = "1e2f3a4b-5c6d-4e7f-8a9b-0c1d2e3f4a5b";
        Resumable(Suspended, app, "suspended headless");
        var key = Guid.NewGuid();
        var path = Path.Combine(f.Root, "profile", "launch-provenance.json");
        new LaunchProvenance(path, _ => { }).Preparing(key, "", null, displayRole: "reviewer", headless: true, resumes: Suspended);
        var suspending = new Suspending(new HeadlessSuspended(key, Suspended, app, null, true, 0)) { LostClaim = true };
        var launcher = Launcher(Config(), headless: suspending);

        launcher.ResumeSuspended(CancellationToken.None);
        for (var i = 0; i < 200 && suspending.Lost == 0; i++) { await Task.Delay(25); }
        for (var i = 0; i < 40 && new LaunchProvenance(path, _ => { }).Unfinished(key); i++) { await Task.Delay(25); }

        Assert.Equal(1, suspending.Lost);
        Assert.Empty(suspending.GivenUp);
        var reread = new LaunchProvenance(path, _ => { });
        Assert.True(reread.Unfinished(key));
        reread.Bound(key, Suspended, new SessionProcess(7101, DateTimeOffset.UtcNow));
        Assert.Equal("reviewer", reread.DisplayRoleKept(Suspended));
    }

    // #8257 review: an unfinished adoption whose resume is given up after the startup check (another process took the session) leaves no
    // unbound record behind; its row is no longer suspended, so nothing would bind it.
    [Fact]
    public async Task An_unfinished_adoption_given_up_inside_its_resume_drops_its_record()
    {
        const string Suspended = "9c0d1e2f-3a4b-4c5d-8e6f-7a8b9c0d1e2f";
        Resumable(Suspended, app, "suspended headless");
        var key = Guid.NewGuid();
        var path = Path.Combine(f.Root, "profile", "launch-provenance.json");
        new LaunchProvenance(path, _ => { }).Preparing(key, "", null, headless: true, resumes: Suspended);
        var suspending = new Suspending(new HeadlessSuspended(key, Suspended, app, null, true, 0));
        suspending.DuringUpdate = () => Live(Suspended, 7400);
        var launcher = Launcher(Config(), headless: suspending);

        launcher.ResumeSuspended(CancellationToken.None);
        for (var i = 0; i < 200 && suspending.GivenUp.IsEmpty && suspending.Resumed.Count == 0; i++) { await Task.Delay(25); }

        Assert.StartsWith("another process may hold that session (", Assert.Single(suspending.GivenUp));
        Assert.False(await Dropped(path, key));
    }

    // #8257 review: the holder check is passed into the nonce update: a console that takes the session after the startup check, during the
    // store wait, gives the resume up rather than loading it beside that console.
    [Fact]
    public async Task A_suspended_resume_reads_its_sessions_holders_inside_the_nonce_update()
    {
        const string Suspended = "6f7a8b9c-0d1e-4f2a-8b3c-4d5e6f7a8b9c";
        Resumable(Suspended, app, "suspended headless");
        var suspending = new Suspending(new HeadlessSuspended(Guid.NewGuid(), Suspended, app, null, true, 0));
        suspending.DuringUpdate = () => Live(Suspended, 7400);
        var launcher = Launcher(Config(), headless: suspending);

        launcher.ResumeSuspended(CancellationToken.None);
        for (var i = 0; i < 200 && suspending.GivenUp.IsEmpty && suspending.Resumed.Count == 0; i++) { await Task.Delay(25); }

        Assert.Empty(suspending.Resumed);
        Assert.StartsWith("another process may hold that session (", Assert.Single(suspending.GivenUp));
    }

    // #8257 review: an adoption a crash left unfinished (its launch record still unbound) is checked against its saved folder again: one
    // whose workspace was unapproved while the host was down is given up, and its record with it, never started in that folder.
    [Fact]
    public async Task An_unfinished_adoption_whose_workspace_was_unapproved_while_the_host_was_down_is_given_up()
    {
        const string Suspended = "7a8b9c0d-1e2f-4a3b-8c4d-5e6f7a8b9c0d";
        Resumable(Suspended, app, "suspended headless");
        var key = Guid.NewGuid();
        var path = Path.Combine(f.Root, "profile", "launch-provenance.json");
        new LaunchProvenance(path, _ => { }).Preparing(key, "", null, headless: true, resumes: Suspended);
        var suspending = new Suspending(new HeadlessSuspended(key, Suspended, app, null, true, 0));
        var launcher = Launcher(Config(), headless: suspending, currentWorkspaces: () => []);

        launcher.ResumeSuspended(CancellationToken.None);
        for (var i = 0; i < 200 && suspending.GivenUp.IsEmpty && suspending.Resumed.Count == 0; i++) { await Task.Delay(25); }

        Assert.Empty(suspending.Resumed);
        Assert.Equal("workspace", Assert.Single(suspending.GivenUp));
        Assert.False(await Dropped(path, key));
    }

    // #8257 review: at host start an adoption whose keeper never registered keeps its launch record (ResumeSuspended resumes and binds it),
    // rather than losing the roles it was prepared with.
    [Fact]
    public void At_host_start_an_unfinished_adoption_keeps_its_launch_record()
    {
        var key = Guid.NewGuid();
        var path = Path.Combine(f.Root, "profile", "launch-provenance.json");
        new LaunchProvenance(path, _ => { }).Preparing(key, "", "fleet", headless: true, resumes: Session);
        var launcher = Launcher(Config(), headless: new Suspending(new HeadlessSuspended(key, Session, app, null, true, 1)));

        launcher.RecoverHeadless();

        Assert.True(new LaunchProvenance(path, _ => { }).Unfinished(key));
        Assert.DoesNotContain(logged, l => l.Contains("named no session"));
    }

    // P1 (#8257): a session an app update suspended that is resumed at a console while its resume's account check is awaited is given up,
    // not loaded by a keeper beside that console.
    [Fact]
    public async Task A_suspended_resume_reads_its_sessions_holders_again_after_the_account_check()
    {
        const string Suspended = "4d5e6f7a-8b9c-4d0e-8f1a-2b3c4d5e6f7a";
        Resumable(Suspended, app, "suspended headless");
        var suspending = new Suspending(new HeadlessSuspended(Guid.NewGuid(), Suspended, app, null, true, 0));
        var launcher = Launcher(Config(), headless: suspending, account: new AccountWhile(() => Live(Suspended, 7400)));

        launcher.ResumeSuspended(CancellationToken.None);
        for (var i = 0; i < 200 && suspending.GivenUp.IsEmpty && suspending.Resumed.Count == 0; i++) { await Task.Delay(25); }

        Assert.Empty(suspending.Resumed);
        Assert.StartsWith("another process may hold that session (", Assert.Single(suspending.GivenUp));
    }

    // #8257 review: a suspended resume whose session's holders cannot be read (here a console resuming a session it does not name) is
    // neither given up nor resumed; it stays suspended, and the next host start resumes it once they read clear.
    [Fact]
    public async Task A_suspended_resume_whose_holders_cannot_be_read_waits_and_is_resumed_once_they_read_clear()
    {
        const string Suspended = "5e6f7a8b-9c0d-4e1f-8a2b-3c4d5e6f7a8b";
        Resumable(Suspended, app, "suspended headless");
        f.Processes.Run(AgentKind.Copilot, 7500, "copilot --continue", DateTimeOffset.UtcNow.AddSeconds(-5));
        await source.RefreshAsync();
        var suspending = new Suspending(new HeadlessSuspended(Guid.NewGuid(), Suspended, app, null, true, 0));
        var launcher = Launcher(Config(), headless: suspending);
        var retry = LaunchService.UnsureRetry;
        LaunchService.UnsureRetry = TimeSpan.FromMilliseconds(50);
        try
        {
            launcher.ResumeSuspended(CancellationToken.None);
            await Task.Delay(500);
            Assert.Empty(suspending.Resumed);
            Assert.Empty(suspending.GivenUp);

            // The next host start, the console gone: resumed.
            f.Processes.Exit(AgentKind.Copilot, 7500);
            await source.RefreshAsync();
            launcher.ResumeSuspended(CancellationToken.None);
            for (var i = 0; i < 200 && suspending.GivenUp.IsEmpty && suspending.Resumed.Count == 0; i++) { await Task.Delay(25); }
            Assert.Equal(Suspended, Assert.Single(suspending.Resumed));
            Assert.Empty(suspending.GivenUp);
        }
        finally { LaunchService.UnsureRetry = retry; }
    }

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

    // Convert to headless: a typed session is resumed by a keeper in its own folder, with its model, effort, context, Allow all only as asked, at the depth
    // it keeps (unknown, so 1). Nothing reaches its console unless headless and launching are on, the account passes and no mail waits for it; the exit adopts it; a console that stays is not resumed.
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
        Fixture.Append(events, Copilot.Event("session.start", new { sessionId = Typed, selectedModel = "gpt-6.1-sol" }, 0),
            Copilot.Event("session.model_change", new { reasoningEffort = "xhigh", contextTier = "long_context" }, 1));
        f.Processes.Run(AgentKind.Copilot, 7200, "copilot", started);
        await source.RefreshAsync();
        Assert.Equal((app, "xhigh", "long_context"), (source.Get(Typed)?.Cwd, source.Get(Typed)?.Effort, source.Get(Typed)?.Context));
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
        if (converting.Adopted is [var adopted]) { Assert.Equal(new HeadlessSuspended(exits[0], Typed, app, "gpt-6.1-sol", true, 1, "xhigh", "long_context"), adopted); }
        var resumes = how is "resumed" or "resume-fails" ? 1 : 0;
        Assert.Equal(resumes, converting.Resumed.Count);
        if (converting.Resumed is [var (start, session)])
        {
            Assert.Equal((exits[0], Typed, app, "gpt-6.1-sol", true, 1, "xhigh", "long_context"),
                (start.Key, session, start.Directory, start.Model, start.AllowAll, start.Depth, start.Effort, start.Context));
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
        // The request's row is a suspended adoption (an earlier attempt's resume the keeper has not finished).
        public bool AdoptingIt;
        public bool Adopting(Guid key) => AdoptingIt;
        // The request's row is claimed by another attempt whose keeper is loading it (not suspended, not given up).
        public bool OwnedIt;
        public bool ResumeOwned(Guid key) => AdoptingIt || OwnedIt;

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

    // #9135: a session an app update's resume loads into a new keeper is a launch of this host again once that keeper's runtime
    // registers (SessionResumed, with the permissions it was launched with), so deliveries to it are not refused for want of a launch record.
    // A runtime the keeper does not run is never taken for it.
    sealed class Resuming(Fixture f, Guid key, bool allowAll, int pid = 7100, DateTimeOffset? at = null) : IHeadlessLauncher
    {
        public bool Composed => true;
        public bool OwnsIt = true;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("no launch here");
        public IReadOnlyList<HeadlessSuspended> Suspended() => [new(key, Session, @"C:\work", "gpt-6.1-sol", allowAll, 1)];
        public Task<string?> ResumeAsync(HeadlessStart start, string session, CancellationToken ct)
        {
            var started = at ?? DateTimeOffset.UtcNow;
            f.CopilotSession(Session, pid, lockWrite: DateTimeOffset.UtcNow.AddSeconds(1));
            f.Processes.Run(AgentKind.Copilot, pid, "copilot --acp", started);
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
        var resuming = new Resuming(f, Guid.NewGuid(), allowAll) { OwnsIt = owned };
        var launcher = Launcher(Config(), headless: resuming, follow: TimeSpan.FromMilliseconds(300));
        var resumed = new List<(string Session, LaunchedWith With)>();
        var started = 0;
        launcher.SessionResumed += (s, w) => { lock (resumed) { resumed.Add((s, w)); } };
        launcher.SessionStarted += (_, _) => Interlocked.Increment(ref started);

        launcher.ResumeSuspended(CancellationToken.None);

        var settled = owned ? "resumed session" : "was not seen registering";
        Assert.True(SpinWait.SpinUntil(() => logged.Any(l => l.Contains(settled) && (owned ? l.Contains("registered (pid 7100)") : true)), TimeSpan.FromSeconds(10)), string.Join(" | ", logged));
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
        var launcher = Launcher(Config(), headless: new Resuming(f, Guid.NewGuid(), allowAll, self.Id, live), follow: TimeSpan.FromMilliseconds(300));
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
