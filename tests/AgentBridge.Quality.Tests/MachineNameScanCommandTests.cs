namespace AgentBridge.Quality.Tests;

public sealed class MachineNameScanCommandTests
{
    // Built at run time, so this file names no machine itself (MachineNameScanTests scans it too).
    static readonly string Vm = "V" + "M5", Owner = "dswett" + "-box", Cloud = "C" + "PC-x", Desk = "DAS" + "DESK";

    static string Diff(string path, int start, params string[] added) =>
        $"diff --git a/{path} b/{path}\nindex 1..2 100644\n--- a/{path}\n+++ b/{path}\n@@ -{start},0 +{start},{added.Length} @@\n"
        + string.Concat(added.Select(line => "+" + line + "\n"));

    static (int Code, string Output) Scan(string? diff)
    {
        using var output = new StringWriter();
        var code = MachineNameScan.Run(["--base", "HEAD^1", "--head", "HEAD"], output, (_, _) => diff);
        return (code, output.ToString());
    }

    [Fact]
    public void An_added_machine_name_fails_with_its_file_and_line()
    {
        var (code, output) = Scan(Diff("src/AgentBridge.Host/Sender.cs", 140, "ok", $"// {Vm} to the other VM, Dec 15")
            + Diff("quality/README.md", 7, $"on {Owner} today"));
        Assert.Equal(1, code);
        Assert.Contains("::error file=src/AgentBridge.Host/Sender.cs,line=141,title=machine name::src/AgentBridge.Host/Sender.cs:141 names a fleet machine.", output, StringComparison.Ordinal);
        Assert.Contains("::error file=quality/README.md,line=7,", output, StringComparison.Ordinal);
        Assert.Contains("2 added line(s)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_rule_keeps_its_own_exemptions_and_scope()
    {
        // Fixtures and the areas not yet cleaned are exempt from the repository rule.
        Assert.False(MachineNameScan.Names("tests/AgentBridge.Quality.Tests/Fixtures/x.json", Vm));
        Assert.False(MachineNameScan.Names("design/x.md", Vm));
        Assert.True(MachineNameScan.Names("docs/design/x.md", Vm));
        Assert.False(MachineNameScan.Names("pwa/test/a.spec.mjs", Vm));
        Assert.True(MachineNameScan.Names("docs/x.md", Vm));
        // Synthetic vm0X ids and a VM inside a longer word are fine for the repository rule...
        Assert.False(MachineNameScan.Names("src/a.cs", "vm0" + "2 and avm5x"));
        // The desktop is caught by its full hostname in any case, never by a bare word or inside a longer one.
        Assert.True(MachineNameScan.Names("docs/x.md", $"moved to {Desk.ToLowerInvariant()}."));
        Assert.True(MachineNameScan.Names("src/a.cs", Desk));
        Assert.False(MachineNameScan.Names("src/a.cs", $"home and {Desk}s and x{Desk}"));
        // ...but the neutral-name rule (app, host, core and protocol tests) is wider, fixtures included.
        Assert.True(MachineNameScan.Names("tests/AgentBridge.Host.Tests/Fixtures/a.cs", Cloud));
        Assert.True(MachineNameScan.Names("tests/AgentBridge.App.Tests/a.cs", "avm5x".ToUpperInvariant()));
        Assert.False(MachineNameScan.Names("tests/AgentBridge.App.Tests/bin/a.cs", Cloud));
        Assert.False(MachineNameScan.Names("tests/AgentBridge.Relay.Tests/a.cs", Cloud));
        Assert.True(MachineNameScan.Names(MachineNameScan.NeutralSpike, Cloud));
    }

    [Fact]
    public void Only_added_lines_count_and_hunk_lines_are_never_headers()
    {
        var diff = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -3,2 +3,3 @@\n-" + Vm + " removed\n+ok\n+++ " + Vm + "\n \n+fine\n"
            + "diff --git a/src/gone.cs b/src/gone.cs\n--- a/src/gone.cs\n+++ /dev/null\n@@ -1 +0,0 @@\n-" + Vm + "\n";
        Assert.Equal([("src/a.cs", 3, "ok"), ("src/a.cs", 4, "++ " + Vm), ("src/a.cs", 6, "fine")], MachineNameScan.Added(diff).ToArray());
        Assert.Equal(1, Scan(diff).Code);
        Assert.Equal(0, Scan(Diff("src/a.cs", 1, "nothing here")).Code);
    }

    [Theory]
    [InlineData("b/src/a.cs", "src/a.cs")]
    [InlineData("b/tests/AgentBridge.App.Tests/a b.cs\t", "tests/AgentBridge.App.Tests/a b.cs")]
    [InlineData("\"b/tests/AgentBridge.App.Tests/a\\tb.cs\"", "tests/AgentBridge.App.Tests/a\tb.cs")]
    [InlineData("\"b/src/q\\\"x\\\\y.cs\"", "src/q\"x\\y.cs")]
    [InlineData("\"b/src/caf\\303\\251.cs\"", "src/caf\u00e9.cs")]
    [InlineData("/dev/null", null)]
    [InlineData("\"b/unterminated", null)]
    public void Git_header_paths_are_read_quoted_or_tab_ended(string header, string? path) =>
        Assert.Equal(path, MachineNameScan.NewPath(header));

    [Fact]
    [Trait("Category", "Process")]
    public void A_real_git_diff_of_awkward_paths_is_scanned()
    {
        var dir = Directory.CreateTempSubdirectory("ab-mn-scan-").FullName;
        try
        {
            string Git(params string[] args)
            {
                var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
                foreach (var a in (string[])["-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "core.autocrlf=false", .. args]) start.ArgumentList.Add(a);
                using var p = System.Diagnostics.Process.Start(start)!;
                var o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
                Assert.Equal(0, p.ExitCode);
                return o;
            }
            Git("init", "-q");
            File.WriteAllText(Path.Combine(dir, "base.txt"), "x\n");
            Git("add", "."); Git("commit", "-q", "-m", "base");
            var folder = Directory.CreateDirectory(Path.Combine(dir, "tests", "AgentBridge.App.Tests")).FullName;
            File.WriteAllText(Path.Combine(folder, "a b.cs"), "ok\n" + Cloud + "\n");
            File.WriteAllText(Path.Combine(folder, "caf\u00e9.cs"), Cloud + "\n");
            Git("add", "."); Git("commit", "-q", "-m", "change");
            var diff = Git("-c", "core.quotePath=false", "diff", "-U0", "--no-color", "--no-renames", "--no-ext-diff", "HEAD^1", "HEAD", "--");
            Assert.Equal([("tests/AgentBridge.App.Tests/a b.cs", 2), ("tests/AgentBridge.App.Tests/caf\u00e9.cs", 1)],
                MachineNameScan.Added(diff).Where(l => MachineNameScan.Names(l.Path, l.Text)).Select(l => (l.Path, l.Number)).ToArray());
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_diff_git_cannot_produce_warns_and_passes_and_bad_arguments_fail()
    {
        var (code, output) = Scan(null);
        Assert.Equal(0, code);
        Assert.StartsWith("::warning title=machine names::couldn't diff HEAD^1..HEAD", output, StringComparison.Ordinal);
        using var w = new StringWriter();
        Assert.Equal(2, MachineNameScan.Run(["--base", "--head", "HEAD"], w, (_, _) => ""));
    }

    [Fact]
    [Trait("Category", "Process")]
    public void The_neutral_pattern_is_Protocol_Tests_own()
    {
        var source = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "tests", "AgentBridge.Protocol.Tests", "NeutralMachineNameTests.cs"));
        Assert.Contains($"new Regex(@\"{MachineNameScan.NeutralPattern}\"", source, StringComparison.Ordinal);
        Assert.Contains("[\"App\", \"Host\", \"Host.Core\", \"Protocol\"]", source, StringComparison.Ordinal);
        Assert.Contains(MachineNameScan.NeutralSpike.Replace("/", "\", \"", StringComparison.Ordinal), source, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void The_plan_scans_every_push_and_pull_request_change()
    {
        var ci = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"));
        Assert.Contains("""
                  - name: No fleet machine names in this change
                    if: github.event_name == 'push' || github.event_name == 'pull_request'
                    run: dotnet tools/AgentBridge.Quality/bin/Release/net10.0/agent-bridge-quality.dll machine-name-scan --base HEAD^1 --head HEAD
            """.Replace("\r\n", "\n", StringComparison.Ordinal), ci.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
    }
}
