using System.IO.Compression;
using System.Security;
using System.Text;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public sealed class CiClusterTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    const string Repo = "o/r";
    const string Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    static object Check(string name, int run, string conclusion = "FAILURE", double hoursAgo = 1) => new
    {
        __typename = "CheckRun", name, conclusion, completedAt = Now.AddHours(-hoursAgo).ToString("O"),
        detailsUrl = $"https://github.com/o/r/actions/runs/{run}/job/{run}0",
    };

    static object Contexts(object[] checks, string? next = null) =>
        new { pageInfo = new { hasNextPage = next is not null, endCursor = next }, nodes = checks };

    static object Pr(int number, object[] checks, bool draft = false, bool armed = true, string? contextsNext = null) => new
    {
        number, isDraft = draft, autoMergeRequest = armed ? new { enabledAt = "2026-12-15T00:00:00Z" } : null, headRefOid = $"h{number}",
        commits = new { nodes = new[] { new { commit = new { oid = $"h{number}", statusCheckRollup = new { id = $"r{number}", contexts = Contexts(checks, contextsNext) } } } } },
    };

    static string Graph(object[] prs, string? next = null) => JsonSerializer.Serialize(new { data = new { repository = new { pullRequests = new
        { pageInfo = new { hasNextPage = next is not null, endCursor = next }, nodes = prs } } } });

    static string Artifacts(params (string Name, long Id)[] artifacts) =>
        JsonSerializer.Serialize(new { artifacts = artifacts.Select(a => new { name = a.Name, id = a.Id, expired = false, size_in_bytes = 1000 }) });

    static string Jobs(params (string Name, string Conclusion)[] jobs) =>
        JsonSerializer.Serialize(new { total_count = jobs.Length, jobs = jobs.Select(j => new { name = j.Name, conclusion = j.Conclusion }) });

    static byte[] ZipOf(Action<ZipArchive> fill)
    {
        var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true)) fill(archive);
        return bytes.ToArray();
    }

    static void Write(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    internal static byte[] Zip(params (string Test, string Outcome)[] results) => ZipOf(archive => Write(archive, "trx/a.trx",
        $"<TestRun xmlns=\"{Ns}\"><Results>" + string.Concat(results.Select(r =>
            $"<UnitTestResult testName=\"{SecurityElement.Escape(r.Test).Replace("\n", "&#10;", StringComparison.Ordinal)}\" outcome=\"{r.Outcome}\" />"))
        + "</Results></TestRun>"));

    /// <summary>A zip of .trx entries, each <paramref name="megabytes"/> of whitespace inside a TestRun once inflated.</summary>
    static byte[] Inflating(int entries, int megabytes) => ZipOf(archive =>
    {
        var space = Encoding.ASCII.GetBytes(new string(' ', 1 << 20));
        for (var i = 0; i < entries; i++)
        {
            using var stream = archive.CreateEntry($"trx/{i}.trx", CompressionLevel.Fastest).Open();
            stream.Write(Encoding.ASCII.GetBytes($"<TestRun xmlns=\"{Ns}\">"));
            for (var m = 0; m < megabytes; m++) stream.Write(space);
            stream.Write("</TestRun>"u8);
        }
    });

    sealed class Fixture
    {
        public Dictionary<string, string> Graphs { get; } = new(StringComparer.Ordinal) { [""] = Graph([]) };
        public Dictionary<string, string> Rest { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> Zips { get; } = new(StringComparer.Ordinal);
        public string MainRuns = """{"workflow_runs":[]}""";
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public List<string> Downloads { get; } = [];
        public string Summary = "";
        public string Json = "";

        public void Prs(params object[] prs) => Graphs[""] = Graph(prs);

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
                    Calls.Add(args);
                    string Var(string name) => args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..] ?? "";
                    if (args[1] == "graphql")
                        return Graphs[args.Any(a => a.Contains("node(id", StringComparison.Ordinal)) ? $"ctx:{Var("id")}:{Var("after")}" : Var("after")];
                    if (Rest.TryGetValue(args[1], out var answer)) return answer;
                    return args[1].Contains("/compare/", StringComparison.Ordinal) ? "ahead\n" : throw new InvalidOperationException($"no answer for {args[1]}");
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
        public object Shard(int pr, string[] tests, double hoursAgo = 1)
        {
            var run = pr * 100;
            Rest[$"repos/{Repo}/actions/runs/{run}/artifacts?per_page=100"] = Artifacts(("test-hang-ubuntu-latest-1", run + 1));
            Zips[$"repos/{Repo}/actions/artifacts/{run + 1}/zip"] = Zip([.. tests.Select(t => (t, "Failed")), ("Other.Passing", "Passed")]);
            return Check("product (ubuntu-latest, 1/4)", run, hoursAgo: hoursAgo);
        }

        public object Failed(int pr, string[] tests, double hoursAgo = 1) => Pr(pr, [Shard(pr, tests, hoursAgo)]);

        public void Runs(params (long Id, double HoursAgo, string Conclusion)[] runs) => MainRuns = JsonSerializer.Serialize(new
        {
            workflow_runs = runs.Select(r => new { id = r.Id, head_sha = $"m{r.Id}", conclusion = r.Conclusion, created_at = Now.AddHours(-r.HoursAgo).ToString("O") }),
        });

        public void Main(params (long Id, double HoursAgo, (string Test, string Outcome)[] Results)[] runs)
        {
            // A run with a result that isn't a pass failed, with its one product shard red.
            Runs([.. runs.Select(r => (r.Id, r.HoursAgo, r.Results.All(x => x.Outcome == "Passed") ? "success" : "failure"))]);
            foreach (var (id, _, results) in runs)
            {
                Rest[$"repos/{Repo}/actions/runs/{id}/artifacts?per_page=100"] = Artifacts(("coverage-ubuntu-latest-1", id + 1));
                Rest[$"repos/{Repo}/actions/runs/{id}/jobs?filter=latest&per_page=100"] = Jobs(("product (ubuntu-latest, 1/4)", "failure"));
                Zips[$"repos/{Repo}/actions/artifacts/{id + 1}/zip"] = Zip(results);
            }
        }

        public IEnumerable<string> Compares => Calls.Select(c => c[1]).Where(p => p.Contains("/compare/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_cluster_needs_two_armed_prs_inside_the_window()
    {
        var f = new Fixture();
        f.Shard(4, ["B.Solo"]);
        f.Prs(f.Failed(1, ["A.Shared", "B.Solo"]), f.Failed(2, ["A.Shared", "C.Old"]), f.Failed(3, ["C.Old"], hoursAgo: 4),
            Pr(4, [Check("product (ubuntu-latest, 1/4)", 400)], draft: true), Pr(5, [Check("product (ubuntu-latest, 1/4)", 400)], armed: false),
            Pr(6, [Check("product (ubuntu-latest, 1/4)", 400, "SUCCESS"), Check("product (windows-11-arm)", 400)]));
        var output = f.Run();
        Assert.Contains("UNKNOWN A.Shared on PRs #1, #2", output, StringComparison.Ordinal);
        Assert.DoesNotContain("B.Solo", output, StringComparison.Ordinal);
        Assert.DoesNotContain("C.Old", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Other.Passing", output, StringComparison.Ordinal);
        Assert.DoesNotContain(f.Calls, c => c[1] == $"repos/{Repo}/actions/runs/300/artifacts?per_page=100");
        Assert.Contains("| A.Shared | UNKNOWN | [#1](https://github.com/o/r/pull/1), [#2](https://github.com/o/r/pull/2) | none |", f.Summary, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(f.Json);
        Assert.Equal([1, 2], json.RootElement.GetProperty("clusters")[0].GetProperty("prs").EnumerateArray().Select(p => p.GetInt32()));
    }

    [Fact]
    public void Trx_is_streamed_as_namespaced_xml_with_the_worst_outcome_kept_and_not_executed_ignored()
    {
        var zip = ZipOf(archive =>
        {
            Write(archive, "x/run.TRX", $"""
                <TestRun xmlns="{Ns}"><Results>
                <!-- <UnitTestResult testName="In.Comment" outcome="Failed" -->
                <UnitTestResult testName="Retried" outcome="Failed" /><UnitTestResult outcome="Passed" testName="Retried" />
                <UnitTestResult testName="Slow" outcome="Passed" /><UnitTestResult testName="Slow" outcome="Timeout" />
                <UnitTestResult testName="Fine" outcome="Passed" /><UnitTestResult testName="Skipped" outcome="NotExecuted" />
                <Other xmlns=""><UnitTestResult testName="No.Namespace" outcome="Failed" /></Other></Results></TestRun>
                """);
            Write(archive, "notes.txt", "<UnitTestResult testName=\"Text\" outcome=\"Failed\"");
        });
        Assert.Equal(new Dictionary<string, string> { ["Retried"] = "Failed", ["Slow"] = "Timeout", ["Fine"] = "Passed" }, CiCluster.Outcomes(zip));
    }

    [Theory]
    [InlineData("main-red", "MAIN-RED T.X on PRs #1, #2; main run 900;", 3)]
    [InlineData("passed-before", "PR-LOCAL T.X on PRs #1, #2; main run 900;", 3)]
    [InlineData("passed-after-and-before", "PR-LOCAL T.X on PRs #1, #2; main run 800;", 4)]
    [InlineData("missing", "UNKNOWN T.X on PRs #1, #2; first seen", 4)]
    [InlineData("red-before-green-since", "UNKNOWN T.X on PRs #1, #2; main run 800;", 4)]
    [InlineData("newer-timeout-older-pass", "UNKNOWN T.X on PRs #1, #2; main run 900;", 3)]
    public void Clusters_are_classified_against_mains_newest_run_with_the_test(string main, string expected, int downloads)
    {
        var f = new Fixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        // The PRs failed an hour ago; a main run 0.5 h old was created after them, one 2 h old before.
        if (main == "main-red") f.Main((900, 0.5, [("T.X", "Failed")]), (800, 2, [("T.X", "Passed")]));
        if (main == "passed-before") f.Main((900, 2, [("T.X", "Passed")]), (800, 3, [("T.X", "Failed")]));
        if (main == "passed-after-and-before") f.Main((900, 0.5, [("T.X", "Passed")]), (800, 2, [("T.X", "Passed")]), (700, 3, [("T.X", "Failed")]));
        if (main == "missing") f.Main((900, 0.5, [("Else", "Passed")]), (800, 2, [("Else", "Failed")]));
        if (main == "red-before-green-since") f.Main((900, 0.5, [("T.X", "Passed")]), (800, 2, [("T.X", "Failed")]), (700, 2.5, [("T.X", "Passed")]));
        if (main == "newer-timeout-older-pass") f.Main((900, 2, [("T.X", "Timeout")]), (800, 3, [("T.X", "Passed")]));
        Assert.Contains(expected, f.Run(), StringComparison.Ordinal);
        Assert.Equal(downloads, f.Downloads.Count);
        Assert.DoesNotContain(f.Calls, c => c[1] == $"repos/{Repo}/actions/runs/{(main == "red-before-green-since" ? 700 : 600)}/artifacts?per_page=100");
    }

    [Fact]
    public void A_green_main_commit_that_isnt_an_ancestor_of_every_pr_head_is_not_pr_local()
    {
        var f = new Fixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        f.Main((900, 2, [("T.X", "Passed")]), (800, 3, [("T.X", "Passed")]));
        f.Rest[$"repos/{Repo}/compare/m900...h2"] = "behind\n"; // PR 2 is stale: based before m900
        f.Rest[$"repos/{Repo}/compare/m800...h2"] = "diverged\n";
        Assert.Contains("UNKNOWN T.X on PRs #1, #2; main run 900;", f.Run(), StringComparison.Ordinal);
        Assert.Equal([$"repos/{Repo}/compare/m900...h1", $"repos/{Repo}/compare/m900...h2", $"repos/{Repo}/compare/m800...h1", $"repos/{Repo}/compare/m800...h2"], f.Compares);
        Assert.Equal(["--jq", ".status"], f.Calls.First(c => c[1].Contains("/compare/", StringComparison.Ordinal)).Skip(2));
    }

    [Theory]
    [InlineData("failed-run", "MAIN-RED T.X on PRs #1, #2; main run 900;")]
    [InlineData("no-artifact", "UNKNOWN T.X on PRs #1, #2; main run 900;")]
    [InlineData("green-retry", "UNKNOWN T.X on PRs #1, #2; main run 900;")]
    public void A_linux_pass_never_hides_a_windows_failure_in_the_same_main_run(string run, string expected)
    {
        var f = new Fixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        f.Main((900, 2, []), (800, 3, [("T.X", "Passed")]));
        if (run != "green-retry") f.Runs((900, 2, "failure"), (800, 3, "success"));
        f.Rest[$"repos/{Repo}/actions/runs/900/artifacts?per_page=100"] = run == "no-artifact"
            ? Artifacts(("coverage-ubuntu-latest-1", 901))
            : Artifacts(("coverage-ubuntu-latest-1", 901), ("coverage-windows-latest-2", 902), ("test-hang-windows-latest-2", 903));
        f.Rest[$"repos/{Repo}/actions/runs/900/jobs?filter=latest&per_page=100"] =
            Jobs(("plan", "success"), ("product (ubuntu-latest, 1/4)", "success"), ("product (windows-latest, 2/9)", "failure"));
        f.Zips[$"repos/{Repo}/actions/artifacts/901/zip"] = Zip(("T.X", "Passed"));
        // A green run's Windows shard kept the failed first attempt beside the retry that passed (product-test-retry).
        f.Zips[$"repos/{Repo}/actions/artifacts/902/zip"] = run == "green-retry" ? Zip(("T.X", "Failed"), ("T.X", "Passed")) : Zip(("T.X", "Failed"));
        f.Zips[$"repos/{Repo}/actions/artifacts/903/zip"] = Zip(("T.X", "Failed"));
        Assert.Contains(expected, f.Run(), StringComparison.Ordinal);
        Assert.Empty(f.Compares);
        Assert.DoesNotContain(f.Calls, c => c[1] == $"repos/{Repo}/actions/runs/800/artifacts?per_page=100");
        Assert.Equal(run == "no-artifact" ? 2 : 4, f.Downloads.Count);
    }

    [Fact]
    public void Downloads_stop_at_the_cap_and_the_rest_are_recorded_not_read()
    {
        var f = new Fixture();
        f.Prs([.. Enumerable.Range(1, CiCluster.MaxDownloads + 2).Select(n => f.Failed(n, ["T.X"]))]);
        f.Main([.. Enumerable.Range(1, 10).Select(n => ((long)(10_000 + n * 10), 2.0, new[] { ("Else", "Passed") }))]);
        var output = f.Run();
        Assert.Equal(CiCluster.MaxDownloads + 10, f.Downloads.Count);
        Assert.Contains("UNKNOWN T.X", output, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(f.Json);
        Assert.Equal(["PR #41 run 4100 test-hang-ubuntu-latest-1 not read (past the 40-download cap)", "PR #42 run 4200 test-hang-ubuntu-latest-1 not read (past the 40-download cap)"],
            json.RootElement.GetProperty("incomplete").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("**Coverage incomplete:**", f.Summary, StringComparison.Ordinal);

        // A main run whose coverage goes past the cap before the test is found is UNKNOWN, even after a pass.
        var main = new Fixture();
        main.Prs(main.Failed(1, ["T.X"]), main.Failed(2, ["T.X"]));
        main.Main((900, 2, [("Else", "Passed")]), (800, 3, [("T.X", "Passed")]));
        main.Rest[$"repos/{Repo}/actions/runs/900/artifacts?per_page=100"] = Artifacts([.. Enumerable.Range(1, 45).Select(n => ($"coverage-windows-latest-{n}", (long)n))]);
        foreach (var n in Enumerable.Range(1, 45)) main.Zips[$"repos/{Repo}/actions/artifacts/{n}/zip"] = Zip(("Else", "Passed"));
        Assert.Contains("UNKNOWN T.X on PRs #1, #2; main run 900;", main.Run(), StringComparison.Ordinal);
        Assert.Equal(2 + CiCluster.MaxDownloads, main.Downloads.Count);
    }

    [Fact]
    public void A_missing_or_expired_artifact_names_no_tests()
    {
        var f = new Fixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        f.Rest[$"repos/{Repo}/actions/runs/200/artifacts?per_page=100"] =
            """{"artifacts":[{"name":"test-hang-ubuntu-latest-1","id":201,"expired":true},{"name":"coverage-ubuntu-latest-1","id":202,"expired":false}]}""";
        Assert.Contains("no test failed on two or more armed pull requests", f.Run(), StringComparison.Ordinal);
        Assert.Equal([$"repos/{Repo}/actions/artifacts/101/zip"], f.Downloads);
    }

    [Theory]
    [InlineData("listed")]
    [InlineData("download")]
    [InlineData("entries")]
    [InlineData("entry")]
    [InlineData("total")]
    public void Oversized_artifacts_are_rejected_unread(string limit)
    {
        var f = new Fixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        var path = $"repos/{Repo}/actions/artifacts/201/zip";
        if (limit == "listed") f.Rest[$"repos/{Repo}/actions/runs/200/artifacts?per_page=100"] =
            $$"""{"artifacts":[{"name":"test-hang-ubuntu-latest-1","id":201,"expired":false,"size_in_bytes":{{CiCluster.MaxArtifactBytes + 1}}}]}""";
        if (limit == "download") f.Zips[path] = new byte[CiCluster.MaxArtifactBytes + 1];
        if (limit == "entries") f.Zips[path] = ZipOf(a => { for (var i = 0; i <= CiCluster.MaxEntries; i++) Write(a, $"{i}.txt", ""); });
        if (limit == "entry") f.Zips[path] = Inflating(1, (int)(CiCluster.MaxEntryBytes >> 20) + 1);
        if (limit == "total") f.Zips[path] = Inflating(3, 40);
        var output = f.Run();
        Assert.Contains("::warning::ci-cluster: PR #2 run 200 test-hang-ubuntu-latest-1 not read (", output, StringComparison.Ordinal);
        Assert.Contains("no test failed on two or more armed pull requests", output, StringComparison.Ordinal);
        Assert.Contains("coverage incomplete: PR #2 run 200 test-hang-ubuntu-latest-1 not read", output, StringComparison.Ordinal);
        Assert.Equal(limit != "listed", f.Downloads.Contains(path));
    }

    [Fact]
    public void Prs_and_their_checks_are_read_page_by_page_and_a_page_limit_is_reported()
    {
        var f = new Fixture();
        f.Graphs[""] = Graph([Pr(1, [], contextsNext: "k1")], next: "c1");
        f.Graphs["ctx:r1:k1"] = JsonSerializer.Serialize(new { data = new { node = new { contexts = Contexts([f.Shard(1, ["T.X"])]) } } });
        f.Graphs["c1"] = Graph([f.Failed(2, ["T.X"])]);
        Assert.Contains("UNKNOWN T.X on PRs #1, #2", f.Run(), StringComparison.Ordinal);
        Assert.DoesNotContain("Coverage incomplete", f.Summary, StringComparison.Ordinal);
        // Newest first, so the page cap drops the least recently updated pull requests.
        Assert.Contains("pullRequests(states:OPEN,first:100,after:$after,orderBy:{field:UPDATED_AT,direction:DESC})", f.Calls[0][3], StringComparison.Ordinal);

        var many = new Fixture();
        many.Graphs[""] = Graph([], next: "c1");
        foreach (var n in Enumerable.Range(1, CiCluster.MaxPrPages)) many.Graphs[$"c{n}"] = Graph([], next: $"c{n + 1}");
        Assert.Contains("coverage incomplete: open pull requests past 500", many.Run(), StringComparison.Ordinal);
        Assert.Equal(CiCluster.MaxPrPages, many.Calls.Count(c => c[1] == "graphql"));
        Assert.Contains("**Coverage incomplete:** open pull requests past 500", many.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"errors":[{"message":"rate limited"}]}""", "couldn't read the armed pull requests")]
    [InlineData("not json", "couldn't read the armed pull requests")]
    [InlineData(null, "run 200's artifacts unreadable")]
    public void Read_failures_warn_and_exit_zero(string? graph, string warning)
    {
        var f = new Fixture();
        f.Prs(f.Failed(1, ["T.X"]), f.Failed(2, ["T.X"]));
        if (graph is null) f.Rest.Remove($"repos/{Repo}/actions/runs/200/artifacts?per_page=100");
        else f.Graphs[""] = graph;
        var output = f.Run();
        Assert.Contains("::warning::ci-cluster: ", output, StringComparison.Ordinal);
        Assert.Contains(warning, output, StringComparison.Ordinal);
    }

    [Fact]
    public void Untrusted_test_names_cannot_break_the_table_mention_anyone_or_start_a_workflow_command()
    {
        const string evil = "Evil|`x`<b>@team\\\n::error::pwn [a](b) ##[error]x ##VSO[task.setvariable]y";
        var f = new Fixture();
        f.Prs(f.Failed(1, [evil]), f.Failed(2, [evil]));
        var output = f.Run();
        Assert.DoesNotContain(output.Split('\n'), line => line.StartsWith("::", StringComparison.Ordinal) && !line.StartsWith("::warning::ci-cluster: ", StringComparison.Ordinal));
        Assert.Contains("UNKNOWN Evil|`x`<b>@team\\ : :error: :pwn [a](b) # #[error]x # #VSO[task.setvariable]y on PRs #1, #2", output, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?i)##(vso)?\[", output);
        var row = f.Summary.Split('\n').Single(l => l.Contains("Evil", StringComparison.Ordinal));
        Assert.StartsWith("| Evil&#124;&#96;x&#96;&lt;b&gt;&#64;team&#92; : :error: :pwn &#91;a&#93;(b) # #&#91;error&#93;x # #VSO&#91;task.setvariable&#93;y | UNKNOWN |", row, StringComparison.Ordinal);
        Assert.DoesNotContain("@", row, StringComparison.Ordinal);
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
