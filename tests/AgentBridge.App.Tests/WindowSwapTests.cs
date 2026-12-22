using AgentBridge.App.Core;
using Xunit;

// The app window swap (#8404): when it may run (D4) and the hand-over between the old window and
// the new version's, which keeps the window gap under 5 s (D8) and never leaves no window.
public sealed class WindowSwapTests
{
    static readonly TimeSpan S = TimeSpan.FromSeconds(1);

    [Fact]
    public void A_window_that_is_not_in_front_is_swapped_at_once()
    {
        Assert.Equal(TimeSpan.Zero, WindowSwapTiming.Wait(inFront: false, sinceInput: TimeSpan.Zero, sincePrepared: TimeSpan.Zero));
    }

    [Fact]
    public void A_window_in_front_and_in_use_waits_for_30_s_without_input()
    {
        Assert.Equal(25 * S, WindowSwapTiming.Wait(inFront: true, sinceInput: 5 * S, sincePrepared: 60 * S));
        Assert.Equal(TimeSpan.Zero, WindowSwapTiming.Wait(inFront: true, sinceInput: 30 * S, sincePrepared: 60 * S));
    }

    [Fact]
    public void A_window_in_constant_use_is_swapped_10_minutes_after_the_version_was_prepared()
    {
        Assert.Equal(10 * S, WindowSwapTiming.Wait(inFront: true, sinceInput: S, sincePrepared: TimeSpan.FromMinutes(10) - 10 * S));
        Assert.Equal(TimeSpan.Zero, WindowSwapTiming.Wait(inFront: true, sinceInput: TimeSpan.Zero, sincePrepared: TimeSpan.FromMinutes(11)));
    }

    [Fact]
    public void The_new_window_loads_hidden_says_it_is_ready_takes_the_lock_and_shows()
    {
        var s = new FakeSignals { OldLeaves = true };
        var outcome = WindowHandover.TakeOver(s, () => { s.Calls.Add("load"); return true; }, () => s.Calls.Add("show"), _ => { });
        Assert.Equal(HandoverOutcome.Shown, outcome);
        Assert.Equal(["claim-next", "load", "ready", "take-main", "show"], s.Calls);
        Assert.Equal(WindowHandover.Gap, s.MainWait);
    }

    [Fact]
    public void A_second_take_over_for_the_profile_does_nothing()
    {
        var s = new FakeSignals { NextHeld = true };
        var loaded = false;
        Assert.Equal(HandoverOutcome.AnotherTakeOver, WindowHandover.TakeOver(s, () => loaded = true, () => throw new InvalidOperationException(), _ => { }));
        Assert.False(loaded);
        Assert.DoesNotContain("ready", s.Calls);
    }

    [Fact]
    public void A_new_window_that_cannot_load_never_says_ready_so_the_old_window_stays()
    {
        var s = new FakeSignals { OldLeaves = true };
        var said = new List<string>();
        Assert.Equal(HandoverOutcome.NotReady, WindowHandover.TakeOver(s, () => throw new IOException("host gone"), () => throw new InvalidOperationException(), said.Add));
        Assert.DoesNotContain("ready", s.Calls);
        Assert.DoesNotContain("take-main", s.Calls);
        Assert.Contains(said, l => l.Contains("IOException"));
    }

    [Fact]
    public void A_new_window_whose_old_one_does_not_leave_within_the_gap_never_shows()
    {
        var s = new FakeSignals { OldLeaves = false };
        var shown = false;
        Assert.Equal(HandoverOutcome.OldStayed, WindowHandover.TakeOver(s, () => true, () => shown = true, _ => { }));
        Assert.False(shown);
    }

    // A take-over the old window accepted just as the gap ran out cannot leave: the old window is closing.
    [Fact]
    public void A_new_window_whose_offer_was_accepted_waits_for_the_old_one_and_shows()
    {
        var s = new FakeSignals { OldLeaves = false, Accepted = true, LeavesOnSecondWait = true };
        var shown = false;
        Assert.Equal(HandoverOutcome.Shown, WindowHandover.TakeOver(s, () => true, () => shown = true, _ => { }));
        Assert.True(shown);
        Assert.Equal(["claim-next", "ready", "take-main", "withdraw", "take-main"], s.Calls);
        Assert.Equal(Timeout.InfiniteTimeSpan, s.MainWait);
    }

    [Fact]
    public void A_new_window_that_gave_up_withdraws_its_offer_before_it_leaves()
    {
        var s = new FakeSignals { OldLeaves = false };
        Assert.Equal(HandoverOutcome.OldStayed, WindowHandover.TakeOver(s, () => true, () => { }, _ => { }));
        Assert.Equal(["claim-next", "ready", "take-main", "withdraw"], s.Calls);
    }

    [Fact]
    public void The_old_window_saves_its_view_and_lets_go_of_the_lock_before_it_closes()
    {
        var calls = new List<string>();
        WindowHandover.HandOver(() => calls.Add("save-view"), () => calls.Add("release-main"), () => calls.Add("close"), _ => { });
        Assert.Equal(["save-view", "release-main", "close"], calls);
    }

    [Fact]
    public void The_old_window_still_hands_over_when_its_view_cannot_be_saved()
    {
        var calls = new List<string>();
        var said = new List<string>();
        WindowHandover.HandOver(() => throw new UnauthorizedAccessException(), () => calls.Add("release-main"), () => calls.Add("close"), said.Add);
        Assert.Equal(["release-main", "close"], calls);
        Assert.Contains(said, l => l.Contains("UnauthorizedAccessException"));
    }

    sealed class FakeSignals : IHandoverSignals
    {
        public bool NextHeld { get; init; }
        public bool OldLeaves { get; init; }
        public bool Accepted { get; init; }
        public bool LeavesOnSecondWait { get; init; }
        public TimeSpan MainWait { get; private set; }
        public List<string> Calls { get; } = [];

        public bool ClaimNext() { Calls.Add("claim-next"); return !NextHeld; }
        public void SayReady() => Calls.Add("ready");
        public bool TakeMain(TimeSpan wait) { Calls.Add("take-main"); var second = Calls.Count(c => c == "take-main") > 1; MainWait = wait; return OldLeaves || (second && LeavesOnSecondWait); }
        public bool Withdraw() { Calls.Add("withdraw"); return !Accepted; }
    }
}
