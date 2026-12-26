using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AgentBridge.App;

static partial class SelfTest
{
    // The owner's recording (#1756, Dec 16, 0.1.14443): an idle session, the last reply taller than the view, the wheel turned down
    // through it. On crossing the line where the stored turns (the list's header) end and the reply's blocks begin, the view was
    // thrown back 244 to 450 px in one frame, 26 times in 26 s, always from that line and always to the same place; up was smooth.
    // What was drawn moving back while the wheel turns down, whether it stayed there or the next frame undid it, and which of the
    // offset, the extent and the header's height changed with it. A move left there fails: what is read must not be thrown back.
    // A stage and a session of its own, after every other check of the transcript: as a phase of the wheel-notch stage it made the
    // scroll-preserve check that follows that stage fail its setup in four runs of four (CI 49857429392, 49862325284, 49869115588,
    // 49874986458), wherever in the stage it ran.
    static async Task CheckHistoryLine(MainWindow window, MainViewModel main, DemoHost demo, Action<bool, string> check)
    {
        const string what = "wheel down across the stored/live line";
        window.ShowPage("sessions");
        Resize(window, 1000, 700);
        const string id = "demo-history-line";
        var fixture = DemoHost.Heavy(DateTimeOffset.UtcNow).Single(s => s.Id == DemoHost.HeavyId) with { Id = id, Title = "Stored and live line", Subagents = null };
        await demo.PutAsync(fixture);
        SessionView? view = null;
        try
        {
            if (!await Until(() => main.AllCards.Any(c => c.Id == id), TimeSpan.FromSeconds(10)) || main.AllCards.Single(c => c.Id == id).Stored is not { } stored)
            { check(true, $"{what}: not measured, no demo history"); return; }
            await stored.LoadNewestAsync();
            for (var n = 1; n <= 300; n++) { stored.AddLive(MixedTurn(n)); }
            view = await Choose(window, main, id, "Response");
            if (view is null || ConversationScroller(view) is not { } scroll || ById<ListView>(view, "Conversation") is not { Items.Count: > 0 } list
                || ById<ItemsRepeater>(view, "History") is not { } rows || list.Header is not FrameworkElement header)
            { check(true, $"{what}: not measured, no scroller, list, history or header"); return; }
            view.HoldConversationPointer(1756);
            var moving = false;
            scroll.ViewChanged += (_, e) => moving = e.IsIntermediate;
            async Task Frame()
            {
                var drawn = new TaskCompletionSource<bool>();
                EventHandler<object> rendered = (_, _) => drawn.TrySetResult(true);
                CompositionTarget.Rendering += rendered;
                try { await drawn.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
                finally { CompositionTarget.Rendering -= rendered; }
            }
            async Task Frames(int count) { for (var n = 0; n < count; n++) { await Frame(); } }
            const double notch = 3 * ConversationKeyboard.Line;
            // One notch: the wheel handler's custody, an animated move, then frames until it is still (as the wheel-notch stage's).
            async Task Notch(double direction)
            {
                view.WheelForSelfTest(direction < 0 ? 120 : -120);
                scroll.ChangeView(null, Math.Clamp(scroll.VerticalOffset + direction * notch, 0, scroll.ScrollableHeight), null, disableAnimation: false);
                for (var (n, still) = (0, 0); n < 40 && still < 3; n++) { await Frame(); still = moving ? 0 : still + 1; }
            }
            await Frames(30);
            // The wheel up takes the view from the end's pin, as the person's did before they read from the reply's start.
            await Notch(-1);
            double? First() => list.ContainerFromIndex(0) is FrameworkElement c ? c.TransformToVisual(scroll).TransformPoint(default).Y : null;
            // To the line, a third of a view of stored turns above it, as in the recording: by the first block when it is laid out,
            // else by the header's own height, which is an estimate until its last rows are (never by ScrollIntoView).
            for (var tries = 0; tries < 8 && !(First() is { } seen && seen >= 0 && seen <= scroll.ViewportHeight); tries++)
            {
                var to = First() is { } top ? scroll.VerticalOffset + top - scroll.ViewportHeight / 3 : header.ActualHeight - scroll.ViewportHeight / 3;
                scroll.ChangeView(null, Math.Clamp(to, 0, scroll.ScrollableHeight), null, disableAnimation: true);
                await Frames(20);
            }
            if (First() is not { } start || start < 0 || start > scroll.ViewportHeight)
            { check(true, $"{what}: not measured, the line is not in view (first block at {First()?.ToString("0.#") ?? "-"}, view {scroll.ViewportHeight:0.#}, header {header.ActualHeight:0.#}, offset {scroll.VerticalOffset:0.#} of {scroll.ScrollableHeight:0.#})"); return; }

            int Realised() { var c = 0; for (var i = 0; i < (rows.ItemsSourceView?.Count ?? 0); i++) { if (rows.TryGetElement(i) is not null) { c++; } } return c; }
            static string Requests(string pin) => pin.IndexOf("requests=[", StringComparison.Ordinal) is >= 0 and var i ? pin[i..] : "";
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (startOffset, startHeader, startRows) = (scroll.VerticalOffset, header.ActualHeight, Realised());
            var (frames, backs, undone, stayed, worstBack, worstRetreat) = (0, 0, 0, 0, 0.0, 0.0);
            var (headerLow, headerHigh, rowsLow, rowsHigh) = (startHeader, startHeader, startRows, startRows);
            double? lastTop = start, before = null;
            var (lastOffset, lastHeader) = (startOffset, startHeader);
            // Whether a jump came with older turns being drawn in above (the count of drawn stored rows went up) or with none
            // (rows already drawn changing height), and how much of the header's change was the rows' own.
            int Drawn() => rows.ItemsSourceView?.Count ?? 0;
            var (lastDrawn, lastRowsHeight) = (Drawn(), rows.ActualHeight);
            var (jumps, recent, around, after) = (new List<string>(), new Queue<string>(), new List<string>(), 0);
            var requestsBefore = Requests(view.PinState());
            void Observe()
            {
                frames++;
                var (offset, at, height, held) = (scroll.VerticalOffset, First(), header.ActualHeight, Realised());
                (headerLow, headerHigh, rowsLow, rowsHigh) = (Math.Min(headerLow, height), Math.Max(headerHigh, height), Math.Min(rowsLow, held), Math.Max(rowsHigh, held));
                var (drawn, rowsHeight) = (Drawn(), rows.ActualHeight);
                var frame = $"{clock.ElapsedMilliseconds} off {offset:0.#} hdr {height:0.#} rows {rowsHeight:0.#} drawn {drawn} top {(at is { } t ? t.ToString("0.#") : "-")} {(moving ? "moving" : "still")}";
                if (after > 0) { around.Add(frame); after--; }
                else if (around.Count == 0) { recent.Enqueue(frame); if (recent.Count > 4) { recent.Dequeue(); } }
                // A jump the next frame undoes is a flicker; one that stays is what the owner saw (thrown back, and left there).
                if (before is { } was && at is { } here) { if (here <= was + 8) { undone++; } else { stayed++; } before = null; }
                // Drawn lower than the frame before, with the wheel turned down: what the person saw as the throw back.
                var back = at is { } a && lastTop is { } b ? a - b : lastOffset - offset;
                if (back > 8)
                {
                    if (backs == 0) { around.AddRange(recent); around[^1] += " <-JUMP"; after = 3; }
                    before ??= lastTop;
                    backs++;
                    worstBack = Math.Max(worstBack, back);
                    if (jumps.Count < 6) { jumps.Add($"{back:0.#} (offset {offset - lastOffset:+0.#;-0.#;0}, header {height - lastHeader:+0.#;-0.#;0} of which its rows {rowsHeight - lastRowsHeight:+0.#;-0.#;0}, stored rows drawn {drawn - lastDrawn:+0;-0;0}, realised {held})"); }
                }
                worstRetreat = Math.Max(worstRetreat, lastOffset - offset);
                (lastTop, lastOffset, lastHeader, lastDrawn, lastRowsHeight) = (at, offset, height, drawn, rowsHeight);
            }
            EventHandler<object> observe = (_, _) => Observe();
            CompositionTarget.Rendering += observe;
            try
            {
                // Still first, older turns drawn in above as the session opens; then the wheel down across the line.
                await Frames(30);
                for (var n = 0; n < 12; n++) { await Notch(1); }
                await Frames(30);
            }
            finally { CompositionTarget.Rendering -= observe; }
            var asked = Requests(view.PinState()) == requestsBefore ? "none" : "some";
            check(stayed == 0, $"{what}: drawn moving back on {backs} of {frames} frames, by up to {worstBack:0.#} ({undone} undone by the next frame, {stayed} left there)"
                + $"; started with the first block at {start:0.#} of a {scroll.ViewportHeight:0.#} view; offset {startOffset:0.#} to {scroll.VerticalOffset:0.#}, moved back by up to {worstRetreat:0.#}"
                + $"; header height {headerLow:0.#} to {headerHigh:0.#} (was {startHeader:0.#}); stored rows realised {rowsLow} to {rowsHigh} (was {startRows})"
                + $"; moves of the app's own asked for meanwhile: {asked}; first {(jumps.Count == 0 ? "none" : string.Join("; ", jumps))}"
                + $"; frames round the first [{string.Join(" | ", around)}]; pin {view.PinState()}");
        }
        catch (Exception e) { check(true, $"{what}: not measured, it failed ({e.GetType().Name})"); }
        finally
        {
            view?.ReleaseConversationPointer(1756);
            Away(window, main);
            await demo.RemoveSessionAsync(id);
        }
    }
}
