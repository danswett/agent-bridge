using AgentBridge.Host;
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

    HeadlessLauncher Open(TimeSpan? wait = null) => new(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
        (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }) { CommitWait = wait ?? TimeSpan.FromSeconds(30) };

    static HeadlessStart Start(Guid key) => new(new LaunchRequest { Request = key.ToString("D"), Agent = "copilot", Workspace = "App", Headless = true, Prompt = "hello" },
        key, "phone", @"C:\work", @"C:\fake\copilot.exe", "gpt-6.1-sol", true, new Dictionary<string, string?> { ["COPILOT_GITHUB_TOKEN"] = "pat" });

    readonly System.Collections.Concurrent.ConcurrentQueue<(Guid Request, string Prompt, string Peer)> held = new();
    readonly System.Collections.Concurrent.ConcurrentQueue<(Guid Request, string Session)> delivered = new();

    HeadlessLauncher Watch(HeadlessLauncher headless)
    {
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

    // A replay of a committed launch, on a host started again over the same store, answers with its session and starts nothing.
    [Fact]
    public async Task A_replayed_committed_launch_answers_its_session_and_starts_no_keeper()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var first = Open();
        var (key, _, launching) = await Begin(first);
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(first.Launch()!.CommitSession(key, Keeper.Identity, session));
        first.Committed(key, session);
        Assert.Equal(session, (await launching).Session);

        held.Clear();
        var again = Watch(Open());
        var replay = await again.LaunchAsync(Start(key), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Started, session), (replay.Outcome, replay.Session));
        Assert.Single(spawned);
        Assert.Empty(held);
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
        var restarted = new HeadlessLauncher(() => on, Store, () => account, root, () => @"C:\fake\copilot.exe",
            (start, arguments) => { spawned.Add((start, arguments)); return Keeper; }, clock: () => now) { SweepDelay = () => release.Task };
        restarted.Recover();
        // A survivor that never registered is refused during the grace too: it was not spawned by this incarnation.
        Assert.Equal(KeeperRegistration.NotSpawned, await restarted.Registration()!.RegisterAsync(key, nonce, Keeper));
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
    public async Task Off_or_signed_out_it_is_refused_and_starts_nothing(string why, string reason)
    {
        on = why != "off";
        if (why == "signed-out") { account = null; }
        var result = await Open().LaunchAsync(Start(Guid.NewGuid()), CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, reason), (result.Outcome, result.Reason));
        Assert.Empty(spawned);
        if (why == "off") { Assert.False(Directory.Exists(root)); }
    }
}