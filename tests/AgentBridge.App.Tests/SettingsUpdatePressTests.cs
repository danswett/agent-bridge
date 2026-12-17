using System.Reflection;
using AgentBridge.App.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_passes_a_persons_press_through_the_shared_updater_without_changing_the_next_background_check(bool fails)
    {
        await Connected();
        var presses = new List<bool>();
        var inner = (IUpdater)pressUpdater.Value.Invoke(null, [new Func<bool, Task>(pressed =>
        {
            presses.Add(pressed);
            return pressed && fails ? Task.FromException(new InvalidOperationException("fake feed unavailable")) : Task.CompletedTask;
        })])!;
        var observed = new ObservedUpdater(inner);
        var page = new SettingsViewModel(connection, manager, observed, atSignIn, () => prefs, p => prefs = p, "0.1.0", "https://relay.default");
        await page.CheckForUpdatesAsync();
        if (fails) { Assert.Equal("fake feed unavailable", page.Error); }
        else { Assert.True(page.UpdateAvailable); Assert.Equal("Version 0.2.0 is available.", page.UpdateStatus); }
        Assert.Equal("0.2.0", await observed.CheckAsync());
        Assert.Equal("0.2.0", await inner.CheckAsync());
        Assert.Equal([true, false, false], presses);
    }

    static readonly Lazy<MethodInfo> pressUpdater = new(CompilePressUpdater);

    // Run the shipping check methods with fake Velopack/policy awaits, never the installed app or a network source.
    static MethodInfo CompilePressUpdater()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var methods = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "Platform.cs")))
            .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == "CheckAsync");
        var source = $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using AgentBridge.App.Core;
            public class Probe : IUpdater {
                public static IUpdater Create(Func<bool, Task> ask) => new Probe(ask);
                Probe(Func<bool, Task> ask) { manager = new FakeManager(ask); }
                readonly FakeManager manager;
                FakeManager Manager() => manager;
                FakeHalts Halts => new();
                Info pending, downloaded, local;
                public string InstalledVersion => "0.1.0";
                public string Ready => null;
                public Task DownloadAsync(Action<int> progress) => throw new NotSupportedException();
                public void ApplyAndRestart(string version, Action handedOver = null) => throw new NotSupportedException();
                {{string.Join("\n", methods)}}
            }
            static class DiscoveredGithubSource { public static readonly AsyncLocal<bool> Pressed = new(); }
            class FakeHalts { public async Task RefreshAsync() { await Task.Yield(); } }
            class FakeManager {
                readonly Func<bool, Task> ask;
                public FakeManager(Func<bool, Task> ask) { this.ask = ask; }
                public async Task<Info> CheckForUpdatesAsync() {
                    await Task.Yield();
                    await ask(DiscoveredGithubSource.Pressed.Value);
                    return new Info();
                }
            }
            class Info { public Info TargetFullRelease => this; public string Version => "0.2.0"; }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(IUpdater).Assembly.Location).Distinct().Select(path => MetadataReference.CreateFromFile(path));
        using var output = new MemoryStream();
        var result = CSharpCompilation.Create("SettingsPressProbe", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, concurrentBuild: false)).Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(output.ToArray()).GetType("Probe")!.GetMethod("Create")!;
    }
}
