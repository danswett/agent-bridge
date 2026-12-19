using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace AgentBridge.App;

// A Fleet card's Running rows and Show all (ui.md §6.6.1 rule 14): a background refresh never shrinks it, so the cards below stay
// put; only the person's own disclosure or Show all (a new Epoch) or a new width lets it take its natural height again.
public sealed partial class RunningPreview : StackPanel
{
    public static readonly DependencyProperty EpochProperty = DependencyProperty.Register(nameof(Epoch), typeof(int), typeof(RunningPreview),
        new PropertyMetadata(0, (d, _) => ((RunningPreview)d).Release()));

    double held, width = double.NaN;

    public int Epoch { get => (int)GetValue(EpochProperty); set => SetValue(EpochProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var natural = base.MeasureOverride(availableSize);
        if (availableSize.Width != width) { width = availableSize.Width; held = 0; }
        held = Math.Max(held, natural.Height);
        return new Size(natural.Width, held);
    }

    void Release()
    {
        held = 0;
        InvalidateMeasure();
    }
}
