using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// A picker whose Disabled entries are listed but cannot be picked, and whose reasons (Choice.Why)
// a screen reader says too: Launch's machines offline or unable to launch (ui.md §6.15 rule 2).
public sealed partial class ChoiceBox : ComboBox
{
    public ChoiceBox() => DefaultStyleKey = typeof(ComboBox);

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is not ComboBoxItem entry || item is not Choice choice) { return; }
        entry.IsEnabled = !choice.Disabled;
        AutomationProperties.SetName(entry, choice.Why is { } why ? $"{choice.Label}, {why}" : choice.Label);
    }
}
