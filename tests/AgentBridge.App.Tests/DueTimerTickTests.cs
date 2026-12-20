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
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Distinct().Select(path => MetadataReference.CreateFromFile(path));
        using var output = new MemoryStream();
        var result = CSharpCompilation.Create("DueTimerTick", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)).Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(output.ToArray()).GetType("Harness")!;
    }
}
