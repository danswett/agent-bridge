using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AgentBridge.App;

static partial class SelfTest
{
    static void CheckFlowLayout(Action<bool, string> check)
    {
        var shrank = false;
        foreach (var width in new[] { 100.0, 100.8, 280.8 })
        {
            var label = new TextBlock
            {
                Text = "A long delegate name that reconnects while this wrapped status label is being laid out.",
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
            };
            var panel = new FlowPanel();
            panel.Children.Add(label);
            panel.Measure(new Size(width, double.PositiveInfinity));
            var desired = label.DesiredSize;
            shrank |= panel.DesiredSize.Width < width;
            var before = FlowPanel.Remeasured;
            panel.Arrange(new Rect(0, 0, panel.DesiredSize.Width, panel.DesiredSize.Height));
            check(FlowPanel.Remeasured == before && label.DesiredSize.Width == desired.Width
                && label.DesiredSize.Height == desired.Height,
                $"arranges a wrapped flowing label at {width} DIP without restarting measure");
        }
        check(shrank, "exercises a native wrapped label whose desired width is smaller than its measure constraint");
    }
}
