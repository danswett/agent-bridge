using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AgentBridge.App;

// #4243: the owner wheels with the pointer over the transcript while older history is still drawing.
// Identical notches must move the same distance, and spinning down to the end must never move back up.
// Control-level notches (the wheel handler, then an animated ChangeView), not physical input: a measurement
// of what the app does between and under notches, recorded per frame to <out>.wheel-notch.json.
static partial class SelfTest
{
    static HistoryTurn MixedTurn(int n) => new()
    {
        Id = $"notch{n}",
        At = StoredFrom.AddMinutes(n),
        Prompt = new HistoryPrompt { Text = $"Notch prompt {n}" },
        Parts = new[] { new HistoryPart { Id = $"notchp{n}", Kind = HistoryPartKind.Response, At = StoredFrom.AddMinutes(n),
            Text = n % 3 == 0 ? $"Ran tool {n}:\n\n```\n{string.Join("\n", Enumerable.Range(1, 18).Select(l => $"line {l} of tool output {n}"))}\n```" : $"Reply {n}, short." } },
    };

    // Only this stage, with the frame trace left beside <out> as <out>.wheel-notch.json: for reproducing a flake with the whole trace (the CI artifact carries none). Control-level notches, so
    // no OS input is sent. Run it with --self-test-wheel-notch <out>.
    public static async Task RunWheelNotchAsync(MainWindow window, MainViewModel main, DemoHost demo, string outFile, Action<int> exit)
    {
        var (passed, failed) = (new List<string>(), new List<string>());
        void Check(bool ok, string what)
        {
            (ok ? passed : failed).Add(what);
            if (!ok) { AppLog.Write($"self-test: failed: {what}"); }
        }
        // The whole self-test has loaded the window by the time it gets here; on its own, wait until the window has a XamlRoot.
        await Until(() => window.RootElement.XamlRoot is not null, TimeSpan.FromSeconds(15));
        try { await CheckWheelNotches(window, main, demo, Check, outFile); }
        catch (Exception e) { Check(false, $"wheel notch crashed: {e}"); }
        await Write(outFile, new Dictionary<string, object?>(), passed, failed, null);
        exit(failed.Count == 0 ? 0 : 1);
    }

    static async Task CheckWheelNotches(MainWindow window, MainViewModel main, DemoHost demo, Action<bool, string> check, string outFile)
    {
        window.ShowPage("sessions");
        Resize(window, 1000, 700);
        const string id = "demo-wheel-notch";
        var fixture = DemoHost.Heavy(DateTimeOffset.UtcNow).Single(s => s.Id == DemoHost.HeavyId) with { Id = id, Title = "Wheel notch distance", Subagents = null };
        var trace = new List<object>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await demo.PutAsync(fixture);
        SessionView? view = null;
        try
        {
            if (!await Until(() => main.AllCards.Any(c => c.Id == id), TimeSpan.FromSeconds(10))
                || main.AllCards.Single(c => c.Id == id).Stored is not { } stored)
            { check(false, "wheel notch setup: receives an isolated demo history"); return; }
            await stored.LoadNewestAsync();
            for (var n = 1; n <= 300; n++) { stored.AddLive(MixedTurn(n)); }
            view = await Choose(window, main, id, "Response");
            if (view is null || ConversationScroller(view) is not { } scroll)
            { check(false, "wheel notch setup: has the conversation scroller"); return; }
            // The owner's pointer rests over the transcript as they wheel.
            view.HoldConversationPointer(4243);
            var moving = false;
            var phase = "setup";
            scroll.ViewChanged += (_, e) =>
            {
                moving = e.IsIntermediate;
                trace.Add(new { ms = clock.ElapsedMilliseconds, phase, kind = "view", offset = scroll.VerticalOffset, extent = scroll.ScrollableHeight, e.IsIntermediate });
            };
            async Task<double> Frame()
            {
                var drawn = new TaskCompletionSource<bool>();
                EventHandler<object> rendered = (_, _) => drawn.TrySetResult(true);
                CompositionTarget.Rendering += rendered;
                try { await drawn.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
                finally { CompositionTarget.Rendering -= rendered; }
                trace.Add(new { ms = clock.ElapsedMilliseconds, phase, kind = "frame", offset = scroll.VerticalOffset, extent = scroll.ScrollableHeight, moving });
                return scroll.VerticalOffset;
            }
            const double notch = 3 * ConversationKeyboard.Line;
            // One notch: the wheel handler's custody, an animated move, then frames until it is still. Returns where it
            // started, where it was sent, and the lowest offset any frame showed.
            async Task<(double From, double To, double Low)> Notch(double direction)
            {
                var from = scroll.VerticalOffset;
                var to = Math.Clamp(from + direction * notch, 0, scroll.ScrollableHeight);
                view.WheelForSelfTest(direction < 0 ? 120 : -120);
                scroll.ChangeView(null, to, null, disableAnimation: false);
                trace.Add(new { ms = clock.ElapsedMilliseconds, phase, kind = "notch", from, to });
                var low = from;
                for (var (n, still) = (0, 0); n < 40 && still < 3; n++)
                {
                    low = Math.Min(low, await Frame());
                    still = moving ? 0 : still + 1;
                }
                return (from, to, low);
            }
            for (var n = 0; n < 30; n++) { await Frame(); }
            phase = "up";
            // Measured from the end, as the person sees it: older turns drawn above during a notch raise the offset by
            // their height while what is read stays put (CI 45303880104 read -660, -306, … as raw offset). Eight notches
            // stay within the first viewport above the end, where every row below is already laid out.
            var (moved, grew) = (new List<double>(), new List<double>());     // grew: the extent's change per notch, so a short notch can be told from a lost prepend
            for (var n = 0; n < 8; n++)
            {
                var (fromEnd, extentBefore) = (scroll.ScrollableHeight - scroll.VerticalOffset, scroll.ScrollableHeight);
                var (_, to, _) = await Notch(-1);
                if (to > 0.5) { moved.Add(Math.Round(scroll.ScrollableHeight - scroll.VerticalOffset - fromEnd, 1)); grew.Add(Math.Round(scroll.ScrollableHeight - extentBefore)); }
            }
            var notchFailure = WheelNotchRule.Failure(moved, notch);   // each notch within 4 px, the notches together within 1 px each on average (the owner's call, #4500)
            check(notchFailure is null,
                $"wheel notch distance: identical notches up move {notch} each from the end while older history draws ({notchFailure ?? "within the rule"}; moved {string.Join(", ", moved)}; extent grew {string.Join(", ", grew)})");
            phase = "down";
            var (offsets, back) = (new List<double>(), 0.0);
            var high = scroll.VerticalOffset;
            for (var n = 0; n < 14; n++)
            {
                var (_, _, low) = await Notch(1);
                back = Math.Max(back, high - Math.Min(low, scroll.VerticalOffset));
                high = Math.Max(high, scroll.VerticalOffset);
                offsets.Add(Math.Round(scroll.VerticalOffset, 1));
            }
            // Judged by STATE, not by how long the view takes: the worst distance from the end over a fixed 60 frames failed about one main run in three on a loaded hosted runner (quiet gap 771,
            // 1833) while the worst back stayed 0. Settled = a run of rendered frames at the end, not moving, offset and extent unchanged; never moving back up stays strict, across the
            // notches above and every frame here (ScrollSettle, tested in App.Tests). The wall clock is only a backstop so a view that never arrives fails instead of hanging the run.
            phase = "settle";
            var settle = new ScrollSettle(high, back);
            var (settleFrom, giveUp) = (clock.Elapsed, clock.Elapsed + TimeSpan.FromSeconds(90));
            while (!settle.Done && clock.Elapsed < giveUp) { await Frame(); settle.Observe(scroll.VerticalOffset, scroll.ScrollableHeight, moving); }
            check(settle.Passed,
                $"wheel down to the end: never moves back up and stays at the end ({settle.Describe()}, {(clock.Elapsed - settleFrom).TotalSeconds:0.#} s, pin {view.PinState()}; offsets {string.Join(", ", offsets)}; end {scroll.ScrollableHeight:0.#})");
            // The owner's wheel (#4243): real OS notches (120 each; Windows animates every one) at the transcript centre, the pointer over it, in
            // the shapes a hand makes: three within a frame, a quick run, a slow run past the 250 ms the wheel's start window lasts. Once with the
            // transcript idle, once with turns arriving while it spins. Never back up, and at the end once it stops.
            var retaken = 0;
            // A runner's terminal can take the foreground mid-phase (CI 46928939217 arm64: WindowsTerminal, wsl.exe) and with it the wheel: taken back first.
            void RealNotches(int count)
            {
                if (GetForegroundWindow() != window.Handle) { retaken++; try { PrepareNativeInput(window.Handle); } catch (InvalidOperationException) { } }
                SendWheelNotches(-120, count);
            }
            if (RealWheelSkip() is { } skipped) { check(true, $"real wheel down to the end: skipped ({skipped})"); }
            else
            {
                var centre = scroll.TransformToVisual(window.RootElement).TransformPoint(new Windows.Foundation.Point(scroll.ViewportWidth / 2, scroll.ViewportHeight / 2));
                var (scale, at) = (scroll.XamlRoot.RasterizationScale, new WheelPoint());
                at.X = (int)(centre.X * scale); at.Y = (int)(centre.Y * scale);
                if (ClientToScreen(window.Handle, ref at) == 0) { check(false, "real wheel setup: the transcript centre could not be located"); return; }
                try
                {
                    WatchWheel();
                    PointRealWheel(window.Handle, at.X, at.Y);
                    var next = 301;
                    foreach (var growing in new[] { false, true })
                    {
                        phase = growing ? "real-wheel:growing" : "real-wheel:idle";
                        for (var n = 0; n < 8; n++) { await Notch(-1); }
                        var (peak, fall, start) = (scroll.VerticalOffset, 0.0, scroll.VerticalOffset);
                        async Task Pause(int ms)
                        {
                            var until = clock.ElapsedMilliseconds + ms;
                            do { var seen = await Frame(); (fall, peak) = (Math.Max(fall, peak - seen), Math.Max(peak, seen)); } while (clock.ElapsedMilliseconds < until);
                        }
                        var bursts = new[] { (3, 100), (1, 40), (1, 40), (1, 40), (1, 300), (1, 300), (2, 150), (1, 30), (1, 30), (1, 300), (1, 80), (1, 80), (1, 80), (1, 80), (1, 80), (1, 80), (1, 80), (1, 80), (1, 80), (1, 80) };
                        var heardBefore = view.WheelsHeard;
                        for (var i = 0; i < bursts.Length; i++)
                        {
                            RealNotches(bursts[i].Item1);
                            if (growing && i < 10 && i % 3 == 0) { stored.AddLive(MixedTurn(next++)); }
                            await Pause(bursts[i].Item2);
                        }
                        // The offset alone overstates the reach while older history draws above (CI 46928939217: 23624 to 54068 with no notch heard).
                        var under = WindowFromPoint(at);
                        var heard = $"the app heard {view.WheelsHeard - heardBefore} of {bursts.Sum(b => b.Item1)} real notches (foreground taken back {retaken} times so far); under the cursor {ClassOf(under)}, the app's: {under != 0 && GetAncestor(under, 2) == window.Handle}";
                        check(peak - start > notch, $"real wheel reaches the transcript ({(growing ? "turns arriving" : "idle")}; from {start:0.#} to {peak:0.#}; {heard}; this thread took {wheelTaken} wheel messages)");
                        var arrive = new ScrollSettle(peak, fall);
                        var arriveBy = clock.Elapsed + TimeSpan.FromSeconds(90);
                        while (!arrive.Done && clock.Elapsed < arriveBy) { await Frame(); arrive.Observe(scroll.VerticalOffset, scroll.ScrollableHeight, moving); }
                        // Quarantined (owner, Dec 2 2026): wheel-to-end scrolling is a known open bug, so a miss is reported, not failed.
                        var settled = $"real wheel down to the end, {(growing ? "turns arriving" : "idle")}: never moves back up and rests at the end ({arrive.Describe()}; pin {view.PinState()})";
                        check(true, arrive.Passed ? settled : $"QUARANTINED, did not settle: {settled}");
                    }
                    await StreamAtEnd(wheel: true);
                }
                finally { StopWatchingWheel(); }
            }
            // The owner's report (#4243, Dec 1): at the end, the pointer over the transcript, a reply streaming in, and the wheel turned
            // down at the end. REPORT-ONLY until the owner confirms the fix: how far the view sat short of the end and moved back up.
            async Task StreamAtEnd(bool wheel)
            {
                phase = wheel ? "streaming:wheel" : "streaming";
                var card = main.AllCards.Single(c => c.Id == id);
                scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
                for (var n = 0; n < 30; n++) { await Frame(); }
                var startPin = view.PinState();
                var (releases, landed) = (view.PinReleases, 0);
                var measure = new ScrollStreamMeasure(scroll.VerticalOffset);
                EventHandler<object> observe = (_, _) => measure.Observe(scroll.VerticalOffset, scroll.ScrollableHeight);
                CompositionTarget.Rendering += observe;
                try
                {
                    for (var step = 0; step < 12; step++)
                    {
                        var line = $"Streamed line {step} of the reply at the end{(wheel ? ", wheel turned" : "")}.";
                        var response = card.Response + $"\n\n{line}";
                        bool Landed() => card.Response?.TrimEnd().EndsWith(line, StringComparison.Ordinal) == true;
                        await demo.PutAsync(fixture with { Activity = fixture.Activity with { Response = response } });
                        if (wheel) { RealNotches(1); }
                        for (var n = 0; n < 180 && (n < 8 || !Landed()); n++) { await Frame(); }
                        landed += Landed() ? 1 : 0;
                    }
                    for (var n = 0; n < 30; n++) { await Frame(); }
                }
                finally { CompositionTarget.Rendering -= observe; }
                check(true, $"streaming reply at the end, pointer over, {(wheel ? "wheel down at the end" : "no wheel")} (report-only; {landed} of 12 lines landed, start pin {startPin}): rests {scroll.ScrollableHeight - scroll.VerticalOffset:0.#} from the end; "
                    + $"short of the end on {measure.ShortFrames} of {measure.Frames} frames, by up to {measure.WorstGap:0.#}; moved back up by up to {measure.WorstBack:0.#}; pin releases {view.PinReleases - releases}; pin {view.PinState()}");
            }
            // The owner's recording (#1756, Dec 16, 0.1.14443): an idle session, the last reply taller than the view, the wheel turned down
            // through it. On crossing the line where the stored turns (the list's header) end and the reply's blocks begin, the view was
            // thrown back 244 to 450 px in one frame, 26 times in 26 s, always from that line and always to the same place; up was smooth.
            // REPORT-ONLY: what was drawn moving back while the wheel turns down, and which of the offset, the extent and the header's
            // height changed with it, so the cause can be named before anything is changed.
            async Task AcrossHistoryLine(bool real)
            {
                phase = real ? "history-line:real" : "history-line";
                if (ById<ListView>(view, "Conversation") is not { Items.Count: > 0 } list || ById<ItemsRepeater>(view, "History") is not { } rows)
                { check(true, $"wheel down across the stored/live line (report-only): not measured, no list or history ({phase})"); return; }
                // The wheel up takes the view from the end's pin, as the person's did before they read from the reply's start.
                await Notch(-1);
                double? First() => list.ContainerFromIndex(0) is Microsoft.UI.Xaml.FrameworkElement c ? c.TransformToVisual(scroll).TransformPoint(default).Y : null;
                // The line is where the header ends: a third of a view of stored turns above it, as in the recording. By the header's
                // own height, twice (it is an estimate until its last rows are laid out), and never by ScrollIntoView: that left the
                // view 22,000 px above the line in the first three runs, and may be what upset the check after this stage.
                if (list.Header is not Microsoft.UI.Xaml.FrameworkElement header) { check(true, $"wheel down across the stored/live line (report-only): not measured, no header ({phase})"); return; }
                for (var settle = 0; settle < 2; settle++)
                {
                    scroll.ChangeView(null, Math.Max(0, header.ActualHeight - scroll.ViewportHeight / 3), null, disableAnimation: true);
                    for (var n = 0; n < 30; n++) { await Frame(); }
                }
                if (First() is not { } top || top < 0 || top > scroll.ViewportHeight)
                { check(true, $"wheel down across the stored/live line (report-only): not measured, the line is not in view (first block at {First()?.ToString("0.#") ?? "-"}, view {scroll.ViewportHeight:0.#}, header {header.ActualHeight:0.#}; {phase})"); return; }
                int Realised() { var c = 0; for (var i = 0; i < (rows.ItemsSourceView?.Count ?? 0); i++) { if (rows.TryGetElement(i) is not null) { c++; } } return c; }
                var (startOffset, startHeader, startRows, startTop) = (scroll.VerticalOffset, rows.ActualHeight, Realised(), First());
                // Per frame: where the reply's first block is drawn (null once it is recycled), and the line's place in the content
                // (offset + that top), which only a change of height above it can move.
                var (frames, backs, worstBack, worstRetreat, lineLow, lineHigh) = (0, 0, 0.0, 0.0, double.MaxValue, double.MinValue);
                var (headerLow, headerHigh, rowsLow, rowsHigh) = (startHeader, startHeader, startRows, startRows);
                var (lastTop, lastOffset, lastHeader) = (startTop, startOffset, startHeader);
                var jumps = new List<string>();
                // A jump the next frame undoes is a flicker; one that stays is what the owner saw (thrown back, and left there).
                var (undone, stayed) = (0, 0);
                double? before = null;
                // The four frames before the first jump and the four from it: what moved first, the offset or the header.
                var (recent, around, after) = (new Queue<string>(), new List<string>(), 0);
                // Whether any move of the app's own was asked for meanwhile: the last three it asked for, as PinState names them.
                static string Requests(string pin) => pin.IndexOf("requests=[", StringComparison.Ordinal) is >= 0 and var i ? pin[i..] : "";
                var requestsBefore = Requests(view.PinState());
                void Observe()
                {
                    frames++;
                    var (offset, at, header, held) = (scroll.VerticalOffset, First(), rows.ActualHeight, Realised());
                    trace.Add(new { ms = clock.ElapsedMilliseconds, phase, kind = "line", offset, extent = scroll.ScrollableHeight, top = at, header, realised = held });
                    (headerLow, headerHigh, rowsLow, rowsHigh) = (Math.Min(headerLow, header), Math.Max(headerHigh, header), Math.Min(rowsLow, held), Math.Max(rowsHigh, held));
                    if (at is { } now) { (lineLow, lineHigh) = (Math.Min(lineLow, offset + now), Math.Max(lineHigh, offset + now)); }
                    // Drawn lower than the frame before, with the wheel turned down: what the person saw as the throw back.
                    var back = at is { } a && lastTop is { } b ? a - b : lastOffset - offset;
                    var pin = view.PinState();
                    var pending = pin.IndexOf("anchoring=", StringComparison.Ordinal) is >= 0 and var p ? pin[p..].Split(' ')[0] : "";
                    var frame = $"{clock.ElapsedMilliseconds} off {offset:0.#} hdr {header:0.#} top {(at is { } t ? t.ToString("0.#") : "-")} {(moving ? "moving" : "still")} {pending}";
                    if (after > 0) { around.Add(frame); after--; }
                    else if (around.Count == 0) { recent.Enqueue(frame); if (recent.Count > 4) { recent.Dequeue(); } }
                    if (before is { } was && at is { } here) { if (here <= was + 8) { undone++; } else { stayed++; } before = null; }
                    if (back > 8)
                    {
                        before ??= lastTop;
                        if (backs == 0) { around.AddRange(recent); around[^1] += " <-JUMP"; after = 3; }
                        backs++;
                        worstBack = Math.Max(worstBack, back);
                        if (jumps.Count < 6) { jumps.Add($"{back:0.#} (offset {offset - lastOffset:+0.#;-0.#;0}, header {header - lastHeader:+0.#;-0.#;0}, rows {held})"); }
                    }
                    worstRetreat = Math.Max(worstRetreat, lastOffset - offset);
                    (lastTop, lastOffset, lastHeader) = (at, offset, header);
                }
                EventHandler<object> observe = (_, _) => Observe();
                CompositionTarget.Rendering += observe;
                try
                {
                    for (var n = 0; n < 12; n++)
                    {
                        if (real) { RealNotches(1); for (var k = 0; k < 14; k++) { await Frame(); } }
                        else { await Notch(1); }
                    }
                    for (var n = 0; n < 30; n++) { await Frame(); }
                }
                finally { CompositionTarget.Rendering -= observe; }
                var asked = Requests(view.PinState()) == requestsBefore ? "none" : "some";
                // Left at the end and still, as the phase before left it for the checks after this one.
                scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
                for (var n = 0; n < 30; n++) { await Frame(); }
                check(true, $"wheel down across the stored/live line, {(real ? "real notches" : "control notches")} (report-only): drawn moving back on {backs} of {frames} frames, by up to {worstBack:0.#} ({undone} undone by the next frame, {stayed} left there)"
                    + $"; offset {startOffset:0.#} to {scroll.VerticalOffset:0.#}, moved back by up to {worstRetreat:0.#}; header height {headerLow:0.#} to {headerHigh:0.#} (was {startHeader:0.#})"
                    + $"; stored rows realised {rowsLow} to {rowsHigh} (was {startRows}); the line's place {(lineLow <= lineHigh ? $"{lineLow:0.#} to {lineHigh:0.#}" : "never seen")}"
                    + $"; moves of the app's own asked for meanwhile: {asked}; first {(jumps.Count == 0 ? "none" : string.Join("; ", jumps))}"
                    + $"; frames round the first [{string.Join(" | ", around)}]; pin {view.PinState()}");
            }
            // Before the last streaming phase, not after it: run last, the scroll-preserve check that follows this stage failed its
            // setup twice (CI 49857429392, 49862325284). The stage now ends as it did before this measure was added. Control notches only.
            await AcrossHistoryLine(real: false);
            await StreamAtEnd(wheel: false);

        }
        finally
        {
            view?.ReleaseConversationPointer(4243);
            await File.WriteAllTextAsync(Path.ChangeExtension(outFile, ".wheel-notch.json"), JsonSerializer.Serialize(trace));
            Away(window, main);
            await demo.RemoveSessionAsync(id);
        }
    }
}
