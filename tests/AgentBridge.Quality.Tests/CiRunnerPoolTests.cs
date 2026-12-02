using System.Diagnostics;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

[Trait("Category", "Process")]
public class CiRunnerPoolTests
{
    static YamlMappingNode Plan()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(
            ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        return (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"])["plan"];
    }

    static List<YamlMappingNode> Steps() => ((YamlSequenceNode)Plan()["steps"]).Children.Cast<YamlMappingNode>().ToList();
    static string Text(YamlMappingNode node, string key) => node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value.ToString() : "";
    static YamlMappingNode Step(string id) => Steps().Single(s => Text(s, "id") == id);
    static object Runner(string pool, string status = "online", bool busy = false, bool rotated = false)
        => new { status, busy, labels = new[] { "self-hosted", "Windows", "X64", rotated ? "removed" : "ab-ci", pool }.Select(name => new { name }) };

    [Fact]
    public void Missing_credentials_and_failed_or_skipped_pool_steps_keep_every_shard_hosted()
    {
        Assert.Equal("${{ steps.runner-pool.outcome == 'success' && steps.runner-pool.outputs.shards || '[]' }}",
            Text((YamlMappingNode)Plan()["outputs"], "ab-ci-shards"));
        var credentials = Step("pool-credentials");
        Assert.Equal("${{ secrets.AB_CI_AUTOMATION_APP_PRIVATE_KEY != '' }}", Text((YamlMappingNode)credentials["env"], "HAS_POOL_KEY"));
        Assert.Equal("steps.pool-credentials.outputs.available == 'true'", Text(Step("pool-token"), "if"));
        Assert.Equal("6005029", Text((YamlMappingNode)Step("pool-token")["with"], "app-id"));
        Assert.Equal("read", Text((YamlMappingNode)Step("pool-token")["with"], "permission-administration"));
        Assert.Equal("steps.pool-token.outcome == 'success'", Text(Step("runner-pool"), "if"));
        foreach (var id in new[] { "pool-token", "runner-pool" })
        {
            Assert.Equal("true", Text(Step(id), "continue-on-error"));
            Assert.Equal("1", Text(Step(id), "timeout-minutes"));
        }
        Assert.True(Steps().FindIndex(s => Text(s, "id") == "runner-pool") < Steps().FindIndex(s => Text(s, "uses").StartsWith("actions/checkout@", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("push", 0, "[]")]
    [InlineData("push", 1, "[1]")]
    [InlineData("push", 3, "[1,2,3]")]
    [InlineData("push", 5, "[1,2,3,4]")]
    [InlineData("pull_request", 0, "[]")]
    [InlineData("pull_request", 1, "[3]")]
    [InlineData("pull_request", 3, "[3,4]")]
    public void Only_idle_capacity_in_the_correct_pool_is_assigned_and_the_rest_overflows(string eventName, int count, string expected)
    {
        var pool = eventName == "push" ? "ab-ci-main" : "ab-ci-pr";
        var pages = new[] {
            new { runners = new[] { Runner(pool, busy: true), Runner(pool, status: "offline"), Runner(pool, rotated: true), Runner(pool == "ab-ci-main" ? "ab-ci-pr" : "ab-ci-main") } },
            new { runners = Enumerable.Range(0, count).Select(_ => Runner(pool)).ToArray() },
        };
        Assert.Equal(expected, RunPool(eventName, JsonSerializer.Serialize(pages)));
    }

    [Theory]
    [InlineData("not json", false)]
    [InlineData("[{}]", false)]
    [InlineData("[]", true)]
    public void Api_errors_and_unreadable_inventory_fail_open_to_hosted(string pages, bool fail)
        => Assert.Equal("[]", RunPool("push", pages, fail));

    [Fact]
    public void A_runner_labelled_for_both_pools_disables_self_hosting_even_with_other_idle_capacity()
    {
        var labels = new[] { "self-hosted", "windows", "x64", "ab-ci", "ab-ci-main", "ab-ci-pr" }.Select(name => new { name });
        var pages = JsonSerializer.Serialize(new[] { new { runners = new object[] { new { status = "online", busy = false, labels }, Runner("ab-ci-pr") } } });
        Assert.Equal("[]", RunPool("pull_request", pages));
    }

    static string RunPool(string eventName, string pages, bool fail = false)
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            var start = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment.Remove("GH_TOKEN");
            start.Environment.Remove("GITHUB_TOKEN");
            start.Environment["EVENT"] = eventName;
            start.Environment["POOL_PAGES"] = pages;
            start.Environment["POOL_SCRIPT"] = Text(Step("runner-pool"), "run");
            start.Environment["POOL_FAIL"] = fail ? "1" : "0";
            start.Environment["GITHUB_OUTPUT"] = Path.Combine(folder, "output");
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                "$ErrorActionPreference = 'Stop'; function gh { $global:LASTEXITCODE = [int]$env:POOL_FAIL; $env:POOL_PAGES }; & ([scriptblock]::Create($env:POOL_SCRIPT))" })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pwsh did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("Runner pool test timed out."); }
            Assert.True(process.ExitCode == 0, output.Result + error.Result);
            return File.ReadAllText(Path.Combine(folder, "output")).Trim()["shards=".Length..];
        }
        finally { Fixture.Delete(folder); }
    }
}
