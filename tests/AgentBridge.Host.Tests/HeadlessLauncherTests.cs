using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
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
        Func<KeeperProcess>? starts = null, bool composed = true, Func<DateTimeOffset>? clock = null, DeliveryGate? gate = null) => Watch(new(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
        (start, arguments) => { spawned.Add((start, arguments)); return starts?.Invoke() ?? Keeper; }, clock: clock, alive: alive, ancestry: ancestry)
    { CommitWait = wait ?? TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10), Gate = gate }, composed);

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

    // #8170 read: profiles share the Copilot home, so retention in one profile keeps another profile's suspended session too; a profile
    // folder that cannot be listed decides nothing.
    [Fact]
    public async Task Retention_keeps_every_profiles_suspended_sessions_and_fails_closed_when_the_profiles_cannot_be_listed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Suspended(Open());
        store!.Dispose();
        store = null;
        var kept = Directory.GetDirectories(root).Single(d => AgentBridge.Inbox.Store.InboxStore.IsStoreFolder(Path.GetFileName(d)));
        var profiles = Path.Combine(root, "profiles");
        var mine = Directory.CreateDirectory(Path.Combine(profiles, "work", "inbox")).FullName;
        Directory.Move(kept, Path.Combine(Directory.CreateDirectory(Path.Combine(profiles, "other", "inbox")).FullName, Path.GetFileName(kept)));
        Directory.CreateDirectory(Path.Combine(profiles, "no-inbox-yet"));
        HeadlessLauncher Over(string? all) => new(() => true, () => null, () => null, mine, () => null, (_, _) => Keeper) { Profiles = all };

        Assert.Empty(Over(null).SuspendedSessions()!);
        Assert.Equal([session], Over(profiles).SuspendedSessions());
        var unlisted = Path.Combine(root, "not-a-folder");
        File.WriteAllText(unlisted, "");
        Assert.Null(Over(unlisted).SuspendedSessions());
    }

    // #8170 read: a live keeper's session stays kept past the launch's hand-off grace, for as long as the inbox owns it, in any profile.
    [Fact]
    public async Task Retention_keeps_an_inbox_owned_session_until_its_ownership_ends()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Equal(session, (await launching).Session);

        Assert.Equal([session], headless.SuspendedSessions());
        Assert.Null(Store()!.SetOwner(session, InputOwner.Inbox, InputOwner.Legacy));
        Assert.Empty(headless.SuspendedSessions()!);
    }

    // #8665: discovery's link from a keeper's `copilot --acp` runtime (no lock, no session on its command line) to its session: under a
    // registered keeper that named it, by pid and start, a resumed keeper too; none while suspended, under another keeper or at another start.
    [Fact]
    public async Task A_runtime_under_a_keeper_that_named_its_session_is_that_sessions_for_discovery()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var at = DateTimeOffset.UtcNow;
        var runtime = new AgentBridge.Host.Core.Processes.AgentProcess(5001, at, "copilot --acp");
        AgentBridge.Local.PeerProcess P(int id, DateTimeOffset? started) => new(id, started, null);
        var trees = new Dictionary<int, AgentBridge.Local.ProcessAncestry> { [5001] = new([P(5001, at), P(Keeper.Pid, Keeper.StartedAt)], true) };
        HeadlessLauncher Over() => Open(ancestry: id => trees.GetValueOrDefault(id, AgentBridge.Local.ProcessAncestry.Unknown));
        var (key, session) = await Suspended(Over());
        var headless = Over();
        Assert.Empty(headless.SessionsOf([runtime]));

        var resuming = headless.ResumeAsync(Start(key), session, CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, nonce, Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Null(await resuming);
        Assert.Equal(session, headless.SessionsOf([runtime])[5001]);
        Assert.Empty(headless.SessionsOf([runtime with { StartedAt = at.AddSeconds(5) }]));
        trees[5001] = new([P(5001, at), P(Keeper.Pid, Keeper.StartedAt.AddMinutes(-3))], true);
        Assert.Empty(headless.SessionsOf([runtime]));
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

    // Q2 on #8626: an update's given-back bulk resume and a refresh can both resume one suspended key. The second steps aside: exactly one
    // keeper is spawned, and the row, its nonce and its spawn settings are left to the first, which loads the session.
    [Fact]
    public async Task A_second_resume_of_a_key_already_resuming_steps_aside_and_spawns_nothing()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        var failed = new List<string>();
        var headless = Open();
        headless.ResumeFailed = (s, _) => failed.Add(s);
        var before = spawned.Count;

        var first = headless.ResumeAsync(Start(key), session, CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.NotNull(await headless.ResumeAsync(Start(key), session, CancellationToken.None));

        Assert.Equal(before + 1, spawned.Count);
        Assert.Empty(failed);
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        Assert.True(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, nonce, Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Null(await first);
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

    // #8864: a person's update waits out a turn up to its bound, holding each keeper already between turns so no new turn starts there, and
    // never cuts one. Past the bound every hold is given back, as it was, and the stop is refused; a turn that ends in time lets it go on.
    [Fact]
    public async Task A_persons_update_holds_idle_keepers_while_a_turn_finishes_and_gives_them_back_past_the_bound()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        var headless = Open(clock: () => now);
        var (idle, busy) = (await Named(headless), await Named(headless));
        var turn = Turn(busy.Session);
        void Move(AgentBridge.Inbox.Contract.ReceiptState to) => this.Move(turn, to);
        var idleKeeper = Store()!.Launch(idle.Key)!;
        // The idle keeper is held at once; the busy one only once its turn ends (end), and is then held too.
        async Task<HeadlessLauncher.TurnHold> HoldTurnsAfter(Action end)
        {
            var hold = headless.HoldTurnsAsync(TimeSpan.FromMinutes(10));
            await Until(() => Store()!.Launch(idle.Key)!.Suspended);
            end();
            return await hold;
        }
        var waiting = headless.HoldTurnsAsync(TimeSpan.FromMinutes(10));
        await Until(() => headless.TurnWaiting is not null);
        Assert.Equal((1, now.AddMinutes(10)), headless.TurnWaiting!.Value);
        Assert.Equal((true, true), (Store()!.Launch(idle.Key)!.Suspended, Store()!.Launch(busy.Key)!.Registered));
        now = now.AddMinutes(10);
        Assert.Equal(1, (await Assert.ThrowsAsync<TurnsBusyException>(() => waiting)).Busy);
        Assert.Equal(idleKeeper, Store()!.Launch(idle.Key));
        Assert.Null(headless.TurnWaiting);
        Assert.Empty(idle.Channel.Sent);
        Assert.Empty(busy.Channel.Sent);
        // Q17: a turn that ends only past the bound still refuses the stop.
        waiting = headless.HoldTurnsAsync(TimeSpan.FromMinutes(10));
        await Until(() => headless.TurnWaiting is not null);
        now = now.AddMinutes(10).AddSeconds(1);
        Move(AgentBridge.Inbox.Contract.ReceiptState.Processed);
        Assert.Equal(1, (await Assert.ThrowsAsync<TurnsBusyException>(() => waiting)).Busy);
        Assert.Equal(idleKeeper, Store()!.Launch(idle.Key));

        // A hold the update then does not use (its fence refused) gives every keeper back.
        using (await HoldTurnsAfter(() => { }))
        {
            Assert.Equal((true, true), (Store()!.Launch(idle.Key)!.Suspended, Store()!.Launch(busy.Key)!.Suspended));
        }
        Assert.Equal(idleKeeper, Store()!.Launch(idle.Key));
        Assert.False(Store()!.Launch(busy.Key)!.Suspended);

        var held = await HoldTurnsAfter(() => { });
        Assert.Empty(busy.Channel.Sent);
        var suspension = (await headless.SuspendForUpdateAsync(held))!;
        Assert.Equal([Keeper, Keeper], suspension.Ended);
        Assert.True(suspension.Complete);
        Assert.Equal(["keeper.end"], idle.Channel.Sent);
        Assert.Equal(["keeper.end"], busy.Channel.Sent);
        Assert.Equal((true, true), (Store()!.Launch(idle.Key)!.Suspended, Store()!.Launch(busy.Key)!.Suspended));
    }
    // #9039: an update's stop refused for a headless turn says so (the app keeps the reason), not the plain 'a delivery or typing is still in
    // progress': the session in a turn at the stop is named, and a session that began one while the holds waited is counted; nothing is ended.
    [Fact]
    public async Task An_update_refused_for_a_turn_says_which_session_is_in_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (idle, busy) = (await Named(headless), await Named(headless));
        var turn = Turn(busy.Session);
        var now = await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync());
        Assert.Equal($"{AgentBridge.Local.HostStopRequest.DeliveryBusy} (headless session {busy.Session[..8]} is in a turn; none was interrupted)", now.Message);
        Assert.False(Store()!.Launch(idle.Key)!.Suspended);

        Move(turn, AgentBridge.Inbox.Contract.ReceiptState.Processed);
        var held = await headless.HoldTurnsAsync(TimeSpan.FromMinutes(10));
        var late = await Named(headless);
        Turn(late.Session);
        var began = await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync(held));
        Assert.Equal($"{AgentBridge.Local.HostStopRequest.DeliveryBusy} (1 headless session began a turn while the update waited; none was interrupted, and every session held was resumed)", began.Message);
        Assert.Equal((false, false), (Store()!.Launch(idle.Key)!.Suspended, Store()!.Launch(busy.Key)!.Suspended));
        Assert.Empty(idle.Channel.Sent);
        Assert.Empty(busy.Channel.Sent);
    }

    // #8864 with the real fence (Q6): a turn still running at a person's press gets the reply it needs delivered while turns are waited for,
    // commits, and the update then fences and suspends every session.
    [Fact]
    public async Task A_turn_running_at_a_persons_update_gets_its_reply_delivered_and_the_update_then_goes_on()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (idle, busy) = (await Named(headless), await Named(headless));
        var turn = Turn(busy.Session);
        var gate = new DeliveryGate();
        KeeperSuspension? suspension = null;
        var update = new PlannedStops(gate, TimeSpan.FromSeconds(30), _ => { }).PrepareUpdateStopAsync(
            async ct => await headless.HoldTurnsAsync(TimeSpan.FromMinutes(10), ct),
            async (held, ct) => (suspension = await headless.SuspendForUpdateAsync(held as HeadlessLauncher.TurnHold, ct)) is { Complete: true } ? new Released(() => { }) : null);
        await Until(() => headless.TurnWaiting is not null);
        using (var reply = gate.TryEnterDelivery())
        {
            Assert.NotNull(reply);
            Move(turn, AgentBridge.Inbox.Contract.ReceiptState.Processed);
        }
        using var stop = await update.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(stop);
        Assert.Null(gate.TryEnterDelivery());
        Assert.Equal([Keeper, Keeper], suspension!.Ended);
        Assert.Equal(["keeper.end"], idle.Channel.Sent);
        Assert.Equal(["keeper.end"], busy.Channel.Sent);
    }

    // #8864: holds are taken one session at a time, so two sessions that are never idle at once still let the update go on. The one held
    // first gets work meanwhile but starts no turn (its claim is refused); the other is held once its turn ends.
    [Fact]
    public async Task Sessions_never_idle_at_the_same_time_are_held_one_by_one()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (first, second) = (await Named(headless), await Named(headless));
        var turn = Turn(first.Session);
        var holding = headless.HoldTurnsAsync(TimeSpan.FromMinutes(10));
        await Until(() => Store()!.Launch(second.Key)!.Suspended);
        var late = Turn(second.Session, admitted: false);
        var o = Store()!.Outcome(late)!.Value;
        Assert.Equal(LaunchRow.SuspendedCode, Store()!.Transition(late, o.Revision, o.Receipt.Uncertain(AgentBridge.Inbox.Host.InboxHost.Dispatching)));
        Move(turn, AgentBridge.Inbox.Contract.ReceiptState.Processed);
        using var held = await holding.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((true, true), (Store()!.Launch(first.Key)!.Suspended, Store()!.Launch(second.Key)!.Suspended));
        Assert.Null(headless.TurnWaiting);
    }

    // Q17: a held keeper whose link ends before the hold is given back is not restored as registered (it took no mail); it stays suspended,
    // and its keeper is handed over to be resumed once it exits.
    [Fact]
    public async Task A_held_keeper_whose_link_ended_stays_suspended_for_its_resume()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var dead = false;
        var headless = Open(alive: _ => !dead);
        var (gone, kept) = (await Named(headless), await Named(headless));
        IReadOnlyList<KeeperProcess>? lost = null;
        headless.LinkLost = ended => lost = ended;
        var held = await headless.HoldTurnsAsync(TimeSpan.FromMinutes(10));
        gone.Channel.Closing.SetResult();
        held.Dispose();
        Assert.Equal((true, true), (Store()!.Launch(gone.Key)!.Suspended, Store()!.Launch(kept.Key)!.Registered));
        Assert.Equal([Keeper], lost);
        // A keeper that died while held, its pipe not yet seen closed, is not given back either.
        held = await headless.HoldTurnsAsync(TimeSpan.FromMinutes(10));
        dead = true;
        held.Dispose();
        Assert.True(Store()!.Launch(kept.Key)!.Suspended);
    }

    // #8945 (c): recovery from an earlier update resumes what that update left suspended, never a later update's live holds (a second keeper
    // beside the held one, and the hold's nonce turned over under it).
    [Fact]
    public async Task Recovery_resumes_an_earlier_updates_sessions_but_not_a_later_updates_live_holds()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (left, later) = (await Named(headless), await Named(headless));
        using (await headless.HoldTurnsAsync(TimeSpan.FromMinutes(10))) { left.Channel.Closing.SetResult(); }
        Assert.Equal((true, true), (Store()!.Launch(left.Key)!.Suspended, Store()!.Launch(later.Key)!.Registered));
        using (await headless.HoldTurnsAsync(TimeSpan.FromMinutes(10)))
        {
            Assert.True(Store()!.Launch(later.Key)!.Suspended);
            Assert.Equal([left.Key], headless.Suspended().Select(s => s.Key));
        }
        Assert.True(Store()!.Launch(later.Key)!.Registered);
        Assert.Equal([left.Key], headless.Suspended().Select(s => s.Key));
    }

    async Task<(Guid Key, string Session, KeeperChannelsTests.Chan Channel)> Named(HeadlessLauncher headless)
    {
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel);
        return (key, session, channel);
    }

    // An operation admitted for the session, by default moved into a turn (ProviderAdmitted).
    Guid Turn(string session, bool admitted = true)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("a turn");
        var turn = AgentBridge.Inbox.Contract.Envelope.Create(new(1, Guid.NewGuid(), "acct", new(session, AgentBridge.Inbox.Contract.AddressMode.SuccessorAllowed, null),
            Guid.NewGuid(), 1, 1, AgentBridge.Inbox.Contract.Verb.Append, AgentBridge.Inbox.Contract.MessageClass.Normal, AgentBridge.Inbox.Contract.Schedule.NextTurn, null, null, null,
            "text/plain", bytes.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "c", null, null),
            new(AgentBridge.Inbox.Contract.OriginKind.Agent, "local", "peer"));
        Assert.NotNull(Store()!.Admit(turn).Receipt);
        if (admitted) { Move(turn.Fields.OperationId, AgentBridge.Inbox.Contract.ReceiptState.ProviderAdmitted); }
        return turn.Fields.OperationId;
    }

    void Move(Guid operation, AgentBridge.Inbox.Contract.ReceiptState to)
    {
        var o = Store()!.Outcome(operation)!.Value;
        Assert.Null(Store()!.Transition(operation, o.Revision, o.Receipt.Move(to)));
    }

    static async Task Until(Func<bool> done) { for (var i = 0; i < 500 && !done(); i++) { await Task.Delay(10); } Assert.True(done()); }

    // #8439 part 2: one keeper on an older release, between turns, is suspended, asked to end and resumed alone; a keeper in a turn and one
    // on this host's release are left as they are.
    [Fact]
    public async Task A_refresh_ends_one_older_keeper_between_turns_and_resumes_only_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (idle, busy, current) = ((await Named(headless)).Key, (await Named(headless)).Key, (await Named(headless)).Key);
        var (idleChannel, busyChannel, currentChannel) = (new KeeperChannelsTests.Chan(), new KeeperChannelsTests.Chan(), new KeeperChannelsTests.Chan());
        headless.Channels.Registered(idle, idleChannel, "1.0.0");
        headless.Channels.Registered(busy, busyChannel, "1.0.0");
        headless.Channels.Registered(current, currentChannel, "1.0.1");
        headless.Channels.Report(busyChannel, KeeperChannelsTests.Turn(busy, "acp-turn-1"), DateTimeOffset.UtcNow);
        var resumed = new List<Guid>();
        var inBulk = true;

        Assert.Equal(idle, await headless.RefreshAsync("1.0.1", (key, _) =>
        { resumed.Add(key); inBulk = headless.Suspended().Any(s => s.Key == key); return Task.CompletedTask; }, CancellationToken.None));
        Assert.Equal([idle], resumed);
        Assert.False(inBulk); // a bulk resume (an ended keeper's LinkLost) must not start it beside the refresh's own resume
        Assert.Equal(["keeper.end"], idleChannel.Sent);
        Assert.Empty(busyChannel.Sent);
        Assert.Empty(currentChannel.Sent);
        Assert.Equal((true, true, true), (Store()!.Launch(idle)!.Suspended, Store()!.Launch(busy)!.Registered, Store()!.Launch(current)!.Registered));
    }

    // A keeper never between turns past NeverIdleAfter is reported once and never ended (Eng, #8439: nothing ends an open turn until #8600).
    [Fact]
    public async Task A_keeper_never_between_turns_is_reported_once_and_never_ended()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var lines = new List<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, clock: () => now, log: lines.Add)
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        var busy = (await Named(headless)).Key;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(busy, channel, "1.0.0");
        async Task Look()
        {
            headless.Channels.Report(channel, KeeperChannelsTests.Turn(busy, "acp-turn-1"), now);
            Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => throw new InvalidOperationException("resumed"), CancellationToken.None));
        }

        await Look();
        now += HeadlessLauncher.NeverIdleAfter - TimeSpan.FromSeconds(1);
        await Look();
        Assert.DoesNotContain(lines, l => l.Contains("has not been between turns", StringComparison.Ordinal));
        now += TimeSpan.FromSeconds(2);
        await Look();
        now += TimeSpan.FromMinutes(5);
        await Look();
        Assert.Single(lines, l => l.Contains($"launch {busy:D} on release 1.0.0 has not been between turns", StringComparison.Ordinal));
        Assert.Empty(channel.Sent);
        Assert.True(Store()!.Launch(busy)!.Registered);
    }

    // One refresh at a time per host, and never beside an update's suspension: an update asked meanwhile waits (null, as for a busy session).
    [Fact]
    public async Task An_update_waits_while_a_refresh_is_resuming()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var key = (await Named(headless)).Key;
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.0");
        var resuming = new TaskCompletionSource();
        var refresh = headless.RefreshAsync("1.0.1", (_, _) => resuming.Task, CancellationToken.None);

        Assert.Null(await headless.SuspendForUpdateAsync());
        Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => throw new InvalidOperationException("twice"), CancellationToken.None));
        resuming.SetResult();
        Assert.Equal(key, await refresh);
        Assert.NotNull(await headless.SuspendForUpdateAsync());
    }

    // Q6 on #8622: an end that throws leaves the session suspended no longer; it is resumed once its keeper has exited, as one that was sent.
    [Fact]
    public async Task A_refresh_whose_end_throws_still_resumes_its_session()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var key = (await Named(headless)).Key;
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan { Fails = new InvalidOperationException("send") }, "1.0.0");
        var resumed = new List<Guid>();

        Assert.Equal(key, await headless.RefreshAsync("1.0.1", (k, _) => { resumed.Add(k); return Task.CompletedTask; }, CancellationToken.None));
        Assert.Equal([key], resumed);
    }

    // Q6 on #8622: the refresh does not hold the update's gate while its keeper exits; a later tick resumes it, and none other starts meanwhile.
    [Fact]
    public async Task A_refresh_waits_for_its_keeper_across_ticks_without_holding_the_gate()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var running = true;
        var headless = Open(alive: _ => Volatile.Read(ref running));
        var (first, second) = ((await Named(headless)).Key, (await Named(headless)).Key);
        var (firstChannel, secondChannel) = (new KeeperChannelsTests.Chan(), new KeeperChannelsTests.Chan());
        headless.Channels.Registered(first, firstChannel, "1.0.0");
        headless.Channels.Registered(second, secondChannel, "1.0.0");
        var resumed = new List<Guid>();
        Task<Guid?> Tick() => headless.RefreshAsync("1.0.1", (k, _) => { resumed.Add(k); return Task.CompletedTask; }, CancellationToken.None);

        var refresh = Tick();
        Assert.True(refresh.IsCompleted);
        var refreshed = await refresh;
        Assert.Null(await Tick());
        Assert.Empty(resumed);
        Assert.Equal(1, firstChannel.Sent.Count + secondChannel.Sent.Count);
        var ended = firstChannel.Sent.Count == 1 ? first : second;
        Assert.Null(refreshed);
        Assert.NotNull(await headless.SuspendForUpdateAsync());
        Volatile.Write(ref running, false);
        // Copilot on #8626: the update's suspension took the pending refresh over, so no tick resumes it under a stopping host.
        Assert.Null(await Tick());
        Assert.Empty(resumed);
    }

    // #8638 (1): a resume that keeps throwing is tried ResumeTries times, one per tick, then logged once and left for the next host start;
    // the refresh is free again and does not try it a further time.
    [Fact]
    public async Task A_refresh_whose_resume_keeps_failing_gives_up_after_its_tries()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var lines = new List<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Add)
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        var key = (await Named(headless)).Key;
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.0");
        var tries = 0;
        Task<Guid?> Tick() => headless.RefreshAsync("1.0.1", (_, _) => { tries++; throw new IOException("resume"); }, CancellationToken.None);

        for (var i = 1; i < headless.ResumeTries; i++) { await Assert.ThrowsAsync<IOException>(Tick); }
        Assert.Null(await Tick());
        Assert.Null(await Tick());
        Assert.Equal(headless.ResumeTries, tries);
        Assert.Single(lines, l => l.Contains($"launch {key:D}: its session could not be resumed", StringComparison.Ordinal));
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.NotNull(await headless.SuspendForUpdateAsync());
    }

    // #8638 (2): a keeper with no process identity is waited for by its channel: the session resumes only once that channel has closed.
    [Fact]
    public async Task A_refresh_of_a_keeper_without_an_identity_waits_for_its_channel_to_close()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open(alive: _ => true);
        var key = Guid.NewGuid();
        var launching = headless.LaunchAsync(Start(key), CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Null(headless.Launch()!.Register(key, nonce, "legacy"));
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, "legacy", session));
        headless.Committed(key, session);
        await launching;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel, "1.0.0");
        var resumed = new List<Guid>();
        Task<Guid?> Tick() => headless.RefreshAsync("1.0.1", (k, _) => { resumed.Add(k); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Null(await Tick());
        Assert.Null(await Tick());
        Assert.Equal(["keeper.end"], channel.Sent);
        Assert.Empty(resumed);
        channel.Closing.SetResult();
        Assert.Equal(key, await Tick());
        Assert.Equal([key], resumed);
    }

    // #8439 part 4: each connected keeper's release as its session's row shows it; a refresh tick returns the sessions whose keeper changed.
    [Fact]
    public async Task A_keepers_release_and_wait_for_idle_are_shown_by_session_and_changes_are_returned()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (older, current) = ((await Named(headless)).Key, (await Named(headless)).Key);
        var (olderSession, currentSession) = (Store()!.Launch(older)!.Session!, Store()!.Launch(current)!.Session!);
        var olderChannel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(older, olderChannel, "1.0.0");
        headless.Channels.Registered(current, new KeeperChannelsTests.Chan(), "1.0.1");

        Assert.Equal(new[] { olderSession, currentSession }.Order(), headless.KeepersChanged("1.0.1").Order());
        Assert.Equal(new SessionKeeper("1.0.0", true), headless.KeeperOf(olderSession));
        Assert.Equal(new SessionKeeper("1.0.1", false), headless.KeeperOf(currentSession));
        Assert.Empty(headless.KeepersChanged("1.0.1"));
        olderChannel.Closing.SetResult();
        Assert.Equal([olderSession], headless.KeepersChanged("1.0.1"));
        Assert.Null(headless.KeeperOf(olderSession));
    }

    // #8439 part 5: a keeper that reports a turn open while its runtime has written nothing, with no question open, for DeafAfter is reported
    // (logged once, keeper_deaf on its row), one keeper a tick, and nothing is ended (Eng R7b: observe and report only until #8600). Heard
    // again, or asking, it is cleared.
    [Fact]
    public async Task A_keeper_whose_turn_stays_open_while_its_runtime_is_silent_is_reported_one_a_tick_and_never_ended()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var opened = now.ToString("O");
        var lines = new List<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, clock: () => now, log: lines.Add)
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        Guid[] requests = [(await Named(headless)).Key, (await Named(headless)).Key];
        var sessions = requests.Select(r => Store()!.Launch(r)!.Session!).ToArray();
        var channels = requests.Select(_ => new KeeperChannelsTests.Chan()).ToArray();
        for (var i = 0; i < 2; i++) { headless.Channels.Registered(requests[i], channels[i], "1.0.1"); }
        var (heard, asking) = (now, false);
        IReadOnlyList<string> Tick()
        {
            for (var i = 0; i < 2; i++) { headless.Channels.Report(channels[i], KeeperChannelsTests.Turn(requests[i], "acp-turn-1", opened), now); }
            return headless.KeepersChanged("1.0.1", _ => (heard, asking, false, true));
        }

        Assert.Equal(2, Tick().Count);
        now += HeadlessLauncher.DeafAfter - TimeSpan.FromSeconds(1);
        Assert.Empty(Tick());
        now += TimeSpan.FromSeconds(2);
        var first = Assert.Single(Tick());
        Assert.True(headless.KeeperOf(first)!.Value.Deaf);
        var second = Assert.Single(Tick());
        Assert.NotEqual(first, second);
        Assert.Empty(Tick());
        Assert.Equal(2, lines.Count(l => l.Contains("[keeper-deaf]", StringComparison.Ordinal) && l.Contains("nothing is ended", StringComparison.Ordinal)));

        asking = true;
        Assert.Equal(2, Tick().Count);
        Assert.All(sessions, s => Assert.False(headless.KeeperOf(s)!.Value.Deaf));
        (heard, asking) = (now, false);
        Assert.Empty(Tick());
        Assert.All(channels, c => Assert.Empty(c.Sent));
        Assert.All(requests, r => Assert.True(Store()!.Launch(r)!.Registered));
    }

    // #8646: a tool call running for DeafAfter writes nothing to the transcript, so its turn is not reported deaf; once it ends unheard, it is.
    [Fact]
    public async Task A_keeper_whose_agent_runs_one_long_tool_call_is_not_reported_deaf()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var lines = new List<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, clock: () => now, log: lines.Add)
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        var request = (await Named(headless)).Key;
        var session = Store()!.Launch(request)!.Session!;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(request, channel, "1.0.1");
        var (heard, tool) = (now, true);
        var opened = now.ToString("O");
        IReadOnlyList<string> Tick()
        {
            headless.Channels.Report(channel, KeeperChannelsTests.Turn(request, "acp-turn-1", opened), now);
            return headless.KeepersChanged("1.0.1", _ => (heard, false, tool, true));
        }

        Assert.Single(Tick());
        now += HeadlessLauncher.DeafAfter + TimeSpan.FromMinutes(5);
        Assert.Empty(Tick());
        Assert.False(headless.KeeperOf(session)!.Value.Deaf);
        Assert.DoesNotContain(lines, l => l.Contains("[keeper-deaf]", StringComparison.Ordinal));
        tool = false;
        Assert.Single(Tick());
        Assert.True(headless.KeeperOf(session)!.Value.Deaf);
    }

    // Copilot on #8643: silence counts only from when the turn opened, and a failed transcript read neither starts nor clears a deaf episode.
    [Fact]
    public async Task A_keeper_is_deaf_only_once_its_turn_and_its_agents_silence_are_both_old_and_its_transcript_was_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, clock: () => now, log: _ => { })
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        var request = (await Named(headless)).Key;
        var session = Store()!.Launch(request)!.Session!;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(request, channel, "1.0.1");
        var (heard, read, unseen) = (now - TimeSpan.FromMinutes(30), true, false);
        var opened = now.ToString("O");
        bool Deaf()
        {
            headless.Channels.Report(channel, KeeperChannelsTests.Turn(request, "acp-turn-1", opened), now);
            headless.KeepersChanged("1.0.1", _ => unseen ? null : (heard, false, false, read));
            return headless.KeeperOf(session)!.Value.Deaf;
        }

        Assert.False(Deaf());
        now += HeadlessLauncher.DeafAfter - TimeSpan.FromSeconds(1);
        Assert.False(Deaf());
        read = false;
        now += TimeSpan.FromSeconds(2);
        Assert.False(Deaf());
        read = true;
        Assert.True(Deaf());
        read = false;
        Assert.True(Deaf());
        // 7HfpMf: no observation at all is not hearing the agent either.
        (read, unseen) = (true, true);
        Assert.True(Deaf());
    }

    // Copilot on #8643: with no event heard yet, silence runs from when the turn opened, so a shown change cannot postpone it.
    [Fact]
    public async Task A_keeper_whose_agent_was_never_heard_is_deaf_from_when_its_turn_opened()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, clock: () => now, log: _ => { })
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        var request = (await Named(headless)).Key;
        var session = Store()!.Launch(request)!.Session!;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(request, channel, "1.0.1");
        var opened = now.ToString("O");
        bool Deaf()
        {
            headless.Channels.Report(channel, KeeperChannelsTests.Turn(request, "acp-turn-1", opened), now);
            headless.KeepersChanged("1.0.1", _ => (null, false, false, true));
            return headless.KeeperOf(session)!.Value.Deaf;
        }

        Assert.False(Deaf());
        now += HeadlessLauncher.DeafAfter - TimeSpan.FromSeconds(1);
        Assert.False(Deaf());
        now += TimeSpan.FromSeconds(2);
        Assert.True(Deaf());
        Assert.Empty(channel.Sent);
    }

    // Copilot on #8626: a keeper suspended and asked to end stays connected until it exits; its row keeps its release meanwhile.
    [Fact]
    public async Task A_suspended_keeper_still_connected_keeps_its_release_shown()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var older = (await Named(headless)).Key;
        var session = Store()!.Launch(older)!.Session!;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(older, channel, "1.0.0");
        Assert.Equal([session], headless.KeepersChanged("1.0.1"));

        Assert.True((await headless.SuspendForUpdateAsync())!.Complete);
        Assert.True(Store()!.Launch(older)!.Suspended);
        Assert.Empty(headless.KeepersChanged("1.0.1"));
        Assert.Equal(new SessionKeeper("1.0.0", true), headless.KeeperOf(session));
        channel.Closing.SetResult();
        Assert.Equal([session], headless.KeepersChanged("1.0.1"));
    }

    // Q2 GPT on #8626: an update's suspension taken while a refresh still waits for its keeper names that keeper among those to end, so its
    // stop given back (complete, or abandoned because a keeper was not reached) resumes the refreshed session only once its keeper has exited.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_update_given_back_waits_for_a_pending_refreshs_keeper_before_resuming(bool abandoned)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var running = true;
        var headless = Open(alive: _ => Volatile.Read(ref running));
        var refreshing = (await Named(headless)).Key;
        headless.Channels.Registered(refreshing, new KeeperChannelsTests.Chan(), "1.0.0");
        Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.True(Store()!.Launch(refreshing)!.Suspended);
        if (abandoned) { headless.Channels.Registered((await Named(headless)).Key, new KeeperChannelsTests.Chan { Fails = new IOException("pipe broken") }, "1.0.1"); }

        var suspension = (await headless.SuspendForUpdateAsync())!;
        Assert.Equal(!abandoned, suspension.Complete);
        Assert.Equal(abandoned ? 2 : 1, suspension.Ended.Count);
        var given = headless.KeepersEndedAsync(suspension.Ended, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(given.IsCompleted);
        Volatile.Write(ref running, false);
        await given;
        var resumed = new List<Guid>();
        Assert.Null(await headless.RefreshAsync("1.0.1", (k, _) => { resumed.Add(k); return Task.CompletedTask; }, CancellationToken.None));
        Assert.Empty(resumed);
    }

    // #8697 thread: a pending refresh of a keeper with no process identity has no process to wait for, so an update is not taken while its
    // channel is open (the given-back bulk resume would start its session beside the old keeper); it is taken once that channel has closed.
    [Fact]
    public async Task An_update_waits_while_a_pending_refreshs_keeper_without_an_identity_is_connected()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open(alive: _ => true);
        var key = Guid.NewGuid();
        var launching = headless.LaunchAsync(Start(key), CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Null(headless.Launch()!.Register(key, nonce, "legacy"));
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, "legacy", session));
        headless.Committed(key, session);
        await launching;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel, "1.0.0");
        Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.True(Store()!.Launch(key)!.Suspended);

        Assert.Null(await headless.SuspendForUpdateAsync());
        channel.Closing.SetResult();
        var suspension = (await headless.SuspendForUpdateAsync())!;
        Assert.True(suspension.Complete);
        Assert.Empty(suspension.Ended);
    }

    // Ha3GQ: a keeper whose spawn settings were never kept could not be resumed, so a refresh leaves it running rather than ending it.
    [Fact]
    public async Task A_refresh_leaves_a_keeper_whose_spawn_settings_were_not_kept()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var key = (await Named(headless)).Key;
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel, "1.0.0");
        File.Delete(Path.Combine(root, "launches", key.ToString("N") + ".json"));

        Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => throw new InvalidOperationException("resumed"), CancellationToken.None));
        Assert.Empty(channel.Sent);
        Assert.True(Store()!.Launch(key)!.Registered);
    }

    // Ha3Ek: a refresh holds the session's delivery claim from its suspension to its resume, so a person's end meanwhile is busy (not
    // satisfied by the refreshed keeper's exit and then undone); a session whose claim is already held is not refreshed.
    [Fact]
    public async Task A_refresh_holds_the_sessions_claim_through_its_resume_and_skips_a_claimed_session()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var gate = new DeliveryGate();
        var headless = Open(gate: gate);
        var (key, session, _) = await Named(headless);
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel, "1.0.0");
        var person = Guid.NewGuid();
        Assert.True(gate.TryClaim(session, person));

        Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => throw new InvalidOperationException("resumed"), CancellationToken.None));
        Assert.Empty(channel.Sent);
        gate.Release(session, person);

        bool? endable = null;
        Assert.Equal(key, await headless.RefreshAsync("1.0.1", (_, _) =>
        {
            endable = gate.TryClaim(session, person);
            if (endable == true) { gate.Release(session, person); }
            return Task.CompletedTask;
        }, CancellationToken.None));
        Assert.False(endable);
        Assert.True(gate.TryClaim(session, person));
    }

    // Ha3Ek with #8626's later-tick resume: the claim is held on every tick the refreshed keeper takes to exit and released once the
    // session resumes; an update that takes the pending refresh over releases it too.
    [Fact]
    public async Task A_refresh_holds_the_sessions_claim_across_ticks_until_it_resumes_or_an_update_takes_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var running = true;
        var gate = new DeliveryGate();
        var headless = Open(alive: _ => Volatile.Read(ref running), gate: gate);
        var (key, session, _) = await Named(headless);
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.0");
        var person = Guid.NewGuid();
        Task<Guid?> Tick() => headless.RefreshAsync("1.0.1", (_, _) => Task.CompletedTask, CancellationToken.None);

        Assert.Null(await Tick());
        Assert.False(gate.TryClaim(session, person));
        Assert.Null(await Tick());
        Assert.False(gate.TryClaim(session, person));
        Volatile.Write(ref running, false);
        Assert.Equal(key, await Tick());
        Assert.True(gate.TryClaim(session, person));
        gate.Release(session, person);
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.1");

        Volatile.Write(ref running, true);
        var (other, otherSession, _) = await Named(headless);
        headless.Channels.Registered(other, new KeeperChannelsTests.Chan(), "1.0.0");
        Assert.Null(await Tick());
        Assert.False(gate.TryClaim(otherSession, person));
        Assert.NotNull(await headless.SuspendForUpdateAsync());
        Assert.True(gate.TryClaim(otherSession, person));
    }

    // Q2 (#8622): a person's end that came first asked the keeper to end under the claim and let it go; the keeper, still connected while it
    // exits, is not refreshed, so the session it ended is never resumed. A reconnect is refreshed again.
    [Fact]
    public async Task A_refresh_leaves_a_keeper_a_persons_end_already_asked_to_end()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var gate = new DeliveryGate();
        var headless = Open(gate: gate);
        var (key, session, _) = await Named(headless);
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel, "1.0.0");
        var person = Guid.NewGuid();
        Assert.True(gate.TryClaim(session, person));
        Assert.True(await headless.Channels.EndAsync(session, CancellationToken.None));
        gate.Release(session, person);

        Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => throw new InvalidOperationException("resumed"), CancellationToken.None));
        Assert.Equal(["keeper.end"], channel.Sent);
        Assert.True(Store()!.Launch(key)!.Registered);

        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.0");
        Assert.Equal(key, await headless.RefreshAsync("1.0.1", (_, _) => Task.CompletedTask, CancellationToken.None));
    }

    // Q2 R9 (#8622): a person's end that lands after the refresh captured its candidate and before it claims, and whose keeper then closed
    // normally (forgetting the connection and its ending mark), is still never resumed: the candidate is checked live under the claim.
    [Fact]
    public async Task A_refresh_leaves_a_candidate_a_persons_end_closed_before_the_claim()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var gate = new DeliveryGate();
        var armed = false;
        HeadlessLauncher? headless = null;
        KeeperChannelsTests.Chan? channel = null;
        string? session = null;
        // The clock is read after the refresh captured its older keepers and before it claims; the person's end runs there.
        headless = Open(gate: gate, clock: () =>
        {
            if (armed)
            {
                armed = false;
                var person = Guid.NewGuid();
                Assert.True(gate.TryClaim(session!, person));
                Assert.True(headless!.Channels.EndAsync(session!, CancellationToken.None).GetAwaiter().GetResult());
                channel!.Closing.SetResult();
                gate.Release(session!, person);
            }
            return DateTimeOffset.UtcNow;
        });
        var (key, named, _) = await Named(headless);
        session = named;
        channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel, "1.0.0");
        armed = true;

        Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => throw new InvalidOperationException("resumed"), CancellationToken.None));
        Assert.False(armed);
        Assert.Equal(["keeper.end"], channel.Sent);
        Assert.True(Store()!.Launch(key)!.Registered);
    }

    // #9368: a refresh that throws while ending (here cancelled while its keeper is still up) gives up its ownership, so the suspended launch
    // is resumed as any other rather than held until the host restarts.
    [Fact]
    public async Task A_cancelled_resume_of_an_ended_keeper_leaves_its_launch_to_the_next_resume()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open(alive: _ => false);
        var key = (await Named(headless)).Key;
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.0");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => headless.RefreshAsync("1.0.1", (_, ct) => throw new OperationCanceledException(ct), new CancellationToken(true)));
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.Contains(headless.Suspended(), s => s.Key == key);
        // 7HfKJS: the cancelled resume gave the launch up, so no later tick resumes it behind a bulk resume's back.
        var resumed = 0;
        Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => { resumed++; return Task.CompletedTask; }, CancellationToken.None));
        Assert.Equal(0, resumed);
    }

    // #9368: a refreshed keeper that never exits is not reported refreshed; the launch stays the refresh's until the next host start.
    [Fact]
    public async Task A_refresh_whose_keeper_never_exits_is_not_reported_refreshed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        var headless = Open(alive: _ => true, clock: () => now += TimeSpan.FromSeconds(20));
        var key = (await Named(headless)).Key;
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.0");

        Assert.Null(await headless.RefreshAsync("1.0.1", (_, _) => throw new InvalidOperationException("resumed"), CancellationToken.None));
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.DoesNotContain(headless.Suspended(), s => s.Key == key);
    }

    // Ha3Fr: an update's hold never suspends a refresh's replacement keeper, registered but not yet named; its naming then goes through.
    [Fact]
    public async Task An_update_hold_leaves_a_refreshs_replacement_to_name_its_session()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (key, session, _) = await Named(headless);
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.0");
        var count = spawned.Count;
        var named = new TaskCompletionSource<string?>();
        var refresh = headless.RefreshAsync("1.0.1", async (k, ct) => named.SetResult(await headless.ResumeAsync(Start(k), session, ct)), CancellationToken.None);
        await Until(() => spawned.Count > count);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, nonce, Keeper));
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.1");

        using (await headless.HoldTurnsAsync(TimeSpan.FromMinutes(10))) { Assert.False(Store()!.Launch(key)!.Suspended); }
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Null(await named.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(key, await refresh);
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
