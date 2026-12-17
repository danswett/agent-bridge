using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Text;

namespace AgentBridge.App;

// Settings > Agent send history (#5413). One line per sender to receiver pair on this PC: counts per outcome, first and last seen.
// Read only, from the host beside the app (SendHistoryModel); it never shows message text.
public sealed class SendHistoryView : UserControl
{
    readonly SettingsListView list;
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    readonly Button refresh = new() { Content = "Refresh" };
    readonly TextBox sender = new() { Header = "Sender", PlaceholderText = "Filter by session or machine name" };
    readonly TextBox receiver = new() { Header = "Receiver", PlaceholderText = "Filter by session or machine name" };
    readonly CheckBox refused = new() { Content = "Refused only" };
    SettingsViewModel? viewModel;
    Func<string?, string>? nameFor;
    bool namesPrepared;
    bool working;

    public SendHistoryView()
    {
        AutomationProperties.SetName(refresh, "Refresh agent send history");
        list = new SettingsListView { Title = "Agent send history", RowFactory = value => Row((SendHistoryPair)value) };
        list.UpdateRow = (element, value) => UpdateRow((TextBlock)element, (SendHistoryPair)value);
        list.BeforeDraw = () =>
        {
            if (!namesPrepared) { nameFor = viewModel?.SendHistory.SnapshotNames(); }
            namesPrepared = false;
        };
        AutomationProperties.SetHeadingLevel(list, AutomationHeadingLevel.Level2);
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Last 24 hours on this PC. Send attempts and refusals are audit outcome counts, not unique messages. Message text is never kept." };
        foreach (var element in new UIElement[] { note, refresh, status, sender, receiver, refused }) { list.BeforeList.Children.Add(element); }
        Content = list;
        refresh.Click += (_, _) => Opened();
        sender.TextChanged += (_, _) => Draw(resetPage: true);
        receiver.TextChanged += (_, _) => Draw(resetPage: true);
        refused.Checked += (_, _) => Draw(resetPage: true);
        refused.Unchecked += (_, _) => Draw(resetPage: true);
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

    void Draw(bool resetPage = false)
    {
        if (resetPage) { list.ResetPage(); }
        refresh.IsEnabled = viewModel is not null;
        AutomationProperties.SetItemStatus(refresh, working ? "Reading the send history..." : "");
        var model = viewModel?.SendHistory;
        status.Text = model is null ? "" : working ? "Reading the send history…"
            : model.Notice ?? (!model.Read ? "" : model.Pairs.Count == 0 ? "No agent sends on this PC in the last 24h."
                : model.Summary);
        list.Summary = !working && model is { Read: true, Notice: null or SendHistoryModel.Incomplete } ? $"{model.Summary}{(model.Notice is null ? "" : $". {model.Notice}")}" : status.Text;
        ReceiptMarkView.SetAnnouncement(list.HeaderText, status.Text);
        nameFor = model?.SnapshotNames();
        namesPrepared = true;
        list.ItemsSource = model?.Pairs.Where(p => (refused.IsChecked != true || p.Count("refused") > 0)
            && Matches(p.Principal, sender.Text) && Matches(p.Target, receiver.Text)).ToArray();
    }

    bool Matches(string? identity, string filter) => filter.Trim().Length == 0
        || nameFor!(identity).Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase);

    UIElement Row(SendHistoryPair pair)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
        };
        UpdateRow(text, pair);
        return text;
    }

    void UpdateRow(TextBlock text, SendHistoryPair pair)
    {
        text.FontWeight = pair.Count("refused") > 0 ? FontWeights.Bold : FontWeights.Normal;
        text.Text = $"{(pair.Count("refused") > 0 ? "REFUSED - " : "")}{nameFor!(pair.Principal)} to {nameFor(pair.Target)}: "
            + $"{string.Join(", ", pair.Counts.Select(c => $"{c.Key} {c.Value}"))}. First {pair.First.LocalDateTime:g}, last {pair.Last.LocalDateTime:g}";
        ToolTipService.SetToolTip(text, $"{pair.Principal} to {pair.Target ?? "(target not recorded)"}");
    }
}
