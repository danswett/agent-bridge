using System.Diagnostics;
using YamlDotNet.RepresentationModel;
using Xunit;

namespace AgentBridge.Quality.Tests;

// What a self-hosted run publishes of its test results (quality/stage-test-results.ps1): the cases are in
// quality/test-public-results.ps1, offline, with made-up names.
public sealed class CiPublicResultsTests
{
    [Fact]
    public void Diagnostic_staging_is_best_effort_but_uploads_require_successfully_rebuilt_outputs_including_retries_and_hangs()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        var jobs = (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode).Children[new YamlScalarNode("jobs")];
        foreach (var (job, stage, directory, count) in new[] {
            ("product", "public-results", "public-product-results", 3),
            ("app", "selftest-text", "public-selftest", 1),
            ("app-installer", "installed-selftest-text", "public-installed-selftest", 1) })
        {
            string Field(YamlMappingNode node, string key) => node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value.ToString() : "";
            var steps = (YamlSequenceNode)((YamlMappingNode)jobs.Children[new YamlScalarNode(job)]).Children[new YamlScalarNode("steps")];
            var staging = steps.Children.Cast<YamlMappingNode>().Single(s => Field(s, "id") == stage);
            Assert.Equal("true", Field(staging, "continue-on-error"));
            Assert.Contains("agent-bridge-quality.dll stage-ci-diagnostics --kind", Field(staging, "run"), StringComparison.Ordinal);
            Assert.Contains(directory, Field(staging, "run"), StringComparison.Ordinal);
            if (job == "product")
                foreach (var pool in new[] { "github-hosted", "self-hosted" })
                    Assert.Contains($"runner.environment == '{pool}'", Field(staging, "if"), StringComparison.Ordinal);
            var uploads = steps.Children.Cast<YamlMappingNode>().Where(s => Field(s, "uses").StartsWith("actions/upload-artifact", StringComparison.Ordinal))
                .Where(s => Field((YamlMappingNode)s.Children[new YamlScalarNode("with")], "name").StartsWith(job == "product" ? "coverage-" : job == "app" ? "app-self-test-" : "app-installer-self-test-", StringComparison.Ordinal)
                    || job == "product" && Field((YamlMappingNode)s.Children[new YamlScalarNode("with")], "name").StartsWith("test-hang-", StringComparison.Ordinal)).ToArray();
            Assert.Equal(count, uploads.Length);
            foreach (var upload in uploads)
            {
                var options = (YamlMappingNode)upload.Children[new YamlScalarNode("with")];
                Assert.Contains($"steps.{stage}.outcome == 'success'", Field(upload, "if"), StringComparison.Ordinal);
                if (job == "product") Assert.EndsWith("-${{ matrix.os }}-${{ matrix.shard }}", Field(options, "name"), StringComparison.Ordinal);
                if (job != "product") Assert.Contains("runner.environment == 'github-hosted'", Field(upload, "if"), StringComparison.Ordinal);
                Assert.Contains(Field(options, "path"), new[] { "${{ runner.temp }}/" + directory + "/", "${{ runner.temp }}/" + directory + "/trx/" });
            }
        }
    }

    [Fact, Trait("Category", "Process")]
    public async Task Published_test_results_carry_class_method_outcome_and_times_only()
        => await RunScript("test-public-results.ps1");

    [Fact, Trait("Category", "Process")]
    public async Task Product_crash_check_accepts_only_successfully_staged_sanitized_hang_results()
        => await RunScript("test-product-crash.ps1");

    private static async Task RunScript(string name)
    {
        var script = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", name);
        var start = new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-File", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"quality/{name} did not finish in 180 s.");
        }
        Assert.True(process.ExitCode == 0, $"{await output}\n{await error}");
    }
}
