namespace AgentBridge.Quality.Tests;

// quality/test-pages-workflow.ps1 counts its failures and must end on their exit: #4370's first head lost that tail, and the
// file then passed whatever it found. Pinned from outside the file, since a lost tail loses any check inside it too (#4425).
public class PagesGateScriptTests
{
    static string Quality(string file) => Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", file);

    [Fact]
    public void The_pages_gate_tests_end_by_failing_on_any_failure_and_never_exit_0()
    {
        var lines = File.ReadAllLines(Quality("test-pages-workflow.ps1")).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        Assert.Equal("if ($failures.Count) { exit 1 }", lines[^1]);
        Assert.DoesNotContain(lines, l => System.Text.RegularExpressions.Regex.IsMatch(l, @"(^|[;{]\s*)exit\s+0\b"));
    }

    [Theory]
    [InlineData("pages-gate.ps1")]
    [InlineData("test-pages-gate.ps1")]
    public void The_native_gate_and_combined_suite_replace_the_legacy_scripts(string file)
    {
        Assert.False(File.Exists(Quality(file)), $"{file} must be retired");
    }

    // By design, not fixed: a renamed or expired 'Pages rollback' run leaves the fence open. It stays written down where
    // the fence is decided.
    [Fact]
    public void The_rollback_fences_exact_title_edge_stays_documented()
    {
        var documentation = File.ReadAllText(Quality("README.md"));
        Assert.Contains("matched by exact run title", documentation, StringComparison.Ordinal);
        Assert.Contains("renamed title", documentation, StringComparison.Ordinal);
    }
}
