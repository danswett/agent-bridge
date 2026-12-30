using System.Text.Json;

namespace AgentBridge.Quality.Tests;

/// <summary>Stand-ins for gh and artifact downloads for the CI cluster tests: nothing reaches GitHub.</summary>
sealed class CiClusterFixture
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    internal const string Repo = "o/r";

    internal static object Check(string name, int run, string conclusion = "FAILURE", double hoursAgo = 1) => new
    {
        __typename = "CheckRun", name, conclusion, completedAt = Now.AddHours(-hoursAgo).ToString("O"),
        detailsUrl = $"https://github.com/o/r/actions/runs/{run}/job/{run}0",
    };

    internal static object Contexts(object[] checks, string? next = null) =>
        new { pageInfo = new { hasNextPage = next is not null, endCursor = next }, nodes = checks };

    /// <summary>A pull request's latest auto-merge event: disarmed (or, with <paramref name="armed"/>, armed) by <paramref name="login"/>.</summary>
    internal static object AutoMerge(string login, string actor = "Bot", bool armed = false) =>
        new { __typename = armed ? "AutoMergeEnabledEvent" : "AutoMergeDisabledEvent", actor = new { __typename = actor, login } };

    internal static object Pr(int number, object[] checks, bool draft = false, bool armed = true, string? contextsNext = null, object? lastAutoMerge = null) => new
    {
        number, isDraft = draft, autoMergeRequest = armed ? new { enabledAt = "2026-12-15T00:00:00Z" } : null, headRefOid = $"h{number}", headRefName = $"b{number}",
        timelineItems = new { nodes = lastAutoMerge is null ? [] : new[] { lastAutoMerge } },
        commits = new { nodes = new[] { new { commit = new { oid = $"h{number}", statusCheckRollup = new { id = $"r{number}", contexts = Contexts(checks, contextsNext) } } } } },
    };

    internal static string Graph(object[] prs, string? next = null) => JsonSerializer.Serialize(new { data = new { repository = new { pullRequests = new
        { pageInfo = new { hasNextPage = next is not null, endCursor = next }, nodes = prs } } } });

    internal static string Artifacts(params (string Name, long Id)[] artifacts) =>
        JsonSerializer.Serialize(new { artifacts = artifacts.Select(a => new { name = a.Name, id = a.Id, expired = false, size_in_bytes = 1000 }) });

    public Dictionary<string, string> Graphs { get; } = new(StringComparer.Ordinal) { [""] = Graph([]) };
    public Dictionary<string, string> Rest { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, byte[]> Zips { get; } = new(StringComparer.Ordinal);
    public List<IReadOnlyList<string>> Calls { get; } = [];
    public List<string> Downloads { get; } = [];
    /// <summary>Every write (a gh call with -X), joined by spaces; each answers <see cref="Created"/>.</summary>
    public List<IReadOnlyList<string>> Writes { get; } = [];
    public string Created { get; set; } = "77\n";

    public void Prs(params object[] prs) => Graphs[""] = Graph(prs);

    internal string Gh(IReadOnlyList<string> args)
    {
        if (args.Contains("-X")) { Writes.Add(args); return Created; }
        Calls.Add(args);
        string Var(string name) => args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..] ?? "";
        if (args[1] == "graphql")
            return Graphs[args.Any(a => a.Contains("node(id", StringComparison.Ordinal)) ? $"ctx:{Var("id")}:{Var("after")}" : Var("after")];
        if (Rest.TryGetValue(args[1], out var answer)) return answer;
        if (args[1].Contains("&page=", StringComparison.Ordinal)) return "0\n"; // no open ci-cluster issue, no marked comment
        return args[1].Contains("/compare/", StringComparison.Ordinal) ? "ahead\n" : throw new InvalidOperationException($"no answer for {args[1]}");
    }

    internal byte[] Download(string path)
    {
        Downloads.Add(path);
        return Zips.TryGetValue(path, out var zip) ? zip : throw new InvalidOperationException("no zip");
    }

    public CiClusterSession Session() => new(Repo, Gh, Download);

    /// <summary>The clusters in the last 3 hours, and the session's warnings and unread record.</summary>
    public (IReadOnlyList<(string Test, IReadOnlyList<CiClusterFailure> Failures)> Clusters, CiClusterSession Session) Clusters()
    {
        var s = Session();
        return (CiClusterPrs.Clusters(s, Now.AddHours(-3)), s);
    }

    /// <summary>A failed product shard on PR <paramref name="pr"/> (run = pr * 100) whose test-hang artifact fails <paramref name="tests"/>.</summary>
    public object Shard(int pr, string[] tests, double hoursAgo = 1)
    {
        var run = pr * 100;
        Rest[$"repos/{Repo}/actions/runs/{run}/artifacts?per_page=100"] = Artifacts(("test-hang-ubuntu-latest-1", run + 1));
        Zips[$"repos/{Repo}/actions/artifacts/{run + 1}/zip"] = CiClusterTrxTests.Zip([.. tests.Select(t => (t, "Failed")), ("Other.Passing", "Passed")]);
        return Check("product (ubuntu-latest, 1/4)", run, hoursAgo: hoursAgo);
    }

    public object Failed(int pr, string[] tests, double hoursAgo = 1) => Pr(pr, [Shard(pr, tests, hoursAgo)]);

    internal static string Jobs(params (string Name, string Conclusion)[] jobs) =>
        JsonSerializer.Serialize(new { total_count = jobs.Length, jobs = jobs.Select(j => new { name = j.Name, conclusion = j.Conclusion }) });

    public string MainRuns { get; set; } = """{"workflow_runs":[]}""";

    /// <summary>The clusters classified against main, and the session.</summary>
    public (IReadOnlyList<CiClusterFinding> Findings, CiClusterSession Session) Classify()
    {
        Rest[$"repos/{Repo}/actions/workflows/ci.yml/runs?branch=main&event=push&status=completed&per_page=10"] = MainRuns;
        var (clusters, s) = Clusters();
        return (CiClusterMain.Classify(clusters, s), s);
    }

    public void Runs(params (long Id, double HoursAgo, string Conclusion)[] runs) => MainRuns = JsonSerializer.Serialize(new
    {
        workflow_runs = runs.Select(r => new { id = r.Id, head_sha = $"m{r.Id}", conclusion = r.Conclusion, created_at = Now.AddHours(-r.HoursAgo).ToString("O") }),
    });

    /// <summary>Main runs with one coverage artifact each; a run with a result that isn't a pass failed, with its one product shard red.</summary>
    public void Main(params (long Id, double HoursAgo, (string Test, string Outcome)[] Results)[] runs)
    {
        Runs([.. runs.Select(r => (r.Id, r.HoursAgo, r.Results.All(x => x.Outcome == "Passed") ? "success" : "failure"))]);
        foreach (var (id, _, results) in runs)
        {
            Rest[$"repos/{Repo}/actions/runs/{id}/artifacts?per_page=100"] = Artifacts(("coverage-ubuntu-latest-1", id + 1));
            Rest[$"repos/{Repo}/actions/runs/{id}/jobs?filter=latest&per_page=100"] = Jobs(("product (ubuntu-latest, 1/4)", "failure"));
            Zips[$"repos/{Repo}/actions/artifacts/{id + 1}/zip"] = CiClusterTrxTests.Zip(results);
        }
    }

    public IEnumerable<string> Compares => Calls.Select(c => c[1]).Where(p => p.Contains("/compare/", StringComparison.Ordinal));

    public string Summary { get; private set; } = "";
    public string Json { get; private set; } = "";
    /// <summary>Point GITHUB_STEP_SUMMARY at a directory, so appending to it fails.</summary>
    public bool SummaryFails { get; set; }
    /// <summary>Point GITHUB_STEP_SUMMARY at a path the file APIs refuse as malformed.</summary>
    public bool SummaryInvalid { get; set; }

    /// <summary>Runs the ci-cluster command against these stand-ins; it must exit 0.</summary>
    public string Run(params string[] extra)
    {
        Rest[$"repos/{Repo}/actions/workflows/ci.yml/runs?branch=main&event=push&status=completed&per_page=10"] = MainRuns;
        var dir = Directory.CreateTempSubdirectory("ci-cluster-");
        try
        {
            var summary = SummaryInvalid ? "bad\0path" : SummaryFails ? dir.FullName : Path.Combine(dir.FullName, "summary.md");
            var json = Path.Combine(dir.FullName, "out.json");
            var output = new StringWriter();
            Assert.Equal(0, CiCluster.Run(["--repository", Repo, "--out", json, .. extra], output, Gh, Download,
                name => name == "GITHUB_STEP_SUMMARY" ? summary : null, () => Now));
            Summary = File.Exists(summary) ? File.ReadAllText(summary) : "";
            Json = File.ReadAllText(json);
            return output.ToString();
        }
        finally { dir.Delete(recursive: true); }
    }
}
