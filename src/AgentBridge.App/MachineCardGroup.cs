using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// A Fleet card (ui.md §6.6.1 rule 15): a group named for its machine, with the card's controls inside it. A panel is not in the
// UI Automation tree on its own (as AgentOfferGroup), so without this a screen reader would meet the controls and no machine.
public sealed partial class MachineCardGroup : Grid
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed partial class Peer(MachineCardGroup owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(MachineCardGroup);
    }
}
