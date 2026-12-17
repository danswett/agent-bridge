using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.App.Tests
{
    public sealed class SessionViewRecoveryTests
    {
        [Theory]
        [InlineData("turn-before-crash", "turn-before-crash", false, 472)]
        [InlineData("turn-before-crash", "replacement", false, 420)]
        [InlineData("turn-before-crash", null, false, 420)]
        [InlineData(null, null, false, 420)]
        [InlineData("turn-before-crash", "replacement", true, 2000)]
        public void A_live_anchor_only_restores_to_its_proven_reply(string? before, string? after, bool atEnd, double expected) => new SessionView().A_live_anchor_only_restores_to_its_proven_reply(before, after, atEnd, expected);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_unavailable_block_stays_pending_until_it_can_be_restored(bool unrealized) => new SessionView().An_unavailable_block_stays_pending_until_it_can_be_restored(unrealized);

        [Theory]
        [InlineData(true, false, false, 0)]
        [InlineData(false, true, false, 1)]
        [InlineData(false, true, false, 4)]
        [InlineData(false, false, true, 4)]
        public void Changed_or_truncated_live_context_cancels_geometry_instead_of_waiting_or_using_shifted_indices(bool advanced, bool truncated, bool wasTruncated, int count) => new SessionView().Changed_or_truncated_live_context_cancels_geometry_instead_of_waiting_or_using_shifted_indices(advanced, truncated, wasTruncated, count);

        [Fact]
        public void A_block_restore_through_scroll_into_view_is_not_taken_as_the_persons_navigation() => new SessionView().A_block_restore_through_scroll_into_view_is_not_taken_as_the_persons_navigation();

        [Fact]
        public void A_layout_cycle_in_the_restores_own_layout_drops_the_restore_instead_of_leaving_the_queued_callback() => new SessionView().A_layout_cycle_in_the_restores_own_layout_drops_the_restore_instead_of_leaving_the_queued_callback();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_queued_restore_cycle_follows_the_end_without_another_layout_event(bool storedTurn) => new SessionView().A_queued_restore_cycle_follows_the_end_without_another_layout_event(storedTurn);

        [Fact]
        public void A_history_cycle_stops_timer_work_until_the_reader_resumes_it() => new SessionView().A_history_cycle_stops_timer_work_until_the_reader_resumes_it();

        [Fact]
        public void A_cycle_drawing_the_saved_older_turn_cancels_the_restore_and_allows_saving() => new SessionView().A_cycle_drawing_the_saved_older_turn_cancels_the_restore_and_allows_saving();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_restore_cycle_on_the_second_deferred_pass_still_schedules_end_follow(bool storedTurn) => new SessionView().A_restore_cycle_on_the_second_deferred_pass_still_schedules_end_follow(storedTurn);

        [Theory]
        [InlineData("prepend", 1)]
        [InlineData("offset", 1)]
        [InlineData("row", 1)]
        [InlineData("row", 2)]
        public void A_history_layout_cycle_aborts_before_inserting_rows_or_using_unsettled_geometry(string operation, int failOn) => new SessionView().A_history_layout_cycle_aborts_before_inserting_rows_or_using_unsettled_geometry(operation, failOn);

        [Theory]
        [InlineData(2, "recover")]
        [InlineData(3, "recover")]
        [InlineData(2, "repeat")]
        [InlineData(3, "repeat")]
        [InlineData(2, "navigation")]
        [InlineData(3, "navigation")]
        public void A_cycle_after_a_prepend_retries_the_owed_correction_once_unless_the_reader_takes_over(int failOn, string outcome) => new SessionView().A_cycle_after_a_prepend_retries_the_owed_correction_once_unless_the_reader_takes_over(failOn, outcome);
    }
}

// Offline geometry only: the production recovery partial runs on the shared pin harness without WinUI.
namespace AgentBridge.App
{
    public sealed partial class SessionView
    {
        double Landed => Scroller.Targets is [.., var to] ? to : Scroller.VerticalOffset;

        void Recover()
        {
            Recovery = new(null, message => throw new InvalidOperationException(message));
            Recovery.Remember(new("local\nsession", null));
            Card = new("session", null) { Row = new("local\nsession"), Session = Make.Session("session") with { Activity = new() { Turn = "turn-before-crash", ResponseTurn = "turn-before-crash" } } };
            (shownHistory, pinEnd, anchor) = ("local\nsession", false, new(3, -12));
            blocks.AddRange([new(), new(), new(), new()]);
            (Scroller.VerticalOffset, Scroller.ScrollableHeight) = (420, 2000);
        }

        internal void A_live_anchor_only_restores_to_its_proven_reply(string? before, string? after, bool atEnd, double expected)
        {
            Recover();
            Card!.Session = Card.Session with { Activity = Card.Session.Activity with { ResponseTurn = before } };
            pinEnd = atEnd;
            SaveReading();
            Card.Session = Card.Session with { Activity = Card.Session.Activity with { ResponseTurn = after } };
            RecoverReading();
            RestoreReading();
            Assert.Null(restoreReading);
            Assert.Equal(expected, Landed);
        }
        internal void An_unavailable_block_stays_pending_until_it_can_be_restored(bool unrealized)
        {
            Recover();
            SaveReading();
            if (unrealized) { ConversationList.Available = false; } else { blocks.Clear(); }
            Scroller.VerticalOffset = Scroller.ScrollableHeight = 0;
            RecoverReading();
            Assert.True(RestoreReading());
            Assert.NotNull(restoreReading);
            if (unrealized) { ConversationList.Available = true; } else { blocks.AddRange([new(), new(), new(), new()]); }
            Scroller.ScrollableHeight = 2000;
            Assert.True(RestoreReading());
            Assert.Null(restoreReading);
            Assert.Equal(52, Landed);
            Assert.False(pinEnd);
        }

        internal void Changed_or_truncated_live_context_cancels_geometry_instead_of_waiting_or_using_shifted_indices(bool advanced, bool truncated, bool wasTruncated, int count)
        {
            Recover();
            Card!.Session = Card.Session with { Activity = Card.Session.Activity with { ResponseTruncated = wasTruncated } };
            SaveReading();
            Card.Session = Card.Session with { Activity = Card.Session.Activity with { Turn = advanced ? "new-prompt" : Card.LiveTurn, ResponseTruncated = truncated } };
            blocks.Clear();
            blocks.AddRange(Enumerable.Range(0, count).Select(_ => new object()));
            RecoverReading();
            RestoreReading();
            Assert.Null(restoreReading);
            Assert.Null(anchor);
            Assert.True(pinEnd);
            Assert.Equal(420, Landed);
            SaveReading();
            Assert.Null(Recovery!.Current!.Position!.Block);
        }

        internal void A_block_restore_through_scroll_into_view_is_not_taken_as_the_persons_navigation()
        {
            Recover();
            SaveReading();
            RecoverReading();
            ConversationList.Scrolled = () => Scroller.Bring(new Microsoft.UI.Xaml.UIElement { Top = -50, Height = 200 }, 0);
            Assert.True(RestoreReading());
            Assert.Equal(0, pinReleases);
            Assert.Null(navigationPending);
            Assert.Equal(472, Landed);
        }

        // WinUI's projected LayoutCycleException carries this HResult; any exception leaving the DispatcherQueue callback fail-fasts the app.
        internal void A_layout_cycle_in_the_restores_own_layout_drops_the_restore_instead_of_leaving_the_queued_callback()
        {
            Recover();
            SaveReading();
            RecoverReading();
            ConversationList.Layout = () => throw new System.Runtime.InteropServices.COMException("cycle", unchecked((int)0x802B0014));
            Assert.True(RestoreReading());
            Assert.Null(restoreReading);
            Assert.Null(anchor);
            Assert.True(pinEnd);
            Assert.Equal(420, Landed);
            DispatcherQueue.Drain();
            Assert.Equal([2000.0], Scroller.Targets);
            ConversationList.Layout = () => throw new InvalidOperationException("not a cycle");
            RecoverReading();
            Assert.Throws<InvalidOperationException>(() => RestoreReading());
        }

        internal void A_history_layout_cycle_aborts_before_inserting_rows_or_using_unsettled_geometry(string operation, int failOn)
        {
            PrepareHistoryForProbe();
            ReleasePin();
            (Scroller.VerticalOffset, Scroller.ScrollableHeight) = (40, 500);
            var layouts = 0;
            HistoryColumn.Layout = () =>
            {
                if (++layouts == failOn) { throw new System.Runtime.InteropServices.COMException("cycle", unchecked((int)0x802B0014)); }
            };
            if (operation == "prepend") { DrawEarlier(); }
            else
            {
                HistoryRows.Realize = _ => new Microsoft.UI.Xaml.FrameworkElement { Top = 50 };
                KeepPlace(false, 90, operation == "row" ? ("newer", 0) : null);
                DispatcherQueue.Drain();
            }
            Assert.Single(historyShown);
            Assert.Empty(Scroller.Targets);
        }

        internal void A_queued_restore_cycle_follows_the_end_without_another_layout_event(bool storedTurn)
        {
            Recover();
            if (storedTurn)
            {
                historyShown.Add(AgentBridge.App.Core.HistoryDraw.Rows([new() { Id = "saved", At = default, Prompt = new() { Text = "Saved prompt" } }], null, openPrompts)[0]);
                HistoryRows.Realize = _ => new Microsoft.UI.Xaml.FrameworkElement();
                Recovery!.Remember(new("local\nsession", new(420, false, Turn: "saved")));
                HistoryColumn.Layout = () => throw new System.Runtime.InteropServices.COMException("cycle", unchecked((int)0x802B0014));
            }
            else
            {
                SaveReading();
                ConversationList.Layout = () => throw new System.Runtime.InteropServices.COMException("cycle", unchecked((int)0x802B0014));
            }
            RecoverReading();
            OnConversationLaidOut(null, null!);
            Assert.Empty(Scroller.Targets);
            DispatcherQueue.Drain();
            Assert.Null(restoreReading);
            Assert.Equal([2000.0], Scroller.Targets);
        }

        internal void A_cycle_after_a_prepend_retries_the_owed_correction_once_unless_the_reader_takes_over(int failOn, string outcome)
        {
            PrepareHistoryForProbe(olderTurns: 3);
            ReleasePin();
            FirstFrameForProbe();
            Assert.True(HistoryDrawing);
            Scroller.VerticalOffset = 40;
            HistoryRows.Realize = _ => new Microsoft.UI.Xaml.FrameworkElement { Top = historyShown.Count == 1 ? 50 : 150 };
            var layouts = 0;
            LayoutDuringMeasure = () =>
            {
                if (++layouts == failOn || outcome == "repeat" && layouts > failOn)
                { throw new System.Runtime.InteropServices.COMException("cycle", unchecked((int)0x802B0014)); }
            };
            DrawEarlier();
            Assert.Equal(["older1", "older", "newer"], historyShown.Select(row => row.Id));
            Assert.Empty(Scroller.Targets);
            Assert.False(HistoryDrawing);
            if (outcome == "navigation") { ReleasePin(); }
            DispatcherQueue.Drain();
            Assert.Equal(outcome == "recover" ? [140.0] : [], Scroller.Targets);
            if (outcome == "repeat")
            {
                Assert.Equal(failOn + 1, layouts);
                historyDraw!.Elapse();
                DispatcherQueue.Drain();
                Assert.Equal(failOn + 1, layouts);
                Assert.Equal(3, historyShown.Count);
                LayoutDuringMeasure = null;
                ReleasePin();
                Assert.True(HistoryDrawing);
                historyDraw.Elapse();
                DispatcherQueue.Drain();
                Assert.Equal(5, historyShown.Count);
            }
        }

        internal void A_history_cycle_stops_timer_work_until_the_reader_resumes_it()
        {
            PrepareHistoryForProbe(olderTurns: 3);
            ReleasePin();
            FirstFrameForProbe();
            Assert.True(HistoryDrawing);
            var measure = HistoryColumn.Layout;
            var layouts = 0;
            HistoryColumn.Layout = () =>
            {
                layouts++;
                throw new System.Runtime.InteropServices.COMException("cycle", unchecked((int)0x802B0014));
            };
            historyDraw!.Elapse();
            DispatcherQueue.Drain();
            Assert.False(HistoryDrawing);
            historyDraw.Elapse();
            DispatcherQueue.Drain();
            Assert.Equal(1, layouts);
            Assert.Single(historyShown);
            HistoryColumn.Layout = measure;
            ReleasePin();
            Assert.True(HistoryDrawing);
            historyDraw.Elapse();
            DispatcherQueue.Drain();
            Assert.Equal(3, historyShown.Count);
        }

        internal void A_cycle_drawing_the_saved_older_turn_cancels_the_restore_and_allows_saving()
        {
            PrepareHistoryForProbe();
            // The offline geometry harness has cached turns but no host to complete their page.
            typeof(AgentBridge.App.Core.SessionHistory).GetProperty(nameof(AgentBridge.App.Core.SessionHistory.State))!
                .SetValue(history, AgentBridge.App.Core.HistoryLoad.StartReached);
            Card = Card! with { Row = new("probe") };
            Recovery = new(null, message => throw new InvalidOperationException(message));
            Recovery.Remember(new("probe", new(0, false, Turn: "older")));
            Scroller.VerticalOffset = 40;
            RecoverReading();
            HistoryColumn.Layout = () => throw new System.Runtime.InteropServices.COMException("cycle", unchecked((int)0x802B0014));
            OnConversationLaidOut(null, null!);
            DispatcherQueue.Drain();
            Assert.Null(restoreReading);
            Assert.Null(anchor);
            Assert.Equal([Scroller.ScrollableHeight], Scroller.Targets);
            SaveReading();
            Assert.True(Recovery.Current!.Position!.AtEnd);
        }

        internal void A_restore_cycle_on_the_second_deferred_pass_still_schedules_end_follow(bool storedTurn)
        {
            Recover();
            var passes = 0;
            if (storedTurn)
            {
                historyShown.Add(AgentBridge.App.Core.HistoryDraw.Rows([new() { Id = "saved", At = default, Prompt = new() { Text = "Saved prompt" } }], null, openPrompts)[0]);
                Recovery!.Remember(new("local\nsession", new(420, false, Turn: "saved")));
                HistoryRows.Realize = _ =>
                {
                    if (++passes == 1) { OnConversationLaidOut(null, null!); return null; }
                    return new Microsoft.UI.Xaml.FrameworkElement();
                };
                HistoryColumn.Layout = () => throw new System.Runtime.InteropServices.COMException("cycle", unchecked((int)0x802B0014));
            }
            else
            {
                SaveReading();
                ConversationList.Available = false;
                ConversationList.Layout = () =>
                {
                    if (++passes == 2) { throw new System.Runtime.InteropServices.COMException("cycle", unchecked((int)0x802B0014)); }
                    OnConversationLaidOut(null, null!);
                };
            }
            RecoverReading();
            OnConversationLaidOut(null, null!);
            DispatcherQueue.Drain();
            Assert.Equal(2, passes);
            Assert.Null(restoreReading);
            Assert.Equal([2000.0], Scroller.Targets);
        }
    }
}