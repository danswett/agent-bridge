using AgentBridge.App.Core;
using Xunit;

// The self-test's look at whether a text box's clear button arms the answer guard (SelfTest.AnswerMoves). It
// settles unrelated setup first, then looks once, shortly after the button appears: a hold the appearance armed
// must still fail, however briefly the guard would have held (#3752's Codex review: waiting after the action tests
// only that a hold ends, so a real regression would pass).
public sealed class HoldProbeTests
{
    // A clock of the probe's own: waits cost nothing, and the question is free or held by what has happened.
    sealed class Question
    {
        public bool Held;
        public TimeSpan Now;
        public readonly List<string> Steps = [];
        public Func<bool> Free => () => !Held;
        public Task<bool> Until(Func<bool> free, TimeSpan timeout)
        {
            Steps.Add("settle");
            return Task.FromResult(free());
        }
        public Task Delay(TimeSpan span) { Now += span; Steps.Add($"wait {span.TotalMilliseconds:0}"); return Task.CompletedTask; }
    }

    [Fact]
    public async Task A_hold_the_buttons_appearance_arms_fails_the_look_however_soon_the_guard_would_let_go()
    {
        var q = new Question();

        var (settled, held) = await HoldProbe.AroundAsync(q.Free, q.Until, q.Delay, () => { q.Held = true; return Task.CompletedTask; });

        Assert.True(settled);
        Assert.True(held);
    }

    [Fact]
    public async Task A_button_that_arms_nothing_passes_the_look_even_after_setup_held_the_question_a_while()
    {
        var q = new Question { Held = true };
        // The setup's own hold ends while the probe settles, as a loaded runner's late layout does.
        Task<bool> until(Func<bool> free, TimeSpan timeout) { q.Held = false; return Task.FromResult(free()); }

        var (settled, held) = await HoldProbe.AroundAsync(q.Free, until, q.Delay, () => Task.CompletedTask);

        Assert.True(settled);
        Assert.False(held);
    }

    [Fact]
    public async Task A_hold_that_never_ends_before_the_action_is_not_settled_and_the_button_is_not_blamed()
    {
        var q = new Question { Held = true };

        var (settled, held) = await HoldProbe.AroundAsync(q.Free, q.Until, q.Delay, () => Task.CompletedTask);

        Assert.False(settled);
        Assert.True(held); // still held: the caller fails on settled first
    }

    [Fact]
    public async Task The_look_comes_after_a_quiet_longer_than_the_guard_and_a_short_wait_after_the_action()
    {
        var q = new Question();

        await HoldProbe.AroundAsync(q.Free, q.Until, q.Delay, () => { q.Steps.Add("act"); return Task.CompletedTask; });

        Assert.Equal(["settle", "wait 600", "act", "wait 100"], q.Steps);
        Assert.True(HoldProbe.Quiet > TimeSpan.FromMilliseconds(500));
    }

    // win-arm64 held the clear button's look with nothing to say what had moved. A held look now names it.
    static readonly DateTimeOffset Act = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    static AnswerLook Look(double offset, double content, double height, params (double X, double Y)[] answers) =>
        new(answers, [new ScrollerLook(8, 40, 0, offset, 0, 500, 600, 300, 600, content, false, 600, content)], 1440, 900, new LookBox(12, 700, 576, height));

    [Fact]
    public void A_held_look_says_what_armed_the_guard_which_answer_moved_how_far_and_the_scroll_before_and_after()
    {
        var before = Look(120, 800, 96, (20, 500), (20, 540), (480, 580));
        var after = Look(158.5, 800, 96, (20, 461.5), (20, 501.5), (480, 541.5));

        var cause = HoldProbe.Cause("OnAnswersMoved", Act.AddMilliseconds(24), (before, after, Act.AddMilliseconds(23)), Act);

        Assert.Equal("guard last armed by OnAnswersMoved 24 ms after the act; a move seen 23 ms after the act: "
            + "answer 1 of 3 moved 0,-38.5 px; scroller 1 offset 120 -> 158.5, top 40 -> 40, view 300 -> 300, content 800 -> 800; "
            + "question 12,700 576x96 -> 12,700 576x96", cause);
    }

    [Fact]
    public void A_held_look_tells_an_answer_coming_or_going_and_the_question_growing_from_a_move()
    {
        var before = Look(0, 800, 96, (20, 500), (20, 540));
        var after = Look(0, 832, 128, (20, 500), (20, 540), (20, 580)) with { Drawn = 1 };

        Assert.Equal("answers 2 -> 3; scroller 1 offset 0 -> 0, top 40 -> 40, view 300 -> 300, content 800 -> 832; "
            + "question 12,700 576x96 -> 12,700 576x128; drawn 0 -> 1, rows 0 -> 0", HoldProbe.Moved(before, after));
        Assert.Equal("first look, 3 answers", HoldProbe.Moved(null, after));
        Assert.StartsWith("2 answers where they were; ", HoldProbe.Moved(before, before));
    }

    [Fact]
    public void A_guard_armed_or_a_move_seen_before_the_act_is_not_blamed_on_it()
    {
        var look = Look(0, 800, 96, (20, 500));

        Assert.Equal("guard not armed since the act (last by OnQuestionWanted); no move seen since the act",
            HoldProbe.Cause("OnQuestionWanted", Act.AddMilliseconds(-1), (look, look, Act.AddMilliseconds(-1)), Act));
        Assert.Equal("guard last armed by Reactivated 0 ms after the act; no move seen since the act",
            HoldProbe.Cause("Reactivated", Act, null, Act));
    }
}
