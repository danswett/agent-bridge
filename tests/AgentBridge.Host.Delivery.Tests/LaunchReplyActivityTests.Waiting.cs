using AgentBridge.Protocol;
using Xunit;

// #4742: a launch left waiting for a person stays listed until the person acts or the thing dies. Nothing here answers one.
public sealed partial class LaunchReplyActivityTests
{
    static string[] Window(string screen) => screen switch
    {
        "bypass" => [" WARNING: Claude Code running in Bypass Permissions mode", " ❯ 1. No, exit", "   2. Yes, I accept"],
        "hooks" => ["Hooks need review"],
        "codex-trust" => ["Trust this folder?", "❯ 1. Trust and continue", "  2. Quit"],
        "answered" => [],
        _ => Rig.Trust,
    };

    [Theory]
    [InlineData("trust", "to trust its folder")]
    [InlineData("bypass", "to confirm Bypass Permissions mode (Allow all)")]
    [InlineData("hooks", "for its hooks to be trusted")]
    public async Task A_launch_still_at_a_question_when_following_ends_stays_listed_for_the_machine_until_its_process_exits(string screen, string asking)
    {
        await using var r = new Rig { Registers = false };
        r.Rows = screen == "trust" ? r.WholeTrust : Window(screen);
        await r.BeginAsync(followed: false);
        var during = r.Launcher.TrustQuestions();
        await r.EndFollowingAsync();
        var ended = r.Now;
        r.Advance(TimeSpan.FromHours(4));
        var q = Assert.Single(r.Launcher.TrustQuestions());
        Assert.False(q.Answerable);
        var at = Assert.NotNull(q.WasAskingAt);
        Assert.InRange(at, q.AskedAt, ended);
        Assert.True(at > q.AskedAt, "the time of the last read, not of the first");
        Assert.Equal($"Waiting at a question: answer at the machine Test box. It was asking at {at:HH:mm} (that machine's time) {asking}; its window is no longer read, so it can't be answered from here.", q.AtMachine);
        Assert.Equal((null, null, null), (q.Root, q.RootNote, q.Warning));
        if (screen == "trust") { Assert.Equal(Assert.Single(during).Id, q.Id); }
        r.Gone = true;
        Assert.Empty(r.Launcher.TrustQuestions());
        r.Gone = false;
        Assert.Empty(r.Launcher.TrustQuestions());
    }

    [Theory]
    [InlineData(false, "answered")]
    // Registered, so listed as a session, though its window was never seen ready.
    [InlineData(true, "trust")]
    public async Task A_launch_whose_question_left_its_window_or_whose_session_registered_is_not_listed_after_following(bool registers, string screen)
    {
        await using var r = new Rig { Registers = registers, Rows = Window("trust") };
        await r.BeginAsync(followed: false);
        r.Rows = Window(screen);
        await r.EndFollowingAsync();
        if (registers) { await r.LeaveAsync(); }
        Assert.Empty(r.Launcher.TrustQuestions());
    }

    [Fact]
    public async Task A_waiting_launch_over_the_cap_is_logged_and_listed_once_an_older_one_goes()
    {
        await using var r = new Rig(remote: false, mostListed: 1) { Registers = false, Rows = Window("codex-trust") };
        await r.BeginCodexAsync();
        await r.EndCodexFollowingAsync();
        var oldest = Assert.Single(r.Launcher.TrustQuestions());
        var started = r.LastStartedAt;
        await r.BeginCodexAsync();
        await r.EndCodexFollowingAsync(() => r.Logged.Any(l => l.EndsWith("is not listed: 1 launches already are; it is listed once one of them goes", StringComparison.Ordinal)));
        var full = Assert.Single(r.Launcher.TrustQuestions());
        Assert.Equal((oldest.Id, $"{oldest.Label} (1 more waiting, not listed)"), (full.Id, full.Label));
        r.Exited.Add(started);
        var next = Assert.Single(r.Launcher.TrustQuestions());
        Assert.NotEqual(oldest.Id, next.Id);
        Assert.Equal(oldest.Label, next.Label);
    }


    // What the one notice per launch is kept by (PushNotifier.LaunchOf).
    [Fact]
    public async Task A_window_that_cannot_be_read_in_full_changes_its_question_id_but_never_when_it_was_first_asked()
    {
        await using var r = new Rig { Registers = false, Rows = Rig.Trust };
        await r.BeginAsync(followed: false);
        var first = Assert.Single(r.Launcher.TrustQuestions());
        await r.EndFollowingAsync();
        var last = Assert.Single(r.Launcher.TrustQuestions());
        Assert.NotEqual(first.Id, last.Id);
        Assert.Equal((first.Agent, first.AskedAt), (last.Agent, last.AskedAt));
    }

    [Fact]
    public void Sixteen_waiting_launches_are_listed_unless_a_test_lowers_it() =>
        Assert.Equal(16, new AgentBridge.Host.Delivery.Launch.LaunchServiceOptions { CopilotHome = "c", ClaudeHome = "c", CodexHome = "c" }.MostLeftListed);

    [Fact]
    public async Task A_launch_that_dies_while_followed_with_the_list_full_is_not_logged_as_waiting()
    {
        await using var r = new Rig(remote: false, mostListed: 1) { Registers = false, Rows = Window("codex-trust") };
        await r.BeginCodexAsync();
        await r.EndCodexFollowingAsync();
        await r.BeginCodexAsync();
        r.Exited.Add(r.LastStartedAt);
        await r.EndCodexFollowingAsync(() => r.Launcher.PendingCodexLaunches().Count == 0);
        // The line, if any, follows at once on the thread that ended the following.
        await Task.Delay(200);
        Assert.DoesNotContain(r.Logged, l => l.Contains("is waiting at a question but is not listed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_waiting_launch_leaves_the_list_once_its_session_registers()
    {
        await using var r = new Rig { Registers = false, Rows = Window("trust") };
        await r.BeginAsync(followed: false);
        await r.EndFollowingAsync();
        Assert.Single(r.Launcher.TrustQuestions());
        await r.RegisterAsync();
        Assert.Empty(r.Launcher.TrustQuestions());
    }

    [Theory]
    [InlineData(4001, 0)]
    [InlineData(5000, 1)]
    public async Task A_waiting_Codex_launch_leaves_the_list_only_for_a_session_in_its_own_process(int pid, int left)
    {
        await using var r = new Rig { Registers = false, Rows = Window("codex-trust") };
        await r.BeginCodexAsync();
        await r.EndCodexFollowingAsync();
        Assert.Single(r.Launcher.TrustQuestions());
        await r.RegisterAsync(pid, codex: true);
        Assert.Equal(left, r.Launcher.TrustQuestions().Count);
    }

    [Fact]
    public async Task A_waiting_launch_cannot_be_answered_from_a_device_that_could_answer_it_while_it_was_followed()
    {
        await using var r = new Rig(remote: true) { Registers = false };
        // Read in full, so the device really can answer it while it is followed.
        r.Rows = r.WholeTrust;
        await r.BeginAsync(followed: false);
        var first = Assert.Single(r.Launcher.TrustQuestions());
        Assert.True(first.Answerable, first.AtMachine);
        await r.EndFollowingAsync();
        var q = Assert.Single(r.Launcher.TrustQuestions());
        Assert.Equal(first.Id, q.Id);
        var result = await r.Launcher.AnswerTrustAsync(Guid.NewGuid(), q.Id, trust: true, "phone", "a phone").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(q.Answerable);
        Assert.Equal(TrustAnswerOutcome.Refused, result.Outcome);
        Assert.Empty(r.Typed);
        Assert.Single(r.Launcher.TrustQuestions());
    }
}
