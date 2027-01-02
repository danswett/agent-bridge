using AgentBridge.App.Core;
using Microsoft.UI.Xaml;

namespace AgentBridge.App;

public sealed partial class SessionView
{
    internal SessionRecovery? Recovery { get; set; }
    SessionPosition? restoreReading;
    bool applyingReading;

    // After any layout under a still view: a block above the anchor realised, or an estimated height
    // corrected, put the anchor back where it was, so what is read never moves (ui.md §6.4). Not while
    // the person pans or a scroll is under way, nor while a correction of ours is on its way.
    readonly DeferredPass laidOut = new();
    bool conversationWidthChanged;
    bool ConversationCorrectionPending => restoreReading is not null || conversationWidthChanged || pinEnd || endLost;
    internal int ConversationLayoutPeak => layoutStorm.Peak;
    internal int ConversationLayoutStorms => layoutStorm.Storms;

    void OnConversationLaidOut(object? sender, object e)
    {
        // MITIGATION (#3782, #3842): corrections that feed each other end in a LayoutCycleException; in a storm, skip them.
        if (!layoutStorm.Allowed(out var runs, out var first))
        {
            if (first) { AppLog.Write($"layout storm: {runs} layout corrections within {LayoutStormGuard.Window.TotalSeconds:0} s; corrections skipped"); }
            // The skipped pass may be the last one: finish a restore, resize or pinned end once the window passes.
            if (ConversationCorrectionPending) { RetryAfterStorm(); }
            return;
        }
        // A scroll correction inside LayoutUpdated starts another layout pass (#3782). Coalesce it after the event.
        laidOut.Request(work => DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => work()), CorrectAfterLayout);
    }

    readonly CoalescedRetry stormRetry = new();

    void RetryAfterStorm() => stormRetry.Request(LayoutStormGuard.Window + TimeSpan.FromMilliseconds(50),
        (delay, fire) =>
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = delay;
            timer.IsRepeating = false;
            timer.Tick += UiCallbacks.Ticks((_, _) => fire());
            timer.Start();
        },
        () => { if (attached && ConversationCorrectionPending) { OnConversationLaidOut(null, null!); } });

    void CorrectAfterLayout()
    {
        // It runs a turn after the layout that asked for it: the view may have gone, or the window be closing, by then.
        if (!attached || !ConversationList.IsLoaded) { return; }
        var widthChanged = conversationWidthChanged;
        conversationWidthChanged = false;
        if (RestoreReading()) { return; }
        if (pinEnd) { FollowPinnedEnd(); return; }
        if (!KeepAnchoredBlock(widthChanged) && widthChanged) { conversationWidthChanged = true; }
    }

    void RecoverReading()
    {
        restoreReading = Recovery?.Current is { } saved && saved.Key == Card?.Row?.Key ? saved.Position : null;
        SetEndPin(restoreReading?.AtEnd ?? true);
    }

    void SaveReading()
    {
        if (!attached || restoreReading is not null || ConversationScroll is not { } scroll
            || Card?.Row?.Key is not { } key || shownHistory != key || Recovery?.Current?.Key != key) { return; }
        var turn = ReadingHistory();
        Recovery.Remember(new(key, new(scroll.VerticalOffset, pinEnd || scroll.VerticalOffset >= scroll.ScrollableHeight - ConversationFollow.Slack,
            anchor, turn?.Id, turn?.Top ?? 0, turn is null && Card?.ResponseTruncated == false ? Card?.Session.Activity.ResponseTurn : null)));
    }

    // History arrives asynchronously and is drawn in small batches. Keep the saved anchor
    // until its row/block is laid out, instead of replacing it with startup's empty offset.
    bool RestoreReading()
    {
        if (restoreReading is not { } saved) { return false; }
        if (applyingReading || shownHistory != Card?.Row?.Key || ConversationScroll is not { ViewportHeight: > 0 } scroll || !ConversationList.IsLoaded) { return true; }
        // A live block needs the same live, untruncated reply: cutting its prefix renumbers the blocks.
        if (!saved.AtEnd && saved.Turn is null && (string.IsNullOrEmpty(saved.ResponseTurn) || saved.ResponseTurn != Card?.Session.Activity.ResponseTurn
            || saved.ResponseTurn != Card?.LiveTurn || Card?.ResponseTruncated == true))
        { restoreReading = null; anchor = null; rowAnchor = null; SetEndPin(true); return false; }
        if (history is { State: HistoryLoad.Loading } or { State: HistoryLoad.Idle, HasOlder: false, Start: null }) { return true; }
        applyingReading = true;
        try
        {
            var target = saved.AtEnd ? scroll.ScrollableHeight : Math.Clamp(saved.Offset, 0, scroll.ScrollableHeight);
            if (!saved.AtEnd && saved.Turn is { } id)
            {
                var index = historyShown.ToList().FindIndex(r => r.Id == id);
                if (index >= 0)
                {
                    if (HistoryRows.GetOrCreateElement(index) is not FrameworkElement row) { return true; }
                    if (!LaidOut(HistoryColumn)) { return DropRestore(); }
                    target = Math.Clamp(scroll.VerticalOffset + Top(row, scroll) - saved.TurnTop, 0, scroll.ScrollableHeight);
                }
                else if (historyShown.FirstOrDefault() is { } first && history?.Turns.TakeWhile(t => t.Id != first.Id).Any(t => t.Id == id) == true)
                {
                    if (!DrawEarlier()) { return DropRestore(); }
                    return true;
                }
                else if (history is { HasOlder: true, State: HistoryLoad.Idle }) { _ = history.LoadOlderAsync(); return true; }
            }
            else if (!saved.AtEnd && saved.Block is { Index: >= 0 } block)
            {
                if (block.Index >= blocks.Count) { return true; }
                // This retry scrolls and lays out before any Anchoring: count it, or the guard cannot see it (#3857).
                layoutStorm.Run();
                ScrollProgrammatically(() => ConversationList.ScrollIntoView(blocks[block.Index]));
                if (!LaidOut(ConversationList)) { return DropRestore(); }
                if (ConversationList.ContainerFromIndex(block.Index) is not FrameworkElement container) { return true; }
                target = block.OffsetFor(scroll.VerticalOffset, Top(container, scroll), scroll.ScrollableHeight);
            }
            restoreReading = null;
            SetEndPin(saved.AtEnd);
            anchor = saved.Block;
            // A stored turn restored is put back where it was read, the place its later settling is kept to.
            rowAnchor = !saved.AtEnd && saved.Block is null && saved.Turn is { } turn ? (turn, saved.TurnTop) : null;
            Anchoring(scroll, target);
        }
        finally { applyingReading = false; }
        return true;
    }

    // The saved place cannot be laid out without a cycle: follow the end, laid out by the next pass, not this one.
    bool DropRestore()
    {
        restoreReading = null;
        anchor = null;
        rowAnchor = null;
        SetEndPin(true);
        var (session, releases) = (shownHistory, pinReleases);
        // A reentrant request on DeferredPass's second pass is discarded; post a fresh turn instead.
        DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (session == shownHistory && releases == pinReleases && restoreReading is null && pinEnd)
            { OnConversationLaidOut(null, null!); }
        });
        return true;
    }
}
