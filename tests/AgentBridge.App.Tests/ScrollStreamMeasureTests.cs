using AgentBridge.App.Core;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class ScrollStreamMeasureTests
{
    [Theory, InlineData(1), InlineData(10), InlineData(20)]
    public void A_bounce_reports_its_full_magnitude_regardless_of_how_many_frames_it_takes(int frames)
    {
        var measure = new ScrollStreamMeasure(100);

        for (var n = 1; n <= frames; n++) { measure.Observe(100 - 20.0 * n / frames, 100); }
        measure.Observe(100, 100);

        Assert.Equal(20, measure.WorstBack);
    }

    [Fact]
    public void Growth_sets_a_new_peak_and_recovery_does_not_forget_a_previous_bounce()
    {
        var measure = new ScrollStreamMeasure(100);

        foreach (var offset in new[] { 120.0, 115, 110, 120, 130, 128, 130 }) { measure.Observe(offset, 130); }

        Assert.Equal(10, measure.WorstBack);
    }

    // #1756: main's streaming report read "moved back up by 71.7" with the view never more than a line from the end.
    [Fact]
    public void An_offset_that_falls_with_a_shrinking_extent_or_stays_under_a_growing_one_is_not_a_retreat_from_the_end()
    {
        var measure = new ScrollStreamMeasure(34785);
        measure.Observe(34785, 34785);
        // The list remeasures: the extent and the offset fall together, the view still at the end.
        measure.Observe(34713, 34713);
        // A line streams in below a still view, then our correction follows it.
        measure.Observe(34713, 34745);
        measure.Observe(34745, 34745);

        Assert.Equal(72, measure.WorstBack);
        Assert.Equal(32, measure.WorstGap);
        Assert.Equal(0, measure.WorstRetreat);
    }

    [Theory, InlineData(1), InlineData(4)]
    public void A_view_that_leaves_the_end_while_the_end_stays_is_a_retreat_of_its_full_distance_however_many_frames_it_takes(int frames)
    {
        var measure = new ScrollStreamMeasure(1000);
        measure.Observe(1000, 1000);
        for (var n = 1; n <= frames; n++) { measure.Observe(1000 - 20.0 * n / frames, 1000); }
        // A line arrives while it is away: only the 20 it moved is the retreat, not the 32 the end moved on.
        measure.Observe(980, 1032);
        measure.Observe(1032, 1032);
        // Back at the end, a second and smaller one does not add to the first.
        measure.Observe(1022, 1032);

        Assert.Equal(20, measure.WorstRetreat, 6);
    }

    [Fact]
    public void Each_observed_frame_counts_and_only_gaps_beyond_rounding_count_as_short()
    {
        var measure = new ScrollStreamMeasure(100);

        foreach (var offset in new[] { 100.0, 99.5, 99, 80, 100 }) { measure.Observe(offset, 100); }

        Assert.Equal(5, measure.Frames);
        Assert.Equal(2, measure.ShortFrames);
        Assert.Equal(20, measure.WorstGap);
        Assert.Equal(20, measure.WorstBack);
    }
}
