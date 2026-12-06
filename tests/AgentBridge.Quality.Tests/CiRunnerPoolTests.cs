using System.Diagnostics;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

[Trait("Category", "Process")]
public class CiRunnerPoolTests
{
    static YamlMappingNode Jobs()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(
            ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci.yml"))));
        return (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["jobs"];
    }

    static YamlMappingNode Pool() => (YamlMappingNode)Jobs()["runner-pool"];
    static List<YamlMappingNode> Steps() => ((YamlSequenceNode)Pool()["steps"]).Children.Cast<YamlMappingNode>().ToList();
    static string Text(YamlMappingNode node, string key) => node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value.ToString() : "";
    static YamlMappingNode Step(string id) => Steps().Single(s => Text(s, "id") == id);
    static object Runner(string pool, string status = "online", bool busy = false, bool rotated = false)
        => new { status, busy, labels = new[] { "self-hosted", "Windows", "X64", rotated ? "removed" : "ab-ci", pool }.Select(name => new { name }) };

    [Fact]
    public void Missing_credentials_and_failed_or_skipped_pool_steps_keep_every_shard_hosted()
    {
        var outputs = (YamlMappingNode)Pool()["outputs"];
        Assert.Equal("${{ steps.runner-pool.outcome == 'success' && steps.runner-pool.outputs.shards || '[]' }}", Text(outputs, "shards"));
        var credentials = Step("pool-credentials");
        Assert.StartsWith("vars.AB_CI_RUNNER_POOLS == 'true' && vars.AB_CI_SELF_HOSTED == 'true' && ", Text(credentials, "if"), StringComparison.Ordinal);
        Assert.Equal("${{ secrets.AB_CI_AUTOMATION_APP_PRIVATE_KEY != '' }}", Text((YamlMappingNode)credentials["env"], "HAS_POOL_KEY"));
        Assert.Equal("steps.pool-credentials.outputs.available == 'true'", Text(Step("pool-token"), "if"));
        Assert.Equal("read", Text((YamlMappingNode)Step("pool-token")["with"], "permission-administration"));
        Assert.Equal("steps.pool-token.outcome == 'success'", Text(Step("runner-pool"), "if"));
        foreach (var id in new[] { "pool-token", "runner-pool" })
        {
            Assert.Equal("true", Text(Step(id), "continue-on-error"));
            Assert.Equal("1", Text(Step(id), "timeout-minutes"));
        }
        Assert.Contains("runner-pool", ((YamlSequenceNode)((YamlMappingNode)Jobs()["product"])["needs"]).Children.Select(n => n.ToString()));
    }

    // #5038 review: the token action keeps the App token in its job for the post-job revoke, so the key and token stay
    // in a job that runs no repository code, holds no GITHUB_TOKEN permissions and hands on only the shard list.
    [Fact]
    public void The_pool_token_never_shares_a_job_with_repository_code()
    {
        Assert.Empty((YamlMappingNode)Pool()["permissions"]);
        Assert.Equal(["shards"], ((YamlMappingNode)Pool()["outputs"]).Children.Keys.Select(k => k.ToString()));
        Assert.All(Steps(), s => Assert.Matches(@"^(actions/create-github-app-token@[0-9a-f]{40})?$", Text(s, "uses")));
        Assert.All(Steps(), s => Assert.DoesNotMatch(@"\./|tools[/\\]|\.ps1|dotnet", Text(s, "run")));
        foreach (var job in Jobs().Children.Where(p => p.Key.ToString() != "runner-pool"))
        {
            var yaml = new StringWriter();
            new YamlStream(new YamlDocument(job.Value)).Save(yaml, assignAnchors: false);
            Assert.DoesNotContain("AB_CI_AUTOMATION_APP_PRIVATE_KEY", yaml.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("create-github-app-token", yaml.ToString(), StringComparison.Ordinal);
        }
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
            new { total_count = 4 + count, runners = new[] { Runner(pool, busy: true), Runner(pool, status: "offline"), Runner(pool, rotated: true), Runner(pool == "ab-ci-main" ? "ab-ci-pr" : "ab-ci-main") } },
            new { total_count = 4 + count, runners = Enumerable.Range(0, count).Select(_ => Runner(pool)).ToArray() },
        };
        Assert.Equal(expected, RunPool(eventName, JsonSerializer.Serialize(pages)));
    }

    // #5532: GitHub lists at most 100 runners per page, so idle capacity past the 100th runner is only on a later
    // page, and a read that stopped early must not pass as the whole inventory.
    [Theory]
    [InlineData(2, false, "[1,2,3]")]
    [InlineData(1, false, "[]")]
    [InlineData(1, true, "[]")]
    public void Eligible_runners_are_counted_across_every_page_and_a_missing_or_failed_page_stays_hosted(int pagesRead, bool fail, string expected)
    {
        var runners = Enumerable.Range(0, 101).Select(i => i is 0 or 50 or 100
            ? Runner("ab-ci-main")
            : Runner("ab-ci-main", status: i % 2 == 0 ? "offline" : "online", busy: i % 2 == 1)).ToArray();
        var pages = runners.Chunk(100).Take(pagesRead).Select(page => new { total_count = 101, runners = page });
        Assert.Equal(expected, RunPool("push", JsonSerializer.Serialize(pages), fail));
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
        var pages = JsonSerializer.Serialize(new[] { new { total_count = 2, runners = new object[] { new { status = "online", busy = false, labels }, Runner("ab-ci-pr") } } });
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
                // Like gh, all pages come back as one JSON array only with --paginate --slurp.
                "$ErrorActionPreference = 'Stop'; function gh { $global:LASTEXITCODE = [int]$env:POOL_FAIL; if ('--paginate' -in $args -and '--slurp' -in $args) { $env:POOL_PAGES } }; & ([scriptblock]::Create($env:POOL_SCRIPT))" })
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
