using System.Text.Json;
using YamlDotNet.RepresentationModel;
using static AgentBridge.Quality.Tests.CiClusterFixture;

namespace AgentBridge.Quality.Tests;

public sealed class CiClusterTests
{
    [Fact]
    public void The_command_prints_each_cluster_and_writes_the_summary_and_json()
    {
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"], hoursAgo: 2));
        f.Main((900, 3, [("T.X", "Passed")]));
        var output = f.Run();
        Assert.Equal("ci-cluster: PR-LOCAL T.X on PRs #2, #1; main run 900; first seen 2026-12-15 10:00 UTC.", output.Split('\n')[0].Trim());
        Assert.Contains("| T.X | PR-LOCAL | [#2](https://github.com/o/r/pull/2), [#1](https://github.com/o/r/pull/1) | [run 900](https://github.com/o/r/actions/runs/900) | 2026-12-15 10:00 UTC |",
            f.Summary, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(f.Json);
        var cluster = json.RootElement.GetProperty("clusters")[0];
        Assert.Equal(("T.X", "PR-LOCAL", 900), (cluster.GetProperty("test").GetString(), cluster.GetProperty("class").GetString(), cluster.GetProperty("mainRun").GetInt32()));
        Assert.Equal([2, 1], cluster.GetProperty("prs").EnumerateArray().Select(p => p.GetInt32()));
        Assert.Equal("h2", cluster.GetProperty("failures")[0].GetProperty("head").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("incomplete").GetArrayLength());
    }

    [Fact]
    public void The_summary_stays_under_its_byte_cap_and_says_how_many_clusters_it_left_out()
    {
        var failures = new[] { new CiClusterFailure(1, "h1", "ubuntu", 1, 100, 1, Now, "b1"), new CiClusterFailure(2, "h2", "ubuntu", 1, 200, 2, Now, "b2") };
        var clusters = Enumerable.Range(0, 50).Select(i => new CiClusterFinding($"T.Ünïcode{i}", "UNKNOWN", failures, null, Now)).ToList();
        var summary = CiCluster.Summary("o/r", 3, clusters, [], [], maxBytes: 2_000);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(summary), 1, 2_000);
        var shown = summary.Split('\n').Count(l => l.StartsWith("| T.", StringComparison.Ordinal));
        Assert.InRange(shown, 1, 49);
        Assert.Contains($"{50 - shown} more clusters not shown; the job log lists every one.", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("not shown", CiCluster.Summary("o/r", 3, clusters, [], []), StringComparison.Ordinal);
    }

    [Fact]
    public void A_summary_that_cannot_be_written_still_leaves_the_json()
    {
        foreach (var f in new[] { new CiClusterFixture { SummaryFails = true }, new CiClusterFixture { SummaryInvalid = true } })
        {
            f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
            var output = f.Run();
            Assert.Contains("::warning::ci-cluster: couldn't write the summary (", output, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(f.Json);
            Assert.Equal("T.X", json.RootElement.GetProperty("clusters")[0].GetProperty("test").GetString());
        }
    }

    [Fact]
    public void Untrusted_test_names_cannot_break_the_table_mention_anyone_or_start_a_workflow_command()
    {
        const string evil = "Evil|`x`<b>@team\\\n::error::pwn [a](b) ##[error]x";
        var f = new CiClusterFixture();
        f.Prs(f.Failed(1, [evil]), f.Failed(2, [evil]));
        var output = f.Run();
        Assert.DoesNotContain(output.Split('\n'), line => line.StartsWith("::", StringComparison.Ordinal));
        Assert.DoesNotMatch(@"(?i)##(vso)?\[", output);
        Assert.Contains("UNKNOWN Evil|`x`<b>@team\\ : :error: :pwn [a](b) # #[error]x on PRs #1, #2", output, StringComparison.Ordinal);
        var row = f.Summary.Split('\n').Single(l => l.StartsWith("| Evil", StringComparison.Ordinal));
        Assert.StartsWith("| Evil&#124;&#96;x&#96;&lt;b&gt;&#64;team&#92; : :error: :pwn &#91;a&#93;(b) # #&#91;error&#93;x | UNKNOWN |", row, StringComparison.Ordinal);
    }

    [Fact]
    public void Unread_artifacts_are_reported_as_coverage_incomplete()
    {
        var f = new CiClusterFixture();
        f.Prs([.. Enumerable.Range(1, CiClusterSession.MaxDownloads + 1).Select(n => f.Failed(n, ["T.X"]))]);
        var output = f.Run();
        Assert.Contains("ci-cluster: coverage incomplete: PR #41 run 4100 test-hang-ubuntu-latest-1 not read (past the 40-download cap).", output, StringComparison.Ordinal);
        Assert.Contains("**Coverage incomplete:** PR #41 run 4100 test-hang-ubuntu-latest-1 not read (past the 40-download cap).", f.Summary, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(f.Json);
        Assert.Equal(1, json.RootElement.GetProperty("incomplete").GetArrayLength());
    }

    [Theory]
    [InlineData("""{"errors":[{"message":"rate limited"}]}""")]
    [InlineData("not json")]
    public void An_unreadable_pr_page_warns_and_exits_zero(string graph)
    {
        var f = new CiClusterFixture();
        f.Graphs[""] = graph;
        var output = f.Run();
        Assert.StartsWith("::warning::ci-cluster: couldn't read the armed pull requests (", output, StringComparison.Ordinal);
        Assert.Contains("ci-cluster: no test failed on two or more armed pull requests in the last 3 h.", output, StringComparison.Ordinal);
        Assert.Contains("No test failed on two or more armed pull requests.", f.Summary, StringComparison.Ordinal);
        // An unread scan is not a clean one: the output, summary and JSON say coverage is incomplete.
        Assert.Contains("ci-cluster: coverage incomplete: the armed pull requests not read.", output, StringComparison.Ordinal);
        Assert.Contains("the armed pull requests not read", f.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--hours", "0", "--hours must be")]
    [InlineData("--bogus", "x", "Unknown option --bogus.")]
    public void Bad_options_refuse(string option, string value, string message)
    {
        var output = new StringWriter();
        Assert.Equal(1, CiCluster.Run([option, value], output, _ => throw new InvalidOperationException(), _ => [], _ => "o/r", () => Now));
        Assert.Contains(message, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void Workflow_reads_only_on_failed_pr_runs_the_schedule_and_by_hand()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", "ci-cluster.yml"))));
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var on = (YamlMappingNode)root["on"];
        Assert.Equal(["workflow_run", "schedule", "workflow_dispatch"], on.Children.Keys.Select(k => k.ToString()));
        Assert.Equal(["CI"], ((YamlSequenceNode)on["workflow_run"]["workflows"]).Children.Select(c => c.ToString()));
        Assert.Equal(["completed"], ((YamlSequenceNode)on["workflow_run"]["types"]).Children.Select(c => c.ToString()));
        Assert.Equal("*/30 * * * *", ((YamlMappingNode)((YamlSequenceNode)on["schedule"]).Children[0])["cron"].ToString());
        Assert.Equal("false", root["concurrency"]["cancel-in-progress"].ToString());
        var job = (YamlMappingNode)root["jobs"]["cluster"];
        Assert.Equal("github.repository == 'danswett/agent-bridge' && (github.event_name != 'workflow_run' || (github.event.workflow_run.event == 'pull_request' && github.event.workflow_run.conclusion == 'failure'))",
            job["if"].ToString());
        Assert.Equal([("contents", "read"), ("actions", "read"), ("pull-requests", "write"), ("checks", "read"), ("statuses", "read"), ("issues", "write")],
            ((YamlMappingNode)job["permissions"]).Children.Select(p => (p.Key.ToString(), p.Value.ToString())));
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        Assert.Equal("main", steps[0]["with"]["ref"].ToString());
        Assert.Equal("false", steps[0]["with"]["persist-credentials"].ToString());
        Assert.Equal("${{ github.token }}", steps[^1]["env"]["GH_TOKEN"].ToString());
        Assert.Contains("agent-bridge-quality.dll ci-cluster --repository \"$REPOSITORY\"", steps[^1]["run"].ToString(), StringComparison.Ordinal);
    }
}
