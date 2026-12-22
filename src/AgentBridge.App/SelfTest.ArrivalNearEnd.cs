using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace AgentBridge.App;

static partial class SelfTest
{
    // #1756 (owner, Dec 15: "the view jumps when new messages arrive"). The scroll-preserve check above proves an arrival
    // leaves a reader alone when they are more than a viewport back with stored turns in view. It does not play the reader
    // a little back from the end, on the tail of the latest reply with no stored turn in view: there the next message takes
    // that reply out of the live list and draws it again as a history row, in another container, and only a numeric offset
    // is kept. REPORT-ONLY: where the line being read was drawn on each frame after the arrival, so a fix has a measured
    // red to turn green, and a pass here is not claimed before it is seen. Nothing it finds or fails to do fails the run.
    static async Task ReportArrivalNearEnd(SessionView view, ScrollViewer scroll, DemoHost demo, Session fixture,
        SessionCardViewModel card, Action<bool, string> check)
    {
        const string what = "arrival a little back from the end (report-only, #1756)";
        try
        {
            static string Words(Inline inline) => inline is Run run ? run.Text
                : inline is Span span ? string.Concat(span.Inlines.Select(Words)) : "";
            static string Text(RichTextBlock text) => string.Concat(text.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).Select(Words));
            double Top(FrameworkElement element) => element.TransformToVisual(scroll).TransformPoint(default).Y;
            // Every drawn copy of a line, wherever it is drawn: a live block or a history row.
            List<double> Drawn(string line) => [.. Find<RichTextBlock>(view).Where(t => t.IsLoaded && t.ActualHeight > 0 && Text(t).Trim() == line).Select(Top)];
            async Task Frames(int count)
            {
                for (var n = 0; n < count; n++)
                {
                    var drawn = new TaskCompletionSource<bool>();
                    EventHandler<object> rendered = (_, _) => drawn.TrySetResult(true);
                    CompositionTarget.Rendering += rendered;
                    try { await drawn.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
                    finally { CompositionTarget.Rendering -= rendered; }
                }
            }
            Session Next(Session was, string response)
            {
                var count = (was.Activity?.TurnCount ?? 0) + 1;
                var turn = StoredTurn(count);
                turn = turn with { Parts = [turn.Parts[0] with { Text = was.Activity?.Response ?? "" }] };
                return was with
                {
                    UpdatedAt = was.UpdatedAt.AddHours(1),
                    Activity = new Activity { UserMessage = "The live exchange", Response = response, TurnCount = count, Notice = turn },
                };
            }

            // A latest reply taller than the view, so its tail can be read with no stored turn in view.
            var lines = Enumerable.Range(1, 40).Select(n => $"Tail line {n} of the reply being read.").ToArray();
            var tall = string.Join("\n\n", lines);
            fixture = Next(fixture, tall);
            await demo.PutAsync(fixture);
            if (!await Until(() => card.Response == tall, TimeSpan.FromSeconds(5))) { check(true, $"{what}: not measured, the tall reply did not arrive"); return; }
            view.ChangeConversationView(scroll, scroll.ScrollableHeight);
            await Frames(30);
            view.ReleasePin();
            var back = Math.Max(0, scroll.ScrollableHeight - 200);
            view.ChangeConversationView(scroll, back);
            // By its distance from the end, not the offset asked for: rows measured above while it moves shift both (its first hosted run:
            // "53687 of 53887", 200 back as asked, and not the offset computed before the extent grew).
            bool Back() => Math.Abs(scroll.ScrollableHeight - scroll.VerticalOffset - 200) <= 60;
            if (!await Until(Back, TimeSpan.FromSeconds(5))) { check(true, $"{what}: not measured, the view did not rest about 200 back from the end ({scroll.VerticalOffset:0.#} of {scroll.ScrollableHeight:0.#})"); return; }
            await Frames(30);
            if (!Back() || view.FollowsConversationEnd) { check(true, $"{what}: not measured, the view did not stay back and let go ({scroll.VerticalOffset:0.#} of {scroll.ScrollableHeight:0.#}; followed {view.FollowsConversationEnd})"); return; }
            var read = lines.Select(line => (Line: line, At: Drawn(line))).FirstOrDefault(l => l.At.Count == 1 && l.At[0] >= 0 && l.At[0] < scroll.ViewportHeight - 40);
            if (read.Line is null) { check(true, $"{what}: not measured, no single tail line is drawn in view at {scroll.VerticalOffset:0.#} of {scroll.ScrollableHeight:0.#}"); return; }
            var (startTop, startOffset, startExtent, followed) = (read.At[0], scroll.VerticalOffset, scroll.ScrollableHeight, view.FollowsConversationEnd);

            const string arriving = "The reply that arrives while the tail is being read.";
            fixture = Next(fixture, arriving);
            await demo.PutAsync(fixture);
            var (frames, missing, twice, worst, firstMoved, last) = (0, 0, 0, 0.0, -1, startTop);
            var arrivedAt = -1;
            for (var n = 0; n < 180; n++)
            {
                await Frames(1);
                frames++;
                if (arrivedAt < 0 && card.Response == arriving) { arrivedAt = n; }
                var at = Drawn(read.Line);
                if (at.Count == 0) { missing++; continue; }
                if (at.Count > 1) { twice++; }
                // The copy nearest where it was read is the one a reader's eye is on.
                last = at.MinBy(top => Math.Abs(top - startTop));
                var moved = Math.Abs(last - startTop);
                if (moved > 0.5 && firstMoved < 0) { firstMoved = n; }
                worst = Math.Max(worst, moved);
                if (arrivedAt >= 0 && n - arrivedAt >= 60) { break; }
            }
            check(true, $"{what}: the line being read was drawn at {startTop:0.#} and moved by up to {worst:0.#} over {frames} frames "
                + $"(first on frame {firstMoved}, the reply arrived on frame {arrivedAt}), resting at {last:0.#}; not drawn on {missing} frames, drawn twice on {twice}; "
                + $"offset {startOffset:0.#} to {scroll.VerticalOffset:0.#}, extent {startExtent:0.#} to {scroll.ScrollableHeight:0.#}; followed before {followed}; pin {view.PinState()}");
        }
        // A report must not fail the run it rides in.
        catch (Exception e) { check(true, $"{what}: not measured, {e.GetType().Name}: {e.Message}"); }
    }
}
