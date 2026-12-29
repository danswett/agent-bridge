using AgentBridge.App.Core.FleetView;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace AgentBridge.App;

// The Fleet page's grid (ui.md §6.6.1 rules 10 and 11): equal-width columns filling the width, as many as FleetLayout gives for the
// page's width (the panel's, plus the page's Inset), each card in a row as tall as the row's tallest so a row's frames line up. One
// column is at most FleetLayout.SingleMax wide. WinUI has no wrapping equal-width panel.
public sealed partial class CardGrid : Panel
{
    public double Spacing { get; set; } = 12;
    public double Inset { get; set; }

    (int Columns, double Width) Fit(double width)
    {
        if (double.IsInfinity(width)) { return (1, FleetLayout.SingleMax); }
        var columns = FleetLayout.Columns(width + Inset);
        var each = Math.Max(0, (width - Spacing * (columns - 1)) / columns);
        return (columns, columns == 1 ? Math.Min(each, FleetLayout.SingleMax) : each);
    }

    protected override Size MeasureOverride(Size available)
    {
        var (columns, column) = Fit(available.Width);
        foreach (var child in Children) { child.Measure(new Size(column, double.PositiveInfinity)); }
        var height = Lay(columns, column, null);
        return new Size(double.IsInfinity(available.Width) ? column : available.Width, height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var (columns, column) = Fit(final.Width);
        Lay(columns, column, (child, at) => child.Arrange(at));
        return final;
    }

    double Lay(int columns, double column, Action<UIElement, Rect>? arrange)
    {
        var shown = Children.Where(c => c.Visibility == Visibility.Visible).ToList();
        double y = 0;
        for (var start = 0; start < shown.Count; start += columns)
        {
            var row = shown.Skip(start).Take(columns).ToList();
            var tallest = row.Max(c => c.DesiredSize.Height);
            for (var i = 0; i < row.Count; i++) { arrange?.Invoke(row[i], new Rect(i * (column + Spacing), y, column, tallest)); }
            y += tallest + Spacing;
        }
        return shown.Count == 0 ? 0 : y - Spacing;
    }
}