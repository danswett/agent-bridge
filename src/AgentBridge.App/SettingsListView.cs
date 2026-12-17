using System.Collections;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// Bound both materialization and layout: a ScrollViewer alone still creates every row.
public sealed class SettingsListView : UserControl
{
    const int PageSize = 25;
    readonly Expander section = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly ItemsControl rows = new();
    readonly ScrollViewer scroll = new() { MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly Button previous = new() { Content = "Previous" };
    readonly Button next = new() { Content = "Next" };
    readonly TextBlock position = new();
    IReadOnlyList<object> values = [];
    int page;
    bool resetScroll;
    string? summary;

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(SettingsListView),
        new PropertyMetadata(null, (d, _) => ((SettingsListView)d).ReadRows()));
    public static readonly DependencyProperty ItemTemplateProperty = DependencyProperty.Register(nameof(ItemTemplate), typeof(DataTemplate), typeof(SettingsListView),
        new PropertyMetadata(null, (d, _) => ((SettingsListView)d).Draw()));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(SettingsListView),
        new PropertyMetadata("Items", (d, _) => ((SettingsListView)d).Draw()));
    public IEnumerable? ItemsSource { get => (IEnumerable?)GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public DataTemplate? ItemTemplate { get => (DataTemplate?)GetValue(ItemTemplateProperty); set => SetValue(ItemTemplateProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Summary { get => summary; set { summary = value; DrawHeader(); } }
    public TextBlock HeaderText { get; } = new() { TextWrapping = TextWrapping.Wrap, MaxLines = 3 };
    public StackPanel BeforeList { get; } = new() { Spacing = 8 };
    public Func<object, UIElement>? RowFactory { get; set; }
    public Action<UIElement, object>? UpdateRow { get; set; }
    public Action? BeforeDraw { get; set; }
    public void ResetPage() { page = 0; resetScroll = true; }

    public SettingsListView()
    {
        scroll.Content = rows;
        section.Header = HeaderText;
        var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { previous, position, next } };
        section.Content = new StackPanel { Spacing = 8, Children = { BeforeList, scroll, navigation } };
        Content = section;
        section.Expanding += (_, _) => Draw(resetViewport: true);
        section.Collapsed += (_, _) => Draw();
        previous.Click += (_, _) => { if (page > 0) { page--; Draw(resetViewport: true); } };
        next.Click += (_, _) => { if ((page + 1) * PageSize < values.Count) { page++; Draw(resetViewport: true); } };
        Draw();
    }

    void ReadRows()
    {
        values = ItemsSource?.Cast<object>().ToArray() ?? [];
        var oldPage = page;
        page = Math.Min(page, Math.Max(0, (values.Count - 1) / PageSize));
        Draw(resetViewport: page != oldPage);
    }

    void DrawHeader()
    {
        HeaderText.Text = $"{Title}: {summary ?? $"{values.Count} items"}";
        AutomationProperties.SetName(previous, $"Previous page of {Title}");
        AutomationProperties.SetName(next, $"Next page of {Title}");
    }

    void Draw(bool resetViewport = false)
    {
        DrawHeader();
        BeforeDraw?.Invoke();
        rows.ItemTemplate = ItemTemplate;
        var slice = section.IsExpanded ? values.Skip(page * PageSize).Take(PageSize).ToArray() : [];
        // Avoid an empty/reset notification on same-page refreshes: it discards the viewport and row focus.
        for (var i = 0; i < slice.Length; i++)
        {
            if (RowFactory is not null && UpdateRow is { } update && i < rows.Items.Count)
            {
                update((UIElement)rows.Items[i], slice[i]);
                continue;
            }
            var value = RowFactory is { } build ? build(slice[i]) : slice[i];
            if (i == rows.Items.Count) { rows.Items.Add(value); }
            else if (!Equals(rows.Items[i], value)) { rows.Items[i] = value; }
        }
        while (rows.Items.Count > slice.Length) { rows.Items.RemoveAt(rows.Items.Count - 1); }
        previous.IsEnabled = page > 0;
        next.IsEnabled = (page + 1) * PageSize < values.Count;
        position.Text = values.Count == 0 ? "No items" : $"{page * PageSize + 1}-{Math.Min((page + 1) * PageSize, values.Count)} of {values.Count}";
        AutomationProperties.SetName(position, position.Text);
        if (resetViewport || resetScroll) { scroll.ChangeView(null, 0, null, true); }
        resetScroll = false;
    }
}
