using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AgentBridge.App;

public sealed partial class SessionView
{
    readonly HashSet<uint> scrollbarPointers = [];
    Func<bool>? navigationPending;
    bool programmaticScroll;
    int conversationLayoutDepth;
    internal bool FollowsConversationEnd => pinEnd;

    internal T DuringConversationLayout<T>(Func<T> layout)
    {
        conversationLayoutDepth++;
        try { return layout(); }
        finally { conversationLayoutDepth--; }
    }

    bool UpdateConversationLayout(FrameworkElement content) =>
        DuringConversationLayout(() => LaidOut(content));

    // An explicit layout that cycles throws here, inside a DispatcherQueue callback, and WinUI fail-fasts on an
    // exception leaving one whatever UnhandledException says (#3782): the caller drops its correction instead.
    static bool LaidOut(FrameworkElement content)
    {
        try { content.UpdateLayout(); return true; }
        catch (Exception error) when (LayoutReset.IsLayoutCycle(error))
        {
            AppLog.Write("layout cycle in a conversation correction; correction dropped");
            LayoutCycleTrace.CorrectionCycled?.Invoke();
            return false;
        }
    }

    internal ItemsUpdatingScrollMode? ConversationAnchoringMode =>
        (ConversationList.ItemsPanelRoot as ItemsStackPanel)?.ItemsUpdatingScrollMode;

    void SetEndPin(bool value) { pinEnd = value; if (value) { clampedToEnd = false; } SyncConversationAnchoring(); }
    // The view is at the end because the list clamped it there, not because the reader went (PinViewChanged).
    bool clampedToEnd;

    void SyncConversationAnchoring()
    {
        if (ConversationList.ItemsPanelRoot is not ItemsStackPanel panel) { return; }
        // Native end anchoring can cycle while remeasuring variable-height content (#3782,
        // microsoft/microsoft-ui-xaml#11128). The deferred FollowPinnedEnd owns the end instead.
        const ItemsUpdatingScrollMode mode = ItemsUpdatingScrollMode.KeepItemsInView;
        if (panel.ItemsUpdatingScrollMode != mode)
        {
            DuringConversationLayout(() => { panel.ItemsUpdatingScrollMode = mode; return 0; });
        }
    }

    internal void HoldConversationPointer(uint pointer) { follow.PointerOver(pointer); SyncConversationAnchoring(); }
    internal void ReleaseConversationPointer(uint pointer) => follow.PointerLeft(pointer);
    internal void HoldConversationPress(uint pointer) { follow.Pressed(pointer); SyncConversationAnchoring(); }
    internal void ReleaseConversationPress(uint pointer) => follow.Released(pointer);

    // Our own ScrollIntoView (a restore) raises the same bring request as question navigation;
    // it must not take the person's navigation custody, or nothing clears it after our anchor.
    void ScrollProgrammatically(Action scroll)
    {
        programmaticScroll = true;
        try { scroll(); }
        finally { programmaticScroll = false; }
    }

    void HookConversationInput(ScrollViewer scroll)
    {
        follow.HoldEnded += () =>
        {
            FollowPinnedEnd();
            if (historyFirstFrame is null && history is { } stored && historyVisible < stored.Turns.Count) { historyDraw?.Start(); }
        };
        // Question navigation and UIA ScrollIntoView own their destination, even without focus.
        scroll.BringIntoViewRequested += (_, e) =>
        {
            if (programmaticScroll) { return; }
            var (target, rect) = (e.TargetElement, e.TargetRect);
            double Top() => target.TransformToVisual(scroll).TransformPoint(new Point(rect.X, rect.Y)).Y;
            var gap = scroll.ViewportHeight - rect.Height;
            var goal = (double.IsNaN(e.VerticalAlignmentRatio)
                ? Math.Clamp(Top(), Math.Min(0, gap), Math.Max(0, gap)) : gap * e.VerticalAlignmentRatio) + e.VerticalOffset;
            bool Pending() => target is not FrameworkElement { IsLoaded: false } && Math.Abs(scroll.VerticalOffset
                - Math.Clamp(scroll.VerticalOffset + Top() - goal, 0, scroll.ScrollableHeight)) > 0.5;
            if (!Pending()) { return; }
            ReleasePin();
            navigationPending = Pending;
        };
        scroll.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
            WheelTurned(scroll, e.GetCurrentPoint(scroll).Properties.MouseWheelDelta)), true);
        // Scrollbar parts handle their presses; release before their first ViewChanged or layout.
        scroll.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            var fromBar = false;
            for (var node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is ScrollViewer owner)
                {
                    if (owner == scroll && fromBar) { scrollbarPointers.Add(e.Pointer.PointerId); ReleasePin(); }
                    return;
                }
                if (node is ScrollBar) { fromBar = true; }
            }
        }), true);
        scroll.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) => EndScrollbarGesture(e.Pointer.PointerId)), true);
        scroll.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, e) => EndScrollbarGesture(e.Pointer.PointerId)), true);
        // A release outside this window may never arrive after capture is lost.
        scroll.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, e) => EndScrollbarGesture(e.Pointer.PointerId)), true);
    }

    // A wheel notch animates from its input, a frame or more before its first view change reaches us. Until one
    // does, the view is the person's: a correction's ChangeView without animation would cancel the notch in
    // flight, so identical notches moved different distances (#4243). A wheel that cannot move the view (at an
    // edge) raises no view change, so the hold lapses on its own after WheelStart.
    bool wheelStarting;
    bool wheelAtEnd;
    // Pinned, and layout moved the view back from the end: follow the end even under the pointer (#4243).
    bool pinCoerced;
    int wheelInputs;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? wheelLapse;
    internal static readonly TimeSpan WheelStart = TimeSpan.FromMilliseconds(250);
    bool ReaderScrolling => scrolling || wheelStarting;

    // The self-test's control-level notch takes the same path as the wheel handler (SelfTest.WheelNotch).
    internal void WheelForSelfTest(int delta) { if (ConversationScroll is { } scroll) { WheelTurned(scroll, delta); } }
    // Every wheel event the transcript heard, the self-test's and the OS's, so a real wheel lost before it reached the app can be told apart.
    internal int WheelsHeard { get; private set; }
    internal int PinReleases => pinReleases;

    // Turned toward the edge the view is already at, the wheel moves nothing: the pin and the view stay as they are,
    // so a reply streaming in at the end is still followed (#4313). Positive is away from the person (up).
    void WheelTurned(ScrollViewer scroll, int delta)
    {
        WheelsHeard++;
        if (delta < 0 && scroll.VerticalOffset >= scroll.ScrollableHeight - 0.5)
        {
            // A later SDK view change can land back from this edge without changing the extent.
            // This input asked to stay at the end, not to release it as a UIA retreat would.
            if (pinEnd) { wheelAtEnd = true; StartWheelLapse(); }
            // At an end the layout put the view on (clampedToEnd), this is the reader asking for it.
            else if (clampedToEnd && scrollbarPointers.Count == 0 && !panning && navigationPending is null)
            {
                TracePin("end taken again by the reader: a notch down at an end the list clamped the view onto");
                SetEndPin(true); FollowPinnedEnd();
            }
            return;
        }
        if (delta > 0 && scroll.VerticalOffset <= 0.5) { return; }
        WheelInput(towardEnd: delta < 0, scroll);
    }

    // The end as it was when the wheel was last turned toward it, until that scroll stops or the reader turns away.
    double? wheelEnd;
    // The notch that set wheelEnd began within a viewport of the end (review on #8511: judged from the notch's start).
    bool wheelNear;

    // The layout, not the reader, left the view one viewport short of an end it had reached, while the wheel or a pan
    // (which released the pin) was bringing it there: the end is still the destination until the reader turns away (#4243).
    bool endLost;

    // Following the end is the reader's choice, so only their input away from it lets go (owner, Dec 15; #1756, #4243).
    // The wheel turned toward the end let go as well, unless the view was within half a pixel of it (#4313): while a reply
    // streams the view is a line short between our corrections, so that notch released the pin, landed where the end had
    // been when it began, and every later line arrived below the view. Toward the end the pin is kept, and only our
    // correction waits for the notch (ReaderScrolling). Only within a viewport of the end: a view pinned further back (a
    // session still opening) is not at an end that moved on, and its notch is the reader taking the view, as before. A
    // reader who had let go and scrolls back down to the end as it
    // was at their last notch has asked for the end again (PinViewChanged), wherever the reply has got to since.
    void WheelInput(bool towardEnd, ScrollViewer scroll)
    {
        wheelStarting = true;
        if (towardEnd && pinEnd && scroll.ScrollableHeight - scroll.VerticalOffset <= scroll.ViewportHeight) { StartWheelLapse(); return; }
        // Keep the normal scrolling hold without forgetting an unsettled end destination.
        var lost = (endLost || wheelAtEnd || pinCoerced) && towardEnd;
        ReleasePin();
        endLost = lost;
        wheelEnd = towardEnd ? scroll.ScrollableHeight : null;
        wheelNear = towardEnd && scroll.ScrollableHeight - scroll.VerticalOffset <= scroll.ViewportHeight;
        StartWheelLapse();
    }

    void StartWheelLapse()
    {
        var input = ++wheelInputs;
        wheelLapse?.Stop();
        wheelLapse = DispatcherQueue.CreateTimer();
        wheelLapse.Interval = WheelStart;
        wheelLapse.IsRepeating = false;
        wheelLapse.Tick += UiCallbacks.Ticks((_, _) =>
        {
            if (input != wheelInputs) { return; }
            wheelStarting = false;
            wheelAtEnd = false;
            if (!scrolling) { wheelEnd = null; }
            // A notch toward the end that moved nothing ends here, not in a view change: the end is followed again.
            if (endLost || pinEnd) { FollowPinnedEnd(); }
        });
        wheelLapse.Start();
    }

    void EndScrollbarGesture(uint pointer)
    {
        if (scrollbarPointers.Remove(pointer)) { follow.Released(pointer); }
    }
    // A rewatch forgets these presses, so their follow hold goes too: nothing could release it later.
    // The measured view stays: the same session keeps its pin, so its first move back must still release.
    void ResetScrollbarGestures()
    {
        foreach (var pointer in scrollbarPointers) { follow.Released(pointer); }
        scrollbarPointers.Clear();
        (stationaryRemeasure, stationaryChange) = (0, 0);
        stationaryFromEnd = false;
        (queuedRemeasure, queuedDrop) = (0, 0);
        endLost = false;
        wheelAtEnd = false;
        // An unfinished notch belongs to the input that was reset: kept, a later view change at the old end re-pinned a
        // reader who had let go, far short of the end as it is now (review P1 on #7929).
        wheelEnd = null;
    }

    (double Offset, double Extent)? seen;
    // Reply corrections to the end queued by KeepPlace and not yet run.
    int endKeepsQueued;
    double stationaryRemeasure;
    double stationaryChange;
    bool stationaryFromEnd;
    // A landing split over view changes while a correction is queued: its drop so far and the remeasure that allowed it.
    double queuedRemeasure;
    double queuedDrop;
    // The window opens with the first queued correction: a closed window's allowance never carries into it.
    void EndKeepQueued() { if (endKeepsQueued++ == 0) { (queuedRemeasure, queuedDrop) = (0, 0); } }
    // The last queued correction ran or was never queued: the window closes. A landing it allowed that is still under way
    // (a drain mid-landing, rejected while scrolling) is the list's until its final view change; else its allowance ends here.
    void EndKeepDone() { if (--endKeepsQueued == 0 && !LandingUnderWay()) { (queuedRemeasure, queuedDrop, stationaryRemeasure, stationaryChange) = (0, 0, 0, 0); stationaryFromEnd = false; } }
    bool LandingUnderWay() => queuedDrop >= 0.5;

    // Layout and stationary view events must not consume the evidence for the next anchored move.
    void RememberStillExtent(ScrollViewer scroll)
    {
        if (seen is { } was && Math.Abs(scroll.VerticalOffset - was.Offset) < 0.5)
        {
            var change = was.Extent - scroll.ScrollableHeight;
            if (Math.Abs(change) >= 0.5)
            {
                stationaryFromEnd |= Math.Abs(was.Offset - was.Extent) <= 1.5;
                stationaryChange = stationaryFromEnd ? change : 0;
            }
            stationaryRemeasure = Math.Max(stationaryRemeasure, Math.Abs(change));
            seen = (was.Offset, scroll.ScrollableHeight);
        }
    }

    // UIA or a screen reader can move the view back from the end with no wheel or press: that is the
    // person's move too, or the final view change pulls it back. Growth or an anchored shrink above
    // can change both the offset and gap while the extent is remeasured or our end correction is pending.
    void PinViewChanged(ScrollViewer scroll, bool final)
    {
        // The notch's own view changes have begun: `scrolling` holds the view from here until its final one.
        wheelStarting = false;
        RememberStillExtent(scroll);
        var (offset, extent) = (scroll.VerticalOffset, scroll.ScrollableHeight);
        // The view was at the end and the extent was remeasured, and the view lands one viewport short of the new end: the
        // list's own landing, whatever the pin (a wheel or pan under way has released it). A reader's move back from the end
        // that is not a remeasure's, or that is a key's or a scrollbar's, is not this. The first view change at the end clears it.
        if (seen is { } at && (at.Offset >= at.Extent - ConversationFollow.EndFollowSlack || stationaryFromEnd) && offset < at.Offset - 8
            && Math.Max(Math.Abs(extent - at.Extent), stationaryRemeasure) > 8 && Math.Abs(extent - offset - scroll.ViewportHeight) <= 8
            && keyTarget is null && scrollbarPointers.Count == 0 && navigationPending is null) { endLost = true; }
        if (offset >= extent - 0.5) { endLost = false; (queuedRemeasure, queuedDrop) = (0, 0); }
        // Native measure/arrange can coerce the offset before returning to the UI dispatcher.
        // Only that synchronous layout owns these moves; reader input still releases directly.
        if (conversationLayoutDepth == 0 && (pinEnd || anchoring is { } pending && Math.Abs(pending - extent) <= ConversationFollow.EndFollowSlack) && seen is { } was && offset < was.Offset - 0.5 && extent - offset > was.Extent - was.Offset + 0.5)
        {
            var (change, drop, gap) = (was.Extent - extent, was.Offset - offset, extent - offset);
            var remeasure = Math.Max(Math.Abs(change), stationaryRemeasure);
            var shrink = Math.Abs(change) >= 0.5 ? change : stationaryChange;
            var (keptRemeasure, keptDrop) = (remeasure + queuedRemeasure, drop + queuedDrop);
            // A shrink above moves the view by at most the extent delta, and a real remeasure (seen before or
            // with this move) can shift the virtualised anchor to one viewport short of the end. A drop under a
            // text line is layout rounding. Anything else, such as a reader stepping or paging back, is the person's move.
            // A remeasure while a reply's correction to the end is queued is the list landing the grown reply short of
            // its new end, which that correction is about to put right (owner, Dec 18: a streaming reply or a new message
            // left a pinned view a little short of the end, and never followed again).
            var layoutOnly = wheelAtEnd || gap <= 1.5 || drop <= 8 || shrink >= 0.5 && drop <= shrink + 1.5
                || Math.Max(remeasure, was.Offset - was.Extent) > 8 && Math.Abs(gap - scroll.ViewportHeight) <= 8
                || (endKeepsQueued > 0 || LandingUnderWay()) && keptRemeasure >= 0.5 && keptDrop <= keptRemeasure + 8;
            if (layoutOnly && (endKeepsQueued > 0 || LandingUnderWay())) { (queuedRemeasure, queuedDrop) = (keptRemeasure, keptDrop); }
            if (!layoutOnly && (anchoring is not { } asked || Math.Abs(offset - asked) >= 0.5)) { ReleasePin(); }
        }
        if (anchoring is { } target && Math.Abs(target - extent) <= ConversationFollow.EndFollowSlack && Math.Abs(offset - extent) <= ConversationFollow.EndFollowSlack)
        {
            if (!pinEnd) { TracePin($"end taken again by layout: our correction landed on the end at {offset:0.#} of {extent:0.#}"); }
            SetEndPin(true);
        }
        // A reader back from the end did not return to it when the conversation got shorter under them and the list
        // clamped the view onto its new end: a reply they were reading left the live list for a history row, the offset
        // fell with the extent, and "at the end" re-engaged following and took them to wherever the end went next
        // (owner, Dec 16; hosted measure on #7933: 200 back, not followed, moved 12,253 and left pinned). Only a view
        // that moved up onto a lower end is this; any other move of the view ends it. A reader's own notch toward the
        // end (wheelEnd) from within a viewport of it, that the list clamps onto its remeasured end, is the reader
        // reaching it, not this (#1756 on 15455: bounced back from the end and never followed again).
        if (seen is { } from && Math.Abs(offset - from.Offset) >= 0.5)
        {
            var notchToEnd = wheelEnd is not null && wheelNear;
            var clamped = !pinEnd && offset < from.Offset - 0.5 && offset >= extent - 0.5
                && from.Offset < from.Extent - ConversationFollow.EndFollowSlack;
            if (clamped)
            {
                TracePin(notchToEnd
                    ? $"reader's notch reached an end the list remeasured, from {from.Offset:0.#} of {from.Extent:0.#} to {offset:0.#} of {extent:0.#}"
                    : $"list clamped a reader back from the end onto a lower end, from {from.Offset:0.#} of {from.Extent:0.#} to {offset:0.#} of {extent:0.#}; not followed");
            }
            clampedToEnd = clamped && !notchToEnd;
        }
        // A near notch clamped onto a lower end part way keeps that end as its destination, so later growth is still
        // reached. A far one keeps its aim: once growth moves it off the clamp it is still short of the end (#8595).
        if (wheelEnd is { } aim && wheelNear && offset >= extent - 0.5 && extent < aim) { wheelEnd = extent; }
        // The person's own scroll (wheel, arrow, key) landing on the very end re-engages the pin (#4243; #1756 case 5),
        // so the last rows realising as the end comes into view are followed, not left above it.
        // A reply that grew during the notch moved the end on; the reader still scrolled as far as there was (wheelEnd).
        var repinned = false;
        if (final && !pinEnd && !clampedToEnd && conversationLayoutDepth == 0 && extent > 0 && offset >= Math.Min(extent, wheelEnd ?? extent) - 0.5
            && scrollbarPointers.Count == 0 && !panning && navigationPending is null)
        {
            TracePin($"end taken again by the reader's own scroll at {offset:0.#} of {extent:0.#}");
            SetEndPin(true);
            repinned = true;
        }
        if (final) { wheelEnd = null; }
        // Still pinned after a move back: layout's, not the person's (they would have released it). Undone even
        // under the pointer, as the hover hold is for moving what is read, and this already moved it (#4243).
        if (pinEnd && seen is { } before && offset < before.Offset - 0.5)
        {
            if (!pinCoerced && !repinned) { TracePin($"followed view moved back {before.Offset - offset:0.#} with the extent going from {before.Extent:0.#} to {extent:0.#}"); }
            pinCoerced = true;
        }
        if (Math.Abs(offset - extent) <= 0.5) { pinCoerced = false; }
        if (seen is { } moved && Math.Abs(offset - moved.Offset) >= 0.5)
        {
            (stationaryRemeasure, stationaryChange) = (0, 0); stationaryFromEnd = false;
        }
        seen = (offset, extent);
        // A landing ends with its final view change: a later move is judged on its own.
        if (final) { wheelAtEnd = false; (queuedRemeasure, queuedDrop) = (0, 0); }
        SyncConversationAnchoring();
    }
    // A final event can belong to a correction queued before this navigation request.
    void CompleteNavigation() { if (navigationPending?.Invoke() == false) { navigationPending = null; } }

    // The person is scrolling: the view is theirs from here, and stays where they leave it.
    internal void ReleasePin([System.Runtime.CompilerServices.CallerMemberName] string by = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var followed = pinEnd;
        restoreReading = null; pinEnd = false; clampedToEnd = false; pinCoerced = false; endLost = false; wheelAtEnd = false; wheelEnd = null; navigationPending = null; anchoring = null; stationaryRemeasure = stationaryChange = 0; stationaryFromEnd = false; queuedRemeasure = queuedDrop = 0; pinReleases++;
        RecordPin(pinReleased, $"{by}:{line} at ({ConversationScroll?.VerticalOffset}, {ConversationScroll?.ScrollableHeight}) seen={seen} layoutDepth={conversationLayoutDepth}");
        if (followed) { TracePin($"end let go by {by}:{line}"); }
        SyncConversationAnchoring();
        if (historyFirstFrame is null && history is { } stored && historyVisible < stored.Turns.Count) { historyDraw?.Start(); }
    }

    // By position, only where the reader put the view: not an end the list clamped it onto, nor one that came to a view
    // that has not moved since it was back from the end (the extent fell to it with no view change at all).
    bool HistoryAtEnd() => navigationPending is null && scrollbarPointers.Count == 0 && (pinEnd || !panning && !ReaderScrolling && keyTarget is null && !clampedToEnd
        && ConversationScroll is { ScrollableHeight: > 0 } scroll && scroll.VerticalOffset >= scroll.ScrollableHeight - ConversationFollow.EndFollowSlack
        && !(seen is { } last && Math.Abs(scroll.VerticalOffset - last.Offset) < 0.5 && last.Offset < last.Extent - ConversationFollow.EndFollowSlack));

    // Older turns can finish measuring after KeepPlace restored an earlier end. Follow the
    // measured end on layout and final view changes, including while an older target is pending.
    void FollowPinnedEnd()
    {
        if (ConversationScroll is { } still) { RememberStillExtent(still); }
        SyncConversationAnchoring();
        if (follow.Gripped && !pinCoerced && !endLost || scrollbarPointers.Count > 0 || panning || ReaderScrolling && anchoring is null || keyTarget is not null || !ConversationList.IsLoaded || ConversationScroll is not { } scroll) { return; }
        if (ConversationEndPin.Correction(pinEnd || endLost, scroll.VerticalOffset, scroll.ScrollableHeight, anchoring) is { } to) { Anchoring(scroll, to); }
    }

    // After a layout under a still view, the block across the top edge back where it was (ui.md §6.4).
    // Not while the person pans, holds a scrollbar part or a scroll is under way, nor while a correction of ours
    // is on its way: a thumb drag's steps are final view changes, and a ChangeView under it bounced the bar (#1756).
    bool KeepAnchoredBlock(bool widthChanged = false)
    {
        // An earlier correction must settle before a queued width change can be consumed.
        if (anchoring is not null) { return false; }
        if (anchor is null && rowAnchor is { } r && ConversationScroll is { } rows && ConversationList.IsLoaded) { return KeepAnchoredRow(rows, r, widthChanged); }
        if (anchor is not { } a || ConversationScroll is not { } scroll || !ConversationList.IsLoaded
            || ConversationList.ContainerFromIndex(a.Index) is not FrameworkElement c) { return true; }
        // A layout skipped while held was drawn: the person saw the block move. After the release (which may raise no
        // view change), start again from where it is, rather than pull the view back by it (#4243, trackpad).
        // Only a pan or a pressed scrollbar part can end with no view change; a wheel notch or key scroll ends in its own,
        // and a wheel event without one lapses, after which its realisation is still put back (CI 45325080892).
        if (panning || scrollbarPointers.Count > 0) { anchorHeld = true; return true; }
        if (ReaderScrolling || keyTarget is not null) { return true; }
        if (anchorHeld) { anchorHeld = false; anchor = new(a.Index, Top(c, scroll)); anchorAt = scroll.VerticalOffset; return true; }
        var correction = widthChanged
            ? a.OffsetFor(scroll.VerticalOffset, Top(c, scroll), scroll.ScrollableHeight)
            : a.Correction(anchorAt, scroll.VerticalOffset, Top(c, scroll), scroll.ScrollableHeight);
        if (correction is { } to && Math.Abs(to - scroll.VerticalOffset) >= 0.5) { Anchoring(scroll, to); }
        return true;
    }
    // Set when the person held the view through a layout; a fresh anchor (TakeAnchor) clears it.
    bool anchorHeld;

    // The stored turn at the top put back as KeepAnchoredBlock puts back a block, under the same gates: one move, once
    // nothing of the person's or ours is under way (#1756, #4243). A row no longer drawn anchors nothing.
    bool KeepAnchoredRow(ScrollViewer scroll, (string Id, double Top) kept, bool widthChanged)
    {
        var index = -1;
        for (var i = 0; i < historyShown.Count; i++) { if (historyShown[i].Id == kept.Id) { index = i; break; } }
        if (index < 0 || HistoryRows.TryGetElement(index) is not FrameworkElement row) { return true; }
        if (panning || scrollbarPointers.Count > 0) { anchorHeld = true; return true; }
        if (ReaderScrolling || keyTarget is not null) { return true; }
        var top = Top(row, scroll);
        if (anchorHeld || ListHoldsPlace(scroll)) { anchorHeld = false; rowAnchor = (kept.Id, top); anchorAt = scroll.VerticalOffset; return true; }
        var at = new ScrollAnchor(index, kept.Top);
        var correction = widthChanged
            ? at.OffsetFor(scroll.VerticalOffset, top, scroll.ScrollableHeight)
            : at.Correction(anchorAt, scroll.VerticalOffset, top, scroll.ScrollableHeight);
        if (correction is { } to && Math.Abs(to - scroll.VerticalOffset) >= 0.5) { Anchoring(scroll, to); }
        return true;
    }

    // The reply's first block in view below the stored turns: the list keeps it in place itself as they grow (KeepItemsInView), so a
    // correction of ours by a stored row moves the view a second time, to a target counted from an offset the list has since moved:
    // thrown back across the line, and left there (#1756, CI 51926957724 and 51931491281). The row is taken again where it is.
    bool ListHoldsPlace(ScrollViewer scroll) => ConversationList.ContainerFromIndex(0) is FrameworkElement first
        && Top(first, scroll) is var at && at >= 0 && at < scroll.ViewportHeight;

    // Every gate FollowPinnedEnd and KeepPlace consult, for a hosted failure to name the one that held.
    // A scroll under way, or a correction of ours not yet landed: an anchor on its way, a reply's correction to the end
    // or the pass after a layout still queued, or a pass a layout storm skipped waiting for its retry.
    internal bool ConversationMoving => scrolling || anchoring is not null || endKeepsQueued > 0 || laidOut.Pending || stormRetry.Pending;
    internal string PinState() => $"pinEnd={pinEnd} anchoring={anchoring} scrolling={scrolling} wheelAtEnd={wheelAtEnd} panning={panning} held={follow.Held} keyTarget={keyTarget} bars={scrollbarPointers.Count} loaded={ConversationList.IsLoaded} navigating={navigationPending is not null} restoring={restoreReading is not null} releases={pinReleases} seen={seen} released=[{string.Join(" | ", pinReleased)}] requests=[{string.Join(" | ", pinRequests)}]";

    static void RecordPin(Queue<string> records, string record)
    {
        if (records.Count == 3) { records.Dequeue(); }
        records.Enqueue(record);
    }

    internal bool ChangeConversationView(ScrollViewer scroll, double to, bool disableAnimation = true,
        [System.Runtime.CompilerServices.CallerMemberName] string by = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        RecordPin(pinRequests, $"{by}:{line} at ({scroll.VerticalOffset}, {scroll.ScrollableHeight}) to={to}");
        return scroll.ChangeView(null, to, null, disableAnimation: disableAnimation);
    }

    // Counts the corrections that moved the view (#3782, #3842); OnConversationLaidOut skips them in a storm.
    readonly LayoutStormGuard layoutStorm = new(TimeProvider.System);

    // #1756: what the pin did, for a report of the view leaving the bottom or bouncing there to be read back from the
    // session it happened in. The code path and the numbers only, and no more than PinTrace lets through.
    readonly PinTrace pinTrace = new(TimeProvider.System);
    Action<string> pinLog = AppLog.Write;

    void TracePin(string what)
    {
        var scroll = ConversationScroll;
        foreach (var line in pinTrace.Lines($"{what}; view {scroll?.VerticalOffset:0.#} of {scroll?.ScrollableHeight:0.#}, viewport {scroll?.ViewportHeight:0.#}; pinned={pinEnd} scrolling={scrolling} wheel={wheelStarting} panning={panning} gripped={follow.Gripped} over={follow.Held} bars={scrollbarPointers.Count} key={keyTarget is not null} layout={conversationLayoutDepth}")) { pinLog(line); }
    }

    void Anchoring(ScrollViewer scroll, double to, [System.Runtime.CompilerServices.CallerMemberName] string by = "")
    {
        // A correction of ours that takes the view up within a viewport of the end is what a bounce at the bottom looks like.
        // Written as asked, with whether the list took the request: a refused one moved nothing.
        var up = to < scroll.VerticalOffset - 0.5 && scroll.ScrollableHeight - scroll.VerticalOffset <= scroll.ViewportHeight ? scroll.VerticalOffset - to : (double?)null;
        layoutStorm.Run();
        anchoring = to;
        anchorAt = to;
        var taken = ChangeConversationView(scroll, to);
        if (!taken) { anchoring = null; }
        if (up is { } rise) { TracePin($"{by} asked to move the view up {rise:0.#} near the end{(taken ? "" : ", refused")}"); }
    }
}

static class ConversationEndPin
{
    public static double? Correction(bool pinned, double offset, double extent, double? pending) =>
        pinned && Math.Abs(extent - offset) > 0.5
        && (pending is not { } asked || Math.Abs(extent - asked) > 0.5) ? extent : null;
}
