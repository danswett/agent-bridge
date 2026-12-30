using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #7698 S3: launch.options is read once for everyone asking at the same time, and while a channel watches (so the recheck keeps it
// current) an ask at an unmoved version and unmoved mark (agents found, workspaces, resumable candidates, git, the checked sessions'
// ownership) is answered from the last read, its live parts read again. Unwatched, every ask reads afresh.
public sealed partial class LaunchFlowTests
{
    [Fact]
    public async Task Askers_at_the_same_time_share_one_read()
    {
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var finds = 0;
        locator.Finding = () => Interlocked.Increment(ref finds);
        await launcher.OptionsAsync();
        var perRead = Interlocked.Exchange(ref finds, 0);

        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource();
        locator.Finding = () => { Interlocked.Increment(ref finds); entered.TrySetResult(); gate.Wait(Patience); };
        var first = Task.Run(() => launcher.OptionsAsync());
        await entered.Task.WaitAsync(Patience);
        // #10599: asked from this thread, each asker joins the read in flight before its call returns (under versionGate, before any
        // await), so how soon the pool would have started it no longer matters.
        var others = Enumerable.Range(0, 3).Select(_ => launcher.OptionsAsync()).ToList();
        Assert.All(others, t => Assert.False(t.IsCompleted));
        gate.Set();
        var answers = await Task.WhenAll([first, .. others]).WaitAsync(Patience);

        Assert.Equal(perRead, finds);
        Assert.All(answers, a => Assert.Equal(Json(answers[0]), Json(a)));
    }

    [Fact]
    public async Task While_watched_an_ask_at_an_unmoved_version_is_answered_without_reading_again()
    {
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        var checks = 0;
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow), folderCheck: _ => Interlocked.Increment(ref checks));
        launcher.Watched(1);
        var first = await launcher.OptionsAsync();
        Assert.NotEqual(0, Interlocked.Exchange(ref checks, 0));

        var second = await launcher.OptionsAsync();

        Assert.Equal(0, Volatile.Read(ref checks));
        Assert.Equal(Json(first), Json(second));
    }

    [Fact]
    public async Task While_watched_git_changing_is_found_on_the_next_ask()
    {
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        var stamp = "git 1";
        var checks = 0;
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow), gitStamp: () => stamp, folderCheck: _ => Interlocked.Increment(ref checks));
        launcher.Watched(1);
        await launcher.OptionsAsync();
        Interlocked.Exchange(ref checks, 0);
        await launcher.OptionsAsync();
        var unmoved = Interlocked.Exchange(ref checks, 0);

        stamp = "git 2";
        await launcher.OptionsAsync();

        Assert.Equal(0, unmoved);
        Assert.NotEqual(0, Volatile.Read(ref checks));
    }

    [Fact]
    public async Task Unwatched_every_ask_reads_afresh()
    {
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        await launcher.OptionsAsync();
        locator.Installed.Remove("copilot");

        var second = await launcher.OptionsAsync();

        Assert.DoesNotContain(second.Agents, a => a.Id == "copilot");
    }

    [Fact]
    public async Task A_held_answer_is_what_a_fresh_read_gives_its_live_parts_read_again()
    {
        starter.Registers = false;
        var headless = new Admitting();
        var (agentLaunch, headlessOn) = (false, false);
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        var checks = 0;
        var launcher = Launcher(Config(), headless: headless, headlessOn: () => headlessOn, agentLaunchCheck: () => agentLaunch, folderCheck: _ => Interlocked.Increment(ref checks));
        launcher.Watched(1);
        await launcher.OptionsAsync();
        screens.Rows =
        [
            "╭──────────────────────────╮",
            "│ Confirm folder trust     │",
            "│ ╭──────────────────────╮ │",
            $"│ │ {app} │ │",
            "│ ╰──────────────────────╯ │",
            "│                          │",
            "│ Copilot can read files in this folder and, with your permission, edit them or run code and shell commands. It will   │",
            "│ remember your permissions for the rest of this session.                                                              │",
            "│                          │",
            "│ Do you trust the files in this folder?                                                                               │",
            "│                          │",
            "│ ❯ 1. Yes                 │",
            "│   2. Yes, and remember this folder for future sessions │",
            "│   3. No (Esc)            │",
            "│                          │",
            "│ ↑/↓ to navigate · enter to select · esc to cancel │",
            "╰──────────────────────────╯",
        ];
        var launched = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Workspace = "App", Prompt = "fixture" }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, launched.Outcome);
        (agentLaunch, headlessOn) = (true, true);
        // The launch's trust question arrives after it returns: settle until two asks agree.
        int? last = null;
        await WaitAsync(async () => { var v = (await launcher.OptionsAsync()).Version; (var same, last) = (v == last, v); return same; });
        Interlocked.Exchange(ref checks, 0);

        var held = await launcher.OptionsAsync();
        headless.Full = "full";
        var heldAfter = await launcher.OptionsAsync();
        Assert.Equal(0, Volatile.Read(ref checks));
        launcher.Watched(0);
        var fresh = await launcher.OptionsAsync();

        Assert.NotNull(held.Busy);
        Assert.NotNull(held.Trust);
        Assert.True(held.AgentLaunch);
        Assert.True(held.Headless);
        Assert.Null(heldAfter.Headless);
        Assert.Equal(Json(fresh), Json(heldAfter));
    }

    [Fact]
    public async Task One_askers_cancellation_leaves_the_shared_read_to_the_others_and_a_failed_read_is_not_kept()
    {
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        launcher.Watched(1);
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource();
        var fail = true;
        locator.Finding = () => { entered.TrySetResult(); gate.Wait(Patience); if (fail) { throw new IOException("fixture"); } };
        using var cancel = new CancellationTokenSource();
        var leaving = Task.Run(() => launcher.OptionsAsync(cancel.Token));
        await entered.Task.WaitAsync(Patience);
        var staying = Task.Run(() => launcher.OptionsAsync());
        await Task.Delay(100);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.WaitAsync(Patience));
        Assert.False(staying.IsCompleted);
        gate.Set();
        await Assert.ThrowsAsync<IOException>(() => staying.WaitAsync(Patience));

        fail = false;
        var finds = 0;
        locator.Finding = () => Interlocked.Increment(ref finds);
        await launcher.OptionsAsync();
        Assert.NotEqual(0, finds);
    }

    [Fact]
    public async Task A_trust_question_that_cannot_be_read_is_one_question_while_it_stays()
    {
        starter.Registers = false;
        var launcher = Launcher(Config());
        screens.Rows =
        [
            "╭──────────────────────────╮",
            "│ Confirm folder trust     │",
            "│ Do you trust the files in this folder?                                                                               │",
            "│ ❯ 1. Yes                 │",
            "│   3. No (Esc)            │",
            "╰──────────────────────────╯",
        ];
        var launched = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Workspace = "App", Prompt = "fixture" }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, launched.Outcome);
        await Task.Delay(300);
        var before = (await launcher.OptionsAsync()).Version;

        await Task.Delay(500);

        Assert.Equal(before, (await launcher.OptionsAsync()).Version);
    }

    // #10056 review: what a held read keeps is read again when it can move with no event or mark of its own.
    [Fact]
    public async Task A_session_live_before_the_launcher_that_ends_moves_the_version()
    {
        Live("55555555-5555-4555-8555-555555555555", 901);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var launcher = Launcher(Config(), time: time);
        var told = Notices(launcher);

        f.Processes.Exit(AgentKind.Copilot, 901);
        for (var i = 0; i < 200 && told.Count == 0; i++) { await source.RefreshAsync(); time.Advance(NoticeDelay); await Task.Delay(10); }

        Assert.Equal([2], told);
    }

    // #10179: Changed is raised off the discovery thread, so the upsert of a session live before the launcher can arrive after it is
    // built. That session has not moved, so the version must not.
    [Fact]
    public async Task A_late_upsert_of_a_session_live_before_the_launcher_does_not_move_the_version()
    {
        const string id = "55555555-5555-4555-8555-555555555555";
        Live(id, 901);
        var late = new LateSource(source);
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow), discovery: late);
        var before = (await launcher.OptionsAsync()).Version;

        late.Deliver(new SessionChange(SessionChangeKind.Upserted, id, source.Get(id), source.Revision));

        Assert.Equal(before, (await launcher.OptionsAsync()).Version);
    }

    // #10183 review: a queued upsert older than the snapshot, with a model the session has since left, is already
    // superseded by the seed, so it neither overwrites the model nor moves the version.
    [Fact]
    public async Task A_late_upsert_older_than_the_seed_does_not_move_the_version()
    {
        const string id = "66666666-6666-4666-8666-666666666666";
        Live(id, 902);
        var late = new LateSource(source);
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow), discovery: late);
        var before = (await launcher.OptionsAsync()).Version;
        var stale = source.Get(id)! with { Model = "an-older-model" };

        late.Deliver(new SessionChange(SessionChangeKind.Upserted, id, stale, source.Revision));
        late.Deliver(new SessionChange(SessionChangeKind.Upserted, id, source.Get(id), source.Revision));

        Assert.Equal(before, (await launcher.OptionsAsync()).Version);
    }

    // #10183 review: past the seed's revision the cutoff skips nothing, so the model decides: the same model is not a move,
    // a new one is.
    [Fact]
    public async Task An_upsert_newer_than_the_seed_moves_the_version_only_for_a_new_model()
    {
        const string id = "77777777-7777-4777-8777-777777777777";
        Live(id, 903);
        var late = new LateSource(source);
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow), discovery: late);
        var before = (await launcher.OptionsAsync()).Version;
        var newer = source.Revision + 1;

        late.Deliver(new SessionChange(SessionChangeKind.Upserted, id, source.Get(id), newer));
        Assert.Equal(before, (await launcher.OptionsAsync()).Version);

        late.Deliver(new SessionChange(SessionChangeKind.Upserted, id, source.Get(id)! with { Model = "a-newer-model" }, newer + 1));
        Assert.NotEqual(before, (await launcher.OptionsAsync()).Version);
    }

    // #10163: a held read also moves with discovery's own list (its Changed comes after it), a start folder coming, and a resume
    // this host started that is still running.
    [Fact]
    public async Task While_watched_a_session_discovery_lists_before_it_tells_leaves_the_resumable_list()
    {
        const string other = "88888888-8888-4888-8888-888888888888";
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        Live(other, 904);
        var late = new LateSource(source);
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow), discovery: late);
        launcher.Watched(1);
        Assert.Contains(Newest, (await launcher.OptionsAsync()).Resumable.Select(r => r.Id));

        late.Also = [source.Get(other)! with { Id = Newest }];

        Assert.DoesNotContain(Newest, (await launcher.OptionsAsync()).Resumable.Select(r => r.Id));
    }

    [Fact]
    public async Task While_watched_a_session_in_a_start_folder_made_later_is_offered_on_the_next_ask()
    {
        var start = Path.Combine(app, Folders.StartFolder);
        Resumable(Newest, start, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        launcher.Watched(1);
        Assert.DoesNotContain(Newest, (await launcher.OptionsAsync()).Resumable.Select(r => r.Id));

        Directory.CreateDirectory(start);

        Assert.Contains(Newest, (await launcher.OptionsAsync()).Resumable.Select(r => r.Id));
    }

    [Fact]
    public async Task While_watched_a_session_a_resume_here_still_runs_leaves_the_resumable_list()
    {
        starter.Registers = false;
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(50));
        launcher.Watched(1);
        Assert.Contains(Newest, (await launcher.OptionsAsync()).Resumable.Select(r => r.Id));

        // Awaited first: the starter lists its pid before the launch records where it ran, so a wait on the pid could ask too soon.
        await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Resume = Newest, Prompt = "carry on", Permissions = "ask" }, "test");
        Assert.Single(starter.Pids);

        Assert.DoesNotContain(Newest, (await launcher.OptionsAsync()).Resumable.Select(r => r.Id));
    }

    // r5085251599: a live session's model is offered from what discovery lists, which moves before its Changed is told, so a held
    // read moves with it, also with no resumable list asked for.
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task While_watched_a_live_model_that_changed_before_its_event_is_offered_on_the_next_ask(int resumeCount)
    {
        const string id = "99999999-9999-4999-8999-999999999999";
        Live(id, 905);
        var late = new LateSource(source);
        late.Also = [source.Get(id)! with { Id = Newest, Model = "model-before" }];
        var launcher = Launcher(Config(c => c with { ResumeCount = resumeCount }), time: new FakeTimeProvider(DateTimeOffset.UtcNow), discovery: late);
        launcher.Watched(1);
        Assert.Contains("model-before", (await launcher.OptionsAsync()).Agents.Single(a => a.Id == "copilot").Models);

        late.Also = [source.Get(id)! with { Id = Newest, Model = "model-after" }];

        Assert.Contains("model-after", (await launcher.OptionsAsync()).Agents.Single(a => a.Id == "copilot").Models);
    }

    // r5085251555: the mark's own reads (a folder on a dead share, git's stamp) block on the asker's budget like the rest of the
    // read, and a mark not taken in time is a changed one: the read is not held.
    [Fact]
    public async Task While_watched_a_mark_that_does_not_finish_within_the_budget_is_not_waited_for()
    {
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        using var stuck = new ManualResetEventSlim(false);
        using var entered = new SemaphoreSlim(0);
        var block = false;
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var launcher = Launcher(Config(), time: time, gitStamp: () => { if (Volatile.Read(ref block)) { entered.Release(); stuck.Wait(); } return "git"; });
        launcher.Watched(1);
        await launcher.OptionsAsync();
        Volatile.Write(ref block, true);
        try
        {
            var ask = launcher.OptionsAsync();
            Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(10)));
            time.Advance(TimeSpan.FromSeconds(60));

            Assert.NotNull(await ask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally { Volatile.Write(ref block, false); stuck.Set(); }

        Assert.Contains(Newest, (await launcher.OptionsAsync()).Resumable.Select(r => r.Id));
    }

    // The fixture's source, its Changed held back until the test delivers one.
    sealed class LateSource(ISessionSource inner) : ISessionSource
    {
        public long Revision => inner.Revision;
        public event EventHandler<SessionChange>? Changed;
        public void Deliver(SessionChange change) => Changed?.Invoke(this, change);
        // Listed with no Changed told for them.
        public volatile IReadOnlyList<Session> Also = [];
        public IReadOnlyList<Session> Snapshot() => [.. inner.Snapshot(), .. Also];
        public (long Revision, IReadOnlyList<Session> Sessions) RevisedSnapshot() { var (r, s) = inner.RevisedSnapshot(); return (r, [.. s, .. Also]); }
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) => inner.Get(id);
        public SessionSubscription Subscribe() => inner.Subscribe();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => inner.RefreshAsync(cancellationToken);
        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task While_watched_a_workspace_folder_made_later_is_offered_on_the_next_ask()
    {
        var later = Path.Combine(f.Root, "later");
        var launcher = Launcher(Config(c => c with { Workspaces = [.. c.Workspaces, new("Later", later, false)] }), time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        launcher.Watched(1);
        Assert.DoesNotContain((await launcher.OptionsAsync()).Workspaces, w => w.Label == "Later");

        Directory.CreateDirectory(later);

        Assert.Contains((await launcher.OptionsAsync()).Workspaces, w => w.Label == "Later");
    }

    [Fact]
    public async Task While_watched_agency_profiles_follow_the_catalog()
    {
        locator.Installed["agency"] = @"C:\fake\agency.exe";
        agency.Profiles = "Profiles:\n  home\n";
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var launcher = new LaunchService(new DeliveryGate(), source, probe, screens, starter, locator, new AgencyCatalog(agency, clock),
            new LaunchServiceOptions { Time = clock, CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome, Config = Config(), PlatformSupported = true, IsSystemDirectory = _ => false });
        launcher.Watched(1);
        await launcher.OptionsAsync();

        agency.Profiles = "Profiles:\n  home\n  work\n";
        clock.Advance(TimeSpan.FromMinutes(11));

        Assert.Equal(["home", "work"], (await launcher.OptionsAsync()).Agents.Single(a => a.Id == "agency").Profiles!);
    }

    [Fact]
    public async Task While_watched_a_resumable_session_updated_within_the_same_second_is_found()
    {
        var at = new DateTimeOffset(DateTimeOffset.UtcNow.AddHours(-1).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var yaml = Path.Combine(Directory.CreateDirectory(Path.Combine(f.CopilotHome, "session-state", Newest)).FullName, "workspace.yaml");
        void Write(DateTimeOffset u) => File.WriteAllText(yaml, $"id: {Newest}\ncwd: '{app}'\nsummary: Newest\nupdated_at: {u.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}\n");
        Write(at.AddMilliseconds(100));
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        launcher.Watched(1);
        await launcher.OptionsAsync();

        Write(at.AddMilliseconds(600));

        await WaitAsync(async () => (await launcher.OptionsAsync()).Resumable.Single(r => r.Id == Newest).UpdatedAt == at.AddMilliseconds(600));
    }

    [Fact]
    public async Task While_watched_a_stuck_ownership_recheck_returns_at_the_budget_without_the_unchecked_session()
    {
        var owners = new BlocksLater();
        var (service, time, _) = await BudgetedAsync(hold: false, ownership: _ => owners);
        service.Watched(1);
        Assert.Contains(Stuck, (await service.OptionsResolvedAsync()).Options.Resumable.Select(r => r.Id));
        try
        {
            owners.Block = true;
            var call = service.OptionsResolvedAsync();
            await owners.Reached.Task.WaitAsync(Patience);
            time.Advance(TimeSpan.FromSeconds(60));

            Assert.DoesNotContain(Stuck, (await call.WaitAsync(Patience)).Options.Resumable.Select(r => r.Id));
        }
        finally { owners.Release.Set(); }
    }

    sealed class BlocksLater : IInputOwnership
    {
        public volatile bool Block;
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new();
        public bool InboxOwns(string sessionId)
        {
            if (Block && sessionId == Stuck) { Reached.TrySetResult(); Release.Wait(); }
            return false;
        }
    }

    sealed class Admitting : IHeadlessLauncher
    {
        public volatile string? Full;
        public bool Composed => true;
        public string? Admits() => Full;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("not launched here");
    }

    static string Json(LaunchOptions o) => System.Text.Json.JsonSerializer.Serialize(o, ProtocolJson.Options);
}
