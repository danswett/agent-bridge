using System.Reflection;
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
    [InlineData(false, 0, """{"complete":true,"pairs":[]}""", "No agent sends on this PC yet.")]
    [InlineData(false, 0, """{"complete":true,"pairs":[{"principal":"builder","target":"lead","counts":{"delivered":1},"first":"2026-12-07T09:00:00-08:00","last":"2026-12-07T09:30:00-08:00"}]}""", "1 sender-receiver pair.")]
    [InlineData(false, 0, """{"complete":true,"pairs":[{"principal":"builder","target":"lead","counts":{"delivered":1},"first":"2026-12-07T09:00:00-08:00","last":"2026-12-07T09:30:00-08:00"},{"principal":"lead","target":"builder","counts":{"delivered":1},"first":"2026-12-07T10:00:00-08:00","last":"2026-12-07T10:30:00-08:00"}]}""", "2 sender-receiver pairs.")]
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
        Assert.Equal(expected, Property<string>(status, "Announcement"));

        commands.Reset();
        var second = Open(view);
        Assert.NotEqual(expected, Property<string>(status, "Announcement"));
        commands.Complete(result);
        await second;
        Assert.Equal(expected, Property<string>(status, "Announcement"));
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
    static object Field(object view, string name) => view.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
    static T Property<T>(object value, string name) => (T)value.GetType().GetProperty(name)!.GetValue(value)!;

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
             CSharpSyntaxTree.ParseText("global using System; global using System.Threading; global using System.Threading.Tasks; global using System.Collections.Generic;")],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, concurrentBuild: false)).Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(output.ToArray());
    }

    const string Stubs = """
        namespace Microsoft.UI.Xaml {
            public class UIElement { }
            public class Style { }
            public enum TextWrapping { Wrap }
            public class Application {
                public static Application Current { get; } = new();
                public Dictionary<string, object> Resources { get; } = new() { ["AbTypeRow"] = new Style() };
            }
        }
        namespace Microsoft.UI.Xaml.Controls {
            public class UserControl : Microsoft.UI.Xaml.UIElement { public object? Content { get; set; } }
            public class StackPanel : Microsoft.UI.Xaml.UIElement {
                public double Spacing { get; set; }
                public List<Microsoft.UI.Xaml.UIElement> Children { get; } = [];
            }
            public class TextBlock : Microsoft.UI.Xaml.UIElement {
                public string Text { get; set; } = "";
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
                public event Action<object, object>? Click { add { } remove { } }
            }
        }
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
