using Xunit;

namespace AgentBridge.App.Tests;

// The self-test's growing-reply check read the view once it had held still across one 150 ms step, for 3 s at most. Reopened,
// the conversation draws its older turns again in batches and the pinned view follows each one a layout pass behind, so on a
// slow hosted runner the cap ran out mid-follow and the read landed one growth step short of the end (#7731, #7932, #8442,
// #8489, #8622, #8832: pinned, our correction to the end still pending, 1032 short).
public sealed class GrowthSettleTests
{
    [Fact]
    public void A_still_offset_is_not_settled_while_older_turns_are_still_drawing() =>
        Assert.False(GrowthSettle.Ready(drawn: 40, turns: 500, moving: false, before: 168815, after: 168815));

    [Fact]
    public void A_still_offset_is_not_settled_while_our_correction_to_the_end_is_on_its_way() =>
        Assert.False(GrowthSettle.Ready(drawn: 500, turns: 500, moving: true, before: 168815, after: 168815));

    [Fact]
    public void A_moving_offset_is_not_settled() =>
        Assert.False(GrowthSettle.Ready(drawn: 500, turns: 500, moving: false, before: 168815, after: 169847));

    [Fact]
    public void Every_turn_drawn_with_nothing_of_ours_moving_the_view_and_a_still_offset_is_settled() =>
        Assert.True(GrowthSettle.Ready(drawn: 500, turns: 500, moving: false, before: 169847, after: 169847.25));

    [Fact]
    public async Task The_read_waits_for_the_last_batch_and_its_correction_rather_than_one_still_step()
    {
        // Each step: (turns drawn, our correction pending, offset). The view holds still for a step while the last batch's
        // correction is on its way, then lands on the end.
        var steps = new (int Drawn, bool Moving, double Offset)[]
        {
            (480, true, 168815), (480, true, 168815), (500, true, 168815), (500, false, 169847), (500, false, 169847),
        };
        var at = 0;
        var settled = await GrowthSettle.Wait(() => steps[at].Drawn, 500, () => steps[at].Moving, () => steps[at].Offset,
            _ => { at = Math.Min(at + 1, steps.Length - 1); return Task.CompletedTask; }, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(30));
        Assert.True(settled);
        Assert.Equal(169847, steps[at].Offset);
    }

    [Fact]
    public async Task A_view_that_never_settles_reports_it_once_the_timeout_runs_out()
    {
        var waited = 0;
        var settled = await GrowthSettle.Wait(() => 500, 500, () => true, () => 168815,
            _ => { waited++; return Task.CompletedTask; }, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(3));
        Assert.False(settled);
        Assert.Equal(20, waited);
    }
}
