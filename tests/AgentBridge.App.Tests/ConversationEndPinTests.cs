using Xunit;

namespace AgentBridge.App.Tests;

public sealed class ConversationEndPinTests
{
    [Theory, InlineData(18), InlineData(299), InlineData(596)]
    public void Native_layout_ownership_keeps_the_end_pin_but_the_same_UIA_retreat_outside_layout_releases_it(double drop)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (299, 50216);
        view.Moved(50216);
        view.LayoutForProbe(() => view.Moved(50216 - drop));
        Assert.True(view.Pinned, view.PinState());
        Assert.Equal(0, view.Releases);
        view.Follow();
        Assert.Equal(50216, Assert.Single(view.Scroller.Targets));
        view.Moved(50216);
        view.Moved(50216 - drop);
        view.Scroller.Targets.Clear();
        view.Follow();
        Assert.False(view.Pinned);
        Assert.Equal(1, view.Releases);
        Assert.Empty(view.Scroller.Targets);
    }

    [Theory, InlineData("wheel"), InlineData("bar"), InlineData("navigation"), InlineData("hold")]
    public void Owned_layout_restore_does_not_overwrite_input_or_a_hold_started_during_measurement(string input)
    {
        var view = new SessionView { MeasuredExtent = 200 };
        view.Moved(200);
        view.LayoutDuringMeasure = () =>
        {
            if (input == "wheel") { view.Scroller.Wheel(); }
            else if (input == "bar") { view.Scroller.Press(new Microsoft.UI.Xaml.Controls.Primitives.ScrollBar { Parent = view.Scroller }); }
            else if (input == "navigation") { view.Scroller.Bring(new Microsoft.UI.Xaml.FrameworkElement()); }
            else { view.FollowState.TouchDown(7); }
            view.Moved(100);
        };
        view.ReplyForProbe();
        view.DrainForProbe();
        Assert.Empty(view.Scroller.Targets);
        Assert.Equal(100, view.Scroller.VerticalOffset);
        Assert.Equal(input == "hold", view.Pinned);
    }

    [Fact]
    public void Nested_native_layout_keeps_the_outer_ownership_until_a_later_UIA_retreat()
    {
        var view = new SessionView();
        view.Moved(200);
        view.LayoutForProbe(() =>
        {
            view.LayoutForProbe(() => view.Moved(181));
            view.Moved(150);
        });
        Assert.True(view.Pinned);
        view.Moved(200);
        view.Moved(150);
        Assert.False(view.Pinned);
    }

    [Fact]
    public void Failed_native_layout_does_not_suppress_the_next_UIA_retreat()
    {
        var view = new SessionView();
        view.Moved(200);
        Assert.Throws<InvalidOperationException>(() => view.LayoutForProbe(() => throw new InvalidOperationException("Layout probe failed.")));
        view.Moved(150);
        Assert.False(view.Pinned);
    }

    [Theory, InlineData("hover"), InlineData("touch"), InlineData("press"), InlineData("pan")]
    public void The_pin_follows_under_hover_and_yields_to_real_holds_without_switching_native_anchoring(string hold)
    {
        var view = new SessionView();
        view.Moved(200);
        view.Follow();
        Assert.Equal(Microsoft.UI.Xaml.Controls.ItemsUpdatingScrollMode.KeepItemsInView, view.NativeMode);
        if (hold == "hover") { view.FollowState.PointerOver(7); }
        else if (hold == "touch") { view.FollowState.TouchDown(7); }
        else if (hold == "press") { view.FollowState.Pressed(7); }
        else { view.FollowState.PanStarted(); }
        view.Scroller.ScrollableHeight = 250;
        view.Follow();
        Assert.Equal(Microsoft.UI.Xaml.Controls.ItemsUpdatingScrollMode.KeepItemsInView, view.NativeMode);
        if (hold == "hover") { Assert.Equal(250, Assert.Single(view.Scroller.Targets)); }
        else { Assert.Empty(view.Scroller.Targets); }
        if (hold == "hover") { view.FollowState.PointerLeft(7); }
        else if (hold == "touch") { view.FollowState.TouchUp(7); }
        else if (hold == "press") { view.FollowState.Released(7); }
        else { view.FollowState.PanEnded(); }
        Assert.Equal(250, Assert.Single(view.Scroller.Targets));
        Assert.Equal(Microsoft.UI.Xaml.Controls.ItemsUpdatingScrollMode.KeepItemsInView, view.NativeMode);
        view.Moved(250);
        view.Moved(200);
        Assert.False(view.Pinned);
        Assert.Equal(Microsoft.UI.Xaml.Controls.ItemsUpdatingScrollMode.KeepItemsInView, view.NativeMode);
    }

    [Fact]
    public void Intermediate_layout_scrolling_keeps_the_pin_without_enabling_native_end_anchoring()
    {
        var view = new SessionView();
        view.Moved(200);
        view.Scrolling();
        view.Follow();
        Assert.True(view.Pinned);
        Assert.Equal(Microsoft.UI.Xaml.Controls.ItemsUpdatingScrollMode.KeepItemsInView, view.NativeMode);
    }

    [Fact]
    public void Near_end_return_acquires_the_pin_without_switching_native_anchoring_before_history_notifications()
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        var extent = view.Scroller.ScrollableHeight;
        view.Moved(extent);
        view.Moved(extent - 100);
        view.Moved(extent - 4);
        var observed = new List<bool>();
        view.ObserveHistoryForProbe(() => observed.Add(view.Pinned &&
            view.NativeMode == Microsoft.UI.Xaml.Controls.ItemsUpdatingScrollMode.KeepItemsInView));
        view.AppendHistoryForProbe();
        view.DrainForProbe();
        Assert.NotEmpty(observed);
        Assert.All(observed, pinned => Assert.True(pinned));
    }

    [Fact]
    public void A_width_change_restores_the_reading_block_after_native_layout_already_moved_the_offset()
    {
        var view = new SessionView();
        view.ReleasePin();
        view.TakeAnchorForProbe(-10);
        view.Scroller.VerticalOffset = 130;
        view.BlockTopForProbe = 20;
        view.LaidOutForProbe(widthChanged: true);
        Assert.Equal(160, Assert.Single(view.Scroller.Targets));
    }

    [Fact]
    public void A_width_anchor_waits_for_an_inflight_correction_before_consuming_the_reflow()
    {
        var view = new SessionView();
        view.ReleasePin();
        view.TakeAnchorForProbe(-10);
        view.AnchorForProbe(120);
        view.Scroller.Targets.Clear();
        view.BlockTopForProbe = 20;
        Assert.False(view.TryWidthAnchorForProbe());
        Assert.Empty(view.Scroller.Targets);
        view.Moved(120);
        Assert.True(view.TryWidthAnchorForProbe());
        Assert.Equal(150, Assert.Single(view.Scroller.Targets));
    }

    [Theory, InlineData("pan"), InlineData("scroll"), InlineData("key")]
    public void A_deferred_width_anchor_does_not_override_active_reader_navigation(string gesture)
    {
        var view = new SessionView();
        view.ReleasePin();
        view.TakeAnchorForProbe(-10);
        view.BlockTopForProbe = 20;
        view.GestureForProbe(gesture);
        view.LaidOutForProbe(widthChanged: true);
        Assert.Empty(view.Scroller.Targets);
    }

    [Theory, InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6), InlineData(7), InlineData(8), InlineData(11), InlineData(299)]
    public void Returning_near_the_end_reengages_replies_but_a_reader_remaining_back_is_not_pulled(double gap)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (299, 52147);
        view.Moved(52147); view.Moved(51848);
        Assert.False(view.Pinned);
        view.Moved(52147 - gap);
        view.FollowState.Scrolled(51848, 52147);
        view.FollowState.Scrolled(view.Scroller.VerticalOffset, 52147);
        Assert.Equal(gap <= 8, view.FollowState.AtEnd);
        Assert.Equal(gap <= 8, view.HistoryEnd);
        foreach (var extent in new[] { 52145.0, 52287 })
        {
            view.ReplyForProbe();
            view.MeasuredExtent = extent + 4;
            view.DrainForProbe();
            if (gap <= 8)
            {
                if (view.Scroller.Targets.Count > 0)
                {
                    view.Scroller.ScrollableHeight = extent; view.Moved(Assert.Single(view.Scroller.Targets) - 8); view.Follow();
                    Assert.Equal(2, view.Scroller.Targets.Count); view.Moved(view.Scroller.Targets[^1]);
                }
                Assert.True(Math.Abs(extent - view.Scroller.VerticalOffset) <= 1.5, view.PinState());
                view.ReleasePin(); view.AnchorForProbe(extent); view.Scroller.Targets.Clear();
                view.Moved(extent - 1000, final: false); view.Moved(extent - 4); view.Follow();
                Assert.False(view.Pinned);
                view.Scroller.Targets.Clear();
            }
            else { Assert.Empty(view.Scroller.Targets); Assert.Equal(52147 - gap, view.Scroller.VerticalOffset); }
        }
    }

    [Fact]
    public void Pin_diagnostics_keep_only_the_last_three_releases_and_view_requests()
    {
        var view = new SessionView();
        for (var n = 1; n <= 4; n++)
        {
            view.ReleasePin($"release{n}", n);
            view.ChangeConversationView(view.Scroller, n, by: $"request{n}", line: n);
        }
        var state = view.PinState();
        Assert.DoesNotContain("release1:", state); Assert.DoesNotContain("request1:", state);
        for (var n = 2; n <= 4; n++) { Assert.Contains($"release{n}:{n} at (100, 200)", state); Assert.Contains($"request{n}:{n} at (100, 200) to={n}", state); }
    }

    [Theory, InlineData(1), InlineData(4), InlineData(8)]
    public void A_layout_drop_under_a_line_keeps_the_pin_and_renders_replies_5_and_6_at_the_end(double drop)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (299, 52145);
        view.Moved(52145); view.Moved(52145 - drop);
        foreach (var extent in new[] { 52145.0, 52287 })
        {
            view.Scroller.ScrollableHeight = extent;
            view.Follow();
            view.Moved(System.Linq.Enumerable.LastOrDefault(view.Scroller.Targets));
            Assert.True(Math.Abs(extent - view.Scroller.VerticalOffset) <= 1.5, $"{view.Scroller.VerticalOffset} of {extent}; {view.PinState()}");
        }
    }

    [Fact]
    public void Review_a_stale_pending_target_does_not_undo_a_small_reader_retreat_after_a_hold()
    {
        var view = new SessionView();
        view.Scroller.ViewportHeight = 299;
        view.Scroller.ScrollableHeight = 52459;
        view.Moved(52304);
        view.Follow();
        view.FollowState.PointerOver(7);
        view.Scroller.ScrollableHeight = 52304;
        view.Follow();
        view.Moved(52204);
        view.Scroller.Targets.Clear();
        view.FollowState.PointerLeft(7);
        Assert.False(view.Pinned, view.PinState());
        Assert.Empty(view.Scroller.Targets);
    }

    [Theory]
    [InlineData(false, -155)]
    [InlineData(true, -155)]
    [InlineData(false, 155)]
    [InlineData(true, 155)]
    public void Review_a_small_reader_retreat_during_remeasurement_releases_the_pin(bool layoutFirst, double delta)
    {
        var view = new SessionView();
        view.Scroller.ViewportHeight = 299;
        view.Scroller.ScrollableHeight = 52304;
        view.Moved(52304);
        view.Scroller.ScrollableHeight = 52304 + delta;
        if (layoutFirst) { view.Follow(); }
        view.Moved(Math.Min(52304, view.Scroller.ScrollableHeight) - 100);
        view.Scroller.Targets.Clear();
        view.Follow();
        Assert.False(view.Pinned, view.PinState());
        Assert.Empty(view.Scroller.Targets);
    }

    [Theory, InlineData(false, false), InlineData(true, false), InlineData(false, true), InlineData(true, true)]
    public void A_stationary_shrink_keeps_its_signed_evidence_but_later_growth_cannot_excuse_a_reader_retreat(bool layoutFirst, bool laterGrowth)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (299, 200);
        view.Moved(200);
        view.Scroller.ScrollableHeight = 300; view.Follow();
        view.Scroller.ScrollableHeight = 200;
        if (laterGrowth) { view.Follow(); view.Scroller.ScrollableHeight = 355; }
        if (layoutFirst) { view.Follow(); }
        view.Moved(100);
        Assert.Equal(!laterGrowth, view.Pinned);
        view.Scroller.Targets.Clear(); view.Follow();
        if (laterGrowth) { Assert.Empty(view.Scroller.Targets); }
        else { Assert.Equal(200, Assert.Single(view.Scroller.Targets)); }
    }

    [Theory, InlineData(0), InlineData(6)]
    public void A_page_back_of_one_viewport_during_a_pending_correction_or_small_remeasure_releases_the_pin(double remeasure)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (299, 52449);
        view.Moved(52449);
        view.Scrolling(52449);
        view.Scroller.ScrollableHeight = 52449 - remeasure;
        view.Moved(52150);
        view.StopScrolling();
        view.Scroller.Targets.Clear();
        view.Follow();
        Assert.False(view.Pinned, view.PinState());
        Assert.Empty(view.Scroller.Targets);
    }

    [Fact]
    public void Review_the_original_pending_correction_reader_retreat_releases_the_pin()
    {
        var view = new SessionView();
        view.Moved(200);
        view.Scroller.ScrollableHeight = 300;
        view.Follow();
        view.Moved(150);
        view.Scroller.Targets.Clear();
        view.Follow();
        Assert.False(view.Pinned);
        Assert.Empty(view.Scroller.Targets);
    }

    [Theory]
    [InlineData("pan", false)]
    [InlineData("scroll", false)]
    [InlineData("key", false)]
    [InlineData("pan", true)]
    [InlineData("scroll", true)]
    [InlineData("key", true)]
    public void A_reply_correction_never_undoes_navigation_that_already_released_the_pin(string gesture, bool startsAfterQueue)
    {
        var view = new SessionView();
        view.ReleasePin();
        if (!startsAfterQueue) { view.GestureForProbe(gesture); }
        view.KeepPlaceForProbe();
        view.GestureForProbe(gesture);
        view.Scroller.VerticalOffset = 80;
        view.DrainForProbe();
        Assert.Equal(80, view.Scroller.VerticalOffset);
        Assert.Empty(view.Scroller.Targets);
    }

    [Theory]
    [InlineData(false, 52149)]
    [InlineData(true, 52149)]
    [InlineData(false, 52145)]
    [InlineData(true, 52145)]
    public void A_screen_reader_move_during_remeasurement_releases_the_end_pin(bool layoutFirst, double finalExtent)
    {
        var view = new SessionView();
        view.Scroller.ViewportHeight = 299;
        view.Scroller.ScrollableHeight = 52304;
        view.Moved(52304);
        view.Scroller.ScrollableHeight = 52149;
        if (layoutFirst) { view.Follow(); view.Scroller.Targets.Clear(); }
        view.Scroller.ScrollableHeight = finalExtent;
        view.Moved(50000);
        view.Follow();
        Assert.False(view.Pinned);
        Assert.Empty(view.Scroller.Targets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_pending_end_correction_survives_further_remeasurement_and_a_short_landing(bool layoutFirst)
    {
        var view = new SessionView();
        view.Scroller.ViewportHeight = 299;
        view.Scroller.ScrollableHeight = 52304;
        view.Moved(52304);
        view.Scroller.ScrollableHeight = 52149;
        if (layoutFirst) { view.Follow(); }
        view.Scroller.ScrollableHeight = 52145;
        view.Moved(51848);
        Assert.True(view.Pinned);
        view.Follow();
        Assert.Equal(52145, view.Scroller.Targets.Last());
        view.Moved(52141);
        view.Follow();
        Assert.True(view.Pinned);
        Assert.Equal(52145, view.Scroller.Targets.Last());
        view.Scroller.ScrollableHeight = 52287;
        view.Follow();
        Assert.Equal(52287, view.Scroller.Targets.Last());
        view.Moved(52287);
        view.Moved(52187);
        Assert.False(view.Pinned);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Scrolling_up_while_still_hovered_resumes_cached_history_drawing(bool heldBeforeFrame)
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        if (heldBeforeFrame) { view.FollowState.PointerOver(7); }
        view.FirstFrameForProbe();
        if (!heldBeforeFrame)
        {
            view.FollowState.PointerOver(7);
            view.DrawEarlierForProbe();
        }
        Assert.False(view.HistoryDrawing);
        Assert.Equal(1, view.ShownCount);
        view.Scroller.Wheel();
        view.Moved(50);
        Assert.False(view.Pinned);
        Assert.True(view.FollowState.Held);
        Assert.True(view.HistoryDrawing);
        view.DrawEarlierForProbe();
        Assert.Equal(2, view.ShownCount);
    }

    [Fact]
    public void Releasing_the_pin_before_the_first_frame_keeps_cached_drawing_deferred()
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        view.FollowState.PointerOver(7);
        view.Scroller.Wheel();
        view.Moved(50);
        Assert.False(view.HistoryDrawing);
        view.FirstFrameForProbe();
        Assert.True(view.HistoryDrawing);
        view.DrawEarlierForProbe();
        Assert.Equal(2, view.ShownCount);
    }

    [Fact]
    public void Releasing_the_pin_after_cached_history_is_drawn_does_not_restart_the_timer()
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        view.FirstFrameForProbe();
        view.DrawEarlierForProbe();
        Assert.Equal(2, view.ShownCount);
        Assert.False(view.HistoryDrawing);
        view.Scroller.Wheel();
        Assert.False(view.HistoryDrawing);
    }

    [Fact]
    public void Resetting_a_session_forgets_scrollbar_custody_without_a_release()
    {
        var view = new SessionView();
        view.Scroller.VerticalOffset = view.Scroller.ScrollableHeight;
        view.Scroller.Press(new Microsoft.UI.Xaml.Controls.Primitives.ScrollBar { Parent = view.Scroller }, 7);
        Assert.False(view.HistoryEnd);
        view.ResetSessionForProbe();
        Assert.True(view.HistoryEnd);
    }

    [Fact]
    public void Resetting_a_session_lets_go_of_the_hold_its_scrollbar_press_left_behind()
    {
        var view = new SessionView();
        view.Scroller.Press(new Microsoft.UI.Xaml.Controls.Primitives.ScrollBar { Parent = view.Scroller }, 7);
        view.FollowState.Pressed(7);
        view.ResetSessionForProbe();
        view.Scroller.EndGesture("capture lost", pointer: 7, contact: true);
        Assert.False(view.FollowState.Held);
    }

    [Fact]
    public void A_screen_reader_moving_the_view_back_from_the_end_releases_the_pin_where_growth_does_not()
    {
        var view = new SessionView();
        view.Moved(200);
        view.Scroller.ScrollableHeight = 300;
        view.Follow();
        // Content above shrinks under an anchored view, then the pin's own correction lands.
        view.Scroller.ScrollableHeight = 200;
        view.Moved(100);
        view.Follow();
        view.Moved(200);
        Assert.True(view.Pinned);
        view.Moved(50);
        view.Follow();
        Assert.False(view.Pinned);
        Assert.Equal([300.0, 200.0], view.Scroller.Targets);
    }

    [Theory]
    [InlineData(false, -155)]
    [InlineData(true, -155)]
    [InlineData(false, 155)]
    [InlineData(true, 155)]
    public void A_remeasured_extent_does_not_release_the_bottom_pin_when_the_list_adjusts_its_anchor(bool layoutFirst, double delta)
    {
        var view = new SessionView();
        view.Scroller.ViewportHeight = 299;
        view.Scroller.ScrollableHeight = 52304;
        view.Moved(52304);
        var extent = view.Scroller.ScrollableHeight = 52304 + delta;
        if (layoutFirst) { view.Follow(); view.Moved(52304, final: false); }
        view.Moved(extent - 299);
        Assert.True(view.Pinned);
        view.Follow();
        Assert.Equal(extent, view.Scroller.Targets.Last());
        view.Moved(extent);
        view.Moved(extent - 100);
        Assert.False(view.Pinned);
    }

    [Theory]
    [InlineData(52304)]
    [InlineData(52149)]
    public void A_shrinking_extent_keeps_the_old_or_clamped_end_pinned(double offset)
    {
        var view = new SessionView();
        view.Scroller.ScrollableHeight = 52304;
        view.Moved(52304);
        view.Scroller.ScrollableHeight = 52149;
        view.Moved(offset);
        view.Follow();
        Assert.True(view.Pinned);
        Assert.Equal(offset == 52304 ? [52149.0] : [], view.Scroller.Targets);
    }

    [Fact]
    public void A_prepend_during_our_own_pending_correction_compensates_the_added_rows()
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        view.ReleasePin();
        view.Scrolling(correction: 150);
        view.DrawEarlierForProbe();
        Assert.Equal(2, view.ShownCount);
        Assert.Equal([300.0], view.Scroller.Targets);
    }

    [Theory, InlineData(false, 150), InlineData(true, 299), InlineData(true, 100)]
    public void Rewatching_the_same_session_still_releases_the_pin_on_the_first_move_back_from_the_end(bool remeasured, double retreat)
    {
        var view = new SessionView();
        if (remeasured)
        {
            view.Scroller.ViewportHeight = 299;
            view.Scroller.ScrollableHeight = 52304; view.Moved(52304);
            view.Scroller.ScrollableHeight = 52459; view.Follow();
            view.Scroller.ScrollableHeight = 52304; view.Follow();
            view.Scroller.Targets.Clear();
        }
        else { view.Moved(200); }
        view.ResetSessionForProbe();
        view.Follow();
        view.Moved((remeasured ? 52304 : 200) - retreat);
        view.Follow();
        Assert.False(view.Pinned);
        Assert.Empty(view.Scroller.Targets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_held_pinned_prepend_waits_without_moving_or_inserting_rows(bool heldBeforeFrame)
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        if (heldBeforeFrame) { view.FollowState.PointerOver(7); }
        view.FirstFrameForProbe();
        Assert.Equal(!heldBeforeFrame, view.HistoryDrawing);
        view.FollowState.PointerOver(7);
        view.FollowState.TouchDown(8);
        view.DrawEarlierForProbe();
        Assert.False(view.HistoryDrawing);
        view.DrainForProbe();
        view.Follow();
        Assert.Empty(view.Scroller.Targets);
        Assert.Equal(1, view.ShownCount);
        view.FollowState.PointerLeft(7);
        Assert.False(view.HistoryDrawing);
        view.FollowState.TouchUp(8);
        Assert.True(view.HistoryDrawing);
        view.DrawEarlierForProbe();
        Assert.Equal(2, view.ShownCount);
        Assert.Contains(view.Scroller.ScrollableHeight, view.Scroller.Targets);
    }

    [Theory]
    [InlineData("held")]
    [InlineData("unheld")]
    [InlineData("ended")]
    [InlineData("navigation")]
    public void Opening_another_session_places_its_end_despite_a_hold_unless_navigation_takes_over(string state)
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        if (state != "unheld") { view.FollowState.PointerOver(7); }
        view.SwitchForProbe();
        if (state == "ended") { view.FollowState.PointerLeft(7); }
        // Opened at the top: a wheel turned up there moves nothing (#4313), so the person's move is turning it down.
        if (state == "navigation") { view.Scroller.Wheel(-120); }
        view.DrainForProbe();
        view.Follow();
        if (state == "navigation") { Assert.Empty(view.Scroller.Targets); }
        else { Assert.Equal([view.Scroller.ScrollableHeight], view.Scroller.Targets); }
    }

    [Theory]
    [InlineData(10, 50, double.NaN, 0, true)]
    [InlineData(-50, 200, double.NaN, 0, true)]
    [InlineData(-50, 200, 0, 0, false)]
    [InlineData(-50, 200, double.NaN, 10, false)]
    public void Only_bring_requests_that_move_the_target_take_navigation_custody(double top, double height, double alignment, double offset, bool still)
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        view.Scroller.Bring(new Microsoft.UI.Xaml.UIElement { Top = top, Height = height }, alignment, offset);
        Assert.Equal(still, view.Pinned);
        Assert.Equal(still, view.HistoryEnd);
        view.DrawEarlierForProbe();
        Assert.Equal(still ? 2 : 1, view.ShownCount);
    }

    [Fact]
    public void A_programmatic_scroll_into_view_anchored_elsewhere_keeps_the_pin_and_lets_earlier_history_draw()
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        view.ProgrammaticBringForProbe(new Microsoft.UI.Xaml.UIElement { Top = -50, Height = 200 }, 0);
        view.AnchorForProbe(50);
        view.Moved(50);
        view.StopScrolling();
        Assert.True(view.Pinned);
        Assert.Equal(0, view.Releases);
        view.DrawEarlierForProbe();
        Assert.Equal(2, view.ShownCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unloaded_or_replaced_session_drops_scrollbar_and_navigation_custody_without_a_release(bool switchSession)
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        view.Scroller.Press(new Microsoft.UI.Xaml.Controls.Primitives.ScrollBar { Parent = view.Scroller }, 7);
        view.Scroller.Bring(new Microsoft.UI.Xaml.UIElement { Top = -50, Height = 200 }, 0);
        if (switchSession) { view.SwitchForProbe(); }
        else { view.DetachForProbe(); }
        view.Scroller.VerticalOffset = view.Scroller.ScrollableHeight;
        Assert.True(view.HistoryEnd);
    }

    [Theory]
    [InlineData("touch")]
    [InlineData("cancel")]
    [InlineData("press")]
    public void A_held_conversation_defers_end_correction_until_the_hold_ends(string hold)
    {
        var view = new SessionView();
        if (hold == "press") { view.FollowState.Pressed(1); }
        else { view.FollowState.TouchDown(1); }
        view.Follow();
        Assert.Empty(view.Scroller.Targets);
        view.Scroller.ScrollableHeight = 300;
        view.Follow();
        Assert.Empty(view.Scroller.Targets);
        if (hold == "press") { view.FollowState.Released(1); }
        else if (hold == "cancel") { view.FollowState.TouchCanceled(1); }
        else { view.FollowState.TouchUp(1); }
        Assert.Equal([300.0], view.Scroller.Targets);
    }

    // #4243: the owner's mouse rests over the transcript as a reply streams in; the pinned end is followed regardless.
    [Fact]
    public void A_pointer_over_the_conversation_does_not_hold_back_a_pinned_end()
    {
        var view = new SessionView();
        view.FollowState.PointerOver(1);
        view.Follow();
        view.Scroller.Targets.Clear();
        view.Scroller.ScrollableHeight = 300;
        view.Follow();
        Assert.Equal([300.0], view.Scroller.Targets);
        Assert.True(view.Pinned);
    }

    [Fact]
    public void Only_the_last_hold_ending_retries_the_latest_end_without_another_layout()
    {
        var view = new SessionView();
        view.FollowState.PointerOver(1);
        view.FollowState.TouchDown(2);
        view.Follow();
        view.FollowState.PointerLeft(1);
        Assert.Empty(view.Scroller.Targets);
        view.Scroller.ScrollableHeight = 400;
        view.FollowState.TouchUp(2);
        Assert.Equal([400.0], view.Scroller.Targets);
    }

    [Fact]
    public void Ending_a_hold_does_not_repin_a_destination_chosen_while_held()
    {
        var view = new SessionView();
        view.FollowState.TouchDown(1);
        view.Follow();
        view.Scroller.Bring(new Microsoft.UI.Xaml.UIElement { Parent = view.Scroller });
        view.FollowState.TouchUp(1);
        Assert.False(view.Pinned);
        Assert.Empty(view.Scroller.Targets);
    }

    [Fact]
    public void History_waits_for_requested_navigation_not_an_earlier_correction_even_when_a_hold_ends()
    {
        var view = new SessionView();
        view.PrepareHistoryForProbe();
        view.Scroller.ScrollableHeight = 250;
        view.Follow();
        view.FollowState.PointerOver(1);
        view.Scroller.Bring(new Microsoft.UI.Xaml.UIElement { Parent = view.Scroller });
        Assert.False(view.HistoryEnd);
        view.FollowState.PointerLeft(1);
        Assert.False(view.HistoryEnd);
        Assert.Equal([250.0], view.Scroller.Targets);
        view.Scroller.VerticalOffset = 250;
        view.StopScrolling();
        view.DrawEarlierForProbe();
        view.DrainForProbe();
        Assert.Equal(1, view.ShownCount);
        Assert.Equal([250.0], view.Scroller.Targets);
        view.Scroller.VerticalOffset = 100;
        view.StopScrolling();
        Assert.False(view.HistoryEnd);
        view.DrawEarlierForProbe();
        Assert.Equal(2, view.ShownCount);
        view.Scroller.VerticalOffset = view.Scroller.ScrollableHeight;
        view.StopScrolling();
        Assert.True(view.HistoryEnd);
    }

    [Theory]
    [InlineData("release", false)]
    [InlineData("cancel", false)]
    [InlineData("capture lost", false)]
    [InlineData("capture lost", true)]
    public void History_cannot_repin_between_a_scrollbar_press_and_its_release_or_cancel(string end, bool contact)
    {
        var view = new SessionView();
        view.Scroller.VerticalOffset = view.Scroller.ScrollableHeight;
        var bar = new Microsoft.UI.Xaml.Controls.Primitives.ScrollBar { Parent = view.Scroller };
        view.Scroller.Press(new Microsoft.UI.Xaml.UIElement { Parent = bar }, pointer: 7);
        if (contact) { view.FollowState.Pressed(7); }
        Assert.False(view.HistoryEnd);
        view.Scrolling();
        view.StopScrolling();
        view.Scroller.EndGesture(end, pointer: 8, contact);
        Assert.False(view.HistoryEnd);
        view.Follow();
        Assert.Empty(view.Scroller.Targets);
        view.Scroller.EndGesture(end, pointer: 7, contact);
        new Microsoft.UI.Xaml.Controls.ScrollViewer().EndGesture("release", pointer: 7);
        Assert.True(view.HistoryEnd);
        Assert.False(view.FollowState.Held);
    }

    [Fact]
    public void A_question_or_screen_reader_bring_request_keeps_its_destination_above_the_end()
    {
        var view = new SessionView();
        view.Follow();
        view.Scroller.Bring(new Microsoft.UI.Xaml.UIElement { Parent = view.Scroller });
        view.Scroller.VerticalOffset = 50;
        view.Scroller.ScrollableHeight = 300;
        view.StopScrolling();
        view.Follow();
        Assert.False(view.Pinned);
        Assert.Equal([200.0], view.Scroller.Targets);
    }

    [Fact]
    public void A_rejected_end_correction_can_retry_on_the_next_layout()
    {
        var view = new SessionView();
        view.Scroller.AcceptChange = false;
        view.Follow();
        view.Scroller.AcceptChange = true;
        view.Follow();
        view.Follow();
        Assert.Equal([200.0, 200.0], view.Scroller.Targets);
    }

    [Theory]
    [InlineData("thumb")]
    [InlineData("track")]
    [InlineData("arrow")]
    public void A_scrollbar_press_releases_the_pin_before_dragging_or_clicking_scrolls(string part)
    {
        var view = new SessionView();
        var bar = new Microsoft.UI.Xaml.Controls.Primitives.ScrollBar { Parent = view.Scroller };
        var source = new Microsoft.UI.Xaml.UIElement { Parent = bar };
        var pressed = part == "thumb" ? new Microsoft.UI.Xaml.UIElement { Parent = source } : source;

        view.Scroller.Press(pressed);

        Assert.False(view.Pinned);
        Assert.Equal(1, view.Releases);
        // Layout can arrive before the first intermediate ViewChanged, or after the final one.
        view.Follow();
        view.Scrolling();
        view.Scroller.VerticalOffset = 50;
        view.Scroller.ScrollableHeight = 300;
        view.Follow();
        view.StopScrolling();
        view.Follow();
        Assert.Empty(view.Scroller.Targets);
    }

    // #1756: dragging the thumb (or holding an arrow) toward the end of a long mixed transcript realises
    // tool rows taller than their estimate. Each realisation moved the block at the top, and the layout
    // correction put it back with ChangeView under the held thumb: the bar bounced up, the end never came.
    [Theory]
    [InlineData("thumb")]
    [InlineData("arrow")]
    [InlineData("track")]
    public void A_held_scrollbar_part_is_never_moved_by_the_top_block_correction_until_released(string part)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        var bar = new Microsoft.UI.Xaml.Controls.Primitives.ScrollBar { Parent = view.Scroller };
        var source = new Microsoft.UI.Xaml.UIElement { Parent = bar };
        view.Scroller.Press(part == "thumb" ? new Microsoft.UI.Xaml.UIElement { Parent = source } : source);
        // Alternate tool rows (estimated 48, real 160) and text rows (estimated 48, real 90) realised above the
        // top block as the drag goes on: the block, at 40 now, was taken that much higher at each step.
        var growth = new[] { 112.0, 42, 112, 42, 112, 42 };
        for (var step = 0; step < growth.Length; step++)
        {
            view.Moved(42000 + step * 1000);
            view.TakeAnchorForProbe(40 - growth[step]);
            view.LaidOutForProbe();
            Assert.Empty(view.Scroller.Targets);
        }
        view.Scroller.EndGesture("release");
        view.LaidOutForProbe();
        // Once let go, the last realisation's move was already drawn under the thumb: it starts again from there
        // rather than pulling the view back on release (#4243).
        Assert.Empty(view.Scroller.Targets);
    }

    // #4243 trackpad: a tool row realises above the top block while a pan (or the thumb) is held still, so the
    // person sees what they read move down. The release raises no view change, and the first layout after it
    // corrected against the anchor from before: a second jump, back, on release. It now starts again from where
    // the person left it, and a later realisation is still kept in place.
    [Theory]
    [InlineData("pan")]
    [InlineData("thumb")]
    public void Rows_realised_under_a_held_gesture_are_not_corrected_after_its_release(string gesture)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(30000);
        var thumb = new Microsoft.UI.Xaml.UIElement { Parent = new Microsoft.UI.Xaml.UIElement { Parent = new Microsoft.UI.Xaml.Controls.Primitives.ScrollBar { Parent = view.Scroller } } };
        if (gesture == "pan") { view.GestureForProbe("pan"); view.ReleasePin(); } else { view.Scroller.Press(thumb); }
        view.Moved(29800, final: false);
        view.TakeAnchorForProbe(40);
        view.BlockTopForProbe = 152;
        view.LaidOutForProbe();
        Assert.Empty(view.Scroller.Targets);
        if (gesture == "pan") { view.GestureForProbe("none"); } else { view.Scroller.EndGesture("release"); }
        view.LaidOutForProbe();
        Assert.Empty(view.Scroller.Targets);
        // A text row realised after the release is kept in place as before.
        view.BlockTopForProbe = 194;
        view.LaidOutForProbe();
        Assert.Equal([29842.0], view.Scroller.Targets);
    }

    // A wheel hold is not a held gesture for the release rule above: its notch ends in its own view changes, and
    // one that raises none lapses. A row realised above the top block in its start window is still put back once
    // the hold lapses; accepting it moved the view a notch plus the row (CI 45325080892: 48, 48, 48, 402, ...).
    [Fact]
    public void A_row_realised_during_a_wheel_start_window_is_still_kept_in_place_after_it_lapses()
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(30000);
        view.TakeAnchorForProbe(40);
        view.Scroller.Wheel();
        view.BlockTopForProbe = 394;
        view.LaidOutForProbe();
        Assert.Empty(view.Scroller.Targets);
        view.LapseWheelForProbe();
        view.LaidOutForProbe();
        Assert.Equal([30354.0], view.Scroller.Targets);
    }

    // #4243: a wheel notch's animation starts before its first view change reaches us. A correction of ours
    // landing in that gap (a row realised above the top block, an earlier-history prepend) is a ChangeView
    // without animation, which cancels the notch where it is: identical notches then move different distances.
    [Theory]
    [InlineData("top-block")]
    [InlineData("earlier-history")]
    public void Identical_wheel_notches_move_the_same_distance_while_rows_realise_between_them(string work)
    {
        var view = new SessionView();
        if (work == "earlier-history")
        {
            view.PrepareHistoryForProbe();
            view.LayoutDuringMeasure = () => view.Scroller.ScrollableHeight = 48000 + view.ShownCount * 160;
            view.FirstFrameForProbe();
        }
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48160);
        view.Moved(30000);
        const double notch = 144; // one 120 wheel delta: three 48 DIP lines
        var moved = new List<double>();
        // Tool rows realise 112 taller than estimated, text rows 42.
        foreach (var grew in new[] { 112.0, 42, 112, 42, 112, 42, 112, 42 })
        {
            var from = view.Scroller.VerticalOffset;
            view.Scroller.Targets.Clear();
            view.Scroller.Wheel();
            if (work == "top-block") { view.TakeAnchorForProbe(40 - grew); view.LaidOutForProbe(); }
            else { view.DrawEarlierForProbe(); view.DrainForProbe(); }
            // Measured as the app would see it: the notch ends at our target if we asked for one, else where it was sent.
            var to = view.Scroller.Targets.Count > 0 ? view.Scroller.Targets[^1] : from - notch;
            view.Moved(from - notch / 2, final: false);
            view.Moved(to);
            moved.Add(Math.Round(from - to, 2));
        }
        Assert.True(moved.All(d => d == notch), $"requested {notch} per notch, moved: {string.Join(", ", moved)}");
        // Once the notch's own view changes arrive, the corrections work again.
        view.Scroller.Targets.Clear();
        view.TakeAnchorForProbe(-72);
        view.LaidOutForProbe();
        Assert.Equal([view.Scroller.VerticalOffset + 112], view.Scroller.Targets);
    }

    // #4243 owner repro: spinning the wheel down "goes about 3 notches and then jumps back up four notches". The
    // last rows realise as the end comes into view (a tall tool row 112 over its estimate), and the list's native
    // remeasure lands one viewport (about four notches) short of the end. The wheel had released the pin and the
    // pointer over the conversation holds end-following, so nothing undid it; spinning on looped.
    [Fact]
    public void Spinning_the_wheel_down_to_the_end_never_moves_the_view_back_up_and_stops_at_the_end()
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.FollowState.PointerOver(7);
        var (offsets, extent) = (new List<double> { 47424 }, 48000.0);
        view.Scroller.Wheel(); view.Moved(47712, final: false); view.Moved(47424);
        for (var notch = 0; notch < 8; notch++)
        {
            view.Scroller.Targets.Clear();
            var from = view.Scroller.VerticalOffset;
            view.Scroller.Wheel(-120);
            view.Moved(Math.Min(from + 72, extent), final: false);
            view.Moved(Math.Min(from + 144, extent));
            if (view.Scroller.VerticalOffset >= extent - 0.5 && extent < 48112)
            {
                extent = 48112;
                view.LayoutForProbe(() => { view.Scroller.ScrollableHeight = extent; view.Moved(extent - 600); });
            }
            view.Follow();
            view.DrainForProbe();
            if (view.Scroller.Targets.Count > 0) { view.Moved(view.Scroller.Targets[^1]); }
            offsets.Add(view.Scroller.VerticalOffset);
        }
        var back = offsets.Zip(offsets.Skip(1), (a, b) => a - b).Max();
        Assert.True(back <= 0.5 && Math.Abs(offsets[^1] - extent) <= 0.5,
            $"offset after each notch: {string.Join(", ", offsets)} (end {extent}, worst move back {back})");
    }

    // #4243, the bounce the end re-pin does not reach: the view arrives at the end mid-gesture, before the gesture's final
    // view change could re-pin it, so the wheel's release still stands when the last rows realise (a tall tool row over its
    // estimate) and the list lands one viewport (about four notches) short of the new end. The undo of that move needed the
    // pin the wheel had just released, and the pointer over the conversation holds the end, so nothing put the view back.
    // The owner's wheel (stepped notches, the pointer over the transcript): three notches in one frame, then one at a time; the
    // wheel's 250 ms start window lapsing before a notch's first view change (a busy UI thread); and a reply growing meanwhile.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void The_layout_landing_one_viewport_short_of_the_end_mid_gesture_is_undone_though_the_wheel_released_the_pin(bool lapseBeforeView, bool growing)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.FollowState.PointerOver(7);
        view.Scroller.Wheel(); view.Moved(47712, final: false); view.Moved(47424);
        var (offset, end) = (47424.0, 48000.0);
        view.Scroller.Wheel(-120); view.Scroller.Wheel(-120);
        while (offset < end)
        {
            view.Scroller.Wheel(-120);
            if (lapseBeforeView) { view.LapseWheelForProbe(); }
            offset = Math.Min(offset + 144, end);
            view.Moved(offset, final: false);
            if (growing && end == 48000 && offset >= 47712) { end = view.Scroller.ScrollableHeight = 48100; view.ReplyForProbe(); view.DrainForProbe(); }
        }
        Assert.False(view.Pinned);
        // Outside our own layout wrapper: the framework's measure, as the owner's machine runs it.
        view.Scroller.ScrollableHeight = end + 112;
        view.Moved(end + 112 - 600, final: false);
        view.Scroller.Wheel(-120);
        view.Moved(end + 112 - 600);
        view.LapseWheelForProbe();
        view.DrainForProbe();
        view.Follow();
        Assert.True(view.Scroller.Targets.Count > 0 && view.Scroller.Targets[^1] == end + 112, $"not put back at the end: {view.PinState()}");
    }

    // The same landing under a trackpad pan (DirectManipulation), which holds the view and released the pin when it began.
    [Fact]
    public void The_layout_landing_one_viewport_short_of_the_end_under_a_pan_is_undone_when_the_pan_ends()
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.FollowState.PointerOver(7);
        view.FollowState.PanStarted();
        view.ReleasePin();
        view.GestureForProbe("pan");
        foreach (var offset in new[] { 47500.0, 47800, 48000 }) { view.Moved(offset, final: false); }
        view.Scroller.ScrollableHeight = 48112;
        view.Moved(47512, final: false);
        view.GestureForProbe("none");
        view.FollowState.PanEnded();
        view.Moved(47512);
        view.DrainForProbe();
        view.Follow();
        Assert.True(view.Scroller.Targets.Count > 0 && view.Scroller.Targets[^1] == 48112, $"not put back at the end: {view.PinState()}");
    }

    // The person's own moves back from the end are never undone: a wheel up while a reply grows, a page back with the
    // extent remeasured, and a wheel up after the layout's move had been undone.
    [Theory]
    [InlineData("wheel", 48100.0, 47856.0)]
    [InlineData("page", 48112.0, 47400.0)]
    [InlineData("up-after-landing", 48112.0, 47368.0)]
    public void A_reader_moving_back_from_the_end_is_not_undone(string how, double extent, double to)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.FollowState.PointerOver(7);
        if (how == "up-after-landing")
        {
            view.Scroller.Wheel(); view.Moved(47712, final: false); view.Moved(48000, final: false);
            view.Scroller.ScrollableHeight = extent; view.Moved(47512, final: false);
            view.Scroller.Wheel(120);
        }
        else if (how == "wheel") { view.Scroller.Wheel(120); }
        view.Scroller.ScrollableHeight = extent;
        view.Moved(to, final: false);
        view.Moved(to);
        view.LapseWheelForProbe();
        view.DrainForProbe();
        view.Follow();
        Assert.Empty(view.Scroller.Targets);
        Assert.False(view.Pinned);
    }

    // A wheel event that raises no view change (another scroller took it, or a zero delta): its hold lapses by
    // itself, and only the latest notch's lapse lets go.
    [Fact]
    public void A_wheel_with_no_view_change_lets_go_after_its_start_window()
    {
        var view = new SessionView();
        view.Moved(200);
        view.Scroller.Wheel();
        Assert.False(view.HistoryEnd);
        view.TakeAnchorForProbe(-72);
        view.LaidOutForProbe();
        Assert.Empty(view.Scroller.Targets);
        var first = view.DispatcherTimersForProbe;
        view.Scroller.Wheel();
        first.Elapse();
        view.LaidOutForProbe();
        Assert.Empty(view.Scroller.Targets);
        // Still at the end once it lapses: the next reply re-engages the pin there.
        view.LapseWheelForProbe();
        Assert.True(view.HistoryEnd, view.PinState());
    }

    // #4313 (P2 on #4252): the wheel turned down at the very end cannot move the view, yet it released the pin and held
    // the view for 250 ms. A reply streaming in meanwhile was not followed, and once it grew past the 8 DIP slack later
    // updates never re-engaged: the view was left above a growing reply. Turning the wheel at the edge it points to
    // now leaves the pin and the view alone; turning it away from the end still releases at once.
    [Fact]
    public void A_wheel_turned_down_at_the_very_end_keeps_following_a_streaming_reply()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(-120);
        foreach (var extent in new[] { 48300.0, 48600 })
        {
            view.MeasuredExtent = view.Scroller.ScrollableHeight = extent;
            view.ReplyForProbe();
            view.DrainForProbe();
            view.LapseWheelForProbe();
            Assert.True(view.Scroller.Targets.Count > 0 && view.Scroller.Targets[^1] == extent, $"follows the reply to {extent}: {view.PinState()}");
            view.Moved(extent);
        }
        Assert.Equal(0, view.Releases);
        view.Scroller.Wheel(120);
        Assert.False(view.Pinned);
    }

    // #1756 (owner, Dec 16: "at the very bottom, a long new message pulls the view to its END, past where it starts").
    // A view following the end is taken to the start of a new reply that does not fit, and lets go of the end there,
    // so nothing pulls the reader on while they read down. A reply that fits is followed to the end as before.
    [Theory]
    [InlineData("tall", 49500.0, 560.0)]
    [InlineData("fits", 48200.0, 560.0)]
    [InlineData("taller-than-the-list-keeps-laid-out", 60000.0, null)]
    public void A_new_reply_under_a_followed_end_is_shown_from_its_start_when_it_does_not_fit(string reply, double extent, double? top)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = extent;

        view.ArrivalForProbe(top);

        Assert.Equal(reply == "fits", view.Pinned);
        Assert.Equal(reply switch { "tall" => [48560.0], "fits" => [48200.0], _ => [] }, view.Scroller.Targets);
        Assert.Equal(top is null ? 1 : 0, view.LedToStartForProbe);
        // Let go at the start: a line streaming into that reply, or the next message, does not pull the reader on.
        if (reply == "fits") { return; }
        if (view.Scroller.Targets.Count > 0) { view.Moved(view.Scroller.Targets[^1]); }
        view.Scroller.Targets.Clear();
        view.MeasuredExtent = view.Scroller.ScrollableHeight = extent + 300;
        view.ReplyForProbe();
        view.DrainForProbe();
        Assert.Empty(view.Scroller.Targets);
    }

    // The reader who is not at the end is left where they are whatever arrives. A reply growing under a followed end is
    // followed while it fits; once following would push its start above the view, the end is let go and its start held
    // at the top (Eng, Dec 18, #7937). A reader back at the end with that start out of view is followed again.
    [Fact]
    public void A_reader_back_from_the_end_is_not_moved_by_a_long_arrival_and_a_streaming_reply_keeps_its_start_in_view()
    {
        var back = new SessionView { MeasuredExtent = 48000 };
        (back.Scroller.ViewportHeight, back.Scroller.ScrollableHeight) = (600, 48000);
        back.Moved(48000);
        back.Scroller.Wheel(120); back.Moved(47000);
        back.MeasuredExtent = back.Scroller.ScrollableHeight = 49500;
        back.ArrivalForProbe(1560);
        Assert.Empty(back.Scroller.Targets);
        Assert.Equal(0, back.LedToStartForProbe);

        var streaming = new SessionView { MeasuredExtent = 48000 };
        (streaming.Scroller.ViewportHeight, streaming.Scroller.ScrollableHeight) = (600, 48000);
        streaming.Moved(48000);
        streaming.GrowForProbe(100, 48050);
        Assert.Equal(48050.0, streaming.Scroller.Targets[^1]);
        Assert.True(streaming.Pinned);
        streaming.Moved(48050);
        // Taller than the viewport now: its start, at 50 in the view, is held at the top and the end let go.
        streaming.Scroller.Targets.Clear();
        streaming.GrowForProbe(50, 48800);
        Assert.Equal([48100.0], streaming.Scroller.Targets);
        Assert.False(streaming.Pinned);
        streaming.Moved(48100);
        streaming.Scroller.Targets.Clear();
        streaming.GrowForProbe(0, 49600);
        Assert.Empty(streaming.Scroller.Targets);

        // The reader scrolls to the end: the start is out of view, so the rest of the reply is followed.
        var followed = new SessionView { MeasuredExtent = 48000 };
        (followed.Scroller.ViewportHeight, followed.Scroller.ScrollableHeight) = (600, 48000);
        followed.Moved(48000);
        followed.GrowForProbe(-1500, 48400);
        Assert.Equal(48400.0, followed.Scroller.Targets[^1]);
        Assert.True(followed.Pinned);
    }

    // Owner, Dec 15 ("the view doesn't stay pinned to the bottom when it should"): a reply streams in, so the view is a line
    // short of the end between our corrections, and the reader turns the wheel down to be sure of the end. That notch is
    // not "at the very end" (#4313), so it released the pin; it then landed where the end had been when it began, a line
    // short of where the reply had got to, and nothing re-engaged: every later line arrived below the view.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void A_wheel_turned_toward_the_end_while_a_reply_streams_keeps_following_it(int notches)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.FollowState.PointerOver(7);
        var end = 48000.0;
        void Grow() => view.MeasuredExtent = view.Scroller.ScrollableHeight = end += 24;
        for (var notch = 0; notch < notches; notch++)
        {
            Grow();
            var landing = end;
            view.Scroller.Wheel(-120);
            view.Moved(landing - 12, final: false);
            Grow();
            view.Moved(landing);
            view.Follow();
            view.DrainForProbe();
            if (view.Scroller.Targets.Count > 0) { view.Moved(view.Scroller.Targets[^1]); }
        }
        view.LapseWheelForProbe();
        view.DrainForProbe();
        Assert.True(view.Pinned, $"the wheel toward the end let go of it: {view.PinState()}");
        Assert.Equal(end, view.Scroller.VerticalOffset);
        Assert.Equal(0, view.Releases);
        Grow();
        view.Scroller.Targets.Clear();
        view.ReplyForProbe();
        view.DrainForProbe();
        Assert.Equal([end], view.Scroller.Targets);
    }

    // Owner, Dec 1 and Dec 15 ("wheeling down at the bottom makes the view jump back up about 20 px, then repeat"): with
    // the pin let go by that notch, the correction a turn after each layout was the top block's, not the end's. Rows the
    // notch brought into the cache were measured, the block at the top edge moved a line under the still view, and
    // putting it back took the view a line up from the end the reader had just wheeled to; the next notch did it again.
    [Fact]
    public void Spinning_the_wheel_at_the_end_of_a_streaming_reply_never_moves_the_view_back_up()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.FollowState.PointerOver(7);
        var (end, offsets) = (48000.0, new List<double> { 48000 });
        void Grow() => view.MeasuredExtent = view.Scroller.ScrollableHeight = end += 24;
        for (var notch = 0; notch < 8; notch++)
        {
            Grow();
            var landing = end;
            view.Scroller.Targets.Clear();
            view.Scroller.Wheel(-120);
            view.Moved(landing - 12, final: false);
            Grow();
            view.Moved(landing);
            offsets.Add(view.Scroller.VerticalOffset);
            // The list measures what the notch brought in: the block at the top edge is 20 higher under a still view.
            view.TakeAnchorForProbe(40);
            view.BlockTopForProbe = 20;
            view.AfterLayoutForProbe();
            view.DrainForProbe();
            if (view.Scroller.Targets.Count > 0) { view.Moved(view.Scroller.Targets[^1]); }
            offsets.Add(view.Scroller.VerticalOffset);
        }
        var back = offsets.Zip(offsets.Skip(1), (a, b) => a - b).Max();
        Assert.True(back <= 0.5 && Math.Abs(offsets[^1] - end) <= 0.5,
            $"offset after each notch and each layout: {string.Join(", ", offsets)} (end {end}, worst move back {back}) {view.PinState()}");
    }

    // The reader had scrolled back, so the pin was theirs to let go, and now wheels down to the end while the reply is
    // still streaming. The last notch stops where the end was when it began. That is as far as there was to scroll, so
    // the end is followed again; a notch that stops short of it is the reader still reading, and nothing follows.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Wheeling_back_down_to_the_end_of_a_streaming_reply_follows_it_again_and_stopping_short_does_not(bool reachesEnd)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.FollowState.PointerOver(7);
        view.Scroller.Wheel(120); view.Moved(47856, final: false); view.Moved(reachesEnd ? 47900 : 47700);
        Assert.False(view.Pinned);
        view.Scroller.Wheel(-120);
        view.Moved(47960 - (reachesEnd ? 0 : 200), final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 48048;
        view.Moved(reachesEnd ? 48000 : 47844);
        view.LapseWheelForProbe();
        view.Follow();
        view.DrainForProbe();
        Assert.Equal(reachesEnd, view.Pinned);
        Assert.Equal(reachesEnd ? [48048.0] : [], view.Scroller.Targets);
    }

    // A notch that raises no view change (the list took it for nothing, or another scroller did) ends when its start
    // window lapses. A kept pin is followed from there, not at whatever layout comes next; and the end a reader's notch
    // was aimed at is forgotten, so a later move that is not that notch's cannot take the end for them.
    [Fact]
    public void A_wheel_toward_the_end_that_moves_nothing_lets_go_of_its_hold_but_not_of_the_end()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 48024;
        view.Scroller.Wheel(-120);
        view.Follow();
        Assert.Empty(view.Scroller.Targets);
        view.LapseWheelForProbe();
        Assert.Equal([48024.0], view.Scroller.Targets);
        Assert.Equal(0, view.Releases);

        var back = new SessionView { MeasuredExtent = 48000 };
        (back.Scroller.ViewportHeight, back.Scroller.ScrollableHeight) = (600, 48000);
        back.Moved(48000);
        back.Scroller.Wheel(120); back.Moved(47700);
        back.Scroller.Wheel(-120);
        back.LapseWheelForProbe();
        back.MeasuredExtent = back.Scroller.ScrollableHeight = 48300;
        // Not the notch's landing: a screen reader's own scroll, long after it.
        back.Moved(48000);
        Assert.False(back.Pinned, back.PinState());
    }

    // Owner, Dec 16 ("scrolled up a little reading the last reply, a new message yanks the view away"), and the hosted
    // measure on #7933: 200 back and not followed, the next reply moved the line being read 12,253 and left the end
    // followed. The reply being read leaves the live list for a history row, the conversation is shorter for a moment,
    // and the list clamps the view onto the new end. Being at the end then re-engaged following, by the view change
    // itself or by the next update's look at where the view is, and the end was followed wherever it went.
    [Theory]
    [InlineData("the view is clamped up onto the lower end")]
    [InlineData("the end comes down to a view that does not move")]
    public void A_reader_back_from_the_end_is_not_taken_to_it_when_the_conversation_gets_shorter_under_them(string how)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(120); view.Moved(47900, final: false); view.Moved(47800);
        Assert.False(view.Pinned);
        var releases = view.Releases;

        if (how.StartsWith("the view is clamped", StringComparison.Ordinal))
        {
            view.MeasuredExtent = view.Scroller.ScrollableHeight = 46500;
            view.Moved(46500);
        }
        else { view.MeasuredExtent = view.Scroller.ScrollableHeight = 47800; }

        Assert.False(view.Pinned, view.PinState());
        Assert.False(view.HistoryEnd, view.PinState());
        // The stored turn and the new reply are drawn: the end moves on, and the reader is not taken with it.
        var at = view.Scroller.VerticalOffset;
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 50000;
        view.Scroller.Targets.Clear();
        view.ReplyForProbe();
        view.DrainForProbe();
        view.Follow();
        Assert.DoesNotContain(50000.0, view.Scroller.Targets);
        Assert.False(view.Pinned);
        Assert.Equal(releases, view.Releases);
        Assert.Equal(at, view.Scroller.VerticalOffset);
    }

    // What still counts as the reader returning: their own move to the end, by the wheel, a key or a screen reader
    // (a view change that goes DOWN to the end), and the wheel turned down at an end the list had put them on.
    [Theory]
    [InlineData("scrolls down to the end")]
    [InlineData("turns the wheel down at the clamped end")]
    public void A_reader_who_goes_to_the_end_themselves_is_followed_again(string how)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(120); view.Moved(47900, final: false); view.Moved(47800);
        if (how.StartsWith("scrolls", StringComparison.Ordinal))
        {
            // A screen reader's own scroll: one final view change, no wheel or key.
            view.Moved(48000);
        }
        else
        {
            view.MeasuredExtent = view.Scroller.ScrollableHeight = 46500;
            view.Moved(46500);
            Assert.False(view.Pinned);
            view.Scroller.Wheel(-120);
        }
        Assert.True(view.Pinned, view.PinState());
        var end = view.Scroller.ScrollableHeight + 300;
        view.MeasuredExtent = view.Scroller.ScrollableHeight = end;
        view.Scroller.Targets.Clear();
        view.ReplyForProbe();
        view.DrainForProbe();
        view.LapseWheelForProbe();
        Assert.Contains(end, view.Scroller.Targets);
    }

    // Owner on 0.1.15455 (#1756 regression): scrolling down to the end bounced back and the end was not followed again.
    // The reader's own notch toward the end is under way when the list realises the last rows and the extent drops, so
    // the view lands on the lower end from above the old one: that is not #7943's view clamped up under a reader who
    // stayed put, it is the reader reaching the end, and it is followed again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_reader_who_wheels_down_to_an_end_the_list_remeasures_on_the_way_is_followed_again(bool clampedInFinal)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(120); view.Moved(47900, final: false); view.Moved(47400);
        Assert.False(view.Pinned);

        view.Scroller.Wheel(-120);
        view.Moved(47700, final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 47650;
        if (clampedInFinal) { view.Moved(47650); }
        else { view.Moved(47650, final: false); view.Moved(47650); }

        Assert.True(view.Pinned, view.PinState());
        var end = view.Scroller.ScrollableHeight + 300;
        view.MeasuredExtent = view.Scroller.ScrollableHeight = end;
        view.Scroller.Targets.Clear();
        view.ReplyForProbe();
        view.DrainForProbe();
        view.LapseWheelForProbe();
        Assert.Contains(end, view.Scroller.Targets);
    }

    // Owner's Dec 16 case 1 on 0.1.15455, whole: at the very bottom a long reply arrives and is shown from its start
    // (#7937), the reader wheels down through it, and the last notch lands on an end the list remeasured on the way.
    // That is the reader reaching the end: it is followed again, not left a remeasure short of every later line.
    [Fact]
    public void A_long_reply_shown_from_its_start_and_read_down_to_its_end_is_followed_again()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 49500;
        view.ArrivalForProbe(560);
        Assert.Equal([48560.0], view.Scroller.Targets);
        view.Moved(48560);
        Assert.False(view.Pinned);

        view.Scroller.Wheel(-120); view.Moved(48800, final: false); view.Moved(49000);
        view.Scroller.Wheel(-120); view.Moved(49300, final: false); view.Moved(49480, final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 49440;
        view.Moved(49440);

        Assert.True(view.Pinned, view.PinState());
        view.Scroller.Targets.Clear();
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 49740;
        view.ReplyForProbe();
        view.DrainForProbe();
        view.LapseWheelForProbe();
        Assert.Contains(49740.0, view.Scroller.Targets);
    }

    // Review on #10103 (Q16 P1): an anchor taken before a reply arrived survived the arrival, so the next layout held its
    // stale top against the landed offset and pulled the view back from the reply's start to where it was (48560 -> 48000).
    [Fact]
    public void A_reply_shown_from_its_start_is_not_pulled_back_by_an_anchor_taken_before_it_arrived()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.BlockTopForProbe = 100;
        view.TakeAnchorForProbe(100);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 49500;
        view.ArrivalForProbe(560);
        Assert.Equal([48560.0], view.Scroller.Targets);
        view.Moved(48560);
        view.Scroller.Targets.Clear();

        view.BlockTopForProbe = 40;
        view.LaidOutForProbe();
        view.DrainForProbe();

        Assert.DoesNotContain(view.Scroller.Targets, t => t < 48560 - 0.5);
        Assert.False(view.HasAnchor);
    }

    // Owner's Dec 16 case 2: a reader scrolled up only a little, reading the last reply, is not yanked by a new
    // message, short or long.
    [Theory]
    [InlineData(48200.0)]
    [InlineData(49500.0)]
    public void A_reader_scrolled_up_a_little_is_not_moved_by_a_new_message(double extent)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(120); view.Moved(47960, final: false); view.Moved(47900);
        view.LapseWheelForProbe();
        view.Scroller.Targets.Clear();

        view.MeasuredExtent = view.Scroller.ScrollableHeight = extent;
        view.ArrivalForProbe(100);
        view.ReplyForProbe();
        view.DrainForProbe();

        Assert.Empty(view.Scroller.Targets);
        Assert.False(view.Pinned, view.PinState());
    }

    // Owner, Dec 18 (HOME, 0.1.15455): pinned at the very end, a streaming reply or a new message moved the view up a little
    // and it stayed there. The list remeasures the grown reply and its own anchoring lands the view short of the new end
    // before our correction runs; that move came with no input, and as it wasn't a whole viewport short it was taken for a
    // screen reader's and let go of the end, so the correction then queued was dropped.
    // A landing split over view changes (review on #8511: 47950 then 47930) is the same landing, bounded by the remeasure.
    [Theory]
    [InlineData(48300.0, 47950.0, 47950.0)]
    [InlineData(48400.0, 47700.0, 47700.0)]
    [InlineData(49500.0, 47900.0, 47900.0)]
    [InlineData(48300.0, 47950.0, 47930.0)]
    [InlineData(48400.0, 47900.0, 47700.0)]
    public void A_pinned_reader_is_kept_at_the_end_when_the_list_lands_a_growing_reply_short_of_it(double extent, double first, double landed)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);

        view.MeasuredExtent = view.Scroller.ScrollableHeight = extent;
        view.ReplyForProbe();
        view.Moved(first, final: false); view.Moved(landed);
        view.DrainForProbe();

        Assert.True(view.Pinned, view.PinState());
        Assert.Equal(extent, view.Scroller.Targets[^1]);
        Assert.Equal(0, view.Releases);
    }

    // A screen reader's own move back while a reply's correction is queued is still the person's, the extent unchanged or
    // grown by less than the move (review on #8511: a pixel of growth made a 1,000 move back look like the list's landing).
    [Theory]
    [InlineData(48000.0)]
    [InlineData(48001.0)]
    public void A_screen_readers_move_back_while_a_reply_correction_is_queued_still_lets_go_of_the_end(double grown)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);

        view.MeasuredExtent = view.Scroller.ScrollableHeight = grown;
        view.ReplyForProbe();
        view.Moved(47700);
        view.DrainForProbe();

        Assert.False(view.Pinned, view.PinState());
        Assert.Empty(view.Scroller.Targets);
    }
    // A correction that ran without moving the view (review on #8511: ChangeView rejected) closes its window: the next
    // reply's correction does not inherit its landing allowance, so an unremeasured move back is the reader's.
    [Fact]
    public void A_split_landing_allowance_ends_with_its_correction_even_when_the_view_did_not_move()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);

        view.MeasuredExtent = view.Scroller.ScrollableHeight = 48300;
        view.ReplyForProbe();
        view.Moved(47950, final: false);
        view.DrainForProbe();

        view.ReplyForProbe();
        view.Moved(47700);
        view.DrainForProbe();

        Assert.False(view.Pinned, view.PinState());
    }
    // The same for a remeasure seen with the view still (review on #8511: extent-only 48000 to 48300): it allowed the
    // closed window's landing, not the next one's, so an unremeasured retreat under a new correction is the reader's.
    [Fact]
    public void A_still_remeasure_allowance_ends_with_its_correction_even_when_the_view_did_not_move()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);

        view.MeasuredExtent = view.Scroller.ScrollableHeight = 48300;
        view.Moved(48000, final: false);
        view.ReplyForProbe();
        view.DrainForProbe();

        view.ReplyForProbe();
        view.Moved(47900);
        view.DrainForProbe();

        Assert.False(view.Pinned, view.PinState());
    }
    // A landing ends with its final view change (review on #8511): a separate final move back before the correction
    // runs is a screen reader's, not more of the landing, and lets go of the end.
    [Fact]
    public void A_separate_final_move_after_a_landing_still_lets_go_of_the_end()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);

        view.MeasuredExtent = view.Scroller.ScrollableHeight = 48300;
        view.ReplyForProbe();
        view.Moved(47950);
        view.Moved(47800);
        view.DrainForProbe();

        Assert.False(view.Pinned, view.PinState());
        Assert.Empty(view.Scroller.Targets);
    }
    // Split over view changes, the landing is still bounded by the remeasure: a move past it is the reader's.
    [Fact]
    public void A_screen_readers_move_back_after_a_split_landing_still_lets_go_of_the_end()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);

        view.MeasuredExtent = view.Scroller.ScrollableHeight = 48300;
        view.ReplyForProbe();
        view.Moved(47950, final: false); view.Moved(47000);
        view.DrainForProbe();

        Assert.False(view.Pinned, view.PinState());
        Assert.Empty(view.Scroller.Targets);
    }

    // The queued-correction window end to end (review on #8511, GueOJ): the window opens with the first queued
    // correction and closes when the last one has run; a landing already under way when it closes is still the list's
    // until its final view change, but a closed window's allowance never carries into the next one's.
    // Steps: E = extent-only remeasure to 48300 with the view still, X = extent 48300, R = reply (queues a correction),
    // D = drain the queue, m/f = an intermediate/final view change to that offset.
    [Theory]
    [InlineData("X R m47950 D f47930", true)]
    [InlineData("X R m47950 f47930 D", true)]
    [InlineData("E R f47900 D", true)]
    [InlineData("X R m47950 D f47930 f47800", false)]
    [InlineData("X R m47950 D f47000", false)]
    [InlineData("X R m47950 D R f47700 D", false)]
    [InlineData("E R D R f47900 D", false)]
    [InlineData("X R f47950 f47800 D", false)]
    [InlineData("X R m47950 f47000 D", false)]
    public void A_queued_corrections_landing_allowance_lives_exactly_as_long_as_its_window(string steps, bool pinned)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);

        foreach (var step in steps.Split(' '))
        {
            switch (step[0])
            {
                case 'X': view.MeasuredExtent = view.Scroller.ScrollableHeight = 48300; break;
                case 'E': view.MeasuredExtent = view.Scroller.ScrollableHeight = 48300; view.Moved(view.Scroller.VerticalOffset, final: false); break;
                case 'R': view.ReplyForProbe(); break;
                case 'D': view.DrainForProbe(); break;
                case 'm': view.Moved(double.Parse(step[1..], System.Globalization.CultureInfo.InvariantCulture), final: false); break;
                case 'f': view.Moved(double.Parse(step[1..], System.Globalization.CultureInfo.InvariantCulture)); break;
            }
        }

        Assert.True(pinned == view.Pinned, $"{steps}: {view.PinState()}");
    }
    // The same remeasure under a reader far back from the end, mid-notch down, is still #7943's shrink under them:
    // the end came to the view, the reader did not go to it, and they are not followed.
    [Fact]
    public void A_reader_far_back_whose_notch_down_the_list_clamps_onto_a_shorter_end_is_not_followed()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(120); view.Moved(47000, final: false); view.Moved(46000);
        Assert.False(view.Pinned);

        view.Scroller.Wheel(-120);
        view.Moved(46100, final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 45000;
        view.Moved(45000, final: false); view.Moved(45000);

        Assert.False(view.Pinned, view.PinState());
    }

    // Review on #8511: a notch is near the end only if it began within a viewport of it. Moving on, or the end shrinking
    // toward the view mid-notch, does not make one from further back the reader reaching the end.
    [Theory]
    [InlineData(46000.0, 46100.0, 46600.0, 45000.0)]
    [InlineData(47300.0, 47500.0, 48000.0, 47000.0)]
    public void A_notch_that_began_more_than_a_viewport_back_is_not_followed_when_the_list_clamps_it_onto_the_end(
        double start, double moved, double remeasured, double clamped)
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(120); view.Moved(start);

        view.Scroller.Wheel(-120);
        view.Moved(moved, final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = remeasured;
        view.Moved(moved, final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = clamped;
        view.Moved(clamped, final: false); view.Moved(clamped);

        Assert.False(view.Pinned, view.PinState());
    }

    // #8595: a notch from more than a viewport back that the list clamps onto a lower end keeps its original aim. When
    // the reply then grows and the notch moves on, the clamp ends, and the reader is still short of the end.
    [Fact]
    public void A_far_notch_clamped_onto_a_lower_end_is_not_followed_when_the_reply_then_grows()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(120); view.Moved(47300);

        view.Scroller.Wheel(-120); view.Moved(47500, final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 47000;
        view.Moved(47000, final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 47200;
        view.Moved(47010);

        Assert.False(view.Pinned, view.PinState());
    }

    // Review on #8511: a notch the list clamps onto a remeasured end mid-way has reached the end, even if the reply then
    // grows before the notch's final view change: the reader is followed again.
    [Fact]
    public void A_notch_clamped_onto_the_end_mid_way_still_takes_the_end_when_the_reply_then_grows()
    {
        var view = new SessionView { MeasuredExtent = 48000 };
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(120); view.Moved(47700);

        view.Scroller.Wheel(-120);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 47650;
        view.Moved(47650, final: false);
        view.MeasuredExtent = view.Scroller.ScrollableHeight = 47800;
        view.Moved(47650);

        Assert.True(view.Pinned, view.PinState());
    }

    // Review P1 on #7929: the end a downward notch was aimed at outlived a reset of the view's input (a detach and
    // rewatch before that notch finished or lapsed). A later view change at the old end then re-pinned a reader who
    // had let go, 12,000 short of the end as it had become. Without the reset the same notch, finishing at the end
    // it was aimed at, is still the reader asking for the end.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_notch_toward_the_end_that_a_reset_cut_short_does_not_take_the_end_later(bool reset)
    {
        var view = new SessionView();
        (view.Scroller.ViewportHeight, view.Scroller.ScrollableHeight) = (600, 48000);
        view.Moved(48000);
        view.Scroller.Wheel(120); view.Moved(47700);
        view.Scroller.Wheel(-120);
        if (reset) { view.ResetSessionForProbe(); }
        view.Scroller.ScrollableHeight = 60000;
        view.Moved(48000);
        Assert.Equal(!reset, view.Pinned);
    }

    [Fact]
    public void Follow_does_not_correct_the_end_while_the_person_is_scrolling()
    {
        var view = new SessionView();
        view.Scrolling();
        view.Follow();
        Assert.Empty(view.Scroller.Targets);
    }

    [Fact]
    public void An_in_flight_correction_still_follows_a_growing_end()
    {
        var view = new SessionView();
        view.Scrolling(correction: 150);
        view.Follow();
        Assert.Equal([200.0], view.Scroller.Targets);
        Assert.Equal(200, view.AnchorAt);
    }

    [Fact]
    public void A_nested_scrollbar_or_conversation_content_does_not_release_the_pin()
    {
        var view = new SessionView();
        var nested = new Microsoft.UI.Xaml.Controls.ScrollViewer { Parent = view.Scroller };
        var bar = new Microsoft.UI.Xaml.Controls.Primitives.ScrollBar { Parent = nested };
        view.Scroller.Press(new Microsoft.UI.Xaml.UIElement { Parent = bar });
        view.Scroller.Press(new Microsoft.UI.Xaml.UIElement { Parent = view.Scroller });
        Assert.True(view.Pinned);
        Assert.Equal(0, view.Releases);
    }

    [Fact]
    public void The_existing_wheel_release_still_leaves_the_readers_offset_alone()
    {
        var view = new SessionView();
        view.Scroller.Wheel();
        view.Follow();
        Assert.False(view.Pinned);
        Assert.Empty(view.Scroller.Targets);
    }

    [Fact]
    public void A_pin_follows_extent_growth_while_an_earlier_correction_is_still_in_flight()
    {
        const double offset = 257484;
        double? pending = offset;
        foreach (var extent in new[] { 257600.0, 257835.0 })
        {
            var target = ConversationEndPin.Correction(true, offset, extent, pending);
            Assert.Equal((double?)extent, target);
            pending = target;
            Assert.Null(ConversationEndPin.Correction(true, offset, extent, pending));
        }
        Assert.Null(ConversationEndPin.Correction(true, 257835, 257835, null));
    }

    [Fact]
    public void A_final_view_change_short_of_the_new_end_gets_another_correction() =>
        Assert.Equal((double?)257835, ConversationEndPin.Correction(true, 257484, 257835, null));

    [Fact]
    public void Releasing_the_pin_leaves_the_readers_offset_alone_even_if_the_extent_grows()
    {
        Assert.Null(ConversationEndPin.Correction(false, 257484, 257835, 257484));
        Assert.Null(ConversationEndPin.Correction(false, 257484, 258000, null));
    }

    [Theory]
    [InlineData(257835.0, null)]
    [InlineData(257834.75, null)]
    [InlineData(257484.0, 257834.75)]
    public void A_reached_or_already_pending_end_needs_no_duplicate_correction(double offset, double? pending) =>
        Assert.Null(ConversationEndPin.Correction(true, offset, 257835, pending));
}
