using AgentBridge.App.Core;
using Xunit;

// The one on-screen signal (#7700): seen only shown, not minimised, not cloaked and not wholly covered.
public sealed class WindowCoverTests
{
    static readonly PixelRect Window = new(100, 100, 800, 600);

    [Theory]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, false, false, false, false)] // hidden in the tray
    [InlineData(true, true, false, false, false)] // minimised
    [InlineData(true, false, true, false, false)] // cloaked, on another desktop
    [InlineData(true, false, false, true, false)] // wholly covered
    public void Each_state_feeds_the_one_signal(bool visible, bool minimised, bool cloaked, bool covered, bool seen) =>
        Assert.Equal(seen, WindowCover.OnScreen(visible, minimised, watched: true, cloaked, covered));

    // A window whose events could not all be hooked has nothing to say it was uncloaked or uncovered: what it last
    // read counts for nothing, and it is seen while shown, so updates never stop with nothing to start them again.
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void Unwatched_a_cloaked_or_covered_reading_counts_as_seen(bool cloaked, bool covered, bool seen)
    {
        Assert.Equal(seen, WindowCover.OnScreen(visible: true, minimised: false, watched: false, cloaked, covered));
        Assert.False(WindowCover.OnScreen(visible: false, minimised: false, watched: false, cloaked, covered));
        Assert.False(WindowCover.OnScreen(visible: true, minimised: true, watched: false, cloaked, covered));
    }

    [Fact]
    public void A_window_wholly_under_one_window_or_several_together_is_covered()
    {
        Assert.True(WindowCover.Covered(Window, [new PixelRect(0, 0, 1920, 1080)]));
        Assert.True(WindowCover.Covered(Window, [new PixelRect(100, 100, 400, 600), new PixelRect(500, 100, 400, 300), new PixelRect(450, 350, 500, 400)]));
    }

    [Fact]
    public void A_window_with_any_part_showing_is_not_covered()
    {
        Assert.False(WindowCover.Covered(Window, []));
        Assert.False(WindowCover.Covered(Window, [new PixelRect(100, 100, 800, 599)]));
        Assert.False(WindowCover.Covered(Window, [new PixelRect(100, 100, 400, 600), new PixelRect(501, 100, 400, 600)]));
        Assert.False(WindowCover.Covered(Window, [new PixelRect(0, 0, 0, 0), new PixelRect(2000, 0, 500, 500)]));
    }

    // A doubt counts as seen: an empty window, or one cut into more pieces than are worked out (every other column first).
    [Fact]
    public void An_empty_or_too_finely_cut_window_counts_as_seen()
    {
        Assert.False(WindowCover.Covered(new PixelRect(0, 0, 0, 0), [new PixelRect(0, 0, 100, 100)]));
        var slivers = Enumerable.Range(0, 300).Select(i => new PixelRect(100 + i * 2, 100, 1, 600))
            .Concat(Enumerable.Range(0, 300).Select(i => new PixelRect(100 + i * 2 + 1, 100, 1, 600)));
        Assert.False(WindowCover.Covered(new PixelRect(100, 100, 600, 600), slivers));
    }
}
