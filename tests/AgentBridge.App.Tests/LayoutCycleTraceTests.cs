using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class LayoutCycleTraceTests
{
    const int Pid = 4242;

    static string Element(string message, int countdown, string type, string name, string instance) =>
        $"[LayoutCycleTracing] \"{message}\",\"LayoutCycleCountdown: {countdown}\",\"ClassName: {type}\",\"Name: {name}\",\"Instance: {instance}\",\"TypeIndex: 701\"";

    [Fact]
    public void Keeps_only_this_process_trace_lines_and_skips_the_bare_newlines()
    {
        var trace = new LayoutCycleTrace(Pid);
        Assert.True(trace.Add(Pid, "[LayoutCycleTracing] Layout Iteration Countdown: 7. Raising SizeChanged Events."));
        Assert.False(trace.Add(Pid, "\n"));
        Assert.False(trace.Add(Pid + 1, "[LayoutCycleTracing] Layout Iteration Countdown: 7. Launching Measure Pass."));
        Assert.False(trace.Add(Pid, "some other debug output"));
        Assert.Equal(1, trace.Count);
    }

    [Fact]
    public void Summary_names_the_oscillating_element_first_with_its_changing_values()
    {
        var trace = new LayoutCycleTrace(Pid);
        for (var countdown = 7; countdown >= 0; countdown--)
        {
            trace.Add(Pid, $"[LayoutCycleTracing] Layout Iteration Countdown: {countdown}. Launching Measure Pass.\n");
            var width = countdown % 2 == 0 ? "866.4" : "865.6";
            trace.Add(Pid, Element($"SetValue(Width={width})", countdown, "Microsoft.UI.Xaml.Shapes.Rectangle", "HorizontalDecreaseRect", "0x01"));
            trace.Add(Pid, Element($"DesiredSize changed, old: 0x0 new: {width}x0", countdown, "Microsoft.UI.Xaml.Shapes.Rectangle", "HorizontalDecreaseRect", "0x01"));
            if (countdown % 4 == 0) { trace.Add(Pid, Element("oldSize: 885x33", countdown, "Microsoft.UI.Xaml.Controls.Grid", "SliderContainer", "0x02")); }
        }

        var lines = trace.Drain();

        Assert.StartsWith("layout cycle trace: 26 lines", lines[0]);
        Assert.Contains("8 iteration markers", lines[0]);
        var top = lines[1];
        Assert.Contains("Microsoft.UI.Xaml.Shapes.Rectangle 'HorizontalDecreaseRect' 0x01: 16 lines, countdown 7..0", top);
        Assert.Contains("SetValue(Width=865.6)", top);
        Assert.Contains("SetValue(Width=866.4)", top);
        Assert.Contains("Microsoft.UI.Xaml.Controls.Grid 'SliderContainer' 0x02: 2 lines", lines[2]);
        Assert.Contains(lines, l => l.Contains("Launching Measure Pass.", StringComparison.Ordinal) && !l.EndsWith('\n'));
        Assert.Equal(0, trace.Count);
        Assert.Empty(trace.Drain());
    }

    [Fact]
    public void A_long_trace_keeps_its_newest_lines_and_reports_what_it_dropped()
    {
        var trace = new LayoutCycleTrace(Pid, capacity: 10);
        for (var i = 0; i < 25; i++) { trace.Add(Pid, Element($"SetValue(Height={i})", 3, "Microsoft.UI.Xaml.Controls.ItemsStackPanel", "", $"0x{i:X}")); }

        var lines = trace.Drain(rawLines: 4, elements: 3);

        Assert.StartsWith("layout cycle trace: 10 lines (15 older dropped)", lines[0]);
        Assert.Equal(3, lines.Count(l => l.StartsWith("  element ", StringComparison.Ordinal)));
        var raw = lines.Where(l => l.StartsWith("  trace ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, raw.Length);
        Assert.Contains("SetValue(Height=24)", raw[^1]);
        Assert.Contains("(unnamed)", lines[1]);
    }

    [Fact]
    public void Excerpt_lines_are_bounded()
    {
        var trace = new LayoutCycleTrace(Pid);
        trace.Add(Pid, "[LayoutCycleTracing] " + new string('x', 5000));
        Assert.All(trace.Drain(), l => Assert.True(l.Length <= LayoutCycleTrace.MaxLine + 16));
    }

    // Q17 on #8466: what a cycle costs the UI thread is bounded.
    [Fact]
    public void A_full_trace_flushes_in_a_few_app_log_entries()
    {
        var trace = new LayoutCycleTrace(Pid);
        for (var i = 0; i < 5000; i++) { trace.Add(Pid, Element($"SetValue(Height={i})", 3, "Microsoft.UI.Xaml.Controls.Grid", $"G{i % 50}", $"0x{i % 50:X}")); }

        var batch = trace.Take();
        Assert.Equal(4000, batch.Lines.Length);
        Assert.Equal(1000, batch.Dropped);
        Assert.Equal(0, trace.Count);

        var summary = LayoutCycleTrace.Summarize(batch);
        Assert.Equal(LayoutCycleTrace.MaxSummaryLines, summary.Count);
        var entries = LayoutCycleTrace.Entries(summary);
        Assert.Equal(4, entries.Count);
        Assert.All(entries, e => Assert.True(e.Split('\n').Length <= LayoutCycleTrace.LinesPerEntry));
        Assert.Equal(summary, entries.SelectMany(e => e.Split('\n')));
    }

    [Fact]
    public void Flushes_at_most_once_a_minute()
    {
        var time = new FakeTimeProvider();
        var pace = new LayoutCycleTrace.Pace(TimeSpan.FromMinutes(1), time);
        Assert.True(pace.Due());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(pace.Due());
        time.Advance(TimeSpan.FromSeconds(58));
        Assert.False(pace.Due());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(pace.Due());
        var flushes = Enumerable.Range(0, 15 * 60).Count(_ => { time.Advance(TimeSpan.FromSeconds(1)); return pace.Due(); });
        Assert.Equal(15, flushes);
    }

    // #8466 review: the summary goes to app.log and so into feedback. It keeps only what WinUI's tracer is known to write
    // (countdowns, class names, x:Name identifiers, instance pointers and numeric layout values); anything else is withheld.
    [Fact]
    public void Summary_keeps_only_known_trace_shapes_and_withholds_text()
    {
        var trace = new LayoutCycleTrace(Pid);
        trace.Add(Pid, "[LayoutCycleTracing] Layout Iteration Countdown: 3. Launching Arrange Pass.");
        trace.Add(Pid, Element("SetValue(Margin=1,2,3,4.5)", 3, "Microsoft.UI.Xaml.Controls.Border", "Card", "0x0000020A1B2C3D40"));
        trace.Add(Pid, Element("Arrange(0.000000,12.500000 866.400000x20.000000)", 3, "Microsoft.UI.Xaml.Controls.Border", "Card", "0x0000020A1B2C3D40"));
        trace.Add(Pid, Element("SetValue(Width=inf)", 3, "Microsoft.UI.Xaml.Controls.Border", "Card", "0x0000020A1B2C3D40"));
        trace.Add(Pid, Element("SetValue(Text=secret reply text)", 3, "Microsoft.UI.Xaml.Controls.TextBlock", "Body", "0x10"));
        trace.Add(Pid, Element("Measure(10x20)", 3, "Microsoft.UI.Xaml.Controls.TextBlock", "dan@contoso.com", "0x11"));
        trace.Add(Pid, Element("Measure(10x20)", 3, "Evil <class> C:\\Users\\dan", "Box", "0x12"));
        trace.Add(Pid, Element("Measure(10x20)", 3, "Microsoft.UI.Xaml.Controls.Grid", "Box", "pointer at C:\\Users\\dan"));
        trace.Add(Pid, "[LayoutCycleTracing] \"Measure(1x2)\",\"Path: C:\\Users\\dan\\notes.txt\",\"ClassName: Microsoft.UI.Xaml.Controls.Grid\",\"Instance: 0x13\",\"TypeIndex: 3\"");
        trace.Add(Pid, "[LayoutCycleTracing] the user typed hunter2 here");

        var text = string.Join("\n", trace.Drain());

        foreach (var leaked in new[] { "secret", "contoso", "Evil", "Users", "notes.txt", "hunter2", "pointer" })
        {
            Assert.DoesNotContain(leaked, text, StringComparison.Ordinal);
        }
        Assert.Contains("SetValue(Margin=1,2,3,4.5)", text, StringComparison.Ordinal);
        Assert.Contains("Arrange(0.000000,12.500000 866.400000x20.000000)", text, StringComparison.Ordinal);
        Assert.Contains("SetValue(Width=inf)", text, StringComparison.Ordinal);
        Assert.Contains("Launching Arrange Pass.", text, StringComparison.Ordinal);
        Assert.Contains("'Card' 0x0000020A1B2C3D40", text, StringComparison.Ordinal);
        Assert.Contains("(name withheld)", text, StringComparison.Ordinal);
        Assert.Contains("6 withheld", text.Split('\n')[0], StringComparison.Ordinal);
    }
}
