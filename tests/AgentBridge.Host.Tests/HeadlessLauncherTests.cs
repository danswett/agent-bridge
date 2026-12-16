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
        Func<KeeperProcess>? starts = null, bool composed = true, Func<KeeperProcess, bool?>? exited = null) => Watch(new(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
        (start, arguments) => { spawned.Add((start, arguments)); return starts?.Invoke() ?? Keeper; }, alive: alive, ancestry: ancestry, exited: exited)
    { CommitWait = wait ?? TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10) }, composed);

    static HeadlessStart Start(Guid key, Action<string>? committed = null, Action? ended = null) => new(new LaunchRequest { Request = key.ToString("D"), Agent = "copilot", Workspace = "App", Headless = true, Prompt = "hello" },
        key, "phone", @"C:\work", @"C:\fake\copilot.exe", "gpt-6.1-sol", true, new Dictionary<string, string?> { ["COPILOT_GITHUB_TOKEN"] = "pat", ["AGENT_BRIDGE_TOKEN"] = "agent-token" }) { Committed = committed, Ended = ended };

    readonly System.Collections.Concurrent.ConcurrentQueue<(Guid Request, string Prompt, string Peer)> held = new();
    readonly System.Collections.Concurrent.ConcurrentQueue<(Guid Request, string Session)> delivered = new();

    HeadlessLauncher Watch(HeadlessLauncher headless, bool bind = true)
    {
        if (!bind) { return headless; }
        headless.HoldFirstPrompt = (request, prompt, peer) => held.Enqueue((request, prompt, peer));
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

    // Headless resume (ruling A, Dec 15): an ended headless session is reopened by a keeper spawned with --resume, which must name the same
    // session; a live keeper, one this host cannot read, or a session that was never headless is refused in named words, nothing spawned.
    [Fact]
    public async Task An_ended_headless_session_is_resumed_by_a_keeper_that_loads_it_and_never_while_its_keeper_runs()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var running = true;
        var next = Keeper with { Pid = 4300 };
        bool? unread = null;
        var headless = Watch(Open(alive: k => k != Keeper || running, starts: () => spawned.Count > 1 ? next : Keeper,
            exited: k => k == Keeper ? unread ?? !running : false));
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        HeadlessStart Resume(Guid k, string s) => Start(k) with { Request = new LaunchRequest { Request = k.ToString("D"), Agent = "copilot", Resume = s, Headless = true } };

        var count = spawned.Count;
        var live = await headless.LaunchAsync(Resume(Guid.NewGuid(), session), CancellationToken.None);
        Assert.Equal(LaunchOutcome.Refused, live.Outcome);
        Assert.StartsWith("live:", live.Reason);
        var typed = await headless.LaunchAsync(Resume(Guid.NewGuid(), Guid.NewGuid().ToString("D")), CancellationToken.None);
        Assert.StartsWith("not-headless:", typed.Reason);
        // A keeper this host cannot read is never taken for ended.
        running = false;
        var exitedUnknown = Watch(Open(alive: _ => false, exited: _ => null));
        Assert.StartsWith("keeper-unknown:", (await exitedUnknown.LaunchAsync(Resume(Guid.NewGuid(), session), CancellationToken.None)).Reason);
        Assert.Equal(count, spawned.Count);

        var again = Guid.NewGuid();
        var resuming = headless.LaunchAsync(Resume(again, session), CancellationToken.None);
        var arguments = spawned[^1].Arguments;
        Assert.Equal((session, again.ToString("D"), @"C:\work"), (Value(arguments, "--resume"), Value(arguments, "--request"), Value(arguments, "--cwd")));
        Assert.Null(await headless.Registration()!.RegisterAsync(again, Guid.Parse(Value(arguments, "--nonce")), next));
        // Registered, still loading: not named until its keeper.session, so a replay never answers Started for a load that may fail.
        Assert.True(Store()!.Launch(again)!.Loading);
        Assert.Null(headless.Named(again));
        Assert.Equal("session-named", headless.Launch()!.CommitSession(again, next.Identity, Guid.NewGuid().ToString("D")));
        Assert.Null(headless.Launch()!.CommitSession(again, next.Identity, session));
        headless.Committed(again, session);
        Assert.Equal((LaunchOutcome.Started, session), ((await resuming).Outcome, (await resuming).Session));
        Assert.Equal(again, Store()!.LaunchOf(session));
        Assert.Equal(InputOwner.Inbox, Store()!.OwnerOf(session));
        Assert.True(Store()!.Launch(key)!.GivenUp);
        Assert.Equal((false, session), (Store()!.Launch(again)!.Loading, headless.Named(again)));
    }

    // Self-review (Dec 15): a resumed keeper that ends before naming its session (it could not load it) marks the launch resume-failed at
    // once, so the session is not loaded again and a replay is never answered Started.
    [Fact]
    public async Task A_resumed_keeper_that_ends_before_naming_its_session_marks_the_resume_failed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var next = Keeper with { Pid = 4400 };
        var nextRunning = true;
        var headless = Watch(Open(alive: k => k == next && nextRunning, starts: () => spawned.Count > 1 ? next : Keeper,
            exited: k => k == next ? !nextRunning : true));
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var ended = 0;
        var again = Guid.NewGuid();
        var resuming = headless.LaunchAsync(Start(again, ended: () => ended++) with
            { Request = new LaunchRequest { Request = again.ToString("D"), Agent = "copilot", Resume = session, Headless = true } }, CancellationToken.None);
        Assert.Null(await headless.Registration()!.RegisterAsync(again, Guid.Parse(Value(spawned[^1].Arguments, "--nonce")), next));
        nextRunning = false;
        Assert.True(SpinWait.SpinUntil(() => Store()!.Launch(again)!.ResumeFailed, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => ended == 1, TimeSpan.FromSeconds(5)));
        var later = await headless.LaunchAsync(Start(Guid.NewGuid()) with
            { Request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = session, Headless = true } }, CancellationToken.None);
        Assert.StartsWith("resume-failed:", later.Reason);
        // Its own request replayed is refused too, never waited on.
        Assert.StartsWith("resume-failed:", (await headless.LaunchAsync(Start(again) with
            { Request = new LaunchRequest { Request = again.ToString("D"), Agent = "copilot", Resume = session, Headless = true } }, CancellationToken.None)).Reason);
        // The launch that was waiting is answered at once, with the same words.
        var answered = await resuming.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LaunchOutcome.Refused, answered.Outcome);
        Assert.StartsWith("resume-failed:", answered.Reason);
    }

    // Self-review (Dec 15): a loading keeper gone before naming its session (a host restart in between, so nothing watched it) is marked
    // resume-failed when the next resume of that session asks, never loaded again by it.
    [Fact]
    public async Task A_dead_loading_resume_found_by_the_next_resume_is_marked_failed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var next = Keeper with { Pid = 4500 };
        var headless = Watch(Open(alive: _ => true, starts: () => spawned.Count > 1 ? next : Keeper, exited: k => k != next));
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var again = Guid.NewGuid();
        _ = headless.LaunchAsync(Start(again) with { Request = new LaunchRequest { Request = again.ToString("D"), Agent = "copilot", Resume = session, Headless = true } }, CancellationToken.None);
        Assert.Null(await headless.Registration()!.RegisterAsync(again, Guid.Parse(Value(spawned[^1].Arguments, "--nonce")), next));
        Assert.True(Store()!.Launch(again)!.Loading);
        var restarted = Watch(Open(exited: _ => true));
        var later = await restarted.LaunchAsync(Start(Guid.NewGuid()) with
            { Request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = session, Headless = true } }, CancellationToken.None);
        Assert.StartsWith("resume-failed:", later.Reason);
        Assert.True(Store()!.Launch(again)!.ResumeFailed);
    }

    // Self-review (Dec 15): a resume replayed after a host restart while its keeper is still loading watches that keeper, so a load that
    // fails then answers the replay at once.
    [Fact]
    public async Task A_replayed_loading_resume_watches_its_keeper_and_answers_a_failed_load_at_once()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var next = Keeper with { Pid = 4600 };
        var loading = true;
        var headless = Watch(Open(alive: _ => true, starts: () => spawned.Count > 1 ? next : Keeper, exited: k => k != next));
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var again = Guid.NewGuid();
        HeadlessStart Resume() => Start(again) with { Request = new LaunchRequest { Request = again.ToString("D"), Agent = "copilot", Resume = session, Headless = true } };
        _ = headless.LaunchAsync(Resume(), CancellationToken.None);
        Assert.Null(await headless.Registration()!.RegisterAsync(again, Guid.Parse(Value(spawned[^1].Arguments, "--nonce")), next));
        var restarted = Watch(Open(alive: k => k != next || loading, exited: k => k == next ? !loading : true));
        var replay = restarted.LaunchAsync(Resume(), CancellationToken.None);
        Assert.False(replay.IsCompleted);
        loading = false;
        var answered = await replay.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.StartsWith("resume-failed:", answered.Reason);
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