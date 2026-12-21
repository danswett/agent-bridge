using AgentBridge.App;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.App.Tests;

// #1756: the end pin writes what it did to app.log, so a report can be read back from the session it happened in.
public sealed class PinTraceTests
{
    [Fact]
    public void A_spun_wheel_or_a_storm_writes_only_its_budget_and_the_next_window_says_how_many_lines_were_held_back()
    {
        var time = new FakeTimeProvider();
        var trace = new PinTrace(time);
        var written = Enumerable.Range(0, PinTrace.Budget + 30).SelectMany(n => trace.Lines($"event {n}")).ToList();
        Assert.Equal(Enumerable.Range(0, PinTrace.Budget).Select(n => $"transcript pin: event {n}"), written);

        time.Advance(PinTrace.Window - TimeSpan.FromSeconds(1));
        Assert.Empty(trace.Lines("still inside the window"));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["transcript pin: 31 more lines were held back", "transcript pin: after it"], trace.Lines("after it"));
        // Nothing was held back in a quiet window, so the one after it says nothing of it.
        time.Advance(PinTrace.Window);
        Assert.Equal(["transcript pin: later"], trace.Lines("later"));
    }

    [Fact]
    public void A_burst_either_side_of_a_window_edge_and_the_held_back_count_share_one_rolling_budget()
    {
        var time = new FakeTimeProvider();
        var trace = new PinTrace(time);
        Assert.Single(trace.Lines("first"));
        time.Advance(PinTrace.Window - TimeSpan.FromSeconds(1));
        Assert.Equal(PinTrace.Budget - 1, Enumerable.Range(0, 20).SelectMany(n => trace.Lines($"late {n}")).Count());
        // The first line has aged out: its one place goes to the count of what was held, and the burst waits.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["transcript pin: 9 more lines were held back"], Enumerable.Range(0, 20).SelectMany(n => trace.Lines($"edge {n}")));
    }

    static SessionView AtEnd()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.PinLines.Clear();
        return view;
    }

    [Fact]
    public void Letting_go_of_a_followed_end_is_written_with_who_let_go_and_where_the_view_was_and_never_what_it_shows()
    {
        var view = AtEnd();
        view.Scroller.Wheel(120);
        var line = Assert.Single(view.PinLines);
        Assert.StartsWith("transcript pin: end let go by WheelInput:", line);
        Assert.Contains("view 48000 of 48000, viewport 600", line);
        // A reader already reading back lets go of nothing: their every notch is not a line.
        view.Moved(47856);
        view.Scroller.Wheel(120);
        Assert.Single(view.PinLines);
    }

    [Fact]
    public void A_followed_view_the_layout_moves_back_is_written_once_until_it_is_at_the_end_again()
    {
        var view = AtEnd();
        view.LayoutForProbe(() => { view.Scroller.ScrollableHeight = 48112; view.Moved(47512, final: false); view.Moved(47500, final: false); });
        Assert.Equal("transcript pin: followed view moved back 488 with the extent going from 48000 to 48112",
            Assert.Single(view.PinLines).Split(';')[0]);
    }

    [Fact]
    public void A_correction_that_takes_the_view_up_near_the_end_names_what_asked_for_it_and_one_far_from_the_end_writes_nothing()
    {
        var view = AtEnd();
        view.Scroller.Wheel(120); view.Moved(47990);
        view.PinLines.Clear();
        view.TakeAnchorForProbe(40);
        view.BlockTopForProbe = 20;
        view.LaidOutForProbe();
        Assert.Equal([47970.0], view.Scroller.Targets);
        Assert.Equal("transcript pin: KeepAnchoredBlock asked to move the view up 20 near the end", Assert.Single(view.PinLines).Split(';')[0]);

        var back = AtEnd();
        back.Scroller.Wheel(120); back.Moved(30000);
        back.PinLines.Clear();
        back.TakeAnchorForProbe(40);
        back.BlockTopForProbe = 20;
        back.LaidOutForProbe();
        Assert.Equal([29980.0], back.Scroller.Targets);
        Assert.Empty(back.PinLines);
    }

    // The clamp and the re-pin are written too, each saying whether the reader or the list did it.
    [Fact]
    public void A_notch_that_reaches_a_remeasured_end_is_written_as_the_reader_reaching_it_and_taking_the_end_again()
    {
        var view = AtEnd();
        view.Scroller.Wheel(120); view.Moved(47900, final: false); view.Moved(47400);
        view.PinLines.Clear();
        view.Scroller.Wheel(-120); view.Moved(47700, final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 47650;
        view.Moved(47650);
        Assert.Equal(["transcript pin: reader's notch reached an end the list remeasured, from 47700 of 48000 to 47650 of 47650",
            "transcript pin: end taken again by the reader's own scroll at 47650 of 47650"], view.PinLines.Select(l => l.Split(';')[0]));
    }

    [Fact]
    public void A_reader_the_list_clamps_onto_a_lower_end_is_written_as_not_followed_and_their_notch_there_as_taking_it_again()
    {
        var view = AtEnd();
        view.Scroller.Wheel(120); view.Moved(47900, final: false); view.Moved(47800);
        view.LapseWheelForProbe();
        view.PinLines.Clear();
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 47500;
        view.Moved(47500);
        Assert.Equal("transcript pin: list clamped a reader back from the end onto a lower end, from 47800 of 48000 to 47500 of 47500; not followed",
            string.Join(';', Assert.Single(view.PinLines).Split(';')[..2]));
        view.Scroller.Wheel(-120);
        Assert.Equal("transcript pin: end taken again by the reader: a notch down at an end the list clamped the view onto", view.PinLines[^1].Split(';')[0]);
    }

    [Fact]
    public void A_correction_near_the_end_the_list_refuses_is_written_as_refused_not_as_a_move()
    {
        var view = AtEnd();
        view.Scroller.Wheel(120); view.Moved(47990);
        view.PinLines.Clear();
        view.Scroller.AcceptChange = false;
        view.TakeAnchorForProbe(40);
        view.BlockTopForProbe = 20;
        view.LaidOutForProbe();
        Assert.Equal("transcript pin: KeepAnchoredBlock asked to move the view up 20 near the end, refused", Assert.Single(view.PinLines).Split(';')[0]);
    }
}
