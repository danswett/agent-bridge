using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// A Fleet tile and its sections (ui.md §6.6.1 rule 15). A panel is not in the UI Automation tree on
// its own, so without these a screen reader would meet the words and buttons with no tile or section
// around them. The tile is a region named by its machine; each section is a group named in XAML.
public sealed partial class FleetTile : Grid
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed partial class Peer(FleetTile owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(FleetTile);
    }
}

public sealed partial class FleetSection : StackPanel
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed partial class Peer(FleetSection owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(FleetSection);
    }
}
