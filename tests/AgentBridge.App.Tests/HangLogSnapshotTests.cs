using System.Reflection;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.App.Core.Feedback;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class HangLogSnapshotTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("hang-log-").FullName;
    readonly Type harness = Compile();

    public void Dispose() => Directory.Delete(folder, recursive: true);

    void Write(string text, string? logFolder = null) =>
        harness.GetMethod("Write")!.Invoke(null, [logFolder ?? Path.Combine(folder, "logs"), text]);

    string[] Snapshot() => (string[])harness.GetMethod("Snapshot")!.Invoke(null, null)!;

    PreviousRun Capture()
    {
        var records = Path.Combine(folder, "runs");
        using (var marker = RunMarker.Start(records, "1.2.3"))
        {
            harness.GetMethod("Hang")!.Invoke(null, [marker]);
        }
        return RunMarker.ReadPrevious(records);
    }

    [Fact]
    public void The_real_hang_callback_keeps_the_last_forty_diagnostic_lines_without_reading_the_log_file()
    {
        for (var i = 0; i < 45; i++) { Write($"diagnostic {i}"); }
        File.Delete(Path.Combine(folder, "logs", "app.log"));
        var snapshot = Snapshot();
        Assert.Equal(40, snapshot.Length);
        snapshot[0] = "changed by the reader";

        var hang = Assert.IsType<HangRecord>(Capture().Hang);

        Assert.Equal(42, hang.ThreadId);
        Assert.Equal(18, hang.SecondsStalled);
        Assert.Equal(40, hang.LastLogLines.Count);
        Assert.EndsWith("diagnostic 5", hang.LastLogLines[0]);
        Assert.EndsWith("diagnostic 44", hang.LastLogLines[^1]);
    }

    [Fact]
    public void Local_hang_evidence_redacts_multiline_material_before_bounding_and_never_enters_recovery_feedback()
    {
        var credential = "ghp_" + new string('x', 30);
        var material = Convert.ToBase64String("synthetic-material"u8);
        Write("diagnostic " + credential + "\n-----BEGIN PRIVATE KEY-----\n"
            + string.Join('\n', Enumerable.Repeat(material, 45)) + "\n-----END PRIVATE KEY-----");
        Write("last diagnostic");
        Write(string.Concat(Enumerable.Repeat("long diagnostic ", 180)));
        var snapshot = Snapshot();
        Assert.All(snapshot, line => Assert.InRange(line.Length, 0, 2048));
        Assert.DoesNotContain(credential, JsonSerializer.Serialize(snapshot));
        Assert.DoesNotContain(material, JsonSerializer.Serialize(snapshot));

        var previous = Capture();
        var hang = Assert.IsType<HangRecord>(previous.Hang);
        Assert.NotEmpty(hang.LastLogLines);
        Assert.Contains(hang.LastLogLines, line => line.Contains(FeedbackRedactor.Mark, StringComparison.Ordinal)
            || line.Contains(FeedbackRedactor.EscapedMark, StringComparison.Ordinal));
        Assert.All(hang.LastLogLines, line => Assert.InRange(line.Length, 0, 2048));
        Assert.Equal(2048, hang.LastLogLines[^1].Length);
        var local = JsonSerializer.Serialize(previous);
        Assert.DoesNotContain(credential, local);
        Assert.DoesNotContain(material, local);
        Assert.DoesNotContain("PRIVATE KEY", local);
        Assert.Contains("last diagnostic", local);

        var gathered = Assert.IsType<FeedbackGatherResult.Ready>(RecoveryFeedback.Build(previous, DateTimeOffset.UtcNow));
        Assert.DoesNotContain("last diagnostic", gathered.Bundle.Text);
        Assert.DoesNotContain("LastLogLines", gathered.Bundle.Text);
        using var report = JsonDocument.Parse(gathered.Bundle.Text);
        Assert.Equal("hang", report.RootElement.GetProperty("recovery").GetProperty("Stage").GetString());
    }

    [Fact]
    public void A_failed_disk_log_write_still_leaves_diagnostics_for_the_hang_marker()
    {
        var blocked = Path.Combine(folder, "not-a-directory");
        File.WriteAllText(blocked, "synthetic obstruction");
        Write("diagnostic before the freeze", blocked);

        Assert.EndsWith("diagnostic before the freeze", Assert.Single(Assert.IsType<HangRecord>(Capture().Hang).LastLogLines));
    }

    [Fact]
    public void The_hang_callback_does_not_wait_for_the_disk_log_write_lock()
    {
        Write("diagnostic before the freeze");
        var gate = harness.GetProperty("DiskGate")!.GetValue(null)!;
        using var finished = new ManualResetEventSlim();
        PreviousRun? previous = null;
        Exception? failure = null;
        var capture = new Thread(() =>
        {
            try { previous = Capture(); }
            catch (Exception error) { failure = error; }
            finally { finished.Set(); }
        });
        Monitor.Enter(gate);
        try
        {
            capture.Start();
            Assert.True(finished.Wait(TimeSpan.FromSeconds(10)));
            Assert.Null(failure);
            Assert.EndsWith("diagnostic before the freeze", Assert.Single(Assert.IsType<HangRecord>(previous!.Hang).LastLogLines));
        }
        finally { Monitor.Exit(gate); Assert.True(capture.Join(TimeSpan.FromSeconds(10))); }
    }

    static Type Compile()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        SyntaxNode Read(string name) => CSharpSyntaxTree.ParseText(
            File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.App", name))).GetRoot();
        var logger = Read("AppOptions.cs").DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(c => c.Identifier.ValueText == "AppLog");
        var callback = Read("App.xaml.cs").DescendantNodes().OfType<ArgumentSyntax>()
            .Single(a => a.NameColon?.Name.Identifier.ValueText == "recordHang").Expression;
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using System.Reflection;
            using AgentBridge.App.Core;
            using AgentBridge.App.Core.Feedback;
            namespace AgentBridge.App {
                public static class Harness {
                    public static object DiskGate => typeof(AppLog).GetField("Gate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                    public static string[] Snapshot() => (string[])typeof(AppLog).GetMethod("RecentLines")!.Invoke(null, null)!;
                    public static void Write(string folder, string text) { Paths.AppData = folder; AppLog.Write(text); }
                    public static void Hang(RunMarker marker) {
                        Program.Marker = marker;
                        var uiThreadId = 42;
                        Action<TimeSpan> record = {{callback}};
                        record(TimeSpan.FromSeconds(18));
                    }
                }
                static class Paths { public static string AppData = ""; }
                static class Program { public static RunMarker? Marker; }
                {{logger}}
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(RunMarker).Assembly.Location).Distinct().Select(path => MetadataReference.CreateFromFile(path));
        using var output = new MemoryStream();
        var result = CSharpCompilation.Create("AgentBridge.App", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, concurrentBuild: false)).Emit(output);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(output.ToArray()).GetType("AgentBridge.App.Harness")!;
    }
}
