using System.Diagnostics;
using Xunit;

namespace AgentBridge.Quality.Tests;

// What a self-hosted run publishes of its test results (quality/stage-test-results.ps1): the cases are in
// quality/test-public-results.ps1, offline, with made-up names.
public sealed class CiPublicResultsTests
{
    [Fact, Trait("Category", "Process")]
    public async Task Published_test_results_carry_class_method_outcome_and_times_only()
    {
        var script = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "test-public-results.ps1");
        var start = new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-File", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("quality/test-public-results.ps1 did not finish in 180 s.");
        }
        Assert.True(process.ExitCode == 0, $"{await output}\n{await error}");
    }
}
