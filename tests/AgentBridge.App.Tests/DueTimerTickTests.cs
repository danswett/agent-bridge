using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

// The due-time timer's tick (#7700): it is stopped while the tick runs, so whatever the tick or the
// recovery prompt throws, the timer is armed again. Otherwise the guard swallows the throw and the
// window's times stand still until something else arms it.
public sealed class DueTimerTickTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void The_tick_rearms_the_timer_even_when_the_tick_or_the_recovery_prompt_throws(bool tickThrows, bool recoveryThrows)
    {
        var run = Compile().GetMethod("Run")!;
        var calls = (string[])run.Invoke(null, [tickThrows, recoveryThrows])!;
        Assert.Equal("stop", calls[0]);
        Assert.Equal("arm", calls[^1]);
        Assert.Single(calls, "arm");
    }

    // The timer waits on the monotonic clock, but a toast's due time is on the wall clock: set forward, a toast
    // that is now due would wait out the old interval, however long. Windows' clock change re-arms it.
    [Fact]
    public void A_wall_clock_change_rearms_the_timer_on_the_ui_thread()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var app = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "App.xaml.cs"))).GetRoot();
        var wiring = app.DescendantNodes().OfType<AssignmentExpressionSyntax>().SingleOrDefault(a => a.Left.ToString() == "tray.ClockChanged");
        Assert.True(wiring is not null, "App does not re-arm the due timer when Windows' clock changes (tray.ClockChanged)");
        var source = $$"""
            using System;
            using System.Collections.Generic;
            public static class Harness {
                sealed class Queue(List<string> calls) { public bool TryEnqueueGuarded(Action a) { calls.Add("queued"); a(); return true; } }
                public static string[] Run() {
                    var calls = new List<string>();
                    var queue = new Queue(calls);
                    void Arm() => calls.Add("arm");
                    Action changed = {{wiring!.Right}};
                    changed();
                    return calls.ToArray();
                }
            }
            """;
        Assert.Equal(["queued", "arm"], (string[])Emit(source).GetMethod("Run")!.Invoke(null, null)!);
    }

    // Shown, the timer must tick each second; hidden, wait for the next toast. A DueChanged re-arm only
    // moves the wake earlier (Q24, #9888), so a visibility change re-arms it afresh, even if catching up throws.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Showing_or_hiding_the_window_rearms_the_timer_afresh(bool catchUpThrows)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var app = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "App.xaml.cs"))).GetRoot();
        var wiring = app.DescendantNodes().OfType<AssignmentExpressionSyntax>().SingleOrDefault(a => a.Left.ToString() == "window.OnScreenChanged");
        Assert.True(wiring is not null, "App does not hand the window's visibility to MainViewModel (window.OnScreenChanged)");
        var source = $$"""
            using System;
            using System.Collections.Generic;
            public static class Harness {
                sealed class Main(List<string> calls, bool fail) {
                    public bool OnScreen { set { calls.Add("onscreen " + value); if (fail) { throw new InvalidOperationException("catch up"); } } }
                }
                public static string[] Run(bool fail) {
                    var calls = new List<string>();
                    var main = new Main(calls, fail);
                    void Arm() => calls.Add("arm");
                    Action<bool> changed = {{wiring!.Right}};
                    try { changed(false); } catch (InvalidOperationException) { }
                    return calls.ToArray();
                }
            }
            """;
        Assert.Equal(["onscreen False", "arm"], (string[])Emit(source).GetMethod("Run")!.Invoke(null, [catchUpThrows])!);
    }

    static Type Compile()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var app = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", "App.xaml.cs"))).GetRoot();
        var handler = ((InvocationExpressionSyntax)app.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .Single(a => a.Left.ToString() == "tick.Tick").Right).ArgumentList.Arguments.Single().Expression;
        var source = $$"""
            using System;
            using System.Collections.Generic;
            public static class Harness {
                sealed class Timer(List<string> calls) { public void Stop() => calls.Add("stop"); }
                sealed class Main(List<string> calls, bool fail) { public void Tick() { calls.Add("tick"); if (fail) { throw new InvalidOperationException("tick"); } } }
                sealed class Window(List<string> calls, bool fail) { public void TryShowRecovery() { calls.Add("recovery"); if (fail) { throw new InvalidOperationException("recovery"); } } }
                public static string[] Run(bool tickThrows, bool recoveryThrows) {
                    var calls = new List<string>();
                    var tick = new Timer(calls);
                    var main = new Main(calls, tickThrows);
                    var window = new Window(calls, recoveryThrows);
                    void Arm() => calls.Add("arm");
                    Action<object?, object?> handler = {{handler}};
                    try { handler(null, null); } catch (InvalidOperationException) { }
                    return calls.ToArray();
                }
            }
            """;
        return Emit(source);
    }

    static Type Emit(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Distinct().Select(path => MetadataReference.CreateFromFile(path));
        using var output = new MemoryStream();
        var result = CSharpCompilation.Create("DueTimerTick", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)).Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(output.ToArray()).GetType("Harness")!;
    }
}
