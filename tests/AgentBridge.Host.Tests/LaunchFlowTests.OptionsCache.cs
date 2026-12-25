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
        var others = Enumerable.Range(0, 3).Select(_ => Task.Run(() => launcher.OptionsAsync())).ToList();
        await Task.Delay(200);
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

    sealed class Admitting : IHeadlessLauncher
    {
        public volatile string? Full;
        public bool Composed => true;
        public string? Admits() => Full;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct) => throw new InvalidOperationException("not launched here");
    }

    static string Json(LaunchOptions o) => System.Text.Json.JsonSerializer.Serialize(o, ProtocolJson.Options);
}
