using System.IO.Compression;
using System.Text;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class CiClusterTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    const string Repo = "o/r";

    static object Check(string name, int run, string conclusion = "FAILURE", double hoursAgo = 1) => new
    {
        __typename = "CheckRun", name, conclusion, completedAt = Now.AddHours(-hoursAgo).ToString("O"),
        detailsUrl = $"https://github.com/o/r/actions/runs/{run}/job/{run}0",
    };

    static object Pr(int number, object[] checks, bool draft = false, bool armed = true) => new
    {
        number, isDraft = draft, autoMergeRequest = armed ? new { enabledAt = "2026-12-15T00:00:00Z" } : null, headRefOid = $"h{number}",
        commits = new { nodes = new[] { new { commit = new { oid = $"h{number}", statusCheckRollup = new { contexts = new { nodes = checks } } } } } },
    };

    static string Graph(params object[] prs) =>
        JsonSerializer.Serialize(new { data = new { repository = new { pullRequests = new { nodes = prs } } } });

    static string Artifacts(params (string Name, long Id)[] artifacts) =>
        JsonSerializer.Serialize(new { artifacts = artifacts.Select(a => new { name = a.Name, id = a.Id, expired = false }) });

    internal static byte[] Zip(params (string Test, string Outcome)[] results)
    {
        var trx = new StringBuilder("<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>");
        foreach (var (test, outcome) in results) trx.Append($"<UnitTestResult testName=\"{test}\" outcome=\"{outcome}\" />");
        var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(archive.CreateEntry("trx/a.trx").Open()))
            writer.Write(trx.Append("</Results></TestRun>"));
        return bytes.ToArray();
    }

    sealed class Fixture
    {
        public string Graph = CiClusterTests.Graph();
        public Dictionary<string, string> Rest { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> Zips { get; } = new(StringComparer.Ordinal);
        public string MainRuns = """{"workflow_runs":[]}""";
        public List<string> Calls { get; } = [];
        public List<string> Downloads { get; } = [];
        public string Summary = "";
        public string Json = "";

        public string Run(params string[] extra)
        {
            Rest[$"repos/{Repo}/actions/workflows/ci.yml/runs?branch=main&event=push&status=completed&per_page=10"] = MainRuns;
            var dir = Directory.CreateTempSubdirectory("ci-cluster-");
            try
            {
                var summary = Path.Combine(dir.FullName, "summary.md");
                var json = Path.Combine(dir.FullName, "out.json");
                var output = new StringWriter();
                var code = CiCluster.Run(["--repository", Repo, "--out", json, .. extra], output, args =>
                {
                    Calls.Add(args[1]);
                    return args[1] == "graphql" ? Graph : Rest.TryGetValue(args[1], out var answer) ? answer : throw new InvalidOperationException($"no answer for {args[1]}");
                }, path => { Downloads.Add(path); return Zips.TryGetValue(path, out var zip) ? zip : throw new InvalidOperationException("no zip"); },
                    name => name == "GITHUB_STEP_SUMMARY" ? summary : null, () => Now);
                Assert.Equal(0, code);
                Summary = File.Exists(summary) ? File.ReadAllText(summary) : "";
                Json = File.ReadAllText(json);
                return output.ToString();
            }
            finally { dir.Delete(recursive: true); }
        }

        /// <summary>A failed product shard on PR <paramref name="pr"/> (run = pr * 100) whose test-hang artifact fails <paramref name="tests"/>.</summary>
        public object Failed(int pr, string[] tests, double hoursAgo = 1, string os = "ubuntu-latest", int shard = 1)
        {
            var run = pr * 100;
            Rest[$"repos/{Repo}/actions/runs/{run}/artifacts?per_page=100"] = Artifacts(($"test-hang-{os}-{shard}", run + 1));
            Zips[$"repos/{Repo}/actions/artifacts/{run + 1}/zip"] = Zip([.. tests.Select(t => (t, "Failed")), ("Other.Passing", "Passed")]);
            return Pr(pr, [Check($"product ({os}, {shard}/4)", run, hoursAgo: hoursAgo)]);
        }

        public void Main(params (long Id, double HoursAgo, (string Test, string Outcome)[] Results)[] runs)
        {
            MainRuns = JsonSerializer.Serialize(new { workflow_runs = runs.Select(r => new { id = r.Id, created_at = Now.AddHours(-r.HoursAgo).ToString("O") }) });
            foreach (var (id, _, results) in runs)
            {
                Rest[$"repos/{Repo}/actions/runs/{id}/artifacts?per_page=100"] = Artifacts(("coverage-ubuntu-latest-1", id + 1));
                Zips[$"repos/{Repo}/actions/artifacts/{id + 1}/zip"] = Zip(results);
            }
        }
    }

    [Fact]
    public void A_cluster_needs_two_armed_prs_inside_the_window()
    {
        var f = new Fixture();
        f.Failed(4, ["B.Solo"]);
        f.Graph = Graph(f.Failed(1, ["A.Shared", "B.Solo"]), f.Failed(2, ["A.Shared", "C.Old"]), f.Failed(3, ["C.Old"], hoursAgo: 4),
            Pr(4, [Check("product (ubuntu-latest, 1/4)", 400)], draft: true), Pr(5, [Check("product (ubuntu-latest, 1/4)", 400)], armed: false),
            Pr(6, [Check("product (ubuntu-latest, 1/4)", 400, "SUCCESS"), Check("product (windows-11-arm)", 400)]));
        var output = f.Run();
        Assert.Contains("UNKNOWN A.Shared on PRs #1, #2", output, StringComparison.Ordinal);
        Assert.DoesNotContain("B.Solo", output, StringComparison.Ordinal);
        Assert.DoesNotContain("C.Old", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Other.Passing", output, StringComparison.Ordinal);
        Assert.DoesNotContain($"repos/{Repo}/actions/runs/300/artifacts?per_page=100", f.Calls);
        Assert.Contains("| `A.Shared` | UNKNOWN | [#1](https://github.com/o/r/pull/1), [#2](https://github.com/o/r/pull/2) | none |", f.Summary, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(f.Json);
        Assert.Equal([1, 2], json.RootElement.GetProperty("clusters")[0].GetProperty("prs").EnumerateArray().Select(p => p.GetInt32()));
    }

    [Fact]
    public void Trx_is_read_as_namespaced_xml_with_failed_winning_and_not_executed_ignored()
    {
        const string trx = """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
            <!-- <UnitTestResult testName="In.Comment" outcome="Failed" -->
            <UnitTestResult testName="Retried" outcome="Failed" /><UnitTestResult outcome="Passed" testName="Retried" />
            <UnitTestResult testName="Fine" outcome="Passed" /><UnitTestResult testName="Skipped" outcome="NotExecuted" />
            <Other xmlns=""><UnitTestResult testName="No.Namespace" outcome="Failed" /></Other></Results></TestRun>
            """;
        var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(archive.CreateEntry("x/run.TRX").Open())) w.Write(trx);
            using (var w = new StreamWriter(archive.CreateEntry("notes.txt").Open())) w.Write("<UnitTestResult testName=\"Text\" outcome=\"Failed\"");
        }
        Assert.Equal(new Dictionary<string, string> { ["Retried"] = "Failed", ["Fine"] = "Passed" }, CiCluster.Outcomes(bytes.ToArray()));
    }

    [Theory]
    [InlineData("main-red", "MAIN-RED T.X on PRs #1, #2; main run 900;", 3)]
    [InlineData("passed-before", "PR-LOCAL T.X on PRs #1, #2; main run 900;", 3)]
    [InlineData("passed-after-and-before", "PR-LOCAL T.X on PRs #1, #2; main run 800;", 4)]
    [InlineData("missing", "UNKNOWN T.X on PRs #1, #2; first seen", 4)]
    public void Clusters_are_classified_against_mains_newest_run_with_the_test(string main, string expected, int downloads)
    {
        var f = new Fixture();
        f.Graph = Graph(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        // The PRs failed an hour ago; a main run 0.5 h old was created after them, one 2 h old before.
        if (main == "main-red") f.Main((900, 0.5, [("T.X", "Failed")]), (800, 2, [("T.X", "Passed")]));
        if (main == "passed-before") f.Main((900, 2, [("T.X", "Passed")]), (800, 3, [("T.X", "Failed")]));
        if (main == "passed-after-and-before") f.Main((900, 0.5, [("T.X", "Passed")]), (800, 2, [("T.X", "Passed")]), (700, 3, [("T.X", "Failed")]));
        if (main == "missing") f.Main((900, 0.5, [("Else", "Passed")]), (800, 2, [("Else", "Failed")]));
        Assert.Contains(expected, f.Run(), StringComparison.Ordinal);
        Assert.Equal(downloads, f.Downloads.Count);
    }

    [Fact]
    public void Main_red_before_the_failures_and_green_since_is_unknown_and_reading_stops_once_resolved()
    {
        var f = new Fixture();
        f.Graph = Graph(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        f.Main((900, 0.5, [("T.X", "Passed")]), (800, 2, [("T.X", "Failed")]), (700, 2.5, [("T.X", "Passed")]));
        Assert.Contains("UNKNOWN T.X on PRs #1, #2; main run 800;", f.Run(), StringComparison.Ordinal);
        Assert.DoesNotContain($"repos/{Repo}/actions/runs/700/artifacts?per_page=100", f.Calls);
    }

    [Fact]
    public void Downloads_stop_at_the_cap_and_the_rest_are_recorded_not_read()
    {
        var f = new Fixture();
        f.Graph = Graph([.. Enumerable.Range(1, CiCluster.MaxDownloads + 2).Select(n => f.Failed(n, ["T.X"]))]);
        f.Main([.. Enumerable.Range(1, 10).Select(n => ((long)(10_000 + n * 10), 2.0, new[] { ("Else", "Passed") }))]);
        var output = f.Run();
        Assert.Equal(CiCluster.MaxDownloads + 10, f.Downloads.Count);
        Assert.Contains("UNKNOWN T.X", output, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(f.Json);
        Assert.Equal(["PR #41 run 4100 test-hang-ubuntu-latest-1", "PR #42 run 4200 test-hang-ubuntu-latest-1"],
            json.RootElement.GetProperty("notRead").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("Not read (past the 40-download cap)", f.Summary, StringComparison.Ordinal);

        var main = new Fixture();
        main.Graph = Graph(main.Failed(1, ["T.X"]), main.Failed(2, ["T.X"]));
        main.Main((900, 2, [("Else", "Passed")]));
        main.Rest[$"repos/{Repo}/actions/runs/900/artifacts?per_page=100"] = Artifacts([.. Enumerable.Range(1, 45).Select(n => ($"coverage-windows-latest-{n}", (long)n))]);
        foreach (var n in Enumerable.Range(1, 45)) main.Zips[$"repos/{Repo}/actions/artifacts/{n}/zip"] = Zip(("Else", "Passed"));
        main.Run();
        Assert.Equal(2 + CiCluster.MaxDownloads, main.Downloads.Count);
    }

    [Fact]
    public void A_missing_or_expired_artifact_names_no_tests()
    {
        var f = new Fixture();
        f.Graph = Graph(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        f.Rest[$"repos/{Repo}/actions/runs/200/artifacts?per_page=100"] =
            """{"artifacts":[{"name":"test-hang-ubuntu-latest-1","id":201,"expired":true},{"name":"coverage-ubuntu-latest-1","id":202,"expired":false}]}""";
        Assert.Contains("no test failed on two or more armed pull requests", f.Run(), StringComparison.Ordinal);
        Assert.Equal([$"repos/{Repo}/actions/artifacts/101/zip"], f.Downloads);
    }

    [Theory]
    [InlineData("""{"errors":[{"message":"rate limited"}]}""", "couldn't read the armed pull requests")]
    [InlineData("not json", "couldn't read the armed pull requests")]
    [InlineData(null, "run 200's artifacts unreadable")]
    public void Read_failures_warn_and_exit_zero(string? graph, string warning)
    {
        var f = new Fixture();
        f.Graph = Graph(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        if (graph is null) f.Rest.Remove($"repos/{Repo}/actions/runs/200/artifacts?per_page=100");
        else f.Graph = graph;
        var output = f.Run();
        Assert.Contains("::warning::ci-cluster: ", output, StringComparison.Ordinal);
        Assert.Contains(warning, output, StringComparison.Ordinal);
    }

    [Fact]
    public void Bad_options_refuse()
    {
        var output = new StringWriter();
        Assert.Equal(1, CiCluster.Run(["--hours", "0"], output, _ => throw new InvalidOperationException(), _ => [], _ => "o/r", () => Now));
        Assert.Contains("--hours must be", output.ToString(), StringComparison.Ordinal);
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
        Assert.Equal([("contents", "read"), ("actions", "read"), ("pull-requests", "read")],
            ((YamlMappingNode)job["permissions"]).Children.Select(p => (p.Key.ToString(), p.Value.ToString())));
        var steps = ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToArray();
        Assert.Equal("main", steps[0]["with"]["ref"].ToString());
        Assert.Equal("false", steps[0]["with"]["persist-credentials"].ToString());
        Assert.Equal("${{ github.token }}", steps[^1]["env"]["GH_TOKEN"].ToString());
        Assert.Contains("agent-bridge-quality.dll ci-cluster --repository \"$REPOSITORY\"", steps[^1]["run"].ToString(), StringComparison.Ordinal);
    }
}
