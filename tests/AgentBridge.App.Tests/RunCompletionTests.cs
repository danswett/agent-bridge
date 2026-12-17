using System.Reflection;
using AgentBridge.App.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentBridge.App.Tests;

// Execute the actual platform method bodies against offline window/installer contracts.
// Safe beside other tests (#4104): it sets no process-wide environment variable (the real guard is asked with the agent's
// session named, LifecycleGuard.Refusal(session)), and its one compile, the first test's, runs on its own thread rather than the thread pool every test shares.
public sealed class RunCompletionTests : IDisposable
{
    static readonly Lazy<MethodInfo> run = new(Compile);
    readonly string folder = Directory.CreateTempSubdirectory("run-completion-").FullName;
    RunMarker? marker;

    public void Dispose()
    {
        (marker as object as IDisposable)?.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Tray_quit_completes_the_marker_after_successful_close_in_either_dispatch_branch(bool queued) =>
        Assert.True(Run("Quit", queued));

    [Theory]
    [InlineData("Update", false)]
    [InlineData("Update", true)]
    [InlineData("Slots", false)]
    [InlineData("Slots", true)]
    public void Update_handoff_completes_the_marker_before_exit_even_if_recording_the_handoff_fails(string operation, bool callbackThrows) =>
        Assert.True(Run(operation, callbackThrows));

    // Owner (Dec 14): the start after this app's own update offers no recovery dialog, even for a report kept from an earlier run.
    [Theory]
    [InlineData("Quit", false)]
    [InlineData("Update", true)]
    [InlineData("Slots", true)]
    public void Only_an_update_handoff_tells_the_next_start_an_update_ended_the_app(string operation, bool afterUpdate)
    {
        Assert.True(Run(operation, false));
        using var next = RunMarker.Start(folder, "1");
        Assert.Equal(afterUpdate, next.StartedAfterUpdate);
    }

    [Theory]
    [InlineData("Quit")]
    [InlineData("Update")]
    [InlineData("Slots")]
    public void Failed_close_or_update_handoff_keeps_the_run_unclean(string operation)
    {
        Assert.Throws<TargetInvocationException>(() => Run(operation, false, fail: true));
        Assert.Single(Directory.GetFiles(folder, "run-marker*.json"));
    }

    [Theory]
    [InlineData("Quit")]
    [InlineData("Update")]
    [InlineData("Slots")]
    public void Successful_quit_or_update_preserves_existing_crash_evidence(string operation) =>
        Assert.False(Run(operation, false, crash: true));

    // #3343: the real CopyHelper copies this temp 'current' to the profile's helper folder; nothing is launched.
    [Fact]
    public void Update_hands_over_to_a_whole_copy_of_the_app_outside_the_installation()
    {
        Assert.True(Run("Update", false));
        var (exe, args) = Started();
        Assert.Equal(Path.Combine(folder, "profile", "app-update-helper", "AgentBridge.exe"), exe);
        Assert.Equal(["exe 1", "dll 1"], [File.ReadAllText(exe!), File.ReadAllText(Path.Combine(Path.GetDirectoryName(exe)!, "lib", "app.dll"))]);
        Assert.Equal(["--inplace-apply", Path.Combine(folder, "Update.fake"), "--background", "--profile", ""], [.. args![..2], .. args[^3..]]);
    }

    [Fact]
    public void An_agent_caller_is_refused_by_LifecycleGuard_before_anything_is_copied_installed_or_started()
    {
        var ran = false;
        Assert.Contains("nothing was installed", Assert.Throws<TargetInvocationException>(() => Run("Update", false, agent: true)).InnerException!.Message);
        Assert.Equal(4, new InPlaceHandoff(Path.Combine(folder, "Update.fake"), new(PackageDigest.Sha256, "00"), folder, folder, 1, 2, [])
            .Run(() => LifecycleGuard.Refusal("run-completion"), Path.Combine(folder, "staged"), _ => { ran = true; return 0; }, () => [], _ => ran = true, _ => { }));
        Assert.False(ran || Directory.Exists(Path.Combine(folder, "profile")) || Started().Exe is not null);
        Assert.Single(Directory.GetFiles(folder, "run-marker*.json"));
    }

    // U7e: a host-only switch under way (its writer intent standing) holds the in-place install before anything is copied or
    // started.
    [Fact]
    public void A_host_only_switch_under_way_holds_the_in_place_install()
    {
        var now = DateTimeOffset.UtcNow;
        File.WriteAllText(Path.Combine(folder, "writer-intent.json"), System.Text.Json.JsonSerializer.Serialize(
            new WriterIntent.Record(10, 20, new string('a', 32), 3, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget)));

        Assert.Contains("a host-only switch is being admitted, so nothing was installed",
            Assert.Throws<TargetInvocationException>(() => Run("Update", false)).InnerException!.Message);
        Assert.True(Started().Exe is null && !Directory.Exists(Path.Combine(folder, "profile", "app-update-helper")));
    }

    // The helper itself, once the app has gone: a switch registered meanwhile holds Update.exe; the app is started again.
    [Fact]
    public void The_in_place_helper_installs_nothing_over_a_host_only_switch_and_still_restarts_the_app()
    {
        var now = DateTimeOffset.UtcNow;
        File.WriteAllText(Path.Combine(folder, "writer-intent.json"), System.Text.Json.JsonSerializer.Serialize(
            new WriterIntent.Record(10, 20, new string('a', 32), 3, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget)));
        var (ran, restarted, said) = (false, false, new List<string>());

        var code = new InPlaceHandoff(Path.Combine(folder, "Update.fake"), new(PackageDigest.Sha256, "00"), folder, folder, 1, 2, ["--background"])
            .Run(() => null, Path.Combine(folder, "staged"), _ => { ran = true; return 0; }, () => [], _ => restarted = true, said.Add);

        Assert.Equal((1, false, true), (code, ran, restarted));
        Assert.Contains("update: a host-only switch is being admitted", said);
        Assert.Null(SwitchFence.InPlaceUnderWay(folder));
    }

    [Fact]
    public void A_helper_copy_that_fails_starts_nothing_and_keeps_the_run_unclean()
    {
        Assert.IsType<DirectoryNotFoundException>(Assert.Throws<TargetInvocationException>(() => Run("Update", false, current: false)).InnerException);
        Assert.True(Started().Exe is null && Directory.GetFiles(folder, "run-marker*.json").Length == 1);
    }

    bool Run(string operation, bool flag, bool fail = false, bool crash = false, bool agent = false, bool current = true)
    {
        marker = RunMarker.Start(folder, "1");
        if (crash) { marker.RecordCrash(new InvalidOperationException()); }
        File.WriteAllText(Path.Combine(folder, "Update.fake"), "");
        if (current) { Directory.CreateDirectory(Path.Combine(folder, "current", "lib")); File.WriteAllText(Path.Combine(folder, "current", "AgentBridge.exe"), "exe 1"); File.WriteAllText(Path.Combine(folder, "current", "lib", "app.dll"), "dll 1"); }
        return (bool)run.Value.Invoke(null, [operation, marker, folder, flag, fail, agent])!;
    }

    static (string? Exe, string[]? Args) Started() => ((string?, string[]?))run.Value.DeclaringType!.GetMethod("Started")!.Invoke(null, null)!;

    static MethodInfo Compile()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        string Methods(string file, params string[] names) =>
            string.Join("\n", CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", file)))
                .GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => names.Contains(m.Identifier.ValueText)));
        // The coordinator's start is recorded rather than run.
        string SlotApply()
        {
            var method = Methods("Platform.cs", "ApplyThroughSlots");
            Assert.Contains("System.Diagnostics.Process.Start(start)", method);
            return method.Replace("System.Diagnostics.Process.Start(start)", "State.Start(start)");
        }
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Threading.Tasks;
            using AgentBridge.App.Core;
            namespace Microsoft.UI.Dispatching { public enum DispatcherQueuePriority { Low } }
            namespace AgentBridge.App {
            public static class Harness {
                public static bool Run(string operation, RunMarker marker, string folder, bool flag, bool fail, bool agent) {
                    Program.Marker = marker; State.Folder = folder; State.Clean = false; State.Agent = agent; State.Exe = null; State.Args = null;
                    State.Slots = operation == "Slots"; State.Fail = fail;
                    if (operation == "Quit") App.Run(flag, fail); else Updater.Run(flag, fail);
                    return State.Clean;
                }
                public static (string, string[]) Started() => (State.Exe, State.Args);
            }
            static class State {
                public static string Folder = ""; public static bool Clean, Agent, Slots, Fail; public static string Exe; public static string[] Args;
                public static Fake Start(System.Diagnostics.ProcessStartInfo start) { Exe = start.FileName; Args = [.. start.ArgumentList]; return new(); }
                public static void Exit() => Clean = Directory.GetFiles(Folder, "run-marker*.json").Length == 0;
            }
            // The real guard, LifecycleGuard.Refusal(session), for an agent caller, its session named rather than set in the
            // environment every test shares; a person is stubbed, since a test runner's own ancestry may be an agent's.
            static class LifecycleGuard { public static string Refusal() => State.Agent ? AgentBridge.App.Core.LifecycleGuard.Refusal("run-completion") : null; }
            static class Program {
                public static RunMarker Marker = null!;
                {{Methods("Program.cs", "CompleteRun", "EndingForUpdate")}}
            }
            static class AppLog { public static void Write(string text) { } }
            class Fake : IDisposable, IAsyncDisposable {
                public bool Queued, Fail; public string SelfTest => null;
                public Fake AppWindow => this; public Fake DispatcherQueue => this; public Fake Order => this;
                public void Stop() { } public void StopClock() { } public void Flush() { } public void SavePlacement() { }
                public void Quit(TimeSpan wait, Action<string> log) { } public void Unregister(object state) { }
                public void Dispose() { } public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public void Hide() { } public void Close() { if (Fail) throw new InvalidOperationException(); }
                public int RouteSignInThroughStableEntry() => 0;
                public bool TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority priority, Action action) {
                    if (Queued) action(); return Queued;
                }
            }
            class App {
                bool quitting;
                Fake timer, autoUpdater, main, manager, showWait, connection, demo, fleet, updateQuit, updateQuitWait;
                Fake tray = new(), options = new(), window;
                public static void Run(bool queued, bool fail) => new App { window = new Fake { Queued = queued, Fail = fail } }.Quit();
                void Exit() => State.Exit();
                public static Fake ManagerFor(string profile) => new();
                {{Methods("App.xaml.cs", "Quit", "CompleteRun")}}
            }
            class Asset { public string Version => "2"; }
            class Release { public Asset TargetFullRelease => new(); }
            record Copy(string Package, PackageDigest Digest);
            class Handoff {
                public bool Fail;
                public Copy Prepare(string file, string version, string source) => new(file, new(PackageDigest.Sha256, "00"));
                public IDisposable Launch(Copy copy, string root, string packages, IReadOnlyList<string> args, Action<IReadOnlyList<string>> start) {
                    if (Fail) throw new InvalidOperationException(); start(args); return null;
                }
            }
            // The slot install's staging, without a coordinator: State.Slots stands for the slot setting.
            static class SlotInstall {
                public static bool On(string root) => State.Slots;
                public static PackageDigest Digest(DownloadMark mark, string version, string source) => new(PackageDigest.Sha256, "00");
                public static (SlotCopy, System.Diagnostics.ProcessStartInfo) Stage(CoordinatorHandoff handoff, UpdateCoordinatorRequest request,
                    string installedHostw, Action<string, string, PackageDigest> prepareSlot) =>
                    State.Fail ? throw new InvalidOperationException() : (new(), new System.Diagnostics.ProcessStartInfo("coordinator", ["--apply"]));
            }
            // CoordinatorHandoff.Copy's shape: a deferred hand-over discards the copy rather than only releasing it.
            class SlotCopy : IDisposable { public void Dispose() { } public void Discard() { } }
            class CoordinatorHandoff { public static string RuntimeTarget => ""; public CoordinatorHandoff(string folder, string runtimeTarget) { } }
            class SlotMigration { public SlotMigration(string root, string runtimeTarget) { } public void Prepare(string package, string version, PackageDigest digest) { } }
            class RunKey { public RunKey(string exe) { } public bool Enabled => false; public void Set(bool on) { } }
            static class InstalledHostPath { public static void SetForUser(string root, bool installed, bool portable, Action<string> log) { } }
            class Process {
                public void StartProcess(string exe, IReadOnlyList<string> args, string dir, bool wait) { State.Exe = exe; State.Args = [.. args]; }
                public void Exit(int code) => State.Exit();
            }
            class VelopackLocator {
                public static bool IsCurrentSet => true; public static VelopackLocator Current => new();
                public string UpdateExePath => Path.Combine(State.Folder, "Update.fake");
                public string RootAppDir => State.Folder; public string PackagesDir => State.Folder; public bool IsPortable => false;
                public Process Process => new();
            }
            class Updater {
                string Ready => "2"; Release pending = new(); Asset local; string source = "", profile = "", profileFolder = Path.Combine(State.Folder, "profile");
                Handoff Handoff = new(); IDisposable handedOver, slotHandedOver; Action<string> log = AppLog.Write; bool? pinnedKeep;
                DownloadMark mark = new(Path.Combine(State.Folder, "update-downloaded.txt"));
                void Manager() { } string PackageFile(Asset asset) => Path.Combine(State.Folder, "Update.fake");
                public static void Run(bool callbackThrows, bool fail) =>
                    new Updater { Handoff = new Handoff { Fail = fail } }.ApplyAndRestart("2",
                        () => { if (callbackThrows) throw new InvalidOperationException(); });
                {{Methods("Platform.cs", "ApplyAndRestart")}}
                {{SlotApply()}}
            }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(RunMarker).Assembly.Location).Distinct().Select(path => MetadataReference.CreateFromFile(path));
        using var output = new MemoryStream();
        var result = CSharpCompilation.Create("RunCompletionProbe", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, concurrentBuild: false)).Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(output.ToArray()).GetType("AgentBridge.App.Harness")!.GetMethod("Run")!;
    }
}
