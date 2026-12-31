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
public sealed partial class HeadlessLauncherTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "headless-" + Guid.NewGuid().ToString("N"));
    readonly List<(HeadlessStart Start, IReadOnlyList<string> Arguments)> spawned = [];
    static readonly KeeperProcess Keeper = new(4242, DateTimeOffset.UtcNow.AddSeconds(-1));
    InboxStore? store;
    bool on = true;
    string? account = "acct";

    public void Dispose() { store?.Dispose(); if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    DateTimeOffset? storeNow;
    InboxStore? Store() => account is null ? null : store ??= InboxStore.Open(root, account, () => storeNow ?? DateTimeOffset.UtcNow);

    HeadlessLauncher Open(TimeSpan? wait = null, Func<KeeperProcess, bool>? alive = null, Func<int, AgentBridge.Local.ProcessAncestry>? ancestry = null,
        Func<KeeperProcess>? starts = null, bool composed = true, Func<DateTimeOffset>? clock = null, Func<KeeperProcess, bool?>? exited = null, DeliveryGate? gate = null, Func<KeeperProcess, bool>? gone = null) => Watch(new(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
        (start, arguments) => { spawned.Add((start, arguments)); return starts?.Invoke() ?? Keeper; }, clock: clock, alive: alive, ancestry: ancestry, exited: exited, log: logged.Enqueue, gone: gone)
    { CommitWait = wait ?? TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10), Gate = gate }, composed);

    readonly System.Collections.Concurrent.ConcurrentQueue<string> logged = new();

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

    // #8288 row 11: a launch's attachments are held with its first prompt (an empty prompt too); an inbox side that takes none, or a claim
    // the attachments fail, refuses the launch by name before a keeper is started.
    [Fact]
    public async Task A_launchs_attachments_are_held_with_its_first_prompt_or_it_is_refused_before_a_keeper_starts()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var key = Guid.NewGuid();
        var start = Start(key) with { Request = Start(key).Request with { Prompt = null, Attachments = [new() { Id = "a1" }] } };

        Assert.Equal((LaunchOutcome.Refused, "headless copilot can't take attachments yet"),
            (await headless.LaunchAsync(start, CancellationToken.None)) is var off ? (off.Outcome, off.Reason) : default);
        string? why = "one of the attachments is not on this machine";
        var asked = new List<(Guid, string, string, string)>();
        headless.HoldAttachedFirstPrompt = (request, prompt, peer, refs) => { asked.Add((request, prompt, peer, refs.Single().Id)); return why; };
        Assert.Equal((LaunchOutcome.Refused, why), (await headless.LaunchAsync(start, CancellationToken.None)) is var bad ? (bad.Outcome, bad.Reason) : default);
        Assert.Empty(spawned);

        why = null;
        var launching = headless.LaunchAsync(start, CancellationToken.None);
        Assert.Single(spawned);
        Assert.False(launching.IsCompleted);
        Assert.Equal([(key, "", "phone", "a1"), (key, "", "phone", "a1")], asked);
        Assert.Empty(held); // never held as a text-only prompt
    }

    HeadlessLauncher Watch(HeadlessLauncher headless, bool bind = true)
    {
        if (!bind) { return headless; }
        headless.HoldFirstPrompt = (request, prompt, peer) => { held.Enqueue((request, prompt, peer)); return holds; };
        headless.DeliverFirstPrompt = (request, session, _) => { delivered.Enqueue((request, session)); return Task.CompletedTask; };
        return headless;
    }

    static string Value(IReadOnlyList<string> arguments, string flag) => arguments[arguments.ToList().IndexOf(flag) + 1];

    async Task<(Guid Key, Guid Nonce, Task<LaunchResult> Launching)> Begin(HeadlessLauncher headless, KeeperProcess? keeper = null)
    {
        var key = Guid.NewGuid();
        var launching = headless.LaunchAsync(Start(key), CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, nonce, keeper ?? Keeper));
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
        var launching = headless.LaunchAsync(Start(key) with { Effort = "high", Context = "long_context" }, CancellationToken.None);
        var (start, arguments) = Assert.Single(spawned);
        Assert.Equal(("pat", key.ToString("D"), @"C:\work", "allowAll", "gpt-6.1-sol"),
            (start.Environment["COPILOT_GITHUB_TOKEN"], Value(arguments, "--request"), Value(arguments, "--cwd"), Value(arguments, "--permissions"), Value(arguments, "--model")));
        Assert.Equal(("high", "long_context"), (Value(arguments, "--effort"), Value(arguments, "--context")));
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

    // #9757 CCR: Ask runs headless only while the host takes a person's answer to a permission prompt (permissions.remoteApproval),
    // re-read each time; with it off, or never wired, the launch side treats this path as one that cannot answer.
    [Fact]
    public void Answering_permissions_follows_whether_the_host_takes_the_answers()
    {
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }));
        Assert.False(headless.AnswersPermissions);
        var approves = false;
        headless.ApprovesPermissions = () => approves;
        Assert.False(headless.AnswersPermissions);
        approves = true;
        Assert.True(headless.AnswersPermissions);
        approves = false;
        Assert.False(headless.AnswersPermissions);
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

    // #9855 P1(b): a host restart while a resumed keeper loads its session. A Loading row whose keeper has exited is given up (resume-failed,
    // the session's error raised); one whose keeper still runs is left loading for it to name its session.
    [Fact]
    public async Task After_a_restart_a_loading_resume_whose_keeper_exited_is_given_up_and_a_live_one_is_kept()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var (gone, goneSession) = await Suspended(headless);
        var (live, _) = await Suspended(headless);
        var dead = new KeeperProcess(4343, DateTimeOffset.UtcNow.AddSeconds(-1));
        foreach (var (key, keeper) in new[] { (gone, dead), (live, Keeper) })
        {
            var n = Guid.NewGuid();
            Assert.True(Store()!.Resume(key, n));
            Assert.Null(Store()!.Register(key, n, keeper.Identity));
            Assert.True(Store()!.Launch(key)!.Loading);
        }
        store!.Dispose();
        store = null;

        var failed = new List<(string, string)>();
        var restarted = new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, alive: k => k != dead)
        { SweepDelay = () => Task.CompletedTask };
        restarted.ResumeFailed = (s, why) => { lock (failed) { failed.Add((s, why)); } };
        restarted.Recover();

        Assert.True(SpinWait.SpinUntil(() => Store()!.Launch(gone) is { ResumeFailed: true }, TimeSpan.FromSeconds(10)));
        Assert.True(SpinWait.SpinUntil(() => { lock (failed) { return failed.Count == 1; } }, TimeSpan.FromSeconds(5)));
        Assert.Equal(goneSession, failed[0].Item1);
        Assert.True(Store()!.Launch(live)!.Loading);
    }

    // #9855 P1(a): an update never stops over a keeper still loading a resumed session (it is not connected as registered, so it would
    // otherwise be skipped and the stop reported complete).
    [Fact]
    public async Task An_update_waits_for_a_keeper_still_loading_a_resumed_session()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open(alive: _ => true);
        var (key, _) = await Suspended(headless);
        var n = Guid.NewGuid();
        Assert.True(Store()!.Resume(key, n));
        Assert.Null(Store()!.Register(key, n, Keeper.Identity));

        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync());
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Assert.True(Store()!.Launch(key)!.Loading);
    }

    // #9855 review: a keeper this host cannot read (not alive to Open, not proven gone) still holds an update.
    [Fact]
    public async Task An_update_waits_for_a_loading_keeper_it_cannot_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var readable = true;
        var headless = Open(alive: _ => readable, gone: _ => false);
        var (key, _) = await Suspended(headless);
        var n = Guid.NewGuid();
        Assert.True(Store()!.Resume(key, n));
        Assert.Null(Store()!.Register(key, n, Keeper.Identity));
        readable = false;

        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.HoldTurnsAsync(TimeSpan.Zero));
        Assert.True(Store()!.Launch(key)!.Loading);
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

    // #10076 (owner P1): a session whose keeper an update, a crash or a reboot ended is reopened from the launch that named it, with that
    [Fact]
    public async Task A_session_whose_keeper_is_proven_gone_is_reopened_once_under_a_new_launch()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var launcher = Open();
        var (key, _, launching) = await Begin(launcher);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(launcher.Launch()!.CommitSession(key, Keeper.Identity, session));
        launcher.Committed(key, session);
        Assert.Equal(session, (await launching).Session);

        Assert.Equal((null, "live"), Open(alive: _ => true, gone: _ => false).Reopenable(session));
        Assert.Equal((null, "keeper-unknown"), Open(gone: _ => false).Reopenable(session));
        Assert.Equal((null, "not-headless"), Open(gone: _ => true).Reopenable(Guid.NewGuid().ToString("D")));
        var headless = Open(gone: _ => true);
        var (kept, why) = headless.Reopenable(session);
        Assert.Null(why);
        Assert.Equal(new HeadlessSuspended(key, session, @"C:\work", "gpt-6.1-sol", true, 0), kept);

        var reopened = Guid.NewGuid();
        Assert.Equal("stale-source", headless.Reopen(reopened, kept! with { Key = Guid.NewGuid() }));
        // #10078 review: the source's own request as the new key is refused, its spawn settings left as they were.
        Assert.Equal("known-request", headless.Reopen(key, kept!));
        Assert.Equal((kept, (string?)null), headless.Reopenable(session));
        Assert.Null(headless.Reopen(reopened, kept!));
        Assert.True(Store()!.Launch(reopened)!.Suspended);
        Assert.True(Store()!.Launch(key)!.GivenUp);
        Assert.Equal((reopened, InputOwner.Inbox), (Store()!.LaunchOf(session), Store()!.OwnerOf(session)));
        Assert.Equal(kept with { Key = reopened }, Assert.Single(headless.Suspended()));
        Assert.False(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
        // Its ended launch is no longer its source: a second resume is not adopted from it again.
        Assert.Equal("stale-source", headless.Reopen(Guid.NewGuid(), kept));
        // #10372 review (PRRT_kwDOVZt1Uc7Jvzvx): the adoption left unfinished (refused before its keeper spawned, or cut off by a restart)
        // is the source a live retry takes over, even after a restart, but only while no keeper it started can still be running.
        var restarted = Open(gone: _ => true);
        Assert.Equal((kept with { Key = reopened }, (string?)null), restarted.Reopenable(session));
        _ = restarted.ResumeAsync(Start(reopened), session, CancellationToken.None);
        Assert.Equal((null, "resuming"), restarted.Reopenable(session));
        Assert.True(Store()!.Launch(reopened)!.Suspended);
        Assert.Equal((null, "live"), Open(alive: _ => true, gone: _ => false).Reopenable(session));
        Assert.Equal((null, "keeper-unknown"), Open(gone: _ => false).Reopenable(session));
        var spawn = Path.Combine(root, "launches", reopened.ToString("N") + ".json");
        var marked = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(spawn))!;
        Assert.Equal(Keeper.Identity, marked["keeper"]!.GetValue<string>());
        marked["keeper"] = "";
        File.WriteAllText(spawn, marked.ToJsonString());
        Assert.Equal((null, "keeper-unknown"), Open(gone: _ => true).Reopenable(session));
        marked["keeper"] = Keeper.Identity;
        File.WriteAllText(spawn, marked.ToJsonString());
        var later = Open(gone: _ => true);
        var retried = Guid.NewGuid();
        Assert.Null(later.Reopen(retried, kept with { Key = reopened }));
        Assert.True(Store()!.Launch(retried)!.Suspended);
        Assert.True(Store()!.Launch(reopened)!.GivenUp);
        Assert.Equal(kept with { Key = retried }, Assert.Single(later.Suspended()));
        // #10372 review (PRRT_kwDOVZt1Uc7Jxzv5): a spawn file that cannot be read at the spawn is not marked, so no keeper is started
        // (one started unmarked would read after a restart as none, and be taken over while it may run).
        var count = spawned.Count;
        using (new FileStream(Path.Combine(root, "launches", retried.ToString("N") + ".json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal((null, "keeper-unknown"), Open(gone: _ => true).Reopenable(session));
            Assert.NotNull(await later.ResumeAsync(Start(retried), session, CancellationToken.None));
        }
        Assert.Equal(count, spawned.Count);
    }

    // #10078 review (P1): a holder that appeared after the caller's check is read again in the adoption, last before it commits; it refuses
    [Fact]
    public async Task A_reopen_whose_session_is_held_at_the_adoption_leaves_its_ended_launch_reopenable()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var launcher = Open();
        var (key, _, launching) = await Begin(launcher);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(launcher.Launch()!.CommitSession(key, Keeper.Identity, session));
        launcher.Committed(key, session);
        Assert.Equal(session, (await launching).Session);
        var headless = Open(gone: _ => true);
        var (kept, _) = headless.Reopenable(session);

        var reopened = Guid.NewGuid();
        Assert.Equal("it is running again", headless.Reopen(reopened, kept!, () => "it is running again"));
        Assert.Null(Store()!.Launch(reopened));
        Assert.False(Store()!.Launch(key)!.GivenUp);
        Assert.True(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
        Assert.False(File.Exists(Path.Combine(root, "launches", reopened.ToString("N") + ".json")));
        Assert.Equal((kept, (string?)null), headless.Reopenable(session));
        Assert.Null(headless.Reopen(reopened, kept!, () => null));
        Assert.True(Store()!.Launch(reopened)!.Suspended);
    }

    // #10078 review (P1): a resume's holder (HeadlessStart.Holder), in the store's resume or at the keeper's spawn, starts no keeper and gives
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_resume_whose_session_is_held_stays_suspended_and_is_not_given_up(int heldAtRead)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        var failed = new List<string>();
        var headless = Open();
        headless.ResumeFailed = (s, _) => failed.Add(s);
        var spawns = spawned.Count;
        var reads = 0;

        var why = await headless.ResumeAsync(Start(key) with { Holder = () => ++reads >= heldAtRead ? "held by pid 7300" : null }, session, CancellationToken.None);
        Assert.Equal("held by pid 7300", why);
        Assert.Equal(heldAtRead, reads);
        Assert.Equal(spawns, spawned.Count);
        Assert.Empty(failed);
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.Equal(key, Assert.Single(headless.Suspended()).Key);
    }

    // #10078 review (P1, r5059932119): a stale slot proof (HeadlessStart.StillFresh) at a resume's spawn starts no keeper and gives nothing up:
    [Fact]
    public async Task A_resume_whose_slot_proof_went_stale_stays_suspended_and_is_not_given_up()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        var failed = new List<string>();
        var headless = Open();
        headless.ResumeFailed = (s, _) => failed.Add(s);
        var spawns = spawned.Count;
        var why = await headless.ResumeAsync(Start(key) with { StillFresh = () => "refused: the source's slot went stale" }, session, CancellationToken.None);
        Assert.Equal("refused: the source's slot went stale", why);
        Assert.Equal(spawns, spawned.Count);
        Assert.Empty(failed);
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.Equal(key, Assert.Single(headless.Suspended()).Key);
    }

    [Fact]
    public async Task A_resume_whose_slot_proof_goes_stale_at_its_spawn_stays_suspended()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        var headless = Open();
        int reads = 0, fresh = 0;
        var first = headless.ResumeAsync(Start(key) with { StillFresh = () => { ++fresh; return null; } }, session, CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, nonce, Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Null(await first);
        (key, session) = await Suspended(Open());
        headless = Open();
        var spawns = spawned.Count;
        Assert.Equal("stale at spawn", await headless.ResumeAsync(Start(key) with { StillFresh = () => ++reads >= fresh ? "stale at spawn" : null }, session, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(spawns, spawned.Count);
        Assert.True(Store()!.Launch(key)!.Suspended);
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

    // #10078 review (P1, r5060660530): a second resume of a launch already starting leaves the first alone; it gives nothing up.
    [Fact]
    public async Task A_second_resume_of_a_starting_launch_gives_nothing_up()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        var failed = new List<string>();
        var headless = Open();
        headless.ResumeFailed = (s, _) => failed.Add(s);

        var resuming = headless.ResumeAsync(Start(key), session, CancellationToken.None);
        var nonce = Guid.Parse(Value(spawned[^1].Arguments, "--nonce"));
        Assert.Equal(IHeadlessLauncher.AlreadyStarting, await headless.ResumeAsync(Start(key), session, CancellationToken.None));
        Assert.Empty(failed);
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        Assert.True(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, nonce, Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Null(await resuming);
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

    // #10078 review (P1): a resume cancelled at its spawn (the lower Spawn turns the cancellation into false) is not given up: it throws,
    [Fact]
    public async Task A_resume_cancelled_at_its_spawn_stays_suspended()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (key, session) = await Suspended(Open());
        var failed = new List<(string, string)>();
        using var cts = new CancellationTokenSource();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { cts.Cancel(); throw new OperationCanceledException(cts.Token); }, alive: _ => false)
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        headless.ResumeFailed = (s, why) => failed.Add((s, why));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => headless.ResumeAsync(Start(key), session, cts.Token));
        Assert.Empty(failed);
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        Assert.True(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
    }

    // #10271 review (P1): a retried resume whose keeper ends before loading is not given up: the row stays suspended (its nonce turned
    // over), the spawn settings are kept, no error is raised, and the failure comes back with RetryPrefix for the next pass.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_retried_resume_whose_keeper_ends_stays_suspended()
    {
        var (key, session) = await Suspended(Open());
        var failed = new List<(string, string)>();
        var lines = new List<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Add, alive: _ => false)
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });
        headless.ResumeFailed = (s, why) => failed.Add((s, why));

        var why = await headless.ResumeAsync(Start(key) with { Retry = true }, session, CancellationToken.None);
        Assert.StartsWith(HeadlessStart.RetryPrefix, why, StringComparison.Ordinal);
        Assert.Empty(failed);
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        Assert.DoesNotContain(lines, l => l.StartsWith(AgentBridge.Inbox.Keeper.KeeperServe.ResumeFailedCode, StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
    }

    // #10271 review (P1): a retried resume whose still-loading keeper cannot be ended leaves its row as it is and is not retried, so no
    // second keeper loads the same session beside the live one.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_retried_resume_whose_keeper_cannot_be_ended_is_left_as_it_is()
    {
        var (key, session) = await Suspended(Open());
        var failed = new List<(string, string)>();
        Guid? nonce = null;
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); nonce = Store()!.Launch(key)!.Nonce; return Keeper; },
            alive: _ => true, terminate: _ => false)
        { KeeperCheck = TimeSpan.FromMilliseconds(10), ResumeWait = TimeSpan.FromMilliseconds(100) });
        headless.ResumeFailed = (s, why) => failed.Add((s, why));

        var why = await headless.ResumeAsync(Start(key) with { Retry = true }, session, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(why!.StartsWith(HeadlessStart.RetryPrefix, StringComparison.Ordinal), why);
        Assert.Empty(failed);
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        Assert.NotNull(nonce);
        Assert.Equal(nonce, Store()!.Launch(key)!.Nonce);
    }

    // #10271 review (P1): ending a keeper only starts its termination, and a keeper that cannot be read is not known to be gone, so a
    // retried resume is held (row as it is, no retry) until the keeper is proven exited; once it is, the resume is retried.
    [WindowsTheory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    public async Task A_retried_resume_is_held_until_its_keeper_is_proven_exited(bool running, bool exits, bool retried)
    {
        var (key, session) = await Suspended(Open());
        Guid? nonce = null;
        var ended = false;
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { nonce = Store()!.Launch(key)!.Nonce; return Keeper; },
            alive: _ => running && !ended, terminate: _ => ended = true, gone: _ => exits && ended)
        { KeeperCheck = TimeSpan.FromMilliseconds(10), ResumeWait = TimeSpan.FromMilliseconds(100) });

        var why = await headless.ResumeAsync(Start(key) with { Retry = true }, session, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(retried, why!.StartsWith(HeadlessStart.RetryPrefix, StringComparison.Ordinal));
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        Assert.Equal(retried, nonce != Store()!.Launch(key)!.Nonce);
    }

    // #10271 review r5082180867: a loading recovery run while a retried resume's registered keeper exits does not fail the row the retry still owns.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_retried_resume_keeps_its_row_from_recovery_while_its_keeper_exits()
    {
        var (key, session) = await Suspended(Open());
        Guid nonce = default;
        var ended = false;
        Task<LaunchResult>? recovery = null;
        HeadlessLauncher headless = null!;
        headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { nonce = Store()!.Launch(key)!.Nonce; return Keeper; }, alive: _ => !ended, gone: _ => ended,
            terminate: _ => { Assert.Null(Store()!.Register(key, nonce, Keeper.Identity)); ended = true; recovery = headless.LaunchAsync(Reopen(key, session), CancellationToken.None); return true; })
        { KeeperCheck = TimeSpan.FromMilliseconds(10), ResumeWait = TimeSpan.FromMilliseconds(100) });

        var why = await headless.ResumeAsync(Start(key) with { Retry = true }, session, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(LaunchOutcome.Failed, (await recovery!.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
        Assert.StartsWith(HeadlessStart.RetryPrefix, why, StringComparison.Ordinal);
        Assert.Equal((true, false), (Store()!.Launch(key)!.Suspended, Store()!.Launch(key)!.ResumeFailed));
        Assert.True(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
    }

    // #10271 review: a new resume clears the previous attempt's abandoned mark, so its commit is not refused as given up.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_new_resume_clears_the_earlier_abandoned_mark()
    {
        var (key, session) = await Suspended(Open());
        var spawns = 0;
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => ++spawns == 1 ? Keeper : throw new IOException("spawn"), alive: _ => false)
        { KeeperCheck = TimeSpan.FromMilliseconds(10) });

        await headless.ResumeAsync(Start(key) with { Retry = true }, session, CancellationToken.None);
        await headless.ResumeAsync(Start(key) with { Retry = true }, session, CancellationToken.None);
        Assert.Equal(2, spawns);
        Assert.Null(headless.CommitClaimed(key, () => null));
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

    // #9046 review (Q19 P1): a keeper's report that it is between turns can be up to a poll old, and the runtime may start a turn of its own
    // that no receipt shows; keeper.end ends the keeper unconditionally. So work in flight holds an update however long its keeper has said
    // it is between turns, and no keeper.end is sent; the log names the session holding the update and why. (A keeper-side conditional end
    // that could let such work go is #9046's follow-up issue.)
    [Fact]
    public async Task Work_in_flight_holds_an_update_however_long_its_keeper_says_it_is_between_turns()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = DateTimeOffset.UtcNow;
        storeNow = now;
        var lines = new List<string>();
        var headless = Watch(new(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe", (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, clock: () => now, log: lines.Add)
            { CommitWait = TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10) }, true);
        var (key, session, channel) = await Named(headless);
        Turn(session);
        void Report(string? turn) => Assert.NotNull(headless.Channels.Report(channel, KeeperChannelsTests.Turn(key, turn), now));

        Report("t1");
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync());
        Assert.Contains(lines, l => l.Contains($"headless session {session[..8]} is in a turn (open since"));
        // An open turn its keeper stopped confirming is not said to be running: the log says it was last reported and is unconfirmed.
        storeNow = now = now.Add(AgentBridge.Inbox.Keeper.KeeperTurnReport.Stale + TimeSpan.FromSeconds(1));
        lines.Clear();
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync());
        Assert.Contains(lines, l => l.Contains($"headless session {session[..8]} last reported a turn open since") && l.Contains("and has since stopped confirming its state"));
        Assert.DoesNotContain(lines, l => l.Contains("is in a turn"));
        storeNow = now = now.AddHours(9);
        for (var i = 0; i < 6; i++) { Report(null); now = now.Add(AgentBridge.Inbox.Keeper.KeeperTurnReport.Refresh); } // cached idle, sampled every Refresh
        Report(null);
        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync());
        Assert.Contains(lines, l => l.Contains($"headless session {session[..8]} has work in flight its keeper has not reported finished"));
        Assert.False(Store()!.Launch(key)!.Suspended);
        Assert.Empty(channel.Sent);
    }
    // #8864: a person's update waits out a turn up to its bound, holding each keeper already between turns so no new turn starts there, and
    // never cuts one. Past the bound the stop is refused and the holds are kept for its retry, which adopts them (so sessions that are never
    // all idle at once still drain); ones no retry adopts within CarryHolds are given back. A turn that ends in time lets it go on.
    [Fact]
    public async Task A_persons_update_holds_idle_keepers_while_a_turn_finishes_and_keeps_them_for_its_retry_past_the_bound()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var now = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        var reads = 0;
        var headless = Open(clock: () => { Interlocked.Increment(ref reads); return now; });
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
        // #10374: within MaxHeld across both tries (AutoTurnWait), so the carried hold is the retry's to adopt.
        // #10449: host.status is pushed on each change of the wait, once as it starts and once as it ends, not on each check.
        var shown = new List<(int, DateTimeOffset)?>();
        headless.TurnWaitingChanged += () => shown.Add(headless.TurnWaiting);
        var waiting = headless.HoldTurnsAsync(TimeSpan.FromMinutes(3));
        await Until(() => headless.TurnWaiting is not null);
        Assert.Equal((1, now.AddMinutes(3)), headless.TurnWaiting!.Value);
        Assert.Equal((true, true), (Store()!.Launch(idle.Key)!.Suspended, Store()!.Launch(busy.Key)!.Registered));
        // #10469: several checks at the same (busy, until) push nothing more (each check reads the clock at least once).
        var checks = Volatile.Read(ref reads);
        await Until(() => Volatile.Read(ref reads) >= checks + 10);
        Assert.Equal([(1, now.AddMinutes(3))], shown);
        var bound = now.AddMinutes(3);
        now = now.AddMinutes(3);
        var past = await Assert.ThrowsAsync<TurnsBusyException>(() => waiting);
        Assert.Equal([(1, bound), null], shown);
        Assert.Equal(1, past.Busy);
        // #9044: the session still in its turn is named, not only counted.
        Assert.Equal([busy.Session], past.InTurn);
        // The idle keeper stays held for the retry: it starts no turn meanwhile.
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        Assert.Null(headless.TurnWaiting);
        Assert.Empty(idle.Channel.Sent);
        Assert.Empty(busy.Channel.Sent);
        // Q17: a turn that ends only past the bound still refuses the stop. The retry adopts the kept hold; unadopted, it is given back.
        headless.CarryHolds = TimeSpan.FromMilliseconds(200);
        waiting = headless.HoldTurnsAsync(TimeSpan.FromMinutes(3));
        await Until(() => headless.TurnWaiting is not null);
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        now = now.AddMinutes(3).AddSeconds(1);
        Move(AgentBridge.Inbox.Contract.ReceiptState.Processed);
        Assert.Equal(1, (await Assert.ThrowsAsync<TurnsBusyException>(() => waiting)).Busy);
        await Until(() => Equals(idleKeeper, Store()!.Launch(idle.Key)));
        headless.CarryHolds = TimeSpan.FromMinutes(10);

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
    // Q2 on #9043: an unattended hold carries no consent to go over a turn. A keeper that registers and begins a turn after the hold took
    // every idle keeper refuses the stop at suspension; the holds are given back and no keeper is asked to end.
    [Fact]
    public async Task An_unattended_update_refuses_a_turn_begun_after_its_hold()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var idle = await Named(headless);
        var held = await headless.HoldTurnsAsync(TimeSpan.FromMinutes(10));
        Assert.True(Store()!.Launch(idle.Key)!.Suspended);
        var late = await Named(headless);
        Turn(late.Session);

        await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync(held));
        Assert.Empty(idle.Channel.Sent);
        Assert.Empty(late.Channel.Sent);
        Assert.Equal((true, true), (Store()!.Launch(idle.Key)!.Registered, Store()!.Launch(late.Key)!.Registered));
        Assert.Empty(headless.Suspended());
    }
    // #9597 review (Q23 P2): a stop with no hold of its own gives back the holds an earlier refused update carried before it looks for keepers,
    // so the keeper held then is suspended and ended too; the stop is not Complete while that keeper is left running.
    // #10374: the unattended wait is AutoTurnWait (3 min); a 10-min wait reached MaxHeld, so the carried hold was already given back.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_stop_without_a_hold_ends_the_keepers_an_earlier_refused_update_carried()
    {
        var now = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        var headless = Open(clock: () => now);
        var (idle, busy) = (await Named(headless), await Named(headless));
        var turn = Turn(busy.Session);
        var waiting = headless.HoldTurnsAsync(TimeSpan.FromMinutes(3));
        await Until(() => Store()!.Launch(idle.Key)!.Suspended);
        now = now.AddMinutes(3);
        await Assert.ThrowsAsync<TurnsBusyException>(() => waiting);
        Move(turn, AgentBridge.Inbox.Contract.ReceiptState.Processed);

        var suspension = (await headless.SuspendForUpdateAsync())!;
        Assert.True(suspension.Complete);
        Assert.Equal([Keeper, Keeper], suspension.Ended);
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
        Assert.Equal($"{AgentBridge.Local.HostStopRequest.DeliveryBusy} (headless session {busy.Session[..8]} has work in flight its keeper has not reported finished; none was interrupted)", now.Message);
        // #9044: carried in full beside the reason (inTurn on the error frame), so the app can say which session by its title and offer to pause it.
        Assert.Equal([busy.Session], now.InTurn);
        Assert.False(Store()!.Launch(idle.Key)!.Suspended);

        Move(turn, AgentBridge.Inbox.Contract.ReceiptState.Processed);
        var held = await headless.HoldTurnsAsync(TimeSpan.FromMinutes(10));
        var late = await Named(headless);
        Turn(late.Session);
        var began = await Assert.ThrowsAsync<TurnsBusyException>(() => headless.SuspendForUpdateAsync(held));
        Assert.Equal($"{AgentBridge.Local.HostStopRequest.DeliveryBusy} (1 headless session began a turn while the update waited; none was interrupted, and every session held was resumed)", began.Message);
        Assert.Equal([late.Session], began.InTurn);
        Assert.Equal((false, false), (Store()!.Launch(idle.Key)!.Suspended, Store()!.Launch(busy.Key)!.Suspended));
        Assert.Empty(idle.Channel.Sent);
        Assert.Empty(busy.Channel.Sent);
    }

    // #9148: a keeper that said it can be asked is asked to end only between turns, never sent keeper.end. One that finds a turn open (a
    // turn that began after the rows were read) refuses the stop busy and keeps its session as it was; the rest, already ending, stay
    // suspended and are resumed once their keepers exit. Once every keeper answers ending, the stop goes on.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task An_update_never_ends_a_keeper_that_finds_a_turn_open()
    {
        var headless = Open();
        var (idle, busy) = (await Named(headless), await Named(headless));
        foreach (var k in new[] { idle, busy })
        {
            var ends = System.Text.Json.JsonSerializer.SerializeToElement(AgentBridge.Inbox.Keeper.KeeperTurnReport.Payload(k.Key, null, ends: AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Ends));
            Assert.NotNull(headless.Channels.Report(k.Channel, ends, DateTimeOffset.UtcNow));
        }
        void Answer((Guid Key, string Session, KeeperChannelsTests.Chan Channel) k, bool ending, string? turn = null) => Assert.NotNull(headless.Channels.EndResult(k.Channel,
            System.Text.Json.JsonSerializer.SerializeToElement(AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Payload(k.Key, ending, turn))));
        IReadOnlyList<KeeperProcess>? resumed = null;
        headless.LinkLost = ended => resumed = ended;
        string[] asked = [AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Event];

        var stop = headless.SuspendForUpdateAsync();
        await Until(() => idle.Channel.Sent.Count == 1 && busy.Channel.Sent.Count == 1);
        Answer(idle, true);
        Answer(busy, false, "t9");
        var refused = await Assert.ThrowsAsync<TurnsBusyException>(() => stop);
        Assert.Contains($"headless session {busy.Session[..8]} found turn t9 open", refused.Message);
        Assert.Equal(asked, idle.Channel.Sent);
        Assert.Equal(asked, busy.Channel.Sent);
        Assert.Equal((true, true), (Store()!.Launch(idle.Key)!.Suspended, Store()!.Launch(busy.Key)!.Registered));
        Assert.Equal([Keeper], resumed);

        busy.Channel.Sent.Clear();
        stop = headless.SuspendForUpdateAsync();
        await Until(() => busy.Channel.Sent.Count == 1);
        Answer(busy, true);
        var suspension = (await stop)!;
        Assert.Equal([Keeper], suspension.Ended);
        Assert.True(suspension.Complete);
        Assert.Equal(asked, busy.Channel.Sent);
        Assert.True(Store()!.Launch(busy.Key)!.Suspended);
    }

    // #9796 review: only an answered turn-open gives a session back. A keeper that never answers may be ending, so it stays suspended and
    // the stop is incomplete (resumed once it exits). The keepers left suspended, ending or with their link lost, are resumed in one recovery.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task An_update_keeps_an_unanswered_keeper_suspended_and_resumes_the_rest_in_one_recovery()
    {
        var headless = Open();
        var (ending, open, silent) = (await Named(headless), await Named(headless), await Named(headless));
        foreach (var k in new[] { ending, open, silent })
        {
            Assert.NotNull(headless.Channels.Report(k.Channel, System.Text.Json.JsonSerializer.SerializeToElement(
                AgentBridge.Inbox.Keeper.KeeperTurnReport.Payload(k.Key, null, ends: AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Ends)), DateTimeOffset.UtcNow));
        }
        void Answer((Guid Key, string Session, KeeperChannelsTests.Chan Channel) k, bool yes, string? turn = null) => Assert.NotNull(headless.Channels.EndResult(k.Channel,
            System.Text.Json.JsonSerializer.SerializeToElement(AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Payload(k.Key, yes, turn))));
        List<IReadOnlyList<KeeperProcess>> recoveries = [];
        headless.LinkLost = recoveries.Add;

        using var cancel = new CancellationTokenSource();
        var stop = headless.SuspendForUpdateAsync(ct: cancel.Token);
        await Until(() => ending.Channel.Sent.Count == 1 && open.Channel.Sent.Count == 1 && silent.Channel.Sent.Count == 1);
        Answer(ending, true);
        open.Channel.Closing.SetResult(); // closed while asked: unanswered
        cancel.Cancel(); // silent: the wait cancelled
        var suspension = (await stop)!;
        Assert.False(suspension.Complete);
        Assert.Equal((true, true, true), (Store()!.Launch(ending.Key)!.Suspended, Store()!.Launch(open.Key)!.Suspended, Store()!.Launch(silent.Key)!.Suspended));
        Assert.Empty(recoveries);
        ending.Channel.Closing.SetResult(); // as their keepers exit
        silent.Channel.Closing.SetResult();

        var (later, gone) = (await Named(headless), await Named(headless));
        foreach (var k in new[] { later, gone })
        {
            Assert.NotNull(headless.Channels.Report(k.Channel, System.Text.Json.JsonSerializer.SerializeToElement(
                AgentBridge.Inbox.Keeper.KeeperTurnReport.Payload(k.Key, null, ends: AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Ends)), DateTimeOffset.UtcNow));
        }
        stop = headless.SuspendForUpdateAsync();
        await Until(() => later.Channel.Sent.Count == 1 && gone.Channel.Sent.Count == 1);
        Answer(gone, false, "t3");
        gone.Channel.Closing.SetResult();
        Answer(later, true);
        await Assert.ThrowsAsync<TurnsBusyException>(() => stop);
        Assert.Equal(2, Assert.Single(recoveries).Count);
        Assert.True(Store()!.Launch(gone.Key)!.Suspended);
    }

    // Q25 P1-1: a retry that finds only turns open raises no recovery of its own (an empty one resumed every suspended session), and a
    // keeper an earlier attempt ended is not resumed by any recovery while it is still alive; once it has exited it is.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_retry_finding_only_open_turns_never_resumes_a_keeper_still_ending()
    {
        var running = true;
        var headless = Open(alive: _ => Volatile.Read(ref running));
        var (ending, busy) = (await Named(headless), await Named(headless));
        foreach (var k in new[] { ending, busy })
        {
            Assert.NotNull(headless.Channels.Report(k.Channel, System.Text.Json.JsonSerializer.SerializeToElement(
                AgentBridge.Inbox.Keeper.KeeperTurnReport.Payload(k.Key, null, ends: AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Ends)), DateTimeOffset.UtcNow));
        }
        void Answer((Guid Key, string Session, KeeperChannelsTests.Chan Channel) k, bool yes, string? turn = null) => Assert.NotNull(headless.Channels.EndResult(k.Channel,
            System.Text.Json.JsonSerializer.SerializeToElement(AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Payload(k.Key, yes, turn))));
        List<IReadOnlyList<KeeperProcess>> recoveries = [];
        headless.LinkLost = recoveries.Add;

        var stop = headless.SuspendForUpdateAsync();
        await Until(() => ending.Channel.Sent.Count == 1 && busy.Channel.Sent.Count == 1);
        Answer(ending, true);
        Answer(busy, false, "t1");
        await Assert.ThrowsAsync<TurnsBusyException>(() => stop);
        busy.Channel.Sent.Clear();
        stop = headless.SuspendForUpdateAsync();
        await Until(() => busy.Channel.Sent.Count == 1);
        Answer(busy, false, "t2");
        await Assert.ThrowsAsync<TurnsBusyException>(() => stop);

        Assert.Equal([1], recoveries.Select(r => r.Count));
        Assert.True(Store()!.Launch(ending.Key)!.Suspended);
        Assert.Empty(headless.Suspended());
        Volatile.Write(ref running, false);
        Assert.Equal([ending.Key], headless.Suspended().Select(s => s.Key));
    }

    // Q25 P1-2: a keeper an earlier attempt could not ask to end stays suspended and may still be in a turn, so a retry that finds no
    // keeper connected is not complete while it is alive; once it has exited the stop goes on.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_retry_is_not_complete_while_a_keeper_an_earlier_attempt_could_not_end_is_alive()
    {
        var running = true;
        var headless = Open(alive: _ => Volatile.Read(ref running));
        var silent = await Named(headless);
        Assert.NotNull(headless.Channels.Report(silent.Channel, System.Text.Json.JsonSerializer.SerializeToElement(
            AgentBridge.Inbox.Keeper.KeeperTurnReport.Payload(silent.Key, null, ends: AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Ends)), DateTimeOffset.UtcNow));

        using var cancel = new CancellationTokenSource();
        var stop = headless.SuspendForUpdateAsync(ct: cancel.Token);
        await Until(() => silent.Channel.Sent.Count == 1);
        cancel.Cancel();
        Assert.False((await stop)!.Complete);

        var retry = (await headless.SuspendForUpdateAsync())!;
        Assert.False(retry.Complete);
        Assert.Equal([Keeper], retry.Ended);
        Volatile.Write(ref running, false);
        Assert.True((await headless.SuspendForUpdateAsync())!.Complete);
    }

    // Q25 thread 5052338544: a retry's rows are suspended before its keepers answer; an earlier keeper exiting while that answer is pending
    // has its recovery resume only its own session, never the retry's, whose keepers still run.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task An_earlier_keeper_exiting_while_a_retrys_answer_is_pending_resumes_only_its_own_session()
    {
        var first = new KeeperProcess(4343, DateTimeOffset.UtcNow.AddSeconds(-2));
        var exited = false;
        var spawning = first;
        var headless = Open(alive: k => k != first || !Volatile.Read(ref exited), starts: () => spawning);
        void Ends((Guid Key, string Session, KeeperChannelsTests.Chan Channel) k) => Assert.NotNull(headless.Channels.Report(k.Channel,
            System.Text.Json.JsonSerializer.SerializeToElement(AgentBridge.Inbox.Keeper.KeeperTurnReport.Payload(k.Key, null, ends: AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Ends)), DateTimeOffset.UtcNow));
        var silent = await Named(headless, first);
        Ends(silent);
        using var cancel = new CancellationTokenSource();
        var stop = headless.SuspendForUpdateAsync(ct: cancel.Token);
        await Until(() => silent.Channel.Sent.Count == 1);
        cancel.Cancel();
        Assert.False((await stop)!.Complete);

        spawning = Keeper;
        var later = await Named(headless);
        Ends(later);
        stop = headless.SuspendForUpdateAsync();
        await Until(() => later.Channel.Sent.Count == 1);
        Volatile.Write(ref exited, true);
        Assert.Equal([silent.Key], headless.Suspended().Select(s => s.Key));
        Assert.NotNull(headless.Channels.EndResult(later.Channel,
            System.Text.Json.JsonSerializer.SerializeToElement(AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Payload(later.Key, true, null))));
        Assert.True((await stop)!.Complete);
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

    async Task<(Guid Key, string Session, KeeperChannelsTests.Chan Channel)> Named(HeadlessLauncher headless, KeeperProcess? keeper = null)
    {
        var (key, _, launching) = await Begin(headless, keeper);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, (keeper ?? Keeper).Identity, session));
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
    // Keeper-turn-never-ends, host side: a session whose keeper still reports the stuck turn is suspended alone, its keeper asked to end,
    // and its spawn settings handed back for a resume. A turn that is not the one reported (it ended, or a later one) changes nothing.
    [Fact]
    public async Task A_stuck_turn_suspends_only_its_own_launch_and_asks_its_keeper_to_end()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open(alive: _ => false);
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var opened = DateTimeOffset.UtcNow.AddHours(-1);
        var channel = StuckKeeper(headless, key, "acp-turn-7", opened);

        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-6", CancellationToken.None));
        Assert.Null(await headless.SuspendStuckAsync(Guid.NewGuid().ToString("D"), "acp-turn-7", CancellationToken.None));
        // #8458 review: the turn the watch saw is its keeper's and its start's too; a keeper or start that changed since is not that turn.
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, turnKeeper: "another-keeper", turnSince: opened));
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, turnKeeper: headless.KeeperOf(session), turnSince: opened.AddSeconds(1)));
        Assert.True(Store()!.Launch(key)!.Registered);
        Assert.Empty(channel.Sent);

        var suspended = await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, turnKeeper: headless.KeeperOf(session), turnSince: opened);
        Assert.Equal(new HeadlessSuspended(key, session, @"C:\work", "gpt-6.1-sol", true, 0), suspended);
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.Equal([AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Event], channel.Sent);
    }

    // #10639: a keeper that reports the turn, says it can be asked to end only between turns, and answers as one would: ending only while the
    // judged turn (id and start) is the one it has open now (open, else the reported one); otherwise turn-open, naming it.
    static KeeperChannelsTests.Chan StuckKeeper(HeadlessLauncher headless, Guid key, string turn, DateTimeOffset since, Func<(string Turn, DateTimeOffset Since)>? open = null)
    {
        var channel = new KeeperChannelsTests.Chan();
        channel.Hears = (name, data) =>
        {
            if (name != AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Event) { return; }
            var now = open?.Invoke() ?? (turn, since);
            var judged = data as System.Text.Json.Nodes.JsonNode;
            var ending = judged?["turn"]?.GetValue<string>() == now.Turn && judged?["since"]?.GetValue<string>() is { } at
                && DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind) == now.Since;
            var answer = new System.Text.Json.Nodes.JsonObject { ["request"] = key.ToString("D"), ["result"] = ending ? "ending" : "turn-open" };
            if (!ending) { answer["turn"] = now.Turn; }
            headless.Channels.EndResult(channel, System.Text.Json.JsonDocument.Parse(answer.ToJsonString()).RootElement);
        };
        headless.Channels.Registered(key, channel);
        var report = new System.Text.Json.Nodes.JsonObject
        {
            ["request"] = key.ToString("D"), ["turn"] = turn, ["since"] = since.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["held"] = 0, ["urgent"] = 0, ["ends"] = "if-between",
        };
        headless.Channels.Report(channel, System.Text.Json.JsonDocument.Parse(report.ToJsonString()).RootElement, DateTimeOffset.UtcNow);
        return channel;
    }

    // #10639 (P1): the keeper ends only while the turn judged stuck is still the one open. One it no longer has (it ended, and a turn the
    // runtime started since is open) is live work: refused, the launch registered again, never suspended, and tried again later.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_stuck_turn_its_keeper_no_longer_has_open_is_never_ended_with_the_turn_open_now()
    {
        var headless = Open(alive: _ => false);
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var opened = DateTimeOffset.UtcNow.AddHours(-1);
        var now = ("acp-turn-7", opened);
        var channel = StuckKeeper(headless, key, "acp-turn-7", opened, () => now);
        now = ("runtime-turn-1", DateTimeOffset.UtcNow);

        var failed = new List<string>();
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add));
        Assert.Equal(["its keeper has another turn open (runtime-turn-1)"], failed);
        Assert.Equal((true, false), (Store()!.Launch(key)!.Registered, Store()!.Launch(key)!.Suspended));
        Assert.Empty(headless.Suspended());

        // Still the same turn (same id, the same start) when tried again: ended.
        now = ("acp-turn-7", opened);
        Assert.Equal(key, (await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None))!.Key);
        Assert.Equal([AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Event, AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Event], channel.Sent);
    }

    // #10414 review (G5, P1): read-only that begins after the sweep began is seen under the claim before the end: nothing is ended.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_stuck_turn_is_never_ended_once_the_host_serves_read_only()
    {
        var headless = Open(alive: _ => false);
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var channel = StuckKeeper(headless, key, "acp-turn-7", DateTimeOffset.UtcNow.AddHours(-1));

        var failed = new List<string>();
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add, readOnly: () => "an update is staged"));
        Assert.Equal(["the host serves read-only (an update is staged)"], failed);
        Assert.Empty(channel.Sent);
        Assert.Equal((true, false), (Store()!.Launch(key)!.Registered, Store()!.Launch(key)!.Suspended));
    }

    // #10414 review (r5094037795): an ask whose send timed out unsent marks nothing ending, so the next try on the same connection ends it.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_stuck_turn_whose_end_timed_out_unsent_is_ended_on_the_next_try_on_the_same_connection()
    {
        var headless = Open(alive: _ => false);
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var channel = StuckKeeper(headless, key, "acp-turn-7", DateTimeOffset.UtcNow.AddHours(-1));
        channel.Stalls = true;

        var failed = new List<string>();
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add));
        Assert.Single(failed);
        Assert.False(Store()!.Launch(key)!.Suspended);

        channel.Stalls = false;
        Assert.Equal(key, (await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add))!.Key);
        Assert.Single(failed);
    }

    // #10414 review (Q34 P3): a keeper asked to end that is never proven exited holds the session's claim no longer than StuckExit +
    // RefreshExit; it is left suspended (as a refresh's) until the next host start, and the claim is released.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_stuck_turn_whose_keeper_is_never_proven_exited_releases_its_claim_in_bounded_time()
    {
        var gate = new DeliveryGate();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, alive: _ => false, exited: _ => null)
        { CommitWait = TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10), StuckExit = TimeSpan.FromMilliseconds(50), RefreshExit = TimeSpan.FromMilliseconds(50), Gate = gate });
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        StuckKeeper(headless, key, "acp-turn-7", DateTimeOffset.UtcNow.AddHours(-1));

        var failed = new List<string>();
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["its keeper did not exit after it was asked to end"], failed);
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.Empty(headless.Suspended());
        Assert.True(gate.TryClaim(session, Guid.NewGuid()));
    }

    // Eng R5: an end that does not reach its keeper clears the suspension (same keeper, same nonce) and says why; a launch whose spawn
    // settings were not kept is never suspended.
    [Fact]
    public async Task A_stuck_turn_whose_end_fails_is_registered_again_and_said()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open(alive: _ => false);
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var nonce = Store()!.Launch(key)!.Nonce;
        var channel = StuckKeeper(headless, key, "acp-turn-7", DateTimeOffset.UtcNow.AddHours(-1));
        channel.Fails = new IOException("pipe");

        var failed = new List<string>();
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add));
        var row = Store()!.Launch(key)!;
        Assert.Equal((true, false, Keeper.Identity, nonce), (row.Registered, row.Suspended, row.Keeper, row.Nonce));
        Assert.Equal(["its keeper could not be reached to end it"], failed);

        // Tried again after the watch's backoff and still unreached: failed is told each time.
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add));
        Assert.Equal(2, failed.Count);

        channel.Fails = null;
        File.Delete(Path.Combine(root, "launches", key.ToString("N") + ".json"));
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add));
        Assert.Equal((true, false), (Store()!.Launch(key)!.Registered, Store()!.Launch(key)!.ResumeFailed));
        Assert.Empty(channel.Sent);
        Assert.Equal("its spawn settings were not kept", failed[^1]);
    }

    // Never ended by its pid (a hard end leaves what it held keeper:submitting); past StuckExit it is only logged and waited for.
    [Fact]
    public async Task A_keeper_slow_to_exit_after_its_stuck_turn_is_waited_for_and_never_ended_by_its_pid()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var running = true;
        var terminated = new System.Collections.Concurrent.ConcurrentQueue<KeeperProcess>();
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Enqueue, alive: _ => Volatile.Read(ref running),
            terminate: k => { terminated.Enqueue(k); return true; })
        { CommitWait = TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10), StuckExit = TimeSpan.FromMilliseconds(50) });
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var channel = StuckKeeper(headless, key, "acp-turn-7", DateTimeOffset.UtcNow.AddHours(-1));

        var suspending = headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => lines.Any(l => l.Contains("has not exited")), TimeSpan.FromSeconds(10)));
        await Task.Delay(100);
        Assert.False(suspending.IsCompleted);
        Assert.Empty(terminated);
        Assert.Empty(headless.Suspended()); // #8458's threads: no other resume (after an update, a lost link) loads it beside the live keeper

        Volatile.Write(ref running, false);
        Assert.NotNull(await suspending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(terminated);
        Assert.Equal(key, Assert.Single(headless.Suspended()).Key);
    }

    // #10414 review: not seen alive is not proof its keeper exited (one that cannot be opened reads as not alive); only exited proves it.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_stuck_turn_waits_for_its_keeper_proven_exited_not_only_unseen()
    {
        var proven = 0;
        var headless = Open(alive: _ => false, exited: _ => Volatile.Read(ref proven) == 1 ? true : null);
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var channel = StuckKeeper(headless, key, "acp-turn-7", DateTimeOffset.UtcNow.AddHours(-1));

        var suspending = headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => channel.Sent.Contains(AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Event), TimeSpan.FromSeconds(10)));
        await Task.Delay(200);
        Assert.False(suspending.IsCompleted);
        Assert.Empty(headless.Suspended());

        Volatile.Write(ref proven, 1);
        Assert.NotNull(await suspending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // #10414 review: the session's delivery claim is held from the suspension through the resume, so a person's end meanwhile is busy rather
    // than undone by the resume; a session already claimed is left as it is and tried again, and one a person's end already asked is left alone.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_stuck_turn_holds_its_sessions_delivery_claim_until_it_is_resumed()
    {
        var gate = new DeliveryGate();
        var headless = Open(alive: _ => false, gate: gate);
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        var channel = StuckKeeper(headless, key, "acp-turn-7", DateTimeOffset.UtcNow.AddHours(-1));

        var person = Guid.NewGuid();
        Assert.True(gate.TryClaim(session, person));
        var failed = new List<string>();
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add));
        Assert.False(Store()!.Launch(key)!.Suspended);
        Assert.Empty(channel.Sent);
        Assert.Single(failed);
        gate.Release(session, person);

        // A person's end (its claim released) asked the keeper to end: it is exiting, never suspended here; told, so tried again.
        Assert.True(await headless.Channels.EndAsync(key, CancellationToken.None));
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, failed: failed.Add));
        Assert.Equal(2, failed.Count);
        Assert.False(Store()!.Launch(key)!.Suspended);
        Assert.Equal(["keeper.end"], channel.Sent);

        StuckKeeper(headless, key, "acp-turn-7", DateTimeOffset.UtcNow.AddHours(-1));
        bool? busy = null;
        var suspended = await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None,
            resume: s => { busy = !gate.TryClaim(session, Guid.NewGuid()); return Task.CompletedTask; });
        Assert.Equal(key, suspended!.Key);
        Assert.True(busy);
        Assert.True(gate.TryClaim(session, person));
        gate.Release(session, person);
    }

    // Eng R5, Fable: once its keeper is gone, what the turn ingested is closed by the host (outcome unknown), so it no longer holds an update.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stuck_turn_the_host_ended_settles_what_it_ingested(bool idle)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var running = true;
        var headless = Watch(new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, log: lines.Enqueue, alive: _ => Volatile.Read(ref running))
        { CommitWait = TimeSpan.FromSeconds(30), KeeperCheck = TimeSpan.FromMilliseconds(10) });
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        await launching;
        Volatile.Write(ref running, false); // its keeper exits once asked to end
        var bytes = System.Text.Encoding.UTF8.GetBytes("mail the stuck turn took");
        var envelope = AgentBridge.Inbox.Contract.Envelope.Create(new(1, Guid.NewGuid(), "acct",
            new(session, AgentBridge.Inbox.Contract.AddressMode.Exact, null), Guid.NewGuid(), 1, 1, AgentBridge.Inbox.Contract.Verb.Append,
            AgentBridge.Inbox.Contract.MessageClass.Normal, AgentBridge.Inbox.Contract.Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "c", null, null),
            new(AgentBridge.Inbox.Contract.OriginKind.Agent, "local", "peer"));
        var op = envelope.Fields.OperationId;
        Assert.Equal(AgentBridge.Inbox.Contract.ReceiptState.Queued, Store()!.Admit(envelope).Receipt!.State);
        var o = Store()!.Outcome(op)!.Value;
        Assert.Null(Store()!.Transition(op, o.Revision, o.Receipt.Move(AgentBridge.Inbox.Contract.ReceiptState.RuntimeIngested)));
        var began = DateTimeOffset.UtcNow.AddHours(-1);
        StuckKeeper(headless, key, "acp-turn-7", began);

        // Fable's read: the host's reading is taken again, given when the turn began, before anything changes; no longer stuck, nothing does.
        var given = new List<DateTimeOffset>();
        Assert.Null(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, since => { given.Add(since); return false; }));
        Assert.Equal([began], given);
        Assert.Equal(new(AgentBridge.Inbox.Contract.ReceiptState.RuntimeIngested, false, null), Store()!.Outcome(op)!.Value.Receipt);
        Assert.False(Store()!.Launch(key)!.Suspended);

        Assert.NotNull(await headless.SuspendStuckAsync(session, "acp-turn-7", CancellationToken.None, idle ? _ => true : null));
        Assert.Equal(new(AgentBridge.Inbox.Contract.ReceiptState.RuntimeIngested, false, InboxStore.TurnClosedByHost), Store()!.Outcome(op)!.Value.Receipt);
        Assert.Contains(lines, l => l.Contains("marked closed by the host"));

        Volatile.Write(ref running, true);
        var resuming = headless.ResumeAsync(Start(key), session, CancellationToken.None);
        Assert.Null(await headless.Registration()!.RegisterAsync(key, Guid.Parse(Value(spawned[^1].Arguments, "--nonce")), Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Null(await resuming);
        Assert.Null(Store()!.SuspendAll([(key, Keeper.Identity)]).Busy);
    }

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

    // #10271 P1 at cfe2eb4b and 50b25f16 (Q36): a replacement connection that has not reported yet is not between turns, however many
    // reconnects follow, whenever the replaced ones close, and when one closes before the next registers; the first one's open turn was the
    // evidence. A report on the latest decides.
    [WindowsTheory]
    [InlineData(2, false, false)]
    [InlineData(3, false, false)]
    [InlineData(4, false, false)]
    [InlineData(3, true, false)]
    [InlineData(3, false, true)]
    [InlineData(1, false, false, true)]
    [InlineData(2, false, false, true)]
    [InlineData(2, false, true, true)]
    [InlineData(1, false, false, true, true)]
    [InlineData(2, false, false, true, true)]
    public async Task A_refresh_never_ends_a_reconnected_keeper_before_it_reports(int registrations, bool closeReplaced, bool reportsIdle, bool closeFirst = false, bool replay = false)
    {
        var headless = Open();
        var (key, _, _) = await Named(headless);
        var keepers = Enumerable.Range(0, registrations).Select(_ => new KeeperChannelsTests.Chan()).ToList();
        headless.Channels.Registered(key, keepers[0], "1.0.0");
        headless.Channels.Report(keepers[0], KeeperChannelsTests.Turn(key, "acp-turn-1"), DateTimeOffset.UtcNow);
        foreach (var keeper in keepers.Skip(1)) { headless.Channels.Registered(key, keeper, "1.0.0"); }
        if (replay) { headless.Channels.Registered(key, keepers[^1], "1.0.0"); }
        if (closeReplaced) { foreach (var keeper in keepers.SkipLast(1)) { keeper.Closing.SetResult(); } }
        if (closeFirst) { keepers[^1].Closing.SetResult(); keepers.Add(new()); headless.Channels.Registered(key, keepers[^1], "1.0.0"); }
        if (reportsIdle) { headless.Channels.Report(keepers[^1], KeeperChannelsTests.Turn(key, null, null), DateTimeOffset.UtcNow); }
        var resumed = 0;
        await headless.RefreshAsync("1.0.1", (_, _) => { resumed++; return Task.CompletedTask; }, CancellationToken.None);
        Assert.Equal(reportsIdle ? [AgentBridge.Inbox.Keeper.KeeperServe.End] : [], keepers[^1].Sent);
        Assert.Equal((reportsIdle ? 1 : 0, !reportsIdle), (resumed, Store()!.Launch(key)!.Registered));
    }

    // #9148: a refresh asks a keeper that said it can be asked to end only between turns, never sends it keeper.end. One that finds a turn
    // open keeps its session as it was, held from any bulk resume while it is given back, and is tried again at a later refresh; one that
    // answers ending is resumed alone as before.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_refresh_never_ends_a_keeper_that_finds_a_turn_open()
    {
        HeadlessLauncher headless = null!;
        var watch = Guid.Empty;
        bool? listed = null; // whether a bulk resume would take the session while it is given back
        var exited = false;
        headless = Open(alive: _ => { if (watch != Guid.Empty) { listed ??= headless.Suspended().Any(s => s.Key == watch); } return !exited; });
        var (key, _, _) = await Named(headless);
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel, "1.0.0");
        var ends = System.Text.Json.JsonSerializer.SerializeToElement(AgentBridge.Inbox.Keeper.KeeperTurnReport.Payload(key, null, ends: AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Ends));
        Assert.NotNull(headless.Channels.Report(channel, ends, DateTimeOffset.UtcNow));
        void Answer(bool ending, string? turn = null) => Assert.NotNull(headless.Channels.EndResult(channel,
            System.Text.Json.JsonSerializer.SerializeToElement(AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Payload(key, ending, turn))));
        var resumed = new List<Guid>();
        Task Resume(Guid k, CancellationToken _) { resumed.Add(k); return Task.CompletedTask; }
        string[] asked = [AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Event];

        var refresh = headless.RefreshAsync("1.0.1", Resume, CancellationToken.None);
        await Until(() => channel.Sent.Count == 1);
        watch = key;
        Answer(false, "t4");
        Assert.Null(await refresh);
        Assert.False(listed);
        watch = Guid.Empty;
        exited = true; // the keeper answers ending next, and exits
        Assert.Equal(asked, channel.Sent);
        Assert.Empty(resumed);
        Assert.True(Store()!.Launch(key)!.Registered);
        Assert.True(headless.Channels.Live(key));

        channel.Sent.Clear();
        refresh = headless.RefreshAsync("1.0.1", Resume, CancellationToken.None);
        await Until(() => channel.Sent.Count == 1);
        Answer(true);
        Assert.Equal(key, await refresh);
        Assert.Equal(asked, channel.Sent);
        Assert.Equal([key], resumed);
    }

    // #9801 review: a keeper that does not answer may be ending, so a refresh waits for its exit as after keeper.end and resumes it.
    [AgentBridge.Transport.Tests.WindowsFact("headless keepers run only on Windows")]
    public async Task A_refresh_waits_out_an_unanswered_keeper_as_after_keeper_end()
    {
        var up = true;
        var headless = Open(alive: _ => up);
        var (key, _, _) = await Named(headless);
        var channel = new KeeperChannelsTests.Chan();
        headless.Channels.Registered(key, channel, "1.0.0");
        Assert.NotNull(headless.Channels.Report(channel, System.Text.Json.JsonSerializer.SerializeToElement(
            AgentBridge.Inbox.Keeper.KeeperTurnReport.Payload(key, null, ends: AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Ends)), DateTimeOffset.UtcNow));
        var resumed = new List<Guid>();
        Task Resume(Guid k, CancellationToken _) { resumed.Add(k); return Task.CompletedTask; }

        var refresh = headless.RefreshAsync("1.0.1", Resume, CancellationToken.None);
        await Until(() => channel.Sent.Count == 1);
        up = false; // it ended before its answer was taken
        channel.Closing.SetResult();
        Assert.Equal(key, await refresh);
        Assert.Equal([key], resumed);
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

    // #9368: a refresh that throws while ending, once its keeper has exited, gives up its ownership, so the suspended launch is resumed as
    // any other rather than held until the host restarts.
    [Fact]
    public async Task A_refresh_that_throws_once_its_keeper_exited_leaves_its_launch_to_the_next_resume()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open(alive: _ => false);
        var key = (await Named(headless)).Key;
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.0");

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => headless.RefreshAsync("1.0.1", (_, _) => throw new InvalidOperationException("resumed"), CancellationToken.None));
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.Contains(headless.Suspended(), s => s.Key == key);
    }

    // #8622 review: a refresh that throws while its keeper is still up (here cancelled while ending) keeps the launch, so a bulk resume
    // never starts the session beside the live keeper; it resumes at the next host start.
    [Fact]
    public async Task A_refresh_that_throws_while_its_keeper_is_up_keeps_its_launch()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open(alive: _ => true);
        var key = (await Named(headless)).Key;
        headless.Channels.Registered(key, new KeeperChannelsTests.Chan(), "1.0.0");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => headless.RefreshAsync("1.0.1", (_, _) => throw new InvalidOperationException("resumed"), new CancellationToken(true)));
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.DoesNotContain(headless.Suspended(), s => s.Key == key);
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

    // #8288 headless parity: an adopted session's effort and context are kept with its spawn settings and read back for its resume; a file
    // from before them reads as none. A blank or non-string one also reads as none, logged, and the session still resumes (Fable: an
    // optional field must not cost the session, since a given-up resume is never cleared).
    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData("\"high\"", "\"long_context\"", "high", "long_context")]
    [InlineData("\" \"", null, null, null)]
    [InlineData("5", "\"\"", null, null)]
    public void A_suspended_launch_keeps_its_effort_and_context(string? effortJson, string? contextJson, string? effort, string? context)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var settings = new HeadlessSuspended(Guid.NewGuid(), Guid.NewGuid().ToString("D"), @"C:\typed", "claude-haiku-4.5", false, 1);
        Assert.Null(headless.Adopt(settings));
        var file = Path.Combine(root, "launches", settings.Key.ToString("N") + ".json");
        Assert.DoesNotContain("effort", File.ReadAllText(file));
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if (effortJson is not null) { json["effort"] = System.Text.Json.Nodes.JsonNode.Parse(effortJson); }
        if (contextJson is not null) { json["context"] = System.Text.Json.Nodes.JsonNode.Parse(contextJson); }
        File.WriteAllText(file, json.ToJsonString());
        var failed = new List<string>();
        var reopened = Open();
        reopened.ResumeFailed = (s, _) => failed.Add(s);
        Assert.Equal(settings with { Effort = effort, Context = context }, Assert.Single(reopened.Suspended()));
        Assert.Empty(failed);
        var unread = (effortJson is not null && effort is null ? 1 : 0) + (contextJson is not null && context is null ? 1 : 0);
        Assert.Equal(unread, logged.Count(l => l.StartsWith($"launch {settings.Key.ToString("D")[..8]}: its kept") && l.EndsWith("resumes with the default")));
    }

    // #8447 review HnR09: an adopted session's tuning is written with its spawn settings, so it survives the host restart of an app update.
    [Fact]
    public void An_adopted_session_writes_its_effort_and_context()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var settings = new HeadlessSuspended(Guid.NewGuid(), Guid.NewGuid().ToString("D"), @"C:\typed", "claude-haiku-4.5", false, 1)
        {
            Effort = "high",
            Context = "long_context",
        };
        Assert.Null(headless.Adopt(settings));
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(root, "launches", settings.Key.ToString("N") + ".json")))!;
        Assert.Equal(("high", "long_context"), ((string?)json["effort"], (string?)json["context"]));
        Assert.Equal(settings, Assert.Single(Open().Suspended()));
    }

    [Fact]
    public void A_headless_launch_hands_its_effort_and_context_to_the_keeper()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var headless = Open();
        var key = Guid.NewGuid();
        _ = headless.LaunchAsync(Start(key) with { Effort = "xhigh", Context = "long_context" }, CancellationToken.None);
        var arguments = spawned[^1].Arguments;
        Assert.Equal(("xhigh", "long_context"), (Value(arguments, "--effort"), Value(arguments, "--context")));
        _ = headless.LaunchAsync(Start(Guid.NewGuid()), CancellationToken.None);
        Assert.DoesNotContain("--effort", spawned[^1].Arguments);
        Assert.DoesNotContain("--context", spawned[^1].Arguments);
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

    // Headless resume of an ended headless session (ruling A): a launch with headless and resume reopens a session a headless launch named,
    // once its keeper is proven gone, under a new keeper given --resume. The old launch is given up as the new one is born with the session.
    static HeadlessStart Reopen(Guid key, string session) => Start(key) with { Request = Start(key).Request with { Workspace = null, Resume = session } };

    async Task<(Guid Key, string Session)> Ended()
    {
        var headless = Open();
        var (key, _, launching) = await Begin(headless);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Equal(session, (await launching).Session);
        return (key, session);
    }

    [Fact]
    public async Task An_ended_headless_session_is_resumed_under_a_new_keeper_that_names_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (old, session) = await Ended();
        var ended = true;
        var headless = Open(exited: k => k == Keeper ? Volatile.Read(ref ended) : null);
        var key = Guid.NewGuid();
        var resuming = headless.LaunchAsync(Reopen(key, session), CancellationToken.None);
        var arguments = spawned[^1].Arguments;
        Assert.Equal((session, key.ToString("D")), (Value(arguments, "--resume"), Value(arguments, "--request")));
        Assert.True(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
        Assert.Equal((true, true, key), (Store()!.Launch(old)!.GivenUp, Store()!.Launch(key)!.Suspended, Store()!.LaunchOf(session)));
        Assert.Null(headless.Named(key)); // born holding the session, named only once its keeper registers
        Assert.Null(await headless.Registration()!.RegisterAsync(key, Guid.Parse(Value(arguments, "--nonce")), Keeper));
        Assert.Equal("session-named", headless.Launch()!.CommitSession(key, Keeper.Identity, Guid.NewGuid().ToString("D")));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        var result = await resuming;
        Assert.Equal((LaunchOutcome.Started, session), (result.Outcome, result.Session));
        Assert.Equal((key, InputOwner.Inbox), (Store()!.LaunchOf(session), Store()!.OwnerOf(session)));
        // A replay answers its session and starts nothing; another resume while the new keeper runs is refused as live.
        Volatile.Write(ref ended, false);
        Assert.Equal(session, (await headless.LaunchAsync(Reopen(key, session), CancellationToken.None)).Session);
        Assert.Equal(2, spawned.Count);
        Assert.StartsWith("live:", (await headless.LaunchAsync(Reopen(Guid.NewGuid(), session), CancellationToken.None)).Reason);
        Assert.Equal(2, spawned.Count);
    }

    // #9860 review (P1, f4ff3af3): a sign-in to another account while an adopted resume's keeper spawns disposes the adopting store; the
    // cleanup cannot prove the adoption uncommitted there, so it keeps the spawn settings the suspended row needs to be resumed.
    [Fact]
    public async Task A_resume_whose_account_changes_during_its_spawn_keeps_its_spawn_settings()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var headless = Open(exited: _ => true, starts: () => { store?.Dispose(); store = null; account = "other"; return Keeper; });
        var key = Guid.NewGuid();
        var released = new List<Guid>();
        headless.ReleaseFirstPrompt = released.Add;
        await Record.ExceptionAsync(() => headless.LaunchAsync(Reopen(key, session), CancellationToken.None));
        Assert.True(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
        Assert.Empty(released);
        store?.Dispose(); store = null; account = "acct";
        Assert.True(Store()!.Launch(key)!.Suspended);
    }

    // Eng's condition 7 (m827): every resume that cannot be taken is refused by name, before any keeper or spawn settings exist for it.
    [Theory]
    [InlineData("live"), InlineData("keeper-unknown"), InlineData("not-headless"), InlineData("session-released"), InlineData("resuming"), InlineData("resume-failed")]
    public async Task A_headless_resume_that_cannot_be_taken_is_refused_by_name(string code)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (old, session) = await Ended();
        bool? gone = code switch { "live" => false, "keeper-unknown" => null, _ => true };
        if (code == "not-headless") { session = Guid.NewGuid().ToString("D"); }
        if (code == "session-released") { Assert.Null(Store()!.SetOwner(session, InputOwner.Inbox, InputOwner.Legacy)); }
        if (code is "resuming" or "resume-failed") { Assert.True(Store()!.Suspend(old, Keeper.Identity)); }
        if (code == "resume-failed") { var n = Guid.NewGuid(); Assert.True(Store()!.Resume(old, n)); Assert.True(Store()!.FailResume(old, n)); }
        var headless = Open(exited: _ => gone);
        var key = Guid.NewGuid();
        var before = spawned.Count;
        var result = await headless.LaunchAsync(Reopen(key, session), CancellationToken.None);
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.StartsWith(code + ":", result.Reason);
        Assert.Equal(before, spawned.Count);
        Assert.Null(Store()!.Launch(key));
        Assert.False(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
    }

    // #8257 review: a runtime that takes the session after the first holder read (here, while the first prompt is held) refuses the resume
    // before anything is adopted or spawned.
    [Fact]
    public async Task A_headless_resume_whose_session_gains_a_holder_after_the_first_read_is_refused_before_the_adopt()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (old, session) = await Ended();
        var headless = Open(exited: _ => true);
        string? holder = null;
        var prompt = headless.HoldFirstPrompt;
        headless.HoldFirstPrompt = (request, text, peer) => { holder = "held-by: a console runtime holds it"; return prompt?.Invoke(request, text, peer) ?? true; };
        var key = Guid.NewGuid();
        var before = spawned.Count;
        var released = new List<Guid>();
        headless.ReleaseFirstPrompt = released.Add;
        var result = await headless.LaunchAsync(Reopen(key, session) with { Holder = () => holder }, CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, "held-by: a console runtime holds it"), (result.Outcome, result.Reason));
        Assert.Equal(key, Assert.Single(released));
        Assert.Equal(before, spawned.Count);
        Assert.Null(Store()!.Launch(key));
        Assert.Equal((false, old), (Store()!.Launch(old)!.GivenUp, Store()!.LaunchOf(session)));
        Assert.False(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
    }

    // #8257 review: a resume whose slot proof went stale is refused before the adopt: the source keeps its session and no row is left to recover.
    [Fact]
    public async Task A_headless_resume_whose_slot_proof_went_stale_is_refused_before_the_adopt()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (old, session) = await Ended();
        var headless = Open(exited: _ => true);
        var released = new List<Guid>();
        headless.ReleaseFirstPrompt = released.Add;
        var key = Guid.NewGuid();
        var before = spawned.Count;
        var result = await headless.LaunchAsync(Reopen(key, session) with { StillFresh = () => "refused: the source's slot went stale" }, CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, "refused: the source's slot went stale"), (result.Outcome, result.Reason));
        // #8257 review: its first prompt's hold is let go with the refusal, not left to count against the inbox for an hour.
        Assert.Equal(key, Assert.Single(released));
        Assert.Equal(before, spawned.Count);
        Assert.Null(Store()!.Launch(key));
        Assert.Equal((false, old), (Store()!.Launch(old)!.GivenUp, Store()!.LaunchOf(session)));
        Assert.False(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
    }

    // A resumed keeper that ends without naming the session could not load it: the new row is marked resume-failed and the launch says so.
    [Fact]
    public async Task A_headless_resume_whose_keeper_ends_unnamed_is_marked_resume_failed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var running = true;
        var headless = Open(TimeSpan.FromMinutes(5), alive: _ => Volatile.Read(ref running), exited: _ => true);
        // #8257 review: the prompt held for it is released once the failure is recorded.
        var released = new List<Guid>();
        headless.ReleaseFirstPrompt = released.Add;
        var key = Guid.NewGuid();
        var resuming = headless.LaunchAsync(Reopen(key, session), CancellationToken.None);
        await Task.Delay(50);
        Volatile.Write(ref running, false);
        var result = await resuming.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.StartsWith(LaunchRow.ResumeFailedCode + ":", result.Reason);
        Assert.Equal((true, key), (Store()!.Launch(key)!.ResumeFailed, Store()!.LaunchOf(session)));
        Assert.Equal(key, Assert.Single(released));
    }

    // #8257 review: an adopted row is suspended until its keeper registers; recovery neither lists it nor, losing the pending claim, fails
    // it under a fresh nonce, so the resume's own keeper still registers at its adopt nonce.
    [Fact]
    public async Task Recovery_leaves_a_resume_still_waiting_for_its_keeper_alone()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var headless = Open(TimeSpan.FromMinutes(5), alive: _ => true, exited: _ => true);
        var key = Guid.NewGuid();
        var resuming = headless.LaunchAsync(Reopen(key, session), CancellationToken.None);
        await Task.Delay(50);
        Assert.Empty(headless.Suspended());
        Assert.NotNull(await headless.ResumeAsync(Start(key), session, CancellationToken.None));
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        var arguments = spawned[^1].Arguments;
        Assert.Null(await headless.Registration()!.RegisterAsync(key, Guid.Parse(Value(arguments, "--nonce")), Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Equal(LaunchOutcome.Started, (await resuming.WaitAsync(TimeSpan.FromSeconds(10))).Outcome);
    }

    // #8257 review: a host that stops after the resumed keeper registered but before it confirmed its load never answers the replay
    // started: it is unconfirmed while that keeper may still run, and resume-failed (the row marked) once the keeper is gone.
    // #9860 review (PRRT_kwDOVZt1Uc7JQnKS, PRRT_kwDOVZt1Uc7JQnKa): gone proves the end when exited is not wired, and the failure is raised
    // (ResumeFailed) and its spawn settings removed, as GiveUpResume does.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_replayed_resume_whose_load_a_restart_left_unconfirmed_is_failed_once_its_keeper_is_gone(bool goneOnly)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None)).Outcome);
        Assert.Null(Store()!.Register(key, Guid.Parse(Value(spawned[^1].Arguments, "--nonce")), Keeper.Identity));
        store!.Dispose();
        store = null; // the host stops; its keeper registered but never named the session
        HeadlessLauncher Ending(bool over) => goneOnly ? Open(gone: _ => over) : Open(exited: _ => over);

        Assert.Equal((true, false), (Store()!.Launch(key)!.Loading, Store()!.Launch(key)!.Registered));
        var before = spawned.Count;
        var waiting = await Ending(false).LaunchAsync(Reopen(key, session), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Unconfirmed, null), (waiting.Outcome, waiting.Session));
        Assert.True(Store()!.Launch(key)!.Loading);
        var ended = Ending(true);
        var raised = new List<string>();
        ended.ResumeFailed = (s, _) => raised.Add(s);
        var failed = await ended.LaunchAsync(Reopen(key, session), CancellationToken.None);
        Assert.Equal(LaunchOutcome.Failed, failed.Outcome);
        Assert.StartsWith(LaunchRow.ResumeFailedCode + ":", failed.Reason);
        Assert.Equal((true, false, key), (Store()!.Launch(key)!.ResumeFailed, Store()!.Launch(key)!.Loading, Store()!.LaunchOf(session)));
        Assert.Equal(before, spawned.Count);
        Assert.Equal(session, Assert.Single(raised));
        Assert.False(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));
    }

    // #8257 review: a replay of a resume whose row already exists never rewrites the spawn settings it was adopted with; a replay naming
    // another session is refused stale-source and the row is still recovered with its own settings.
    [Fact]
    public async Task A_replayed_resume_keeps_the_spawn_settings_its_row_was_adopted_with()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None)).Outcome);
        var file = Path.Combine(root, "launches", key.ToString("N") + ".json");
        var kept = File.ReadAllText(file);
        store!.Dispose();
        store = null; // the host stops before the resumed keeper registered

        var other = Path.Combine(root, "elsewhere");
        var replay = Reopen(key, Guid.NewGuid().ToString("D")) with { Directory = other, Model = "another-model", AllowAll = !Start(key).AllowAll };
        var refused = await Open(exited: _ => true).LaunchAsync(replay, CancellationToken.None);
        Assert.Equal(LaunchOutcome.Refused, refused.Outcome);
        Assert.Equal(kept, File.ReadAllText(file));
        Assert.Equal((true, key), (Store()!.Launch(key)!.Suspended, Store()!.LaunchOf(session)));
        // #8257 review: one whose checked folder differs from the kept one is refused, never started in a folder LaunchService did not check.
        var before = spawned.Count;
        var moved = await Open(exited: _ => true).LaunchAsync(Reopen(key, session) with { Directory = other }, CancellationToken.None);
        Assert.Equal(LaunchOutcome.Refused, moved.Outcome);
        Assert.Equal(before, spawned.Count);
        Assert.True(Store()!.Launch(key)!.Suspended);
        // The same session replayed with another model resumes the row as it was adopted.
        _ = Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session) with { Model = "another-model" }, CancellationToken.None);
        Assert.Equal(before + 1, spawned.Count);
        Assert.Equal((Start(key).Directory, Start(key).Model), (spawned[^1].Start.Directory, spawned[^1].Start.Model));
        Assert.Equal(kept, File.ReadAllText(file));
    }

    // #9860 review: LaunchService checks a retry's own permissions, so an allowAll replay of a resume adopted to ask is refused while the host
    // cannot answer permission prompts (never a keeper in Ask mode no one answers), and resumes in Ask once it can.
    [Fact]
    public async Task A_replay_of_a_resume_kept_to_ask_is_refused_while_the_host_cannot_answer_permissions()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session) with { AllowAll = false }, CancellationToken.None)).Outcome);
        store!.Dispose();
        store = null; // the host stops before the resumed keeper registered

        var before = spawned.Count;
        var refused = await Open(exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None);
        Assert.Equal(LaunchOutcome.Refused, refused.Outcome);
        Assert.Contains("permission", refused.Reason);
        Assert.Equal(before, spawned.Count);
        Assert.True(Store()!.Launch(key)!.Suspended);

        var answering = Open(TimeSpan.FromMilliseconds(50), exited: _ => true);
        answering.ApprovesPermissions = () => true;
        _ = answering.LaunchAsync(Reopen(key, session), CancellationToken.None);
        Assert.Equal(before + 1, spawned.Count);
        Assert.False(spawned[^1].Start.AllowAll);
    }

    // #8257 review: a suspended replay's slot proof is read before its nonce turns over: a stale one refuses it with no keeper, and the row
    // keeps its nonce, so the earlier attempt is left as it was.
    [Fact]
    public async Task A_suspended_replay_whose_slot_proof_went_stale_is_refused_and_keeps_its_row()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None)).Outcome);
        store!.Dispose();
        store = null; // the host stops before the resumed keeper registered

        var nonce = Store()!.Launch(key)!.Nonce;
        var before = spawned.Count;
        var refused = await Open(exited: _ => true).LaunchAsync(Reopen(key, session) with { StillFresh = () => "refused: the source's slot went stale" }, CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, "refused: the source's slot went stale"), (refused.Outcome, refused.Reason));
        Assert.Equal(before, spawned.Count);
        Assert.Equal((true, nonce), (Store()!.Launch(key)!.Suspended, Store()!.Launch(key)!.Nonce));
    }

    // #8257 review: a suspended replay refused after it took the first prompt's hold lets go of that hold only when it took it; the original
    // attempt's hold, still owed to its row, is kept.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_suspended_replay_releases_only_a_first_prompt_hold_it_took(bool heldBefore)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None)).Outcome);
        store!.Dispose();
        store = null;

        var holding = new System.Collections.Concurrent.ConcurrentDictionary<Guid, byte>();
        if (heldBefore) { holding[key] = 0; }
        var headless = Open(exited: _ => true);
        headless.HoldFirstPrompt = (request, _, _) => holding.TryAdd(request, 0) || true;
        headless.FirstPromptHeld = holding.ContainsKey;
        headless.ReleaseFirstPrompt = request => holding.TryRemove(request, out _);
        var refused = await headless.LaunchAsync(Reopen(key, session) with { StillFresh = () => "refused: the source's slot went stale" }, CancellationToken.None);

        Assert.Equal((LaunchOutcome.Refused, "refused: the source's slot went stale"), (refused.Outcome, refused.Reason));
        Assert.True(Store()!.Launch(key)!.Suspended);
        Assert.Equal(heldBefore, holding.ContainsKey(key));
    }

    // #8257 review (HwXmu): a refused resume lets go of its prompt and spawn settings while it still owns the request's claim, so a retry
    // arriving during that cleanup is refused as already starting, never left to lose its own prompt or settings to it.
    [Fact]
    public async Task A_retry_arriving_during_a_refused_resumes_cleanup_is_refused_as_already_starting()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        var headless = Open(TimeSpan.FromMilliseconds(50), exited: _ => true);
        Task<LaunchResult>? retry = null;
        headless.ReleaseFirstPrompt = _ => retry ??= headless.LaunchAsync(Reopen(key, session), CancellationToken.None);

        var refused = await headless.LaunchAsync(Reopen(key, session) with { StillFresh = () => "refused: the source's slot went stale" }, CancellationToken.None);

        Assert.Equal((LaunchOutcome.Refused, "refused: the source's slot went stale"), (refused.Outcome, refused.Reason));
        var result = await retry!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((LaunchOutcome.Refused, "this launch request is already starting"), (result.Outcome, result.Reason));
    }

    // #8257 review: recovery's give-up holds the request's claim while it marks the row, so a replay arriving meanwhile is refused as already
    // starting rather than taking the claim and having its own attempt failed under it.
    [Fact]
    public async Task A_replay_arriving_during_a_give_up_is_refused_and_the_give_up_fails_only_the_suspended_row()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None)).Outcome);
        store!.Dispose();
        store = null;
        Assert.True(Store()!.Launch(key)!.Suspended);

        HeadlessLauncher headless = null!;
        Task<LaunchResult>? replay = null;
        var armed = false;
        bool Enabled()
        {
            if (armed) { armed = false; replay = headless.LaunchAsync(Reopen(key, session), CancellationToken.None); }
            return on;
        }
        headless = Watch(new(Enabled, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, exited: _ => true)
        { CommitWait = TimeSpan.FromMilliseconds(50), KeeperCheck = TimeSpan.FromMilliseconds(10) });
        var before = spawned.Count;

        armed = true;
        headless.GiveUpResume(key, session, "its spawn settings were not kept");

        var result = await replay!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((LaunchOutcome.Refused, "this launch request is already starting"), (result.Outcome, result.Reason));
        Assert.Equal(before, spawned.Count);
        Assert.True(Store()!.Launch(key)!.ResumeFailed);
    }

    // #8257 review: a holder read that throws after the claim is taken leaves no claim behind, so a retry is not refused as already starting.
    [Fact]
    public async Task A_resume_whose_holder_check_throws_leaves_no_claim_behind()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var headless = Open(TimeSpan.FromMilliseconds(50), exited: _ => true);
        var key = Guid.NewGuid();
        var calls = 0;
        await Assert.ThrowsAsync<IOException>(() => headless.LaunchAsync(Reopen(key, session) with { Holder = () => ++calls < 2 ? null : throw new IOException("unreadable") }, CancellationToken.None));
        Assert.Equal(2, calls);
        var retried = await headless.LaunchAsync(Reopen(key, session), CancellationToken.None);
        Assert.NotEqual("this launch request is already starting", retried.Reason);
    }

    // #8257 review: startup's holder check runs inside the nonce update; a holder seen there leaves the row suspended and spawns nothing.
    [Fact]
    public async Task A_suspended_resume_whose_holder_appears_in_the_nonce_update_stays_suspended()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None)).Outcome);
        store!.Dispose();
        store = null; // the host stops before the resumed keeper registered

        var nonce = Store()!.Launch(key)!.Nonce;
        var before = spawned.Count;
        Assert.Equal("taken", await Open(exited: _ => true).ResumeAsync(Start(key) with { Holder = () => "taken" }, session, CancellationToken.None));
        Assert.Equal(before, spawned.Count);
        Assert.Equal((true, false, nonce), (Store()!.Launch(key)!.Suspended, Store()!.Launch(key)!.ResumeFailed, Store()!.Launch(key)!.Nonce));
    }

    // #8257 review: a replay naming another session than its confirmed row is refused stale-source, never answered with the row's session.
    [Fact]
    public async Task A_replayed_resume_naming_another_session_than_its_confirmed_row_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var ended = true;
        var headless = Open(exited: k => Volatile.Read(ref ended));
        var key = Guid.NewGuid();
        var resuming = headless.LaunchAsync(Reopen(key, session), CancellationToken.None);
        Volatile.Write(ref ended, false);
        Assert.Null(await headless.Registration()!.RegisterAsync(key, Guid.Parse(Value(spawned[^1].Arguments, "--nonce")), Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Equal(LaunchOutcome.Started, (await resuming).Outcome);
        var before = spawned.Count;
        var replay = await headless.LaunchAsync(Reopen(key, Guid.NewGuid().ToString("D")), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, null), (replay.Outcome, replay.Session));
        Assert.StartsWith("stale-source", replay.Reason);
        Assert.Equal(before, spawned.Count);
    }

    // #8257 review: a replayed resume whose kept spawn settings are gone is refused (as recovery refuses that row), never spawned with the
    // replay's own settings; the row stays suspended.
    [Fact]
    public async Task A_replayed_resume_whose_spawn_settings_were_lost_is_refused_not_spawned()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None)).Outcome);
        store!.Dispose();
        store = null; // the host stops before the resumed keeper registered
        File.Delete(Path.Combine(root, "launches", key.ToString("N") + ".json"));

        var before = spawned.Count;
        var result = await Open(exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, "its spawn settings were not kept, so it was not resumed"), (result.Outcome, result.Reason));
        Assert.Equal(before, spawned.Count);
        Assert.True(Store()!.Launch(key)!.Suspended);
    }

    // #8257 review: a holder read that throws inside the adopt's transaction leaves no claim, prompt hold or kept settings: a retry of the
    // same request resumes rather than being refused as already starting.
    [Fact]
    public async Task A_headless_resume_whose_adopt_throws_leaves_no_claim_and_can_be_retried()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (old, session) = await Ended();
        var headless = Open(TimeSpan.FromMilliseconds(50), exited: _ => true);
        var reads = -1;
        var prompt = headless.HoldFirstPrompt;
        headless.HoldFirstPrompt = (request, text, peer) => { Interlocked.CompareExchange(ref reads, 0, -1); return prompt?.Invoke(request, text, peer) ?? true; };
        var released = new List<Guid>();
        headless.ReleaseFirstPrompt = released.Add;
        string? Holder() => Volatile.Read(ref reads) >= 0 && Interlocked.Increment(ref reads) == 2 ? throw new IOException("the holders could not be read") : null;
        var key = Guid.NewGuid();
        var before = spawned.Count;
        await Assert.ThrowsAsync<IOException>(() => headless.LaunchAsync(Reopen(key, session) with { Holder = Holder }, CancellationToken.None));
        Assert.Equal(key, Assert.Single(released));
        Assert.Equal(before, spawned.Count);
        Assert.Null(Store()!.Launch(key));
        Assert.Equal((false, old), (Store()!.Launch(old)!.GivenUp, Store()!.LaunchOf(session)));
        Assert.False(File.Exists(Path.Combine(root, "launches", key.ToString("N") + ".json")));

        var retried = await headless.LaunchAsync(Reopen(key, session), CancellationToken.None);
        Assert.Equal(LaunchOutcome.Unconfirmed, retried.Outcome);
        Assert.Equal(before + 1, spawned.Count);
    }

    // #8257 review: a resumed keeper the host cannot read (exited unknown, alive false) is not proof it ended: the row is not marked
    // resume-failed, since that mark is permanent.
    [Fact]
    public async Task A_headless_resume_whose_keeper_cannot_be_read_is_not_marked_resume_failed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var resuming = true;
        var headless = Open(TimeSpan.FromMilliseconds(300), alive: _ => false, exited: _ => Volatile.Read(ref resuming) ? true : null);
        var key = Guid.NewGuid();
        var launching = headless.LaunchAsync(Reopen(key, session), CancellationToken.None);
        Volatile.Write(ref resuming, false);
        var result = await launching.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.False(Store()!.Launch(key)!.ResumeFailed);
        Assert.True(Store()!.Launch(key)!.Suspended);
    }

    // #8257 review: FailResume marks only a row still resuming; a resume's row whose keeper confirmed its load is never failed afterwards.
    [Fact]
    public async Task A_confirmed_resume_is_never_marked_resume_failed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (old, session) = await Ended();
        Assert.True(Store()!.Suspend(old, Keeper.Identity));
        var nonce = Guid.NewGuid();
        Assert.True(Store()!.Resume(old, nonce));
        Assert.Null(Store()!.Register(old, nonce, Keeper.Identity));
        Assert.True(Store()!.Launch(old)!.Loading);
        Assert.Null(Open().Launch()!.CommitSession(old, Keeper.Identity, session));
        Assert.False(Store()!.FailResume(old, nonce));
        Assert.Equal((false, true), (Store()!.Launch(old)!.ResumeFailed, Store()!.Launch(old)!.Registered));
    }

    // #8257 review: after a restart, a loading row whose keeper may still run is watched on KeeperCheck after the sweep pass (not looked at
    // once), and is marked resume-failed once its keeper is proven exited.
    [Fact]
    public async Task A_loading_row_a_restart_left_is_watched_by_the_sweep_until_its_keeper_exits()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (_, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None)).Outcome);
        Assert.Null(Store()!.Register(key, Guid.Parse(Value(spawned[^1].Arguments, "--nonce")), Keeper.Identity));
        store!.Dispose();
        store = null;

        bool? gone = false;
        var passes = 0;
        var swept = 0;
        var gate = new SemaphoreSlim(0);
        // #9861 review: each state counts only once the sweep pass's wait has completed (never the first RecoverLoading at Recover), and each
        // wait is on an explicit signal from the probe or the failure, not a poll.
        var (live, unreadable, failed) = (Signal(), Signal(), Signal());
        var restarted = new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, exited: _ => gone, gone: _ =>
            {
                var now = gone;
                if (Volatile.Read(ref swept) == 1) { (now switch { false => live, null => unreadable, _ => null })?.TrySetResult(); }
                return now == true;
            })
        {
            SweepDelay = async () => { Interlocked.Increment(ref passes); await gate.WaitAsync(); Volatile.Write(ref swept, 1); },
            KeeperCheck = TimeSpan.FromMilliseconds(20),
            ResumeFailed = (_, _) => failed.TrySetResult(),
        };
        restarted.Recover();
        gate.Release();
        await live.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Store()!.Launch(key)!.Loading);
        gone = null; // unreadable: still not proof
        await unreadable.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Store()!.Launch(key)!.Loading);
        gone = true;
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Store()!.Launch(key)!.ResumeFailed);
        Assert.Equal(1, Volatile.Read(ref passes));

        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    // Crash safety (m827 condition 3): a host that stops after the adopt committed but before the new keeper registered finds the new row
    // suspended with its spawn settings, kept before the commit, and resumes it as an update's; the session is never left unowned.
    [Fact]
    public async Task A_host_stopped_mid_resume_resumes_the_adopted_session_at_its_next_start()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (old, session) = await Ended();
        var key = Guid.NewGuid();
        Assert.Equal(LaunchOutcome.Unconfirmed, (await Open(TimeSpan.FromMilliseconds(50), exited: _ => true).LaunchAsync(Reopen(key, session), CancellationToken.None)).Outcome);
        store!.Dispose();
        store = null; // the host stops; its keeper never registered

        var headless = Open();
        Assert.Equal(new HeadlessSuspended(key, session, @"C:\work", "gpt-6.1-sol", true, 0), Assert.Single(headless.Suspended()));
        Assert.Equal((true, key, InputOwner.Inbox), (Store()!.Launch(old)!.GivenUp, Store()!.LaunchOf(session), Store()!.OwnerOf(session)));
        var resuming = headless.ResumeAsync(Start(key), session, CancellationToken.None);
        var arguments = spawned[^1].Arguments;
        Assert.Equal(session, Value(arguments, "--resume"));
        Assert.Null(await headless.Registration()!.RegisterAsync(key, Guid.Parse(Value(arguments, "--nonce")), Keeper));
        Assert.Null(headless.Launch()!.CommitSession(key, Keeper.Identity, session));
        headless.Committed(key, session);
        Assert.Null(await resuming);
        Assert.Equal(key, Store()!.LaunchOf(session));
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

    sealed class WindowsTheoryAttribute : TheoryAttribute { public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) { Skip = "headless keepers run only on Windows"; } } }
}