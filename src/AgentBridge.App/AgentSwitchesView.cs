using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// Settings > Agents on every host (Phase 1, #6382; AgentSwitchesModel): the agent switches, the Chief's role and an optional role
// catalog, set on every machine this app reaches in one press, with each machine's own answer beneath.
public sealed class AgentSwitchesView : UserControl
{
    readonly ToggleSwitch enabled = new() { Header = "Agents on", IsOn = true };
    readonly ToggleSwitch launch = new() { Header = "Agents may launch sessions", IsOn = true };
    readonly ToggleSwitch allowAll = new() { Header = "Allow-all launches", IsOn = true };
    readonly ToggleSwitch endWhenIdle = new() { Header = "End launched sessions when idle", IsOn = true };
    readonly TextBox chief = new() { Header = "Chief role (empty: none)", Text = "chief", MaxLength = 64 };
    readonly TextBox roles = new()
    {
        Header = "Role catalog, JSON (empty: leave it as it is on each host)", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        MaxLength = AgentSwitchesModel.MaxRoles, MinHeight = 96,
    };
    readonly Button apply = new() { Content = "Set on every host" };
    readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    readonly TextBlock rows = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    SettingsViewModel? viewModel;

    public AgentSwitchesView()
    {
        var heading = new TextBlock { Text = "Agents on every host", Style = (Style)Application.Current.Resources["AbSectionTitle"] };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        AutomationProperties.SetLiveSetting(rows, AutomationLiveSetting.Polite);
        var note = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Sets these on every machine connected now, this one included. A machine with agents.restrictions on keeps its own. "
                + "Each line below is that machine's own answer.",
        };
        Content = new StackPanel { Spacing = 8, Children = { heading, note, enabled, launch, allowAll, endWhenIdle, chief, roles, apply, notice, rows } };
        apply.Click += async (_, _) =>
        {
            if (viewModel?.AgentSwitches is not { Working: false } model) { return; }
            apply.IsEnabled = false;
            notice.Text = "Setting…";
            try { await model.SetAsync(enabled.IsOn, launch.IsOn, allowAll.IsOn, endWhenIdle.IsOn, chief.Text, roles.Text); }
            finally { apply.IsEnabled = true; }
            notice.Text = model.Notice ?? "";
            rows.Text = string.Join(Environment.NewLine, model.Rows);
            FrameworkElementAutomationPeer.CreatePeerForElement(rows)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        };
    }

    public void Attach(SettingsViewModel? model) => viewModel = model;
}
