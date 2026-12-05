using AgentBridge.App.Core;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class LatestReturnTests
{
    static string ViewSource(string file)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", file));
    }

    [Fact]
    public void Question_navigation_releases_the_pin_before_requesting_bring_into_view()
    {
        var source = ViewSource("SessionView.xaml.cs");
        var start = source.IndexOf("void OnQuestionBar(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var handler = source[start..source.IndexOf("\n    }", start, StringComparison.Ordinal)];
        var release = handler.IndexOf("ReleasePin();", StringComparison.Ordinal);
        var navigate = handler.IndexOf("QuestionCard.StartBringIntoView(", StringComparison.Ordinal);
        Assert.True(release >= 0 && navigate > release, "Question navigation must release the Jump pin before moving the viewport.");
    }

    [Fact]
    public void Jump_rearms_the_current_end_pin_and_follows_later_growth()
    {
        var view = new AgentBridge.App.SessionView();
        view.ReleasePin();
        view.Scroller.VerticalOffset = 50;
        view.JumpToLatest();
        Assert.True(view.Pinned);
        Assert.Equal(view.Scroller.ScrollableHeight, view.Scroller.Targets[^1]);
        view.Moved(view.Scroller.ScrollableHeight);
        view.Scroller.ScrollableHeight += 100;
        view.Follow();
        Assert.Equal(view.Scroller.ScrollableHeight, view.Scroller.Targets[^1]);
    }

    [Fact]
    public void Question_navigation_after_jump_keeps_its_destination_through_later_layout()
    {
        var view = new AgentBridge.App.SessionView();
        view.JumpToLatest();
        view.Moved(view.Scroller.ScrollableHeight);
        view.Scroller.Bring(new Microsoft.UI.Xaml.FrameworkElement { Top = -100 });
        Assert.False(view.Pinned);
        view.Moved(100);
        view.StopScrolling();
        view.Scroller.Targets.Clear();
        view.Scroller.ScrollableHeight += 10;
        view.Follow();
        Assert.False(view.Pinned);
        Assert.Equal(100, view.Scroller.VerticalOffset);
        Assert.Empty(view.Scroller.Targets);
    }

    [Fact]
    public void Jump_invalidates_an_older_queued_numeric_restore()
    {
        var view = new AgentBridge.App.SessionView();
        view.PrepareHistoryForProbe();
        view.ReleasePin();
        view.Scroller.VerticalOffset = 50;
        view.KeepPlaceForProbe();
        view.JumpToLatest();
        view.Moved(view.Scroller.ScrollableHeight);
        view.Scroller.Targets.Clear();
        view.DrainForProbe();
        Assert.True(view.Pinned);
        Assert.Equal(view.Scroller.ScrollableHeight, view.Scroller.VerticalOffset);
        Assert.Empty(view.Scroller.Targets);
    }

    [Fact]
    public void A_released_jump_keeps_the_response_block_anchor_through_layout()
    {
        var view = new AgentBridge.App.SessionView();
        view.JumpToLatest();
        view.Moved(view.Scroller.ScrollableHeight);
        view.ReleasePin();
        view.Moved(100);
        view.TakeAnchorForProbe(40);
        view.BlockTopForProbe = 90;
        view.LaidOutForProbe();
        Assert.False(view.Pinned);
        Assert.Equal(150, view.Scroller.Targets[^1]);
    }

    [Fact]
    public void Jump_discards_an_active_navigation_destination_and_old_block_anchor()
    {
        var view = new AgentBridge.App.SessionView();
        view.ReleasePin();
        view.Moved(100);
        view.TakeAnchorForProbe(40);
        view.Scroller.Bring(new Microsoft.UI.Xaml.FrameworkElement { Top = -50 });
        view.JumpToLatest();
        Assert.True(view.Pinned);
        Assert.False(view.HasAnchor);
        Assert.Equal(view.Scroller.ScrollableHeight, view.Scroller.Targets[^1]);
    }

    [Theory]
    [InlineData(80)]
    [InlineData(120)]
    public void A_released_jump_restores_its_numeric_offset_and_recaptures_the_response_anchor(double movedTo)
    {
        var view = new AgentBridge.App.SessionView();
        view.Scroller.ApplyChangeSynchronously = true;
        view.PrepareHistoryForProbe();
        view.JumpToLatest();
        view.Moved(view.Scroller.ScrollableHeight);
        view.ReleasePin();
        view.Moved(100);
        view.TakeAnchorForProbe(40);
        view.BlockTopForProbe = 70;
        view.KeepPlaceForProbe();
        view.Scroller.VerticalOffset = movedTo;
        view.DrainForProbe();
        Assert.Equal(100, view.Scroller.VerticalOffset);
        Assert.Equal(100, view.AnchorAt);
        view.Moved(100);
        view.Scroller.Targets.Clear();
        view.LaidOutForProbe();
        Assert.Empty(view.Scroller.Targets);
    }

    [Fact]
    public void A_released_jump_still_compensates_a_prepend_with_no_visible_stored_row()
    {
        var view = new AgentBridge.App.SessionView();
        view.Scroller.ApplyChangeSynchronously = true;
        view.PrepareHistoryForProbe(olderTurns: 2);
        view.JumpToLatest();
        view.Moved(view.Scroller.ScrollableHeight);
        view.ReleasePin();
        view.Moved(100);
        view.DrawEarlierForProbe();
        Assert.Equal(300, view.Scroller.VerticalOffset);
        Assert.False(view.Pinned);
    }

    [Fact]
    public void Opening_another_session_forgets_the_previous_sessions_jump()
    {
        var view = new AgentBridge.App.SessionView();
        view.PrepareHistoryForProbe();
        view.JumpToLatest();
        view.Moved(view.Scroller.ScrollableHeight);
        view.SwitchForProbe();
        view.DrainForProbe();
        view.ReleasePin();
        view.Moved(100);
        view.KeepPlaceForProbe();
        view.Scroller.VerticalOffset = 120;
        view.DrainForProbe();
        Assert.Equal(120, view.Scroller.VerticalOffset);
    }

    [Fact]
    public void The_latest_input_receipt_for_the_exact_view_is_accepted()
    {
        var gate = new LatestReceiptGate(Guid.NewGuid());
        var input = gate.Issue();
        Assert.True(gate.Accepts(input.Arrived(59451.46, 59920)));
    }

    [Fact]
    public void Reaching_the_old_end_cannot_satisfy_a_later_input()
    {
        var gate = new LatestReceiptGate(Guid.NewGuid());
        var oldEnd = gate.Issue().Arrived(59398, 59398);
        var latest = gate.Issue();

        Assert.False(gate.Accepts(oldEnd));
        Assert.True(gate.Accepts(latest.Arrived(59451.46, 59920)));
        Assert.False(gate.Accepts(oldEnd));
    }

    [Fact]
    public void An_intermediate_input_cannot_replace_the_latest_issued_input()
    {
        var gate = new LatestReceiptGate(Guid.NewGuid());
        var first = gate.Issue();
        var intermediate = gate.Issue();
        var latest = gate.Issue();

        Assert.True(first.Sequence < intermediate.Sequence);
        Assert.True(intermediate.Sequence < latest.Sequence);
        Assert.False(gate.Accepts(intermediate.Arrived(59398, 59398)));
        Assert.False(gate.Accepts(first.Arrived(59398, 59398)));
        Assert.True(gate.Accepts(latest.Arrived(62878, 62878)));
    }

    [Fact]
    public void Another_views_receipt_is_rejected_even_with_the_same_sequence_and_offsets()
    {
        var gate = new LatestReceiptGate(Guid.NewGuid());
        var other = new LatestReceiptGate(Guid.NewGuid());
        var input = gate.Issue();
        var foreign = other.Issue();

        Assert.Equal(input.Sequence, foreign.Sequence);
        Assert.False(gate.Accepts(foreign.Arrived(59398, 59398)));
        Assert.True(gate.Accepts(input.Arrived(59398, 59398)));
    }

    [Fact]
    public void Issuing_another_input_invalidates_a_previously_accepted_receipt()
    {
        var gate = new LatestReceiptGate(Guid.NewGuid());
        var arrived = gate.Issue().Arrived(59398, 59398);
        Assert.True(gate.Accepts(arrived));

        gate.Issue();

        Assert.False(gate.Accepts(arrived));
    }

    [Fact]
    public void A_receipt_cannot_be_accepted_before_any_input_was_issued()
    {
        var view = Guid.NewGuid();
        var gate = new LatestReceiptGate(view);
        Assert.False(gate.Accepts(new LatestInputReceipt(view, 0, 59398, 59398)));
        Assert.False(gate.Accepts(new LatestInputReceipt(view, 1, 59398, 59398)));
    }

    [Fact]
    public void An_unissued_future_sequence_cannot_satisfy_the_latest_input()
    {
        var view = Guid.NewGuid();
        var gate = new LatestReceiptGate(view);
        var input = gate.Issue();
        Assert.False(gate.Accepts(new LatestInputReceipt(view, input.Sequence + 1, 59398, 59398)));
    }

    [Fact]
    public void A_delayed_arrival_is_not_restamped_with_the_newest_sequence()
    {
        var gate = new LatestReceiptGate(Guid.NewGuid());
        var input = gate.Issue();
        gate.Issue();
        var receipt = input.Arrived(59451.46, 59920);

        Assert.False(gate.Accepts(receipt));
    }

    // The native slices run in WinUI; keep their issue/arrival/check wiring guarded here too.
    [Theory]
    [InlineData("firstScroll", "firstInput", "try { method = Press", "\"finishes the first native scroll\"")]
    [InlineData("fillingScroll", "fillingInput", "Press(window.Handle, VirtualKey.PageUp", "\"finishes native scrolling during older drawing\"")]
    public void Each_native_history_key_checks_the_receipt_captured_for_its_issued_input(
        string prefix, string stamp, string dispatch, string settled)
    {
        var source = HistoryBudgetSource();
        Assert.Contains($"{prefix}Receipt ??= away.StampLatestNativeInput({stamp}, scroll);", source, StringComparison.Ordinal);
        AssertOrdered(source,
            $"{prefix}Input = away.BeginLatestNativeInput();",
            dispatch,
            settled,
            $"CheckLatestNativeReceipt(away, {prefix}Receipt, check);");
        if (prefix == "firstScroll")
        {
            AssertOrdered(source, "CheckLatestNativeReceipt(away, firstScrollReceipt, check);",
                "fillingScrollInput = away.BeginLatestNativeInput();");
        }
    }

    [Fact]
    public void The_native_wheel_checks_its_arriving_receipt_without_bypassing_quarantine()
    {
        var source = HistoryBudgetSource();
        Assert.Contains("wheelReceipt ??= away.StampLatestNativeInput(input, scroll);", source, StringComparison.Ordinal);
        AssertOrdered(source,
            "wheelInput = away.BeginLatestNativeInput();",
            "Wheel(window, list);",
            "var quarantined = wheelReceivedCount is null",
            "if (!quarantined)",
            "CheckLatestNativeReceipt(away, wheelReceipt, check);");
    }

    static string HistoryBudgetSource()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx")))
        {
            root = root.Parent ?? throw new DirectoryNotFoundException("Cannot find the app's self-test sources.");
        }
        return File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "SelfTest.HistoryBudget.cs"));
    }

    static void AssertOrdered(string source, params string[] steps)
    {
        var after = 0;
        foreach (var step in steps)
        {
            var found = source.IndexOf(step, after, StringComparison.Ordinal);
            Assert.True(found >= 0, $"Expected self-test wiring after position {after}: {step}");
            after = found + step.Length;
        }
    }
}
