using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using AgentBridge.App.Core;

namespace AgentBridge.App;

// Agent text Markdig cannot take, or takes only slowly (#440): drawn as written, in the reading
// role, in time that grows linearly with it. A response of 50,000 `[` ended the app with a stowed
// ArgumentException (0xC000027B), and 5,000 `[` with a stack overflow (0xC00000FD), once each was
// on screen; 20,000 `[](` took Markdig 5 to 9 s. The time is judged by its growth between two
// sizes (Growth), not by a limit in milliseconds, which CI's Arm64 runner exceeded drawing 20,000
// `[](` linearly (#681).
static partial class SelfTest
{
    static async Task CheckMarkdownTables(MainWindow window, Action<bool, string> check, string outFile)
    {
        const string sentence = "Every word of this deliberately long table cell stays available at the right edge, including the final word: complete.";
        var root = (Panel)window.RootElement;
        foreach (var width in new[] { 420, 1000 })
        foreach (var columns in new[] { 2, 7 })
        {
            var cells = columns == 2 ? new[] { "Result", sentence }
                : Enumerable.Range(1, columns).Select(i => $"Column-{i}-{new string('w', 48)}").ToArray();
            var markdown = $"| {string.Join(" | ", cells.Select((_, i) => $"Column {i + 1}"))} |\n| {string.Join(" | ", cells.Select(_ => "---"))} |\n| {string.Join(" | ", cells)} |";
            var md = new MarkdownView { Reading = true, Markdown = markdown };
            var column = new ReadingColumn { MaxWidth = (double)Application.Current.Resources["AbLayoutReadingMax"], Padding = new Thickness(24) };
            column.Children.Add(md);
            var host = new Border { Width = width, Child = column, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            root.Children.Add(host);
            try
            {
                host.UpdateLayout();
                var scroll = Find<ScrollViewer>(md).Single();
                await Until(() => scroll.ScrollableWidth > 0, TimeSpan.FromSeconds(5));
                check(scroll.ActualWidth <= width - 48 + 1 && scroll.ViewportWidth > 0 && scroll.ScrollableWidth > 0
                    && scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Visible && scroll.VerticalScrollMode == ScrollMode.Disabled,
                    $"contains a {columns}-column table in its own horizontal viewport at {width}px");
                check(scroll.IsTabStop && scroll.Focus(FocusState.Keyboard),
                    $"the keyboard reaches a {columns}-column table without links at {width}px");
                var body = Find<RichTextBlock>(md).Skip(columns).ToList();
                foreach (var cell in body) { cell.SelectAll(); }
                check(body.Select(c => c.SelectedText).SequenceEqual(cells),
                    $"a {columns}-column table retains every cell's full text at {width}px");
                scroll.ChangeView(scroll.ScrollableWidth, null, null, disableAnimation: true);
                await Until(() => scroll.HorizontalOffset >= scroll.ScrollableWidth - 1, TimeSpan.FromSeconds(5));
                var last = body[^1];
                var edge = last.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point(last.ActualWidth, 0)).X;
                check(scroll.HorizontalOffset > 0 && edge <= scroll.ActualWidth + 1,
                    $"the last cell of a {columns}-column table scrolls fully into view at {width}px");
                await Picture(host, Path.ChangeExtension(outFile, $".table-{columns}-{width}.png"));
            }
            finally { root.Children.Remove(host); }
        }
    }

    static async Task CheckUnparsableMarkdown(MainWindow window, Action<bool, string> check)
    {
        static string Repeat(string s, int n) => string.Concat(Enumerable.Repeat(s, n));
        var root = (Panel)window.RootElement;

        // What a view draws for the text, laid out as on screen.
        string Draw(string text)
        {
            var view = new MarkdownView { Reading = true, Width = 600, IsHitTestVisible = false, Opacity = 0 };
            try
            {
                view.Markdown = text;
                root.Children.Add(view);
                view.UpdateLayout();
                return string.Concat(view.Children.OfType<RichTextBlock>().SelectMany(r => r.Blocks.OfType<Paragraph>()).SelectMany(p => p.Inlines.OfType<Run>()).Select(r => r.Text));
            }
            finally { root.Children.Remove(view); }
        }

        var wrong = new List<string>();
        foreach (var (name, text) in new[] { ("50,000 [", new string('[', 50000)), ("5,000 [", new string('[', 5000)), ("20,000 \" *a\"", Repeat(" *a", 20000)), ("20,000 [](", Repeat("[](", 20000)) })
        {
            try
            {
                if (Draw(text) is var drawn && drawn != text) { wrong.Add($"{name}: {drawn.Length} of {text.Length} characters drawn as written"); }
            }
            catch (Exception e) { wrong.Add($"{name}: {e.GetType().Name}"); }
            await Task.Delay(50);
        }
        check(wrong.Count == 0, $"draws agent text the Markdown parser cannot take as written{(wrong.Count > 0 ? $": not {string.Join("; ", wrong)}" : "")}");

        var growth = new List<string>();
        var steeper = new List<string>();
        foreach (var (unit, size) in new[] { ("[", 12500), (" *a", 5000), ("[](", 5000) })
        {
            var name = $"\"{unit}\" ×{size:N0} to ×{size * Growth.Step:N0}";
            try
            {
                var result = Growth.Measure(n => Draw(Repeat(unit, n)), size);
                growth.Add($"{name}: {result}");
                if (!result.Linear) { steeper.Add(name); }
            }
            catch (Exception e) { steeper.Add($"{name}: {e.GetType().Name}"); }
            await Task.Delay(50);
        }
        check(steeper.Count == 0, $"draws such text in time that grows linearly with it ({string.Join("; ", growth)}){(steeper.Count > 0 ? $": not {string.Join("; ", steeper)}" : "")}");
    }

    // A word WinUI's text layout fails on (#493): "Done: " and 32,000 `[` in the conversation's
    // reading column threw E_FAIL from RichTextBlock's Measure, and the app ended with 0xC000027B.
    // Drawn now in pieces with breaks of no width between them: every character as written, and
    // selecting all of it copies exactly the text. Its time is judged by its growth (Growth).
    static async Task CheckLongWords(MainWindow window, Action<bool, string> check)
    {
        static string Repeat(string s, int n) => string.Concat(Enumerable.Repeat(s, n));
        var root = (Panel)window.RootElement;

        // What a view in the conversation's reading column draws for the text, and what selecting
        // all of it copies.
        (string Drawn, string Copied) Draw(string markdown)
        {
            var view = new MarkdownView { Reading = true };
            var column = new ReadingColumn { MaxWidth = (double)Application.Current.Resources["AbLayoutReadingMax"], Padding = new Thickness(24, 8, 24, 24) };
            column.Children.Add(view);
            var scroll = new ScrollViewer { Width = 700, Height = 600, Content = column, IsHitTestVisible = false, Opacity = 0 };
            try
            {
                view.Markdown = markdown;
                root.Children.Add(scroll);
                scroll.UpdateLayout();
                var blocks = view.Children.OfType<RichTextBlock>().ToList();
                var drawn = string.Concat(blocks.SelectMany(r => r.Blocks.OfType<Paragraph>()).SelectMany(p => p.Inlines.OfType<Run>()).Select(r => r.Text));
                var copied = string.Concat(blocks.Select(r =>
                {
                    r.SelectAll();
                    return r.SelectedText;
                }));
                return (drawn, copied);
            }
            finally { root.Children.Remove(scroll); }
        }

        var wrong = new List<string>();
        var a = new string('a', 20000);
        var b = new string('b', 20000);
        foreach (var (name, markdown, text) in new[]
        {
            ("\"Done: \" and 32,000 [", "Done: " + new string('[', 32000), "Done: " + new string('[', 32000)),
            ("\"Done: \" and 100,000 [", "Done: " + new string('[', 100000), "Done: " + new string('[', 100000)),
            // One word on screen across two runs, neither alone near the limit.
            ("a bold word run on", $"Done: **{a}**{b}", $"Done: {a}{b}"),
            // No line may end after `[`, even past a space: as unbreakable as the word above.
            ("\"Done: \" and 20,000 \"[ \"", "Done: " + Repeat("[ ", 20000), "Done: " + Repeat("[ ", 20000)),
        })
        {
            try
            {
                var (drawn, copied) = Draw(markdown);
                if (drawn != text) { wrong.Add($"{name}: {drawn.Length} of {text.Length} characters drawn as written"); }
                if (copied != text) { wrong.Add($"{name}: copies {copied.Length} characters, not the {text.Length} written"); }
            }
            catch (Exception e) { wrong.Add($"{name}: {e.GetType().Name} {e.Message}"); }
            await Task.Delay(50);
        }
        var growth = "";
        try
        {
            var result = Growth.Measure(n => Draw("Done: " + new string('[', n)), 12500);
            growth = $"; \"[\" ×12,500 to ×{12500 * Growth.Step:N0}: {result}";
            if (!result.Linear) { wrong.Add($"time grows {result.Ratio:0.0}× for {Growth.Step}× the text"); }
        }
        catch (Exception e) { wrong.Add($"growth: {e.GetType().Name}"); }
        check(wrong.Count == 0, $"draws a word too long for WinUI's text layout as written, and copies it exactly{growth}{(wrong.Count > 0 ? $": not {string.Join("; ", wrong)}" : "")}");
    }
}
