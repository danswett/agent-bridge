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
