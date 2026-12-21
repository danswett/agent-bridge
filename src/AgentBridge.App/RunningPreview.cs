using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace AgentBridge.App;

// A Fleet card's Running rows and Show all (ui.md §6.6.1 rule 14): a background refresh never changes its height, so the cards below stay
// put. While the preview is open it holds room for Slots rows (its five and Show all) at the tallest row drawn, so going from one session
// to five does not grow it; it never shrinks. Only the person's own disclosure or Show all (a new Epoch or Slots) or a new width lets it
// take its natural height again.
public sealed partial class RunningPreview : StackPanel
{
    public static readonly DependencyProperty EpochProperty = DependencyProperty.Register(nameof(Epoch), typeof(int), typeof(RunningPreview),
        new PropertyMetadata(0, (d, _) => ((RunningPreview)d).Release()));

    public static readonly DependencyProperty SlotsProperty = DependencyProperty.Register(nameof(Slots), typeof(int), typeof(RunningPreview),
        new PropertyMetadata(0, (d, _) => ((RunningPreview)d).Release()));

    // A row is a 44 px touch target at least (rule 15), so a preview with no rows drawn yet still holds that much a slot.
    const double RowFloor = 44;

    double held, row = RowFloor, width = double.NaN;

    public int Epoch { get => (int)GetValue(EpochProperty); set => SetValue(EpochProperty, value); }

    public int Slots { get => (int)GetValue(SlotsProperty); set => SetValue(SlotsProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var natural = base.MeasureOverride(availableSize);
        if (availableSize.Width != width) { width = availableSize.Width; held = 0; row = RowFloor; }
        foreach (var child in Children)
        {
            if (child is ItemsControl { ItemsPanelRoot: { } panel })
            {
                foreach (var item in panel.Children) { row = Math.Max(row, item.DesiredSize.Height); }
            }
        }
        var slots = Slots;
        var reserve = slots > 0 ? slots * row + Spacing : 0;
        held = Math.Max(held, Math.Max(natural.Height, reserve));
        return new Size(natural.Width, held);
    }

    void Release()
    {
        held = 0;
        InvalidateMeasure();
    }
}