using System.Reflection;
using AgentBridge.App.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

public sealed class ScriptCredentialsViewExpiryTests
{
    static readonly Lazy<Type> View = new(CompileDraw);

    [Theory]
    [InlineData(2, "expires in 6 days")]
    [InlineData(3, "expires in 5 days")]
    [InlineData(8, "expired: the script's runs fail until it is rotated")]
    public void Reopening_unchanged_credentials_refreshes_the_warning_without_replacing_buttons(int days, string note) =>
        View.Value.GetMethod("Run")!.Invoke(null, [days, note]);

    static Type CompileDraw()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var syntax = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "ScriptCredentialsView.cs"))).GetRoot();
        var fields = string.Join("\n", syntax.DescendantNodes().OfType<FieldDeclarationSyntax>());
        var methods = string.Join("\n", syntax.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.ValueText is "Draw" or "RowText" or "Row")).Replace("DateTimeOffset.Now", "Now", StringComparison.Ordinal);
        var source = $$"""
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            using AgentBridge.App.Core;
            using AgentBridge.Local;
            enum Visibility { Visible, Collapsed }
            enum TextWrapping { Wrap }
            enum Orientation { Horizontal }
            class UIElement { }
            class TextBlock : UIElement { public string Text = ""; public TextWrapping TextWrapping; public bool IsTextSelectionEnabled; }
            class TextBox { public string Text = ""; public string PlaceholderText = ""; public int MaxLength; }
            class Button { public object? Content; public bool IsEnabled; }
            class StackPanel : UIElement { public int Spacing; public Orientation Orientation; public List<object> Children = []; }
            class SettingsListView {
                public string Title = "";
                public Func<object, UIElement> RowFactory = null!;
                public Action BeforeDraw = null!;
                public List<UIElement> Rows = [];
                public IEnumerable<ScriptCredentialRow> ItemsSource {
                    set { BeforeDraw(); Rows.Clear(); Rows.AddRange(value.Take(25).Select(r => RowFactory(r))); }
                }
            }
            class Model {
                public bool Available => true;
                public string? Notice => null;
                public string RowsKey => "unchanged";
                public List<ScriptCredentialRow> Rows = [];
            }
            class SettingsViewModel { public Model ScriptCredentials = new(); public bool HostRunning => true; }
            public class Probe {
                {{fields}}
                Visibility Visibility;
                bool Idle => !working;
                DateTimeOffset Now = new(2026, 11, 24, 8, 0, 0, TimeSpan.Zero);
                {{methods}}
                Button Button(string automationName, string label, bool enabled, Func<Task> press) {
                    var button = new Button { Content = label, IsEnabled = enabled };
                    actionButtons.Add(button); return button;
                }
                Task PressAsync(string op, string script) => throw new NotSupportedException();
                public static void Run(int days, string note) {
                    var view = new Probe { viewModel = new() };
                    view.list.RowFactory = row => view.Row((ScriptCredentialRow)row);
                    view.list.BeforeDraw = () => { view.actionButtons.Clear(); view.rowTexts.Clear(); };
                    view.viewModel.ScriptCredentials.Rows.Add(new("dispatcher", "read+reply", view.Now.AddDays(8), 1, false, null));
                    view.Draw();
                    var panel = (StackPanel)view.list.Rows.Single();
                    var text = (TextBlock)panel.Children[0];
                    if (text.Text.Contains("Warning:")) throw new InvalidOperationException("Premature warning.");
                    var buttons = view.actionButtons.ToArray();
                    var initial = view.Now;
                    view.Now = initial.AddDays(1); view.Draw();
                    if (!text.Text.Contains(". Warning: expires in 7 days")) throw new InvalidOperationException("Missing first warning.");
                    view.Now = initial.AddDays(days); view.Draw();
                    if (!text.Text.Contains(". Warning: " + note)) throw new InvalidOperationException("Stale expiry warning: " + text.Text);
                    if (!ReferenceEquals(panel, view.list.Rows.Single()) || !buttons.SequenceEqual(view.actionButtons))
                        throw new InvalidOperationException("Unchanged credential buttons were replaced.");
                }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(ScriptCredentialRow).Assembly.Location).Append(typeof(AgentBridge.Local.HostOps).Assembly.Location)
            .Distinct().Select(path => MetadataReference.CreateFromFile(path));
        using var output = new MemoryStream();
        var result = CSharpCompilation.Create("ScriptCredentialsExpiryProbe", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(output.ToArray()).GetType("Probe")!;
    }
}
