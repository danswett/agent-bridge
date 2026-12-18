using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
using Xunit;

// L3c-2 of headless launch: the host's headless path composed. A settled launch starts one keeper with the session's environment; only the
// keeper spawned for that request and nonce registers; its session, named over keeper.session and inbox-owned, is what the launch answers.
public sealed class HeadlessLauncherTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "headless-" + Guid.NewGuid().ToString("N"));
    readonly List<(HeadlessStart Start, IReadOnlyList<string> Arguments)> spawned = [];
    static readonly KeeperProcess Keeper = new(4242, DateTimeOffset.UtcNow.AddSeconds(-1));
    InboxStore? store;
    bool on = true;
    string? account = "acct";

    public void Dispose() { store?.Dispose(); if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    InboxStore? Store() => account is null ? null : store ??= InboxStore.Open(root, account, () => DateTimeOffset.UtcNow);

    HeadlessLauncher Open(TimeSpan? wait = null, Func<KeeperProcess, bool>? alive = null, Func<int, AgentBridge.Local.ProcessAncestry>? ancestry = null,
        Func<KeeperProcess>? starts = null, bool composed = true) => Watch(new(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
        (start, arguments) => { spawned.Add((start, arguments)); return starts?.Invoke() ?? Keeper; }, alive: alive, ancestry: ancestry)
    { CommitWait = wait ?? TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10) }, composed);

    static HeadlessStart Start(Guid key, Action<string>? committed = null, Action? ended = null) => new(new LaunchRequest { Request = key.ToString("D"), Agent = "copilot", Workspace = "App", Headless = true, Prompt = "hello" },
        key, "phone", @"C:\work", @"C:\fake\copilot.exe", "gpt-6.1-sol", true, new Dictionary<string, string?> { ["COPILOT_GITHUB_TOKEN"] = "pat", ["AGENT_BRIDGE_TOKEN"] = "agent-token" }) { Committed = committed, Ended = ended };

    readonly System.Collections.Concurrent.ConcurrentQueue<(Guid Request, string Prompt, string Peer)> held = new();
    readonly System.Collections.Concurrent.ConcurrentQueue<(Guid Request, string Session)> delivered = new();

    bool holds = true;

    // #7803: the launch went on to start a keeper and answer Started though its first prompt was held nowhere.
    [Fact]
    public async Task A_launch_whose_first_prompt_could_not_be_held_is_refused_before_a_keeper_is_started_and_can_be_asked_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var key = Guid.NewGuid();
        holds = false;

        var refused = await headless.LaunchAsync(Start(key), CancellationToken.None);

        Assert.Equal((LaunchOutcome.Refused, HeadlessLauncher.NotHeld), (refused.Outcome, refused.Reason));
        Assert.Empty(spawned);

        // The refusal leaves nothing behind: the same request starts normally once the prompt can be held.
        holds = true;
        var launching = headless.LaunchAsync(Start(key), CancellationToken.None);
        Assert.Single(spawned);
        Assert.False(launching.IsCompleted);
    }

    HeadlessLauncher Watch(HeadlessLauncher headless, bool bind = true)
    {
        if (!bind) { return headless; }
        headless.HoldFirstPrompt = (request, prompt, peer) => { held.Enqueue((request, prompt, peer)); return holds; };
        headless.DeliverFirstPrompt = (request, session, _) => { delivered.Enqueue((request, session)); return Task.CompletedTask; };
        return headless;
    }

    static string Value(IReadOnlyList<string> arguments, string flag) => arguments[arguments.ToList().IndexOf(flag) + 1];

    async Task<(Guid Key, Guid Nonce, Task<LaunchResult> Launching)> Begin(HeadlessLauncher headless)
    {
        var key = Guid.NewGuid();
        var launching = headless.LaunchAsync(Start(key), CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, nonce, Keeper));
        return (key, nonce, launching);
    }

    // X4 (K3c): a headless Codex launch. Its own switch, its own executable, and what the launch chose on the keeper's command line.
    bool codexOn = true;
    string? codexPath = @"C:\fake\codex.exe";
    HeadlessLauncher WithCodex() => Watch(new(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
        (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, codex: () => codexPath, codexEnabled: () => codexOn)
    { CommitWait = TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10) });
    static HeadlessStart CodexStart(Guid key, bool plan = false, bool allowAll = true, string? model = "gpt-6.1-sol") =>
        new(new LaunchRequest { Request = key.ToString("D"), Agent = "codex", Workspace = "App", Headless = true, Plan = plan ? true : null, Prompt = "hello" },
            key, "phone", @"C:\work", @"C:\fake\codex.exe", model, allowAll, new Dictionary<string, string?> { ["AGENT_BRIDGE_TOKEN"] = "agent-token" }) { Agent = "codex", Plan = plan };

    [Fact]
    public void A_Codex_launch_spawns_its_keeper_for_codex_with_plan_mode_only_when_asked_and_the_ack_names_the_codex()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = WithCodex();

        _ = headless.LaunchAsync(CodexStart(Guid.NewGuid(), plan: true), CancellationToken.None);
        _ = headless.LaunchAsync(CodexStart(Guid.NewGuid(), model: null), CancellationToken.None);
        _ = headless.LaunchAsync(Start(Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(3, spawned.Count);
        var planned = AgentBridge.Inbox.Keeper.KeeperArguments.Parse(spawned[0].Arguments);
        Assert.Equal((AgentBridge.Inbox.Keeper.KeeperArguments.Codex, true, "allowAll", "gpt-6.1-sol", @"C:\work"), (planned.Agent, planned.Plan, planned.Permissions, planned.Model, planned.WorkingDirectory));
        var plain = AgentBridge.Inbox.Keeper.KeeperArguments.Parse(spawned[1].Arguments);
        Assert.Equal((AgentBridge.Inbox.Keeper.KeeperArguments.Codex, false, (string?)null), (plain.Agent, plain.Plan, plain.Model));
        // A Copilot launch beside them is spawned exactly as it always was: no agent, no mode on its command line.
        Assert.DoesNotContain(spawned[2].Arguments, a => a is "--agent" or "--mode");
        Assert.Equal(new KeeperHostDetails("acct", root, @"C:\fake\copilot.exe", @"C:\fake\codex.exe"), headless.Details());
        // With the person's switch off, Codex is installed all the same and a keeper is told nothing of it (review of #8072).
        codexOn = false;
        Assert.Equal(new KeeperHostDetails("acct", root, @"C:\fake\copilot.exe"), headless.Details());
    }

    public static TheoryData<string, string> CodexNotStarted => new()
    {
        { "off", HeadlessLauncher.CodexOff },
        { "missing", HeadlessLauncher.CodexMissing },
        { "relative", HeadlessLauncher.CodexMissing },
        { "cmd", HeadlessLauncher.CodexShim },
        { "bat", HeadlessLauncher.CodexShim },
        { "ask", HeadlessLauncher.CodexNeedsAllowAll },
    };

    [Theory, MemberData(nameof(CodexNotStarted))]
    public async Task A_Codex_launch_this_host_cannot_serve_is_refused_by_name_with_nothing_held_or_started(string how, string why)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        (codexOn, codexPath) = (how != "off", how switch { "missing" => null, "relative" => "codex.exe", "cmd" => @"C:\Users\x\AppData\Roaming\npm\codex.cmd", "bat" => @"C:\tools\CODEX.BAT", _ => @"C:\fake\codex.exe" });
        var headless = WithCodex();

        var result = await headless.LaunchAsync(CodexStart(Guid.NewGuid(), allowAll: how != "ask"), CancellationToken.None);

        Assert.Equal((LaunchOutcome.Refused, why), (result.Outcome, result.Reason));
        Assert.Empty(spawned);
        Assert.Empty(held);
        // A codex a keeper cannot run is never named to one.
        if (how is "missing" or "relative" or "cmd" or "bat") { Assert.Null(headless.Details()!.Codex); }
    }

    [Fact]
    public async Task Each_agents_switch_is_its_own()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // Copilot's off, Codex's on: a Codex launch is still served, a Copilot one refused by Copilot's own words.
        on = false;
        var headless = WithCodex();
        Assert.Equal((LaunchOutcome.Refused, HeadlessLauncher.Off), (await headless.LaunchAsync(Start(Guid.NewGuid()), CancellationToken.None)) is var c ? (c.Outcome, c.Reason) : default);
        _ = headless.LaunchAsync(CodexStart(Guid.NewGuid()), CancellationToken.None);
        Assert.Single(spawned);
        // And a launcher composed without Codex at all (as every host was) refuses one as off.
        var none = Open();
        Assert.Equal(HeadlessLauncher.CodexOff, (await none.LaunchAsync(CodexStart(Guid.NewGuid()), CancellationToken.None)).Reason);
        Assert.Null(none.Details()?.Codex);
    }

    // Reviews of #8072 and #8078: Details asked for a Copilot CLI whatever the keeper ran, so a host with Codex and no Copilot
    // refused its own Codex keeper `unavailable`. Only the registering keeper's own runtime is required.
    [Fact]
    public void A_host_with_Codex_and_no_Copilot_serves_its_own_Codex_keeper_and_still_refuses_a_Copilot_keeper()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Watch(new(() => on, Store, () => account, root, () => null,
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, codex: () => codexPath, codexEnabled: () => codexOn)
        { CommitWait = TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10) });
        var (codex, copilot) = (Guid.NewGuid(), Guid.NewGuid());
        _ = headless.LaunchAsync(CodexStart(codex), CancellationToken.None);
        _ = headless.LaunchAsync(Start(copilot), CancellationToken.None);
        Assert.Equal(2, spawned.Count);

        Assert.Equal(new KeeperHostDetails("acct", root, null, @"C:\fake\codex.exe"), headless.Details(codex));
        // A Copilot keeper, and a request this host never spawned as Codex, need the CLI exactly as they always did.
        Assert.Null(headless.Details(copilot));
        Assert.Null(headless.Details(Guid.NewGuid()));
        Assert.Null(headless.Details());
        // A Codex this host cannot run, or the person's switch turned off since: nothing is named, so there is nothing to tell.
        codexPath = @"C:\fake\codex.cmd";
        Assert.Null(headless.Details(codex));
        (codexPath, codexOn) = (@"C:\fake\codex.exe", false);
        Assert.Null(headless.Details(codex));
    }

    // The kept spawn record names no agent and a keeper cannot resume a Codex thread yet: a Codex spawn is not kept, so it is
    // never resumed as Copilot after an app update.
    [Fact]
    public void A_Codex_spawn_is_not_kept_for_a_resume_and_a_Copilot_spawn_still_is()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = WithCodex();
        var (codex, copilot) = (Guid.NewGuid(), Guid.NewGuid());

        _ = headless.LaunchAsync(CodexStart(codex), CancellationToken.None);
        _ = headless.LaunchAsync(Start(copilot), CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(root, "launches", codex.ToString("N") + ".json")));
        Assert.True(File.Exists(Path.Combine(root, "launches", copilot.ToString("N") + ".json")));
    }

    // #7634: the headless-by-default probe never throws; a store that cannot be opened is a reason, so the launch goes typed.
    [Fact]
    public void Admits_turns_a_store_that_cannot_be_opened_into_a_reason()
    {
        if (!OperatingSystem.IsWindows()) { return; } // the inbox store requires DPAPI
        Assert.NotNull(Store());
        var headless = Watch(new HeadlessLauncher(() => true, () => throw new StoreBackpressureException("db"), () => "acct", root,
            () => @"C:\fake\copilot.exe", (_, _) => Keeper));
        Assert.Equal("the headless launch store could not be read (StoreBackpressureException)", headless.Admits());
        Assert.Null(Open().Admits());
    }

    // #7634: launch.options asks Admits, so it never creates the store; a store only a launch made is read for its room.
    [Fact]
    public void Admits_never_creates_the_store()
    {
        if (!OperatingSystem.IsWindows()) { return; } // the inbox store requires DPAPI
        var headless = Open();
        Assert.Null(headless.Admits());
        Assert.False(File.Exists(InboxStore.FileOf(root, "acct")));
        Assert.Null(store);
        Assert.NotNull(Store());
        Assert.Null(headless.Admits());
    }

    [Fact]
    public async Task A_launch_starts_one_keeper_and_answers_started_with_the_session_its_keeper_named()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Watch(Open());

        var key = Guid.NewGuid();
        var launching = headless.LaunchAsync(Start(key), CancellationToken.None);
        var (start, arguments) = Assert.Single(spawned);
        Assert.Equal(("pat", key.ToString("D"), @"C:\work", "allowAll", "gpt-6.1-sol"),
            (start.Environment["COPILOT_GITHUB_TOKEN"], Value(arguments, "--request"), Value(arguments, "--cwd"), Value(arguments, "--permissions"), Value(arguments, "--model")));
        // Secrets go to the keeper by its environment only, never its command line (Eng's H2 ruling (5)).
        Assert.DoesNotContain(arguments, a => a.Contains("pat") || a.Contains("agent-token"));
        var nonce = Guid.Parse(Value(arguments, "--nonce"));

        // Only the process spawned for this request and nonce registers; then it is told the account, the store and the CLI.
        Assert.Equal(KeeperRegistration.NotSpawned, await headless.Registration()!.RegisterAsync(key, nonce, Keeper with { Pid = 4243 }));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, nonce, Keeper));
        Assert.Equal(new KeeperHostDetails("acct", root, @"C:\fake\copilot.exe"), headless.Details());
        Assert.False(launching.IsCompleted);

        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        var result = await launching;
        Assert.Equal((LaunchOutcome.Started, session), (result.Outcome, result.Session));
        Assert.Equal((key, "hello", "phone"), Assert.Single(held));
        Assert.True(SpinWait.SpinUntil(() => delivered.Count == 1, TimeSpan.FromSeconds(5)));
        Assert.Equal((key, session), Assert.Single(delivered));
        Assert.Equal(key, Store()!.LaunchOf(session));
        Assert.Equal(InputOwner.Inbox, Store()!.OwnerOf(session));
    }

    // A keeper slower than the launch's wait still hands its first prompt over once it names its session.
    [Fact]
    public async Task A_keeper_that_names_its_session_after_the_wait_still_hands_over_the_first_prompt()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Watch(Open(TimeSpan.FromMilliseconds(50)));
        var (key, _, launching) = await Begin(headless);
        Assert.Equal(LaunchOutcome.Unconfirmed, (await launching).Outcome);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        // Every ack delivers, keyed by the launch request: the inbox side makes a repeat the same operation.
        headless.Committed(key, session);
        headless.Committed(key, session);
        Assert.True(SpinWait.SpinUntil(() => delivered.Count == 2, TimeSpan.FromSeconds(5)));
        Assert.All(delivered, d => Assert.Equal((key, session), d));
    }

    // A keeper of this attempt that names its session before the launch reads its row still hands its first prompt over.
    [Fact]
    public async Task A_keeper_naming_its_session_early_still_hands_over_the_first_prompt()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Watch(Open());
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Equal(session, (await launching).Session);
        Assert.True(SpinWait.SpinUntil(() => delivered.Count == 1, TimeSpan.FromSeconds(5)));
    }

    // A committed launch's replay after a restart answers its session and starts nothing, even unbound: it needs no first prompt.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_replayed_committed_launch_answers_its_session_and_starts_no_keeper(bool composed)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var first = Open();
        var (key, _, launching) = await Begin(first);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(first.Launch()!.CommitSession(key, Keeper.Identity, session));
        first.Committed(key, session);
        Assert.Equal(session, (await launching).Session);

        held.Clear();
        var again = Open(composed: composed);
        Assert.Equal(session, again.Named(key));
        Assert.Null(again.Named(Guid.NewGuid()));
        var replay = await again.LaunchAsync(Start(key), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Started, session), (replay.Outcome, replay.Session));
        Assert.Single(spawned);
        Assert.Empty(held);
    }

    // The launch is told its session once, on the keeper's first ack, a late one too (LaunchService then follows its registration).
    [Fact]
    public async Task The_launch_is_told_its_session_once_even_when_the_keeper_names_it_after_the_wait()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var told = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var headless = Open(TimeSpan.FromMilliseconds(50), alive: _ => true);
        var key = Guid.NewGuid();
        var launching = headless.LaunchAsync(Start(key, told.Enqueue), CancellationToken.None);
        Assert.Null(await headless.Registration()!.RegisterAsync(key, Guid.Parse(Value(spawned[^1].Arguments, "--nonce")), Keeper));
        Assert.Equal(LaunchOutcome.Unconfirmed, (await launching).Outcome);

        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        headless.Committed(key, session);
        Assert.Equal([session], told);
    }

    // A keeper gone without naming a session (past the wait): the launch is told it ended, once, and a later ack tells it nothing.
    [Fact]
    public async Task A_keeper_gone_without_naming_a_session_ends_its_launch_once()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var running = true;
        var ended = 0;
        var told = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var headless = Open(TimeSpan.FromMilliseconds(50), alive: k => k == Keeper && Volatile.Read(ref running));
        var key = Guid.NewGuid();
        var launching = headless.LaunchAsync(Start(key, told.Enqueue, () => Interlocked.Increment(ref ended)), CancellationToken.None);
        Assert.Equal(LaunchOutcome.Unconfirmed, (await launching).Outcome);
        await Task.Delay(50);
        Assert.Equal(0, Volatile.Read(ref ended));

        Volatile.Write(ref running, false);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref ended) == 1, TimeSpan.FromSeconds(5)));
        headless.Committed(key, Guid.NewGuid().ToString("D"));
        Assert.Empty(told);
        Assert.Equal(1, Volatile.Read(ref ended));
    }

    // F25 #7807: a keeper that dies before naming a session fails its launch now, told once, rather than waiting out CommitWait as unconfirmed.
    [Fact]
    public async Task A_keeper_that_dies_within_the_wait_fails_the_launch_at_once()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var running = true;
        var ended = 0;
        var headless = Open(TimeSpan.FromMinutes(5), alive: _ => Volatile.Read(ref running));
        var launching = headless.LaunchAsync(Start(Guid.NewGuid(), ended: () => Interlocked.Increment(ref ended)), CancellationToken.None);
        await Task.Delay(50);
        Assert.False(launching.IsCompleted);

        Volatile.Write(ref running, false);
        var result = await launching.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((LaunchOutcome.Failed, HeadlessLauncher.KeeperEnded), (result.Outcome, result.Reason));
        Assert.Equal(1, Volatile.Read(ref ended));
    }

    // F25 #7807: a keeper still unnamed past KeeperGiveUp (a hung ACP negotiation) is ended, by its own identity, and its launch given up once.
    [Fact]
    public async Task A_keeper_unnamed_past_the_give_up_is_ended_and_its_launch_given_up()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var running = true;
        var ended = 0;
        var terminated = new System.Collections.Concurrent.ConcurrentQueue<KeeperProcess>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, alive: _ => Volatile.Read(ref running),
            terminate: k => { terminated.Enqueue(k); Volatile.Write(ref running, false); return true; })
        { CommitWait = TimeSpan.FromMilliseconds(50), KeeperCheck = TimeSpan.FromMilliseconds(10), KeeperGiveUp = TimeSpan.FromMilliseconds(200) });
        var launching = headless.LaunchAsync(Start(Guid.NewGuid(), ended: () => Interlocked.Increment(ref ended)), CancellationToken.None);
        Assert.Equal(LaunchOutcome.Unconfirmed, (await launching).Outcome);
        Assert.Empty(terminated);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref ended) == 1, TimeSpan.FromSeconds(10)));
        Assert.Equal(Keeper, Assert.Single(terminated));
    }

    // F25 follow-up: the commit and the give-up take one claim. A session committed at the deadline, before Committed has run, keeps its keeper.
    [Fact]
    public async Task A_session_committed_at_the_give_up_deadline_keeps_its_keeper()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var ended = 0;
        var terminated = new System.Collections.Concurrent.ConcurrentQueue<KeeperProcess>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, alive: _ => true, terminate: k => { terminated.Enqueue(k); return true; })
        { CommitWait = TimeSpan.FromMilliseconds(50), KeeperCheck = TimeSpan.FromMilliseconds(10), KeeperGiveUp = TimeSpan.FromMilliseconds(200) });
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await headless.LaunchAsync(Start(key, ended: () => Interlocked.Increment(ref ended)), CancellationToken.None)).Outcome);

        Assert.Null(headless.CommitClaimed(key, () => null));
        await Task.Delay(500);
        Assert.Empty(terminated);
        Assert.Equal(0, Volatile.Read(ref ended));
        headless.Committed(key, "s1");
    }

    // Once the launch is given up, its keeper's late keeper.session is refused given-up and never committed.
    [Fact]
    public async Task A_launch_given_up_refuses_its_keepers_late_session()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var running = true;
        var ended = 0;
        var key = Guid.NewGuid();
        var committed = false;
        string? late = "unset";
        HeadlessLauncher headless = null!;
        headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, alive: _ => Volatile.Read(ref running),
            terminate: _ => { late = headless.CommitClaimed(key, () => { committed = true; return null; }); Volatile.Write(ref running, false); return true; })
        { CommitWait = TimeSpan.FromMilliseconds(50), KeeperCheck = TimeSpan.FromMilliseconds(10), KeeperGiveUp = TimeSpan.FromMilliseconds(100) });
        Assert.Equal(LaunchOutcome.Unconfirmed, (await headless.LaunchAsync(Start(key, ended: () => Interlocked.Increment(ref ended)), CancellationToken.None)).Outcome);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref ended) == 1, TimeSpan.FromSeconds(10)));
        Assert.Equal(HeadlessLauncher.GivenUp, late);
        Assert.False(committed);
        Assert.Equal(HeadlessLauncher.GivenUp, headless.CommitClaimed(key, () => null));
    }

    // A resume still not loaded past ResumeWait ends its keeper, so a late load never names the session it gave up.
    [Fact]
    public async Task A_resume_not_loaded_in_time_ends_its_keeper()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        var terminated = new System.Collections.Concurrent.ConcurrentQueue<KeeperProcess>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, alive: _ => true, terminate: k => { terminated.Enqueue(k); return true; })
        { KeeperCheck = TimeSpan.FromMilliseconds(10), ResumeWait = TimeSpan.FromMilliseconds(100) });

        var why = await headless.ResumeAsync(Start(key), session, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("it was not loaded within", why, StringComparison.Ordinal);
        Assert.Equal(Keeper, Assert.Single(terminated));
        Assert.True(Store()!.Launch(key)!.ResumeFailed);
    }

    // The session's registered process is this launch's only when it runs under the keeper started for it (pid and start), read from the
    // process tree now; after a host restart, under the keeper its launch row holds. Another tree, a reused pid or an unread tree is no.
    [Fact]
    public async Task Only_a_process_under_the_launchs_keeper_is_its_session()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var copilot = new SessionProcess(5001, DateTimeOffset.UtcNow);
        AgentBridge.Local.PeerProcess P(int id, DateTimeOffset? at) => new(id, at, null);
        var trees = new Dictionary<int, AgentBridge.Local.ProcessAncestry>();
        HeadlessLauncher Over(AgentBridge.Local.ProcessAncestry tree) { trees[5001] = tree; return Open(ancestry: id => trees.GetValueOrDefault(id, AgentBridge.Local.ProcessAncestry.Unknown)); }

        var headless = Over(new([P(5001, copilot.StartedAt), P(5000, null), P(Keeper.Pid, Keeper.StartedAt)], true));
        var (key, _, _) = await Begin(headless);
        Assert.True(headless.Owns(key, copilot));
        Assert.False(headless.Owns(Guid.NewGuid(), copilot));
        Assert.False(headless.Owns(key, copilot with { StartedAt = copilot.StartedAt!.Value.AddSeconds(5) }));

        trees[5001] = new([P(5001, copilot.StartedAt), P(Keeper.Pid, Keeper.StartedAt.AddMinutes(-3))], true);
        Assert.False(headless.Owns(key, copilot));
        trees[5001] = AgentBridge.Local.ProcessAncestry.Unknown;
        Assert.False(headless.Owns(key, copilot));

        // A restarted host knows the keeper from the launch row it registered.
        trees[5001] = new([P(5001, copilot.StartedAt), P(Keeper.Pid, Keeper.StartedAt)], true);
        var restarted = Open(ancestry: id => trees.GetValueOrDefault(id, AgentBridge.Local.ProcessAncestry.Unknown));
        Assert.True(restarted.Owns(key, copilot));
    }

    // A keeper that cannot be started fails the launch at once and tells it, once; nothing waits out the commit wait.
    [Fact]
    public async Task A_keeper_that_cannot_be_started_fails_the_launch_at_once()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var ended = 0;
        var headless = Open(starts: () => throw new System.ComponentModel.Win32Exception(2));
        var result = await headless.LaunchAsync(Start(Guid.NewGuid(), ended: () => Interlocked.Increment(ref ended)), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.Equal(1, ended);
    }

    // #7338 follow-up: a remote launch's slot proof is checked again at the keeper's spawn. Stale by then, no keeper is started, the launch is
    // refused with the proof's own words (not told Ended: no keeper ran); nothing waits out the commit wait.
    [Fact]
    public async Task A_slot_proof_gone_stale_by_the_spawn_starts_no_keeper_and_refuses_the_launch()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var ended = 0;
        var headless = Open();
        var result = await headless.LaunchAsync(Start(Guid.NewGuid(), ended: () => Interlocked.Increment(ref ended)) with { StillFresh = () => "refused: the source's slot went stale" },
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((LaunchOutcome.Refused, "refused: the source's slot went stale"), (result.Outcome, result.Reason));
        Assert.Empty(spawned);
        Assert.Equal(0, ended);
    }

    // The followers of one headless launch never undo each other: its record is bound or given up once, never both, each only while unbound;
    // only records marked headless are recovered.
    [Fact]
    public void A_headless_launch_record_is_bound_or_given_up_once_and_never_both()
    {
        var file = new LaunchProvenance(Path.Combine(root, "launch-provenance.json"), _ => { });
        var process = new SessionProcess(7100, DateTimeOffset.UtcNow);
        const string session = "7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";
        var (bound, gone, console) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        file.Preparing(bound, "", "fleet", headless: true);
        file.Preparing(gone, "", "fleet", headless: true);
        file.Preparing(console, "", "fleet");
        Assert.Equal(new[] { bound, gone }.Order(), file.UnfinishedHeadless().Order());

        Assert.True(file.BindUnfinished(bound, session, process));
        Assert.False(file.AbandonUnbound(bound));
        Assert.False(file.BindUnfinished(bound, session, process with { Id = 7101 }));
        Assert.True(file.Matches(bound, session, process));
        Assert.True(file.BoundTo(bound, session));

        Assert.True(file.AbandonUnbound(gone));
        Assert.False(file.BindUnfinished(gone, session, process));
        Assert.False(file.Unfinished(gone) || file.BoundTo(gone, session));
        Assert.Empty(file.UnfinishedHeadless());
        Assert.True(file.Unfinished(console));
    }

    // Keeper reconnect (Dec 14): at host start a launch the restart left starting (its keeper never registered) is given up once the grace
    // passes, never replaced: its request answers host-restarted and a late original is refused. Recover composes without a new launch.
    [Fact]
    public async Task After_a_restart_a_launch_left_starting_is_given_up_once_the_grace_passes()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var key = Guid.NewGuid();
        _ = Open().LaunchAsync(Start(key), CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => spawned.Count == 1, TimeSpan.FromSeconds(5)));
        var nonce = Guid.Parse(Value(spawned[0].Arguments, "--nonce"));
        store!.Dispose();
        store = null;

        var now = DateTimeOffset.UtcNow;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first pass runs before the grace (as after a wall clock set back): it gives up nothing and the sweep waits again.
        var passes = 0;
        var restarted = new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, clock: () => now)
        { SweepDelay = () => Interlocked.Increment(ref passes) == 1 ? Task.CompletedTask : release.Task };
        restarted.Recover();
        // A survivor that never registered is refused during the grace too: it was not spawned by this incarnation.
        Assert.Equal(KeeperRegistration.NotSpawned, await restarted.Registration()!.RegisterAsync(key, nonce, Keeper));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref passes) == 2, TimeSpan.FromSeconds(5)));
        Assert.False(Store()!.Launch(key)!.GivenUp);
        now += AgentBridge.Inbox.Launch.HeadlessLaunch.RegistrationGrace;
        release.SetResult();

        Assert.True(SpinWait.SpinUntil(() => Store()!.Launch(key) is { GivenUp: true }, TimeSpan.FromSeconds(10)));
        Assert.Equal((AgentBridge.Inbox.Launch.LaunchStatus.Refused, "host-restarted"), (restarted.Launch()!.Status(key).Status, restarted.Launch()!.Status(key).Refused));
        Assert.Equal(AgentBridge.Inbox.Store.LaunchRow.GiveUpCode, await restarted.Registration()!.RegisterAsync(key, nonce, Keeper));
        Assert.Single(spawned);
    }

    // An app update suspended a committed launch's keeper between turns: after it, the launch is resumed from its kept spawn settings by a
    // keeper given --resume and a fresh nonce, which registers and names the same session again.
    async Task<(Guid Key, string Session)> Suspended(HeadlessLauncher headless)
    {
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Equal(session, (await launching).Session);
        Assert.True(Store()!.Suspend(key, Keeper.Identity));
        return (key, session);
    }

    [Fact]
    public async Task A_suspended_launch_is_resumed_by_a_keeper_that_loads_its_session()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        var failed = new List<string>();
        var headless = Open();
        headless.ResumeFailed = (s, _) => failed.Add(s);
        var kept = Assert.Single(headless.Suspended());
        Assert.Equal(new HeadlessSuspended(key, session, @"C:\work", "gpt-6.1-sol", true, 0), kept);

        var resuming = headless.ResumeAsync(Start(key), session, CancellationToken.None);
        var arguments = spawned[^1].Arguments;
        Assert.Equal(session, Value(arguments, "--resume"));
        var nonce = Guid.Parse(Value(arguments, "--nonce"));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, nonce, Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Null(await resuming);
        Assert.Empty(failed);
        Assert.Empty(Store()!.SuspendedLaunches());
        Assert.Equal(key, Store()!.LaunchOf(session));
    }

    // A resumed keeper that ends without loading its session (the CLI could not load it): the row is marked resume-failed, never loaded
    // again, its spawn settings dropped, and the host raises the session's error.
    [Fact]
    public async Task A_resume_whose_keeper_ends_is_given_up_and_raises_the_sessions_error()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        var failed = new List<(string, string)>();
        var lines = new List<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Add, alive: _ => false)
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        headless.ResumeFailed = (s, why) => failed.Add((s, why));

        var why = await headless.ResumeAsync(Start(key), session, CancellationToken.None);
        Assert.Equal("its keeper ended without loading the session", why);
        Assert.Equal((session, why), Assert.Single(failed));
        Assert.True(Store()!.Launch(key)!.ResumeFailed);
        Assert.Contains(lines, l => l.StartsWith(AgentBridge.Inbox.Keeper.KeeperServe.ResumeFailedCode, StringComparison.Ordinal));
        Assert.Empty(headless.Suspended());
        Assert.False(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
    }

    // An app update suspends the keepers connected now and asks each to end; a launch whose keeper is not connected stays as it is (it is not
    // resumed after the update, and the app waits for it). A keeper the end does not reach stays suspended and the stop is refused.
    [Fact]
    public async Task An_update_suspends_only_the_connected_keepers_and_ends_them()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        async Task<Guid> Named()
        {
            var (key, _, launching) = await Begin(headless);
            var session = Guid.NewGuid().ToString("D");
            Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
            headless.Committed(key, session);
            await launching;
            return key;
        }
        var (connected, gone, broken) = (await Named(), await Named(), await Named());
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(connected, channel);
        var closed = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(gone, closed);
        closed.Closing.SetResult();
        headless.Channels.Registered(broken, new KeeperChannelsTests.Chan { Fails = new IOException("pipe broken") });

        var suspension = (await headless.SuspendForUpdateAsync())!;
        Assert.Equal([Keeper, Keeper], suspension.Ended);
        Assert.False(suspension.Complete);
        Assert.True(Store()!.Launch(broken)!.Suspended);
        Assert.Equal(["keeper.end"], channel.Sent);
        Assert.Empty(closed.Sent);
        Assert.Equal((true, true), (Store()!.Launch(connected)!.Suspended, Store()!.Launch(gone)!.Registered));
        Assert.Equal(new[] { connected, broken }.Order(), headless.Suspended().Select(s => s.Key).Order());
    }

    // Convert to headless: a typed session whose console exited is adopted as a launch born suspended, inbox-owned, with its spawn settings
    // kept, and resumed as an update's is. A second adoption of the session is refused and keeps nothing.
    [Fact]
    public async Task A_typed_session_is_adopted_suspended_with_its_settings_and_resumed_once()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (key, session) = (Guid.NewGuid(), Guid.NewGuid().ToString("D"));
        var settings = new HeadlessSuspended(key, session, @"C:\typed", "claude-haiku-4.5", false, 1);

        Assert.Null(headless.Adopt(settings));
        Assert.Equal(settings, Assert.Single(headless.Suspended()));
        Assert.Equal(InputOwner.Inbox, Store()!.OwnerOf(session));
        var again = Guid.NewGuid();
        Assert.Equal("session-named-elsewhere", headless.Adopt(settings with { Key = again }));
        Assert.False(File.Exists(Path.Combine(root, "launches", again.ToString("N") + ".json")));

        var resuming = headless.ResumeAsync(Start(key), session, CancellationToken.None);
        var arguments = spawned[^1].Arguments;
        Assert.Equal(session, Value(arguments, "--resume"));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, Guid.Parse(Value(arguments, "--nonce")), Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Null(await resuming);
        Assert.Equal(key, Store()!.LaunchOf(session));
        Assert.Empty(Store()!.SuspendedLaunches());
    }

    // A suspended launch whose spawn settings were not kept cannot be resumed as it was: it is given up at once.
    [Fact]
    public async Task A_suspended_launch_without_its_spawn_settings_is_given_up()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        File.Delete(Path.Combine(root, "launches", key.ToString("N") + ".json"));
        var failed = new List<string>();
        var headless = Open();
        headless.ResumeFailed = (s, _) => failed.Add(s);
        Assert.Empty(headless.Suspended());
        Assert.Equal(session, Assert.Single(failed));
        Assert.True(Store()!.Launch(key)!.ResumeFailed);
    }

    // A store that cannot be opened at host start (here corrupt) never stops the host: Recover logs and returns.
    [Fact]
    public void A_store_that_cannot_be_opened_at_host_start_does_not_stop_the_host()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var file = AgentBridge.Inbox.Store.InboxStore.FileOf(root, "acct");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "not a database");
        var lines = new List<string>();
        var headless = new HeadlessLauncher(() => false, Store, () => account, root, () => @"C:\fake\copilot.exe", (_, _) => Keeper, log: lines.Add);
        headless.Recover();
        Assert.Contains(lines, l => l.Contains("could not be opened at host start"));
    }

    // With the switch on but no launch ever made, a host start makes no store (an account's empty store would outlive its sign-out).
    [Fact]
    public void A_host_start_with_no_store_makes_none_even_with_the_switch_on()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe", (_, _) => Keeper).Recover();
        Assert.Null(store);
        Assert.False(File.Exists(AgentBridge.Inbox.Store.InboxStore.FileOf(root, "acct")));
    }

    // After a host restart no launch has run yet, but a keeper that outlived it is told the same details when it registers again.
    [Fact]
    public void A_keeper_after_a_host_restart_is_told_the_hosts_details_with_no_new_launch()
    {
        Assert.Equal(new KeeperHostDetails("acct", root, @"C:\fake\copilot.exe"), Open().Details());
        account = null;
        Assert.Null(Open().Details());
    }

    // Dark is dark: with the switch off, the keeper ops and the channels make no store; a store a launch already made is still read (a keeper
    // admitted before the switch went off registers and names its session, session-adoption.md section 4).
    [Fact]
    public async Task With_the_switch_off_nothing_makes_a_store_but_an_existing_one_is_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        on = false;
        var off = Open();
        Assert.Null(off.Registration());
        Assert.Null(off.Launch());
        Assert.Null(off.Named(Guid.NewGuid()));
        Assert.False(off.Owns(Guid.NewGuid(), new SessionProcess(5001, DateTimeOffset.UtcNow)));
        Assert.False(await off.Channels.EndAsync(Guid.NewGuid().ToString("D"), CancellationToken.None));
        Assert.False(Directory.Exists(root));

        on = true;
        Assert.NotNull(Open().Registration());
        store?.Dispose();
        store = null;
        on = false;
        Assert.NotNull(Open().Registration());
    }

    [Theory]
    [InlineData("off", HeadlessLauncher.Off)]
    [InlineData("signed-out", "this host is not signed in to an account, so no headless session was started")]
    [InlineData("unbound", HeadlessLauncher.NotComposed)]
    public async Task Off_signed_out_or_unbound_it_is_refused_and_starts_nothing(string why, string reason)
    {
        // Unbound is reached signed in with the switch on, so the store opens: it needs DPAPI.
        if (why == "unbound" && !OperatingSystem.IsWindows()) { return; }
        on = why != "off";
        if (why == "signed-out") { account = null; }
        var headless = Open(composed: why != "unbound");
        Assert.Equal(why != "unbound", headless.Composed);
        var result = await headless.LaunchAsync(Start(Guid.NewGuid()), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, reason), (result.Outcome, result.Reason));
        Assert.Empty(spawned);
        if (why == "off") { Assert.False(Directory.Exists(root)); }
    }
}