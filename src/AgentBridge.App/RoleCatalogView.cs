using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// Settings > Role catalog (#6862 N8b): pick a role class, edit its definition as JSON, add or remove a class, then Save; the host checks
// and writes the whole catalog for the person, and its refusal is shown here (RoleCatalogModel).
public sealed class RoleCatalogView : UserControl
{
    readonly ComboBox classes = new() { Header = "Role class", MinWidth = 240 };
    readonly TextBox editor = new()
    {
        Header = "Definition: kind, agent, models, handover and brief", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        MinHeight = 160, MaxHeight = 400, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
    };
    readonly TextBox name = new() { PlaceholderText = "New role class, for example reviewer", MaxLength = 64 };
    // A class name typed and not yet added (#7004): a quit would lose it.
    internal bool HasDraft => name.Text.Length > 0;
    readonly Button add = new() { Content = "Add class" }, remove = new() { Content = "Remove class" }, save = new() { Content = "Save role catalog" }, reload = new() { Content = "Reload" };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    SettingsViewModel? viewModel;
    bool drawing, working;

    public RoleCatalogView()
    {
        var heading = new TextBlock { Text = "Role catalog", Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        AutomationProperties.SetName(name, "New role class name");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "What each role class launches with and the brief it is given. Only you can change it here; an agent cannot. The host checks the whole catalog before saving." };
        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                heading, note, classes, editor,
                new WrapRow { Spacing = 8, Children = { name, add, remove } },
                new WrapRow { Spacing = 8, Children = { save, reload } },
                status,
            },
        };
        classes.SelectionChanged += (_, _) => { if (!drawing && Model is { } m) { m.Select(classes.SelectedItem as string); Draw(); } };
        editor.TextChanged += (_, _) => { if (!drawing && Model is { Selected: { } s } m) { m.Edit(s, editor.Text); } };
        add.Click += (_, _) => { if (Model?.Add(name.Text.Trim()) == true) { name.Text = ""; } Draw(); };
        remove.Click += (_, _) => { if (Model is { Selected: { } s } m) { m.Remove(s); } Draw(); };
        save.Click += async (_, _) => await RunAsync(m => m.SaveAsync());
        reload.Click += async (_, _) => await RunAsync(m => m.RefreshAsync());
    }

    RoleCatalogModel? Model => viewModel?.RoleCatalog;

    public void Attach(SettingsViewModel? model)
    {
        viewModel = model;
        Draw();
    }

    public async void Opened() => await RunAsync(m => m.RefreshAsync());

    async Task RunAsync(Func<RoleCatalogModel, Task> act)
    {
        if (working || Model is not { } m || viewModel?.HostRunning != true) { Draw(); return; }
        working = true; Draw();
        try { await act(m); }
        finally { working = false; Draw(); }
    }

    void Draw()
    {
        var model = Model;
        Visibility = model is { Available: true } && viewModel!.HostRunning ? Visibility.Visible : Visibility.Collapsed;
        if (model is null) { return; }
        drawing = true;
        try
        {
            classes.ItemsSource = model.Names;
            classes.SelectedItem = model.Selected;
            editor.Text = model.Selected is { } s ? model.TextOf(s) : "";
            editor.IsEnabled = remove.IsEnabled = !working && model.Selected is not null;
            add.IsEnabled = save.IsEnabled = reload.IsEnabled = !working;
            var text = working ? "Working…" : model.Notice ?? (model.Names.Count == 0 ? "No role classes yet." : "");
            if (status.Text != text)
            {
                status.Text = text;
                FrameworkElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
        }
        finally { drawing = false; }
    }
}
