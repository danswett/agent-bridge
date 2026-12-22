using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// A Fleet card's sections (ui.md §6.6.1 rule 15). A panel is not in the UI Automation tree on its own, so
// without this a screen reader would meet the words and buttons with no section around them; each is a group named in XAML.
public sealed partial class FleetSection : StackPanel
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed partial class Peer(FleetSection owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(FleetSection);
    }
}
