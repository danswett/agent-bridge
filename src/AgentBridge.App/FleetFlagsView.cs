using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// Settings > Fleet flags (#6873 slice 2): the owner's fleet-wide messaging and relay switches, set through this machine's host, and each
// host's own read beneath them (FleetFlagsModel). The switches start from what this host reads, so an unreadable record shows off.
public sealed class FleetFlagsView : UserControl
{
    readonly ToggleSwitch messaging = new() { Header = "Fleet messaging" };
    readonly ToggleSwitch relay = new() { Header = "Fleet messaging through the relay (to another machine)" };
    readonly Button apply = new() { Content = "Set on every host" };
    readonly Button refresh = new() { Content = "Refresh" };
    readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    readonly TextBlock rows = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    SettingsViewModel? viewModel;
    bool working;

    public FleetFlagsView()
    {
        var heading = new TextBlock { Text = "Fleet flags", Style = (Style)Application.Current.Resources["AbSectionTitle"] };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        var note = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Off stops agent messaging on every host signed in to your account; relay off stops only sends to another machine. "
                + "On never lifts a kill. Each line below is what that host says it reads now; a host that cannot read its record is off.",
        };
        Content = new StackPanel { Spacing = 8, Children = { heading, note, messaging, relay, apply, notice, refresh, rows } };
        apply.Click += async (_, _) =>
        {
            if (working || viewModel is not { } vm) { return; }
            working = true;
            Draw(reset: false);
            try { await vm.FleetFlags.SetAsync(messaging.IsOn, relay.IsOn); }
            finally { working = false; Draw(reset: false); }
            FrameworkElementAutomationPeer.CreatePeerForElement(notice)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        };
        refresh.Click += (_, _) => Draw(reset: true);
        // Hosts' rows follow their hellos and connections while shown (#7700: on the model's change, never a timer); the switches keep
        // an unset choice. Shown again, it draws what is current at once.
        Loaded += (_, _) => { Follow(true); Draw(reset: false); };
        Unloaded += (_, _) => Follow(false);
    }

    public void Attach(SettingsViewModel? model)
    {
        Follow(false);
        viewModel = model;
        Follow(IsLoaded);
        Draw(reset: true);
    }

    bool following;

    void Follow(bool on)
    {
        if (on == following || viewModel?.FleetFlags is not { } model) { return; }
        following = on;
        if (on) { model.Changed += Redraw; } else { model.Changed -= Redraw; }
    }

    void Redraw() => Draw(reset: false);

    public void Opened() => Draw(reset: true);

    // reset: the switches go back to what this host reads now (on opening and on Refresh), dropping an unset choice.
    void Draw(bool reset)
    {
        var model = viewModel?.FleetFlags;
        var here = model?.Here;
        Visibility = here is null ? Visibility.Collapsed : Visibility.Visible;
        if (model is null || here is null) { return; }
        if (reset) { (messaging.IsOn, relay.IsOn) = (here.MessagingOn, here.RelayOn); }
        apply.IsEnabled = messaging.IsEnabled = relay.IsEnabled = !working;
        notice.Text = working ? "Setting…" : model.Notice ?? "";
        rows.Text = string.Join(Environment.NewLine, model.Rows);
    }
}
