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
    public StackPanel BeforeList { get; } = new() { Spacing = 8 };
    public Func<object, UIElement>? RowFactory { get; set; }
    public Action? BeforeDraw { get; set; }
    public void ResetPage() => page = 0;

    public SettingsListView()
    {
        scroll.Content = rows;
        var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { previous, position, next } };
        section.Content = new StackPanel { Spacing = 8, Children = { BeforeList, scroll, navigation } };
        Content = section;
        section.Expanding += (_, _) => Draw();
        section.Collapsed += (_, _) => Draw();
        previous.Click += (_, _) => { if (page > 0) { page--; Draw(); } };
        next.Click += (_, _) => { if ((page + 1) * PageSize < values.Count) { page++; Draw(); } };
        Draw();
    }

    void ReadRows()
    {
        values = ItemsSource?.Cast<object>().ToArray() ?? [];
        page = Math.Min(page, Math.Max(0, (values.Count - 1) / PageSize));
        Draw();
    }

    void DrawHeader()
    {
        section.Header = new TextBlock { Text = $"{Title}: {summary ?? $"{values.Count} items"}", TextWrapping = TextWrapping.Wrap, MaxLines = 3 };
        AutomationProperties.SetName(previous, $"Previous page of {Title}");
        AutomationProperties.SetName(next, $"Next page of {Title}");
    }

    void Draw()
    {
        DrawHeader();
        rows.ItemsSource = null;
        rows.Items.Clear();
        BeforeDraw?.Invoke();
        if (section.IsExpanded)
        {
            rows.ItemTemplate = ItemTemplate;
            var slice = values.Skip(page * PageSize).Take(PageSize);
            if (RowFactory is { } build) { foreach (var value in slice) { rows.Items.Add(build(value)); } }
            else { rows.ItemsSource = slice.ToArray(); }
        }
        previous.IsEnabled = page > 0;
        next.IsEnabled = (page + 1) * PageSize < values.Count;
        position.Text = values.Count == 0 ? "No items" : $"{page * PageSize + 1}-{Math.Min((page + 1) * PageSize, values.Count)} of {values.Count}";
        AutomationProperties.SetName(position, position.Text);
        scroll.ChangeView(null, 0, null, true);
    }
}
