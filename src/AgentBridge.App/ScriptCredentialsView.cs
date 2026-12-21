using AgentBridge.App.Core;
using AgentBridge.Local;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// Settings > Script credentials (HA retirement row 1). Names, scope, expiry and last use per script; Add, Rotate, Revoke and the launch tick,
// each behind a confirmation dialog, then the host's own confirmation (ScriptCredentialsModel). It never shows or copies a secret.
public sealed class ScriptCredentialsView : UserControl
{
    readonly SettingsListView list = new() { Title = "Script credentials" };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    readonly TextBox name = new() { PlaceholderText = "Script name, for example pump-wake", MaxLength = 64 };
    // A name typed and not yet added (#7004): a quit would lose it.
    internal bool HasDraft => name.Text.Length > 0;
    readonly Button add = new() { Content = "Add script credential" };
    readonly List<Button> actionButtons = [];
    readonly List<(ScriptCredentialRow Row, TextBlock Text)> rowTexts = [];
    SettingsViewModel? viewModel;
    string? drawnKey;
    bool working;

    public ScriptCredentialsView()
    {
        AutomationProperties.SetName(name, "New script credential name");
        AutomationProperties.SetName(add, "Add script credential");
        AutomationProperties.SetHeadingLevel(list, AutomationHeadingLevel.Level2);
        foreach (var element in new UIElement[] { name, add, status }) { list.BeforeList.Children.Add(element); }
        list.RowFactory = value => Row((ScriptCredentialRow)value);
        list.BeforeDraw = () => { actionButtons.Clear(); rowTexts.Clear(); };
        Content = list;
        // A keystroke only decides whether Add is enabled; redrawing the rows here would drop keyboard focus from a row button.
        name.TextChanged += (_, _) => add.IsEnabled = Idle && ScriptCredentialsModel.ValidName(name.Text.Trim());
        add.Click += async (_, _) => await PressAsync(HostOps.ScriptAdd, name.Text.Trim(), then: () => name.Text = "");
    }

    public void Attach(SettingsViewModel? model)
    {
        if (viewModel is { } old) { old.PropertyChanged -= Changed; }
        viewModel = model;
        if (viewModel is { } vm) { vm.PropertyChanged += Changed; }
        Draw();
    }

    public async void Opened() { if (viewModel is { } vm) { await vm.ScriptCredentials.RefreshAsync(); Draw(); } }

    void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => DispatcherQueue.TryEnqueueGuarded(Draw);

    bool Idle => !working && viewModel?.Busy == false;

    void Draw()
    {
        var model = viewModel?.ScriptCredentials;
        Visibility = model is { Available: true } && viewModel!.HostRunning ? Visibility.Visible : Visibility.Collapsed;
        if (model is null) { return; }
        var idle = Idle;
        add.IsEnabled = idle && ScriptCredentialsModel.ValidName(name.Text.Trim());
        status.Text = model.Notice ?? (model.Rows.Count == 0 ? "No script credentials on this PC." : "");
        var now = DateTimeOffset.Now;
        // The rows are rebuilt only when the list changed; otherwise the buttons keep their place (and keyboard focus) and only their
        // enabled state and time-dependent warnings are refreshed in place.
        if (model.RowsKey == drawnKey)
        {
            foreach (var (row, text) in rowTexts) { text.Text = RowText(row, now); }
            foreach (var button in actionButtons) { button.IsEnabled = idle; }
            return;
        }
        drawnKey = model.RowsKey;
        list.ItemsSource = model.Rows;
    }

    UIElement Row(ScriptCredentialRow row)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Text = RowText(row, DateTimeOffset.Now) };
        rowTexts.Add((row, text));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(Button($"Rotate {row.Name}", "Rotate", Idle, () => PressAsync(HostOps.ScriptAdd, row.Name)));
        buttons.Children.Add(Button($"Revoke {row.Name}", "Revoke", Idle, () => PressAsync(HostOps.ScriptRevoke, row.Name)));
        buttons.Children.Add(Button($"{(row.FleetLaunch ? "Stop" : "Allow")} launching for {row.Name}", row.FleetLaunch ? "Stop launching" : "Allow launching", Idle,
            () => PressAsync(row.FleetLaunch ? HostOps.ScriptRevokeFleet : HostOps.ScriptGrantFleet, row.Name)));
        return new StackPanel { Spacing = 4, Children = { text, buttons } };
    }

    static string RowText(ScriptCredentialRow row, DateTimeOffset now) =>
        $"{row.Name}: {row.Scope}, {row.Live} live, expires {row.ExpiresAt.LocalDateTime:g}, "
        + (row.LastUse is { } used ? $"last used {used.LocalDateTime:g} (since this host started)" : "not used since this host started")
        + (row.FleetLaunch ? ", may launch worker sessions" : "")
        + (row.ExpiryNote(now) is { } note ? $". Warning: {note}" : "");

    Button Button(string automationName, string label, bool enabled, Func<Task> press)
    {
        var button = new Button { Content = label, IsEnabled = enabled };
        AutomationProperties.SetName(button, automationName);
        button.Click += async (_, _) => await press();
        actionButtons.Add(button);
        return button;
    }

    async Task PressAsync(string op, string script, Action? then = null)
    {
        if (working || viewModel is not { } vm || XamlRoot is null || !ScriptCredentialsModel.ValidName(script)) { return; }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Confirm", PrimaryButtonText = "Confirm", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock { Text = vm.ScriptCredentials.ConsentFor(op, script), TextWrapping = TextWrapping.Wrap },
        };
        AutomationProperties.SetName(dialog, "Person confirmation: script credential");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) { return; }
        working = true; Draw();
        try
        {
            var model = vm.ScriptCredentials;
            if (op == HostOps.ScriptAdd) { await model.AddAsync(script); }
            else if (op == HostOps.ScriptRevoke) { await model.RevokeAsync(script); }
            else { await model.SetLaunchAsync(script, op == HostOps.ScriptGrantFleet); }
            if (model.Notice is null) { then?.Invoke(); }
        }
        finally { working = false; Draw(); }
    }
}
