using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// #7529: HOME's layout cycles name no element. Armed by a caught cycle, the capture turns on WinUI's layout cycle
// tracing and reads it back in process, so the next cycle's summary names the element that kept changing. Here an
// element that toggles its own width on every SizeChanged cycles on purpose, in an explicit UpdateLayout that throws
// to its caller, and is out of the tree before any layout pass the framework runs itself.
static partial class SelfTest
{
    const string CycleProbe = "LayoutCycleProbe";

    static void CheckLayoutCycleTrace(MainWindow window, Action<bool, string> check)
    {
        var root = (Panel)window.RootElement;
        var probe = new Border { Name = CycleProbe, Width = 10, Height = 10, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        void Toggle(object sender, SizeChangedEventArgs e) => probe.Width = probe.Width == 10 ? 11 : 10;
        var cycled = false;
        try
        {
            LayoutCycleCapture.Cycled();
            check(LayoutCycleCapture.Armed, $"layout cycle trace: a caught cycle arms the in-process trace reader ({LayoutCycleCapture.NotArmed ?? "armed"})");
            if (!LayoutCycleCapture.Armed) { return; }
            probe.SizeChanged += Toggle;
            root.Children.Add(probe);
            try { probe.UpdateLayout(); }
            catch (Exception error) when (LayoutReset.IsLayoutCycle(error)) { cycled = true; }
            probe.SizeChanged -= Toggle;
            root.Children.Remove(probe);
            root.UpdateLayout();
            LayoutCycleCapture.Cycled();
            var written = LayoutCycleCapture.LastFlush.Wait(TimeSpan.FromSeconds(10));
            var summary = LayoutCycleCapture.LastSummary;
            var named = summary.FirstOrDefault(l => l.StartsWith("  element ", StringComparison.Ordinal) && l.Contains($"'{CycleProbe}'", StringComparison.Ordinal));
            check(written && cycled && summary.Count > 0 && summary[0].StartsWith("layout cycle trace:", StringComparison.Ordinal) && named is not null
                && named.Contains("SetValue(Width", StringComparison.Ordinal),
                $"layout cycle trace: the next cycle's summary, written off the UI thread, names the element that kept changing and its changing width (written {written}; cycled {cycled}; {named ?? summary.FirstOrDefault() ?? "nothing traced"})");
        }
        finally
        {
            probe.SizeChanged -= Toggle;
            root.Children.Remove(probe);
            LayoutCycleCapture.Disarm();
        }
    }
}
