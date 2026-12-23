using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AgentBridge.App;

// The stored turns above the latest exchange (#292 W2a, ui.md §6.4 History): drawn read-only from the
// session's SessionHistory, oldest first. A session opens at its end, the latest reply (#1646), and the
// view stays at the end as turns and replies arrive until the person scrolls (#1635); a person scrolled
// back keeps their offset.
public sealed partial class SessionView
{
    SessionHistory? history;
    // From opening a session until the person scrolls: whatever grows the conversation keeps it at its end.
    bool pinEnd;
    int pinReleases;
    readonly Queue<string> pinReleased = new(), pinRequests = new();
    string? shownHistory;
    string? rowsOf;
    int historyVisible = 1;
    bool historyDrawQueued;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? historyDraw;
    EventHandler<object>? historyFirstFrame;
    readonly System.Collections.ObjectModel.ObservableCollection<HistoryRow> historyShown = [];
    readonly Dictionary<string, HistoryDisclosure> openPrompts = [];
    double historyOffset;
    bool historyUp;
    object? historyDrawKey;
    IReadOnlyList<AgentBridge.Protocol.HistoryTurn> historyDrawn = [];

    // The session shown is another: its turns replace the last one's, and it opens at its end.
    // The same session shown again (the view re-attached) keeps what it has and does not scroll.
    void WatchHistory()
    {
        UnwatchHistory();
        history = Card?.Stored;
        var key = Card?.Row?.Key ?? Card?.Id;
        var opening = shownHistory != key;
        if (opening) { shownHistory = key; SetEndPin(true); RecoverReading(); navigationPending = null; seen = null; openPrompts.Clear(); historyVisible = 1; }
        if (history is not null) { history.Changed += OnHistoryChanged; }
        ShowHistory(opening);
        if (history is not null) { _ = history.LoadNewestAsync(); }
    }

    // Capabilities arriving (the host's hello) is when a first page that could not be asked for is asked.
    void RetryHistory()
    {
        if (history is { State: HistoryLoad.Idle }) { _ = history.LoadNewestAsync(); }
    }

    void UnwatchHistory()
    {
        ResetScrollbarGestures();
        historyDraw?.Stop();
        if (historyFirstFrame is not null) { CompositionTarget.Rendering -= historyFirstFrame; historyFirstFrame = null; }
        if (history is not null) { history.Changed -= OnHistoryChanged; }
        history = null;
        historyDrawKey = null;
        navigationPending = null;
    }

    // Raised on whichever thread finished the load.
    void OnHistoryChanged() => DispatcherQueue.TryEnqueueGuarded(ShowHistory);

    void ShowHistory() => ShowHistory(opening: false);

    // An agent's message names its sender's machine by relay device id: drawn with the name this app shows.
    Func<string, string?>? Names() => Card is { } card ? card.MachineNameOf : null;

    void ShowHistory(bool opening)
    {
        var turns = history?.Turns ?? [];
        var liveTurn = Card?.LiveTurn;
        // The live turn's time places delegates too (PlaceDelegates), so a refresh that supplies it draws again.
        var key = (history, history?.State, history?.HasOlder, history?.Start, liveTurn, turns.FirstOrDefault(t => t.Id == liveTurn)?.At, Card?.UserMessage, Card?.MachineNames);
        var retained = turns.Where(t => t.Id != liveTurn).ToArray();
        if (Equals(historyDrawKey, key) && historyDrawn.SequenceEqual(retained)) { return; }
        historyDrawKey = key;
        historyDrawn = retained;
        var from = Math.Max(0, turns.Count - historyVisible);
        if (from > 0 && from == turns.Count - 1 && turns[^1].Id == liveTurn) { from--; }
        // A live arrival extends what is already drawn instead of dropping its oldest visible turn.
        if (rowsOf == shownHistory && historyShown.FirstOrDefault() is { } first)
        {
            for (var i = 0; i < from; i++) { if (turns[i].Id == first.Id) { from = i; break; } }
        }
        var rows = WithGaps(HistoryDraw.Rows(turns.Skip(from).ToArray(), Card?.UserMessage, openPrompts, liveTurn: liveTurn, machineNameOf: Names()));
        PlaceDelegates(turns, from);
        historyVisible = Math.Max(1, turns.Count - from);
        var scroll = ConversationScroll;
        // Measured before the rows change: the pane collapsing under the view must not read as scrolled back.
        var atEnd = HistoryAtEnd();
        var offset = scroll?.VerticalOffset ?? 0;
        var reading = atEnd ? null : ReadingHistory();
        var (session, releases) = (shownHistory, pinReleases);
        if (atEnd) { SetEndPin(true); }
        var changed = DuringConversationLayout(() => HistoryRowSync.Apply(historyShown, rows) | ShowHistoryHeader(rows.Count, from > 0));
        rowsOf = shownHistory;
        // Nothing moved when no row or header line changed, and a scroller left from another session says nothing of where this one is.
        // A failed page or a start reached moves only the header above the turns, and the reader stays where they were (#1593).
        if ((changed || opening) && session == shownHistory && releases == pinReleases)
        { if (atEnd) { anchor = null; } KeepPlace(atEnd, offset, reading, opening: opening); }
        if (from > 0)
        {
            if (historyDraw is null)
            {
                historyDraw = DispatcherQueue.CreateTimer();
                historyDraw.Interval = TimeSpan.FromMilliseconds(16);
                historyDraw.Tick += UiCallbacks.Ticks((_, _) =>
                {
                    if (historyDrawQueued) { return; }
                    var session = shownHistory;
                    historyDrawQueued = DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        historyDrawQueued = false;
                        if (session == shownHistory) { DrawEarlier(); }
                    });
                });
            }
            if (!historyDraw.IsRunning && historyFirstFrame is null)
            {
                // Older work waits for the latest exchange's first frame before competing with input.
                historyFirstFrame = (_, _) =>
                {
                    if (ConversationScroll is not { } s || pinEnd && s.VerticalOffset < s.ScrollableHeight - 1.5) { return; }
                    CompositionTarget.Rendering -= historyFirstFrame;
                    historyFirstFrame = null;
                    if (!follow.Held || !HistoryAtEnd()) { historyDraw.Start(); }
                };
                CompositionTarget.Rendering += historyFirstFrame;
            }
        }
        else { historyDraw?.Stop(); }
    }

    // The lines above the stored turns: the meta line, Try again and Load earlier. Whether any of them moved the turns below.
    bool ShowHistoryHeader(int drawn, bool earlierUndrawn)
    {
        var line = history is null ? null : HistoryDraw.Line(history.State, drawn, !string.IsNullOrEmpty(Card?.UserMessage), history.Start, earlierUndrawn);
        var retry = Ui.Show(history?.State == HistoryLoad.Failed);
        var earlier = Ui.Show(history?.HasOlder == true && history.State != HistoryLoad.Failed);
        var moved = HistoryLine.Text != (line ?? "") || HistoryLine.Visibility != Ui.Show(line is not null)
            || HistoryRetry.Visibility != retry || HistoryEarlier.Visibility != earlier;
        HistoryLine.Text = line ?? "";
        HistoryLine.Visibility = Ui.Show(line is not null);
        HistoryRetry.Visibility = retry;
        HistoryEarlier.Visibility = earlier;
        HistoryEarlier.Content = history?.State == HistoryLoad.Loading ? "Loading earlier messages…" : "Load earlier messages";
        return moved;
    }

    bool DrawEarlier()
    {
        if (follow.Held && HistoryAtEnd()) { historyDraw?.Stop(); return true; }
        if (!IsLoaded || navigationPending is not null || scrollbarPointers.Count > 0 || ReaderScrolling && anchoring is null || panning || keyTarget is not null) { return true; }
        var turns = history?.Turns ?? [];
        var first = historyShown.FirstOrDefault();
        var end = first is null ? turns.Count - 1 : 0;
        while (first is not null && end < turns.Count && turns[end].Id != first.Id) { end++; }
        if (end <= 0 || end == turns.Count) { historyDraw?.Stop(); return true; }
        var from = Math.Max(0, end - 2);
        var rows = WithGaps(HistoryDraw.Rows(turns.Skip(from).Take(end - from).ToArray(), null, openPrompts, machineNameOf: Names()));
        var scroll = ConversationScroll;
        // Count from a settled layout: rows measured since the last prepend have moved the extent, and a stale read counts that drift as this prepend's height (#4500).
        if (scroll is not null && !UpdateConversationLayout(HistoryColumn))
        {
            // Resume only on changed history or reader input, not another 16 ms tick of the same failed layout.
            historyDraw?.Stop();
            return false;
        }
        var atEnd = HistoryAtEnd();
        // Where the view is going, not where an earlier prepend's correction has animated to (ConversationKeep.PrependBaseline).
        var offset = ConversationKeep.PrependBaseline(anchoring, scroll?.VerticalOffset ?? 0);
        var extent = scroll?.ScrollableHeight ?? 0;
        var reading = atEnd ? null : ReadingHistory();
        var (session, releases) = (shownHistory, pinReleases);
        if (atEnd) { SetEndPin(true); anchor = null; }
        DuringConversationLayout(() =>
        {
            for (var i = rows.Count - 1; i >= 0; i--) { historyShown.Insert(0, rows[i]); }
            // The start row joins once the oldest held turn is drawn, inside the extent the place is kept against.
            if (from == 0) { ShowHistoryHeader(historyShown.Count, earlierUndrawn: false); }
            return 0;
        });
        historyVisible = turns.Count - from;
        PlaceDelegates(turns, from);
        if (session == shownHistory && releases == pinReleases)
        {
            KeepPlace(atEnd, offset, reading, extent);
            if (atEnd) { KeepPlace(true, 0); }
        }
        if (from == 0) { historyDraw?.Stop(); }
        return true;
    }

    // Each turn drawn carries the delegate lines in the gap after it (ui.md §6.4, #661 D1): the card keeps one per turn, so a
    // row drawn again keeps its fold as the person left it.
    IReadOnlyList<HistoryRow> WithGaps(IReadOnlyList<HistoryRow> rows) =>
        Card is { } card ? [.. rows.Select(r => r with { Gap = card.Delegates.GapAfter(r.Id) })] : rows;

    // The delegate lines go between the turns drawn from `from` on, by when each was sent, the live turn's gap being the live
    // exchange's lines. Those older than the oldest drawn are Earlier, until the session's start is drawn (D4).
    void PlaceDelegates(IReadOnlyList<AgentBridge.Protocol.HistoryTurn> turns, int from)
    {
        if (Card is not { } card) { return; }
        var marks = turns.Skip(from).Select(t => new TurnMark(t.Id, t.At == default ? null : t.At)).ToList();
        // Only the session's real start ends Earlier: not a limited start, nor one whose oldest turns were trimmed since.
        card.Delegates.Place(marks, card.LiveTurn, start: from == 0 && history is { Start.Limited: not true, Start: not null, OldestDropped: false },
            retained: turns.Select(t => t.Id).ToHashSet(StringComparer.Ordinal));
    }
    (string Id, double Top)? ReadingHistory()
    {
        if (ConversationScroll is not { } scroll) { return null; }
        for (var i = 0; i < historyShown.Count; i++)
        {
            if (HistoryRows.TryGetElement(i) is FrameworkElement row && Top(row, scroll) + row.ActualHeight > 0 && Top(row, scroll) < scroll.ViewportHeight)
            {
                return (historyShown[i].Id, Top(row, scroll));
            }
        }
        return null;
    }

    void HistoryScrolled(bool intermediate)
    {
        if (ConversationScroll is not { } scroll) { return; }
        if (scroll.VerticalOffset != historyOffset) { historyUp = scroll.VerticalOffset < historyOffset; }
        historyOffset = scroll.VerticalOffset;
        if (!intermediate && !pinEnd && historyUp && scroll.VerticalOffset <= scroll.ViewportHeight) { LoadEarlier(); }
        if (!intermediate) { historyUp = false; }
    }

    void LoadEarlier()
    {
        if (history is not { HasOlder: true, State: HistoryLoad.Idle }) { return; }
        ReleasePin();
        _ = history.LoadOlderAsync();
    }

    void OnHistoryEarlier(object sender, RoutedEventArgs e) => LoadEarlier();

    // The newest reply's first block laid out with its top inside the view: the start a growing reply keeps in view (#7937).
    bool ReplyStartShown() => blocks.Count > 0 && ConversationScroll is { } scroll
        && ConversationList.ContainerFromIndex(0) is FrameworkElement first && Top(first, scroll) is var top && top >= -0.5 && top < scroll.ViewportHeight;

    // Content changed in the conversation can reflow it, so the place is put back once layout has settled:
    // the end if pinned, else the stored turn's screen position through a prepend (#1593).
    // Without a visible stored turn, keep the previous offset if the layout moved it up (#1635).
    // Skipped if another session was opened, or the person took the view, meanwhile.
    // arrived: a new reply came whole under a view following the end. One too tall for the view is shown from its start
    // and the end let go (ConversationKeep.ArrivalStart; owner, Dec 16): the reader reads down from there, and scrolling
    // to the end follows it again. One that fits follows the end as before. Also a reply whose start was in view as it grew
    // (#7937): following stops where it would push that start above the view. Back at the end its start is out of view, so it follows.
    void KeepPlace(bool atEnd, double offset, (string Id, double Top)? reading = null, double? earlierExtent = null, bool opening = false, bool arrived = false)
    {
        if (navigationPending is not null || scrollbarPointers.Count > 0 || panning || ReaderScrolling && anchoring is null || keyTarget is not null) { return; }
        var (session, releases, anchors) = (shownHistory, pinReleases, responseAnchors);
        bool Current() => session == shownHistory && releases == pinReleases && restoreReading is null
            && scrollbarPointers.Count == 0 && !panning && (!ReaderScrolling || anchoring is not null)
            && keyTarget is null && (opening || !follow.Gripped || !atEnd && !pinEnd);
        var retried = false;
        bool LayoutReady()
        {
            if (UpdateConversationLayout(HistoryColumn)) { return true; }
            historyDraw?.Stop();
            // Rows already inserted still owe a correction, but a persistent cycle must not feed itself.
            if (earlierExtent is not null && !retried)
            {
                retried = true;
                DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Restore);
            }
            return false;
        }
        void Restore()
        {
            if (!Current() || ConversationScroll is not { } scroll) { return; }
            if (!LayoutReady()) { return; }
            if (!Current()) { return; }
            if (!atEnd && !pinEnd && reading is null && anchors != responseAnchors) { return; }
            if (arrived && (atEnd || pinEnd) && blocks.Count > 0)
            {
                // Its first block is laid out unless the reply is taller than the list keeps realised, which is taller than the view.
                var start = ConversationList.ContainerFromIndex(0) is FrameworkElement first
                    ? ConversationKeep.ArrivalStart(scroll.VerticalOffset, Top(first, scroll), scroll.ScrollableHeight, scroll.ViewportHeight) : double.NaN;
                if (start is { } to)
                {
                    ReleasePin();
                    if (double.IsNaN(to)) { ScrollProgrammatically(() => ConversationList.ScrollIntoView(blocks[0], ScrollIntoViewAlignment.Leading)); }
                    else if (Math.Abs(scroll.VerticalOffset - to) > 0.5) { Anchoring(scroll, to); }
                    return;
                }
            }
            var target = atEnd || pinEnd ? scroll.ScrollableHeight : Math.Min(offset + (earlierExtent is { } extent ? scroll.ScrollableHeight - extent : 0), scroll.ScrollableHeight);
            if (!atEnd && !pinEnd && reading is { } kept)
            {
                var index = historyShown.ToList().FindIndex(r => r.Id == kept.Id);
                if (index >= 0 && HistoryRows.GetOrCreateElement(index) is FrameworkElement row)
                {
                    if (!LayoutReady()) { return; }
                    if (!Current()) { return; }
                    // For a prepend, from where the view is going when an earlier correction is still on its way: this offset is the animation's, and counting from it loses that correction's height.
                    var from = earlierExtent is not null ? ConversationKeep.PrependBaseline(anchoring, scroll.VerticalOffset) : scroll.VerticalOffset;
                    target = Math.Clamp(from + Top(row, scroll) - kept.Top, 0, scroll.ScrollableHeight);
                }
            }
            var off = reading is not null || atEnd || pinEnd ? Math.Abs(scroll.VerticalOffset - target) > 0.5 : scroll.VerticalOffset < target - 0.5;
            if (off && anchoring != target) { Anchoring(scroll, target); }
        }
        // Compensate a prepend before input can land between insertion and correction.
        if (earlierExtent is not null) { Restore(); }
        else if (atEnd || pinEnd)
        {
            EndKeepQueued();
            if (!DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { try { Restore(); } finally { EndKeepDone(); } })) { EndKeepDone(); }
        }
        else { DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Restore); }
    }

    void OnHistoryRetry(object sender, RoutedEventArgs e) => _ = history?.LoadOlderAsync();
}
