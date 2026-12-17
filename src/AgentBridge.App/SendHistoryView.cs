using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// Settings > Agent send history (#5413). One line per sender to receiver pair on this PC: counts per outcome, first and last seen.
// Read only, from the host beside the app (SendHistoryModel); it never shows message text.
public sealed class SendHistoryView : UserControl
{
    readonly StackPanel rows = new() { Spacing = 4 };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    readonly Button refresh = new() { Content = "Refresh" };
    SettingsViewModel? viewModel;
    bool working;

    public SendHistoryView()
    {
        AutomationProperties.SetName(refresh, "Refresh agent send history");
        var panel = new StackPanel { Spacing = 8 };
        var heading = new TextBlock { Text = "Agent send history", Style = (Style)Application.Current.Resources["AbTypeRow"] };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Who sent to whom from this PC and how each send ended. Message text is never kept." };
        foreach (var element in new UIElement[] { heading, note, refresh, status, rows }) { panel.Children.Add(element); }
        Content = panel;
        refresh.Click += (_, _) => Opened();
    }

    public void Attach(SettingsViewModel? model)
    {
        viewModel = model;
        Draw();
    }

    public async void Opened()
    {
        if (working || viewModel is not { } vm) { return; }
        working = true;
        Draw();
        try { await vm.SendHistory.RefreshAsync(); }
        finally { working = false; Draw(); }
    }

    void Draw()
    {
        refresh.IsEnabled = viewModel is not null;
        AutomationProperties.SetItemStatus(refresh, working ? "Reading the send history..." : "");
        var model = viewModel?.SendHistory;
        rows.Children.Clear();
        status.Text = model is null ? "" : working ? "Reading the send history…"
            : model.Notice ?? (!model.Read ? "" : model.Pairs.Count == 0 ? "No agent sends on this PC yet."
                : $"{model.Pairs.Count} sender-receiver pair{(model.Pairs.Count == 1 ? "" : "s")}.");
        ReceiptMarkView.SetAnnouncement(status, status.Text);
        if (model is null) { return; }
        foreach (var pair in model.Pairs)
        {
            rows.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                Text = $"{pair.Summary}. First {pair.First.LocalDateTime:g}, last {pair.Last.LocalDateTime:g}",
            });
        }
    }
}
