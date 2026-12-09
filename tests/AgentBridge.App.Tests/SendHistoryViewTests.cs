using System.Reflection;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Usage;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

public sealed class SendHistoryViewTests
{
    static readonly Lazy<Assembly> Probe = new(CompileView);
    static readonly InstallLayout Layout = new(Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "send-history-demo"), "demo");

    [Fact]
    public async Task A_thousand_pairs_start_collapsed_and_expand_to_one_bounded_page()
    {
        var commands = new HoldingCommands();
        var view = CreateView(new SendHistoryModel(commands, Layout));
        var pending = Open(view);
        CompletePairs(commands, 1000, i => new
        {
            principal = $"sender-{i}", target = "lead", counts = new { attempted = 1, refused = 1 },
            first = DateTimeOffset.UnixEpoch.AddMinutes(i), last = DateTimeOffset.UnixEpoch.AddMinutes(i),
        });
        await pending;

        var list = Property<object>(view, "Content");
        Assert.Equal("SettingsListView", list.GetType().Name);
        var section = Field(list, "section");
        Assert.False(Property<bool>(section, "IsExpanded"));
        Assert.Empty(Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items"));
        section.GetType().GetProperty("IsExpanded")!.SetValue(section, true);
        var rows = Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items");
        Assert.Equal(25, rows.Cast<object>().Count());
        Assert.InRange(Property<double>(Field(list, "scroll"), "MaxHeight"), 1, 360);
        Assert.Contains("999", Property<string>(rows.Cast<object>().First(), "ToolTip"));
        Assert.Contains("1000 pairs, 1000 send attempts, 1000 refusals", Property<string>(Field(view, "status"), "Text"));
        Click(Field(list, "next"));
        Assert.Equal(25, rows.Cast<object>().Count());
        Assert.Contains("974", Property<string>(rows.Cast<object>().First(), "ToolTip"));
        Click(Field(list, "previous"));
        Assert.Contains("999", Property<string>(rows.Cast<object>().First(), "ToolTip"));
        section.GetType().GetProperty("IsExpanded")!.SetValue(section, false);
        Assert.Empty(rows.Cast<object>());
    }

    [Fact]
    public async Task Named_filters_combine_with_refused_only_and_reset_the_page_without_reading_again()
    {
        var commands = new HoldingCommands();
        var rosterReads = 0;
        var model = new SendHistoryModel(commands, Layout)
        {
            Roster = () => { rosterReads++; return [new("m", "12345678-1234-1234-1234-123456789abc", "Chief", "Build PC")]; },
        };
        var view = CreateView(model);
        var pending = Open(view);
        CompletePairs(commands, 26, i => new
        {
            principal = "script:m/dispatcher", target = "m/agent_bridge_1234567812341234", counts = i == 0 ? new { attempted = 1, refused = 1 } : new { attempted = 1, refused = 0 },
            first = DateTimeOffset.UnixEpoch.AddMinutes(i), last = DateTimeOffset.UnixEpoch.AddMinutes(i),
        });
        await pending;
        var list = Property<object>(view, "Content");
        Property<object>(list, "Content").GetType().GetProperty("IsExpanded")!.SetValue(Property<object>(list, "Content"), true);
        Click(Field(list, "next"));
        Assert.Single(Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items").Cast<object>());
        rosterReads = 0;
        Field(view, "sender").GetType().GetProperty("Text")!.SetValue(Field(view, "sender"), "dispatcher");
        Field(view, "receiver").GetType().GetProperty("Text")!.SetValue(Field(view, "receiver"), "BUILD pc");
        Assert.Equal(2, rosterReads);
        Assert.Equal(25, Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items").Cast<object>().Count());
        var scroll = Field(list, "scroll");
        scroll.GetType().GetMethod("ChangeView")!.Invoke(scroll, [null, 120d, null, true]);
        Field(view, "refused").GetType().GetProperty("IsChecked")!.SetValue(Field(view, "refused"), true);
        Assert.Equal(0d, Property<double>(scroll, "VerticalOffset"));
        var row = Assert.Single(Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items").Cast<object>());
        Assert.Contains("REFUSED - Script dispatcher on Build PC to Chief on Build PC", Property<string>(row, "Text"));
        Assert.DoesNotContain("script:m", Property<string>(row, "Text"));
        Assert.DoesNotContain("agent_bridge_", Property<string>(row, "Text"));
        Assert.Equal(700, Property<int>(row, "FontWeight"));
        Field(view, "receiver").GetType().GetProperty("Text")!.SetValue(Field(view, "receiver"), "missing");
        Assert.Empty(Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items").Cast<object>());
        Assert.Equal(1, commands.Calls);
    }

    [Fact]
    public async Task Paging_uses_one_current_roster_snapshot_for_the_whole_page()
    {
        var commands = new HoldingCommands();
        var reads = 0;
        var title = "Before rename";
        var model = new SendHistoryModel(commands, Layout)
        {
            Roster = () => { reads++; return [new("m", "session", title, "Build PC")]; },
        };
        var view = CreateView(model);
        var pending = Open(view);
        CompletePairs(commands, 26, i => new
        {
            principal = "agent:m/session", target = "m/session", counts = new { attempted = 1 },
            first = DateTimeOffset.UnixEpoch.AddMinutes(i), last = DateTimeOffset.UnixEpoch.AddMinutes(i),
        });
        await pending;
        var list = Property<object>(view, "Content");
        var section = Field(list, "section");
        section.GetType().GetProperty("IsExpanded")!.SetValue(section, true);
        reads = 0;
        title = "After rename";
        Click(Field(list, "next"));
        var row = Assert.Single(Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items").Cast<object>());
        Assert.Contains("After rename on Build PC to After rename on Build PC", Property<string>(row, "Text"));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task Refresh_updates_history_text_in_place_and_keeps_the_page_and_viewport()
    {
        var commands = new HoldingCommands();
        var title = "Before rename";
        var model = new SendHistoryModel(commands, Layout)
        {
            Roster = () => [new("m", "session", title, "Build PC")],
        };
        var view = CreateView(model);
        var pending = Open(view);
        object Pair(int i, int refusals) => new
        {
            principal = $"script:m/dispatcher-{i}", target = "m/session", counts = new { attempted = 1, refused = refusals },
            first = DateTimeOffset.UnixEpoch, last = DateTimeOffset.UnixEpoch.AddMinutes(i),
        };
        CompletePairs(commands, 26, i => Pair(i, 0));
        await pending;
        var list = Property<object>(view, "Content");
        var section = Field(list, "section");
        section.GetType().GetProperty("IsExpanded")!.SetValue(section, true);
        Click(Field(list, "next"));
        var scroll = Field(list, "scroll");
        scroll.GetType().GetMethod("ChangeView")!.Invoke(scroll, [null, 120d, null, true]);
        var rows = Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items");
        var row = Assert.Single(rows.Cast<object>());
        commands.Reset();
        title = "After rename";
        pending = Open(view);
        Assert.Same(row, Assert.Single(rows.Cast<object>()));
        CompletePairs(commands, 26, i => Pair(i, 1));
        await pending;
        Assert.Same(row, Assert.Single(rows.Cast<object>()));
        Assert.Contains("REFUSED - Script dispatcher-0 on Build PC to After rename on Build PC", Property<string>(row, "Text"));
        Assert.Equal(700, Property<int>(row, "FontWeight"));
        Assert.Equal("script:m/dispatcher-0 to m/session", Property<string>(row, "ToolTip"));
        Assert.Equal(120d, Property<double>(scroll, "VerticalOffset"));
    }

    [Fact]
    public void Other_settings_lists_page_the_original_objects_without_creating_off_page_controls()
    {
        var list = Activator.CreateInstance(Probe.Value.GetType("AgentBridge.App.SettingsListView")!)!;
        var source = Enumerable.Range(0, 26).Select(_ => new object()).ToArray();
        list.GetType().GetProperty("ItemsSource")!.SetValue(list, source);
        var section = Field(list, "section");
        section.GetType().GetProperty("IsExpanded")!.SetValue(section, true);
        var rows = Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items").Cast<object>().ToArray();
        Assert.Equal(source.Take(25), rows);
        Click(Field(list, "next"));
        Assert.Same(source[25], Assert.Single(Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items").Cast<object>()));
        list.GetType().GetProperty("ItemsSource")!.SetValue(list, source.ToArray());
        Assert.Same(source[25], Assert.Single(Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items").Cast<object>()));
        list.GetType().GetProperty("ItemsSource")!.SetValue(list, source.Take(1).ToArray());
        Assert.Same(source[0], Assert.Single(Property<System.Collections.IEnumerable>(Field(list, "rows"), "Items").Cast<object>()));
        Assert.False(Property<bool>(Field(list, "next"), "IsEnabled"));
        Assert.False(Property<bool>(Field(list, "previous"), "IsEnabled"));
    }

    [Fact]
    public void Background_rebinds_keep_the_viewport_but_navigation_expansion_and_page_clamping_reset_it()
    {
        var list = Activator.CreateInstance(Probe.Value.GetType("AgentBridge.App.SettingsListView")!)!;
        var source = Enumerable.Range(0, 60).Select(_ => new object()).ToArray();
        var items = list.GetType().GetProperty("ItemsSource")!;
        items.SetValue(list, source);
        var section = Field(list, "section");
        var expanded = section.GetType().GetProperty("IsExpanded")!;
        expanded.SetValue(section, true);
        Click(Field(list, "next"));
        var scroll = Field(list, "scroll");
        var move = scroll.GetType().GetMethod("ChangeView")!;
        move.Invoke(scroll, [null, 120d, null, true]);
        items.SetValue(list, source.ToArray());
        Assert.Equal(120d, Property<double>(scroll, "VerticalOffset"));
        Click(Field(list, "next"));
        Assert.Equal(0d, Property<double>(scroll, "VerticalOffset"));
        move.Invoke(scroll, [null, 120d, null, true]);
        Click(Field(list, "previous"));
        Assert.Equal(0d, Property<double>(scroll, "VerticalOffset"));
        move.Invoke(scroll, [null, 120d, null, true]);
        items.SetValue(list, source.Take(1).ToArray());
        Assert.Equal(0d, Property<double>(scroll, "VerticalOffset"));
        move.Invoke(scroll, [null, 120d, null, true]);
        expanded.SetValue(section, false);
        expanded.SetValue(section, true);
        Assert.Equal(0d, Property<double>(scroll, "VerticalOffset"));
    }

    [Fact]
    public void Settings_reads_send_history_from_the_managers_data_root()
    {
        var environment = (IReadOnlyDictionary<string, string>?)Probe.Value.GetType("SettingsProbe")!
            .GetMethod("EnvironmentFor")!.Invoke(null, [Layout]);

        Assert.NotNull(environment);
        Assert.Equal(Layout.DataRoot, environment["AGENT_BRIDGE_PROFILE_ROOT"]);
    }

    [Fact]
    public async Task Refresh_keeps_keyboard_focus_exposes_busy_and_ignores_repeated_presses()
    {
        var commands = new HoldingCommands();
        var view = CreateView(new SendHistoryModel(commands, Layout));
        var button = Field(view, "refresh");
        button.GetType().GetProperty("Focused")!.SetValue(button, true);

        var first = Open(view);
        Assert.True(Property<bool>(button, "IsEnabled"));
        Assert.True(Property<bool>(button, "Focused"));
        Assert.NotEmpty(Property<string>(button, "ItemStatus"));
        await Open(view);
        Assert.Equal(1, commands.Calls);

        commands.Complete(new(true, false, 0, """{"complete":true,"pairs":[]}"""));
        await first;
        Assert.True(Property<bool>(button, "Focused"));
        Assert.Equal("", Property<string>(button, "ItemStatus"));
    }

    [Theory]
    [InlineData(true, -1, "", SendHistoryModel.TooSlow)]
    [InlineData(false, 2, "", SendHistoryModel.Unreadable)]
    [InlineData(false, 1, """{"complete":false,"pairs":[]}""", SendHistoryModel.Incomplete)]
    [InlineData(false, 0, """{"complete":true,"pairs":[]}""", "No agent sends on this PC in the last 24h.")]
    [InlineData(false, 0, """{"complete":true,"pairs":[{"principal":"builder","target":"lead","counts":{"delivered":1},"first":"2026-12-07T09:00:00-08:00","last":"2026-12-07T09:30:00-08:00"}]}""", "1 pair, 0 send attempts, 0 refusals in the last 24h")]
    [InlineData(false, 0, """{"complete":true,"pairs":[{"principal":"builder","target":"lead","counts":{"delivered":1},"first":"2026-12-07T09:00:00-08:00","last":"2026-12-07T09:30:00-08:00"},{"principal":"lead","target":"builder","counts":{"delivered":1},"first":"2026-12-07T10:00:00-08:00","last":"2026-12-07T10:30:00-08:00"}]}""", "2 pairs, 0 send attempts, 0 refusals in the last 24h")]
    [InlineData(false, 1, """{"complete":false,"pairs":[{"principal":"builder","target":"lead","counts":{"delivered":1},"first":"2026-12-07T09:00:00-08:00","last":"2026-12-07T09:30:00-08:00"}]}""", SendHistoryModel.Incomplete)]
    public async Task Refresh_announces_each_async_outcome_and_repeats_it_after_another_read(bool timedOut, int exitCode, string output, string expected)
    {
        var commands = new HoldingCommands();
        var view = CreateView(new SendHistoryModel(commands, Layout));
        var status = Field(view, "status");
        var result = new CommandResult(true, timedOut, exitCode, output);

        var first = Open(view);
        commands.Complete(result);
        await first;
        Assert.Equal(expected, Property<string>(status, "Text"));
        var section = Field(Property<object>(view, "Content"), "section");
        Assert.False(Property<bool>(section, "IsExpanded"));
        var announcement = Property<object>(section, "Header");
        Assert.Equal(expected, Property<string>(announcement, "Announcement"));
        var header = Property<string>(announcement, "Text");
        if (timedOut || exitCode == 2) { Assert.Contains(expected, header); Assert.DoesNotContain("0 refusals", header); }
        else { Assert.Contains("in the last 24h", header); }

        commands.Reset();
        var second = Open(view);
        Assert.Same(announcement, Property<object>(section, "Header"));
        Assert.NotEqual(expected, Property<string>(announcement, "Announcement"));
        commands.Complete(result);
        await second;
        Assert.Equal(expected, Property<string>(announcement, "Announcement"));
    }

    static object CreateView(SendHistoryModel model)
    {
        var type = Probe.Value.GetType("AgentBridge.App.SendHistoryView")!;
        var view = Activator.CreateInstance(type)!;
        var settings = Activator.CreateInstance(Probe.Value.GetType("AgentBridge.App.SettingsViewModel")!, [model]);
        type.GetMethod("Attach")!.Invoke(view, [settings]);
        return view;
    }

    static Task Open(object view) => (Task)view.GetType().GetMethod("Opened")!.Invoke(view, null)!;
    static void CompletePairs(HoldingCommands commands, int count, Func<int, object> pair) =>
        commands.Complete(new(true, false, 0, JsonSerializer.Serialize(new { complete = true, pairs = Enumerable.Range(0, count).Select(pair) })));
    static object Field(object view, string name) => view.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
    static T Property<T>(object value, string name) => (T)value.GetType().GetProperty(name)!.GetValue(value)!;
    static void Click(object button) => button.GetType().GetMethod("Press")!.Invoke(button, null);

    sealed class HoldingCommands : ICommandRunner
    {
        TaskCompletionSource<CommandResult> pending = new();
        public int Calls { get; private set; }
        public void Complete(CommandResult result) => pending.SetResult(result);
        public void Reset() => pending = new();
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Calls++;
            return pending.Task;
        }
    }

    // Compile the actual view over UI stand-ins, as in GrantIssueViewFailureTests. No host or WinUI window runs.
    static Assembly CompileView()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var view = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "SendHistoryView.cs"))).GetRoot();
        var opened = view.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Opened");
        view = view.ReplaceNode(opened, opened.WithReturnType(SyntaxFactory.ParseTypeName("Task").WithTrailingTrivia(SyntaxFactory.Space)));
        var settings = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App.Core", "SettingsViewModel.cs"))).GetRoot();
        var history = settings.DescendantNodes().OfType<AssignmentExpressionSyntax>().Single(a => a.Left.ToString() == "SendHistory");
        var wiring = $$"""
            using AgentBridge.App.Core;
            public static class SettingsProbe {
                public static System.Collections.Generic.IReadOnlyDictionary<string, string>? EnvironmentFor(AgentBridge.App.Core.InstallLayout layout) {
                    var manager = new { Layout = layout };
                    var {{history}};
                    return AgentBridge.Host.Core.Usage.CommandRunner.LastEnvironment;
                }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(SendHistoryModel).Assembly.Location).Append(typeof(ICommandRunner).Assembly.Location)
            .Distinct().Select(path => MetadataReference.CreateFromFile(path));
        using var output = new MemoryStream();
        var result = CSharpCompilation.Create("SendHistoryViewProbe",
            [CSharpSyntaxTree.ParseText(view.ToFullString()), CSharpSyntaxTree.ParseText(Stubs), CSharpSyntaxTree.ParseText(wiring),
             CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "SettingsListView.cs"))),
             CSharpSyntaxTree.ParseText("global using System; global using System.Linq; global using System.Threading; global using System.Threading.Tasks; global using System.Collections.Generic;")],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, concurrentBuild: false)).Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(output.ToArray());
    }

    const string Stubs = """
        namespace Microsoft.UI.Xaml {
            public record DependencyProperty(PropertyMetadata Metadata) {
                public static DependencyProperty Register(string name, Type type, Type owner, PropertyMetadata metadata) => new(metadata);
            }
            public record PropertyMetadata(object? Value, Action<DependencyObject, object> Changed);
            public class DependencyObject {
                readonly Dictionary<DependencyProperty, object?> values = [];
                public object? GetValue(DependencyProperty property) => values.GetValueOrDefault(property, property.Metadata.Value);
                public void SetValue(DependencyProperty property, object? value) { values[property] = value; property.Metadata.Changed(this, new()); }
            }
            public enum HorizontalAlignment { Stretch }
            public class UIElement : DependencyObject {
                public HorizontalAlignment HorizontalAlignment { get; set; }
                public double MaxHeight { get; set; } = double.PositiveInfinity;
                public string ToolTip { get; set; } = "";
            }
            public class DataTemplate { }
            public class Style { }
            public enum TextWrapping { Wrap }
            public class Application {
                public static Application Current { get; } = new();
                public Dictionary<string, object> Resources { get; } = new() { ["AbTypeRow"] = new Style() };
            }
        }
        namespace Microsoft.UI.Xaml.Controls {
            public enum Orientation { Horizontal }
            public enum ScrollBarVisibility { Auto, Disabled }
            public class ScrollViewer : UserControl {
                public ScrollBarVisibility VerticalScrollBarVisibility { get; set; }
                public ScrollBarVisibility HorizontalScrollBarVisibility { get; set; }
                public double VerticalOffset { get; private set; }
                public bool ChangeView(double? x, double? y, float? zoom, bool disableAnimation) { if (y is { } offset) VerticalOffset = offset; return true; }
            }
            public class Expander : UserControl {
                bool expanded;
                public object? Header { get; set; }
                public bool IsExpanded { get => expanded; set { expanded = value; if (value) Expanding?.Invoke(this, new()); else Collapsed?.Invoke(this, new()); } }
                public event Action<object, object>? Expanding;
                public event Action<object, object>? Collapsed;
            }
            public class ItemsControl : Microsoft.UI.Xaml.UIElement {
                public List<object> Items { get; } = [];
                public Microsoft.UI.Xaml.DataTemplate? ItemTemplate { get; set; }
                public System.Collections.IEnumerable? ItemsSource { get => Items; set { Items.Clear(); if (value != null) Items.AddRange(value.Cast<object>()); } }
            }
            public class TextBox : Microsoft.UI.Xaml.UIElement {
                string text = "";
                public string Text { get => text; set { text = value; TextChanged?.Invoke(this, new()); } }
                public object? Header { get; set; }
                public string PlaceholderText { get; set; } = "";
                public event Action<object, object>? TextChanged;
            }
            public class CheckBox : Microsoft.UI.Xaml.UIElement {
                bool? check;
                public object? Content { get; set; }
                public bool? IsChecked { get => check; set { check = value; if (value == true) Checked?.Invoke(this, new()); else Unchecked?.Invoke(this, new()); } }
                public event Action<object, object>? Checked;
                public event Action<object, object>? Unchecked;
            }
            public static class ToolTipService { public static void SetToolTip(Microsoft.UI.Xaml.UIElement target, object text) => target.ToolTip = (string)text; }
            public class UserControl : Microsoft.UI.Xaml.UIElement { public object? Content { get; set; } }
            public class StackPanel : Microsoft.UI.Xaml.UIElement {
                public double Spacing { get; set; }
                public Orientation Orientation { get; set; }
                public List<Microsoft.UI.Xaml.UIElement> Children { get; } = [];
            }
            public class TextBlock : Microsoft.UI.Xaml.UIElement {
                public string Text { get; set; } = "";
                public int MaxLines { get; set; }
                public int FontWeight { get; set; }
                public Microsoft.UI.Xaml.TextWrapping TextWrapping { get; set; }
                public bool IsTextSelectionEnabled { get; set; }
                public Microsoft.UI.Xaml.Style? Style { get; set; }
                public string Announcement { get; set; } = "";
            }
            public class Button : Microsoft.UI.Xaml.UIElement {
                bool enabled = true;
                public object? Content { get; set; }
                public bool Focused { get; set; }
                public bool IsEnabled { get => enabled; set { enabled = value; if (!value) Focused = false; } }
                public string ItemStatus { get; set; } = "";
                public event Action<object, object>? Click;
                public void Press() { if (IsEnabled) Click?.Invoke(this, new()); }
            }
        }
        namespace Microsoft.UI.Text { public static class FontWeights { public static int Bold => 700; public static int Normal => 400; } }
        namespace Microsoft.UI.Xaml.Automation.Peers { public enum AutomationHeadingLevel { Level2 } }
        namespace Microsoft.UI.Xaml.Automation {
            public static class AutomationProperties {
                public static void SetName(object target, string name) { }
                public static void SetHeadingLevel(object target, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel level) { }
                public static void SetItemStatus(Microsoft.UI.Xaml.Controls.Button target, string status) => target.ItemStatus = status;
            }
        }
        namespace AgentBridge.App {
            public class SettingsViewModel(AgentBridge.App.Core.SendHistoryModel model) {
                public AgentBridge.App.Core.SendHistoryModel SendHistory { get; } = model;
            }
            public static class ReceiptMarkView {
                public static void SetAnnouncement(Microsoft.UI.Xaml.Controls.TextBlock target, string text) => target.Announcement = text;
            }
        }
        namespace AgentBridge.Host.Core.Usage {
            public class CommandRunner(IReadOnlyDictionary<string, string>? environment = null) : ICommandRunner {
                public static IReadOnlyDictionary<string, string>? LastEnvironment { get; private set; }
                readonly object? captured = Capture(environment);
                static object? Capture(IReadOnlyDictionary<string, string>? value) { LastEnvironment = value; return null; }
                public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct = default) =>
                    throw new InvalidOperationException("The wiring probe must never run a host.");
            }
        }
        """;
}
