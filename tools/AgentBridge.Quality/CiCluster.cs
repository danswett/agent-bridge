using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AgentBridge.Quality;

/// <summary>
/// The shared-failure detector's first slice, C1a (quality/README.md §5, "CI clusters"). One GraphQL read finds the open,
/// non-draft, auto-merge-armed pull requests and their head's failed product shards; each failed shard's
/// <c>test-hang-OS-K</c> artifact (sanitized TRX) names its failed tests. A test failing on two or more armed PRs inside
/// the window is a cluster, classified against main's newest completed ci.yml push runs (their <c>coverage-OS-K</c> TRX,
/// passed and failed, and <c>test-hang-*</c>): MAIN-RED, PR-LOCAL or UNKNOWN. It only reads and reports: a summary table,
/// one line per cluster, and with --out a JSON file. Read failures warn and exit 0; issues, comments and reruns come later.
/// </summary>
static partial class CiCluster
{
    const string Usage = """
          ci-cluster [--repository OWNER/REPO] [--hours 3] [--out FILE]
              Report tests failing on two or more auto-merge-armed pull requests' product
              shards in the last HOURS, each classified MAIN-RED, PR-LOCAL or UNKNOWN against
              main's newest 10 CI push runs. Read only; read failures warn and exit 0.
        """;
    internal const int MaxDownloads = 40;
    internal const int MainRuns = 10;
    static readonly XNamespace Trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
    const string Query = """
        query($owner:String!,$name:String!){repository(owner:$owner,name:$name){pullRequests(states:OPEN,first:100,orderBy:{field:UPDATED_AT,direction:DESC}){nodes{
        number isDraft autoMergeRequest{enabledAt} headRefOid commits(last:1){nodes{commit{oid statusCheckRollup{contexts(first:100){nodes{
        __typename ... on CheckRun{name conclusion completedAt detailsUrl}}}}}}}}}}}
        """;

    internal sealed record Failure(int Pr, string Os, int Shard, long Run, long Job, DateTimeOffset CompletedAt);
    internal sealed record Cluster(string Test, string Class, IReadOnlyList<Failure> Failures, long? MainRun, DateTimeOffset FirstSeen);
    sealed record MainRun(long Id, DateTimeOffset Created);
    sealed class Budget(int left) { public int Left = left; public List<string> NotRead { get; } = []; }

    [QualityCommand("ci-cluster", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, RerunKnownFlakesCommand.ExecuteGh, Download, Environment.GetEnvironmentVariable, () => DateTimeOffset.UtcNow);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh,
        Func<string, byte[]> download, Func<string, string?> env, Func<DateTimeOffset> now)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        string repository = env("GITHUB_REPOSITORY") ?? "", outFile = "";
        var hours = 3;
        try
        {
            for (var i = 0; i < args.Count; i += 2)
            {
                var value = i + 1 < args.Count ? args[i + 1] : throw new ArgumentException($"{args[i]} needs a value.");
                switch (args[i])
                {
                    case "--repository": repository = value; break;
                    case "--out": outFile = value; break;
                    case "--hours" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out hours) && hours is >= 1 and <= 24: break;
                    case "--hours": throw new ArgumentException("--hours must be a whole number from 1 to 24.");
                    default: throw new ArgumentException($"Unknown option {args[i]}.");
                }
            }
            if (!RepositoryPattern().IsMatch(repository)) throw new ArgumentException("Give --repository OWNER/REPO (or GITHUB_REPOSITORY).");
        }
        catch (ArgumentException e) { output.WriteLine($"ci-cluster: {e.Message}"); return 1; }

        var at = now();
        var warnings = new List<string>();
        var notRead = new List<string>();
        IReadOnlyList<Cluster> clusters = [];
        try
        {
            var failures = Failures(gh(["api", "graphql", "-f", $"query={Query}", "-f", $"owner={repository.Split('/')[0]}",
                "-f", $"name={repository.Split('/')[1]}"]), at - TimeSpan.FromHours(hours));
            var named = FailedTests(failures, repository, gh, download, warnings, notRead);
            clusters = Classify(Group(named), repository, gh, download, warnings, notRead);
        }
        catch (Exception e) when (IsReadFailure(e)) { warnings.Add($"couldn't read the armed pull requests ({e.Message})."); }

        foreach (var warning in warnings) output.WriteLine($"::warning::ci-cluster: {warning}");
        foreach (var c in clusters)
            output.WriteLine($"ci-cluster: {c.Class} {c.Test} on PRs {string.Join(", ", c.Failures.Select(f => $"#{f.Pr}").Distinct())}"
                + (c.MainRun is { } run ? $"; main run {run}" : "") + $"; first seen {Stamp(c.FirstSeen)}.");
        if (clusters.Count == 0) output.WriteLine($"ci-cluster: no test failed on two or more armed pull requests in the last {hours} h.");
        try
        {
            if (env("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary) File.AppendAllText(summary, Summary(repository, hours, clusters, notRead));
            if (outFile.Length > 0) File.WriteAllText(outFile, Json(repository, hours, at, clusters, notRead, warnings));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { output.WriteLine($"::warning::ci-cluster: couldn't write the summary or --out ({e.Message})."); }
        return 0;
    }

    static bool IsReadFailure(Exception e) => e is InvalidOperationException or JsonException or IOException or InvalidDataException
        or KeyNotFoundException or FormatException or XmlException or System.ComponentModel.Win32Exception;

    /// <summary>Failed <c>product (OS, K/N)</c> checks on the head of each open, non-draft, armed PR, completed since <paramref name="since"/>.</summary>
    internal static IReadOnlyList<Failure> Failures(string json, DateTimeOffset since)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            throw new InvalidDataException($"GraphQL answered with errors: {errors}");
        var list = new List<Failure>();
        foreach (var pr in doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequests").GetProperty("nodes").EnumerateArray())
        {
            if (pr.GetProperty("isDraft").GetBoolean() || pr.GetProperty("autoMergeRequest").ValueKind == JsonValueKind.Null) continue;
            var head = pr.GetProperty("headRefOid").GetString();
            foreach (var commit in pr.GetProperty("commits").GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("commit")))
            {
                if (commit.GetProperty("oid").GetString() != head || commit.GetProperty("statusCheckRollup").ValueKind == JsonValueKind.Null) continue;
                foreach (var check in commit.GetProperty("statusCheckRollup").GetProperty("contexts").GetProperty("nodes").EnumerateArray())
                {
                    if (!check.TryGetProperty("name", out var name) || check.GetProperty("conclusion").GetString() != "FAILURE") continue;
                    var shard = ShardPattern().Match(name.GetString() ?? "");
                    var url = RunUrlPattern().Match(check.GetProperty("detailsUrl").GetString() ?? "");
                    if (!shard.Success || !url.Success || check.GetProperty("completedAt").GetString() is not { } done) continue;
                    var completed = DateTimeOffset.Parse(done, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
                    if (completed < since) continue;
                    list.Add(new(pr.GetProperty("number").GetInt32(), shard.Groups["os"].Value, int.Parse(shard.Groups["k"].Value, CultureInfo.InvariantCulture),
                        long.Parse(url.Groups["run"].Value, CultureInfo.InvariantCulture), long.Parse(url.Groups["job"].Value, CultureInfo.InvariantCulture), completed));
                }
            }
        }
        return list;
    }

    /// <summary>Each failure with the failed test names in its shard's <c>test-hang-OS-K</c> artifact; missing or expired gives none.</summary>
    static List<(Failure Failure, string Test)> FailedTests(IReadOnlyList<Failure> failures, string repository, Func<IReadOnlyList<string>, string> gh,
        Func<string, byte[]> download, List<string> warnings, List<string> notRead)
    {
        var budget = new Budget(MaxDownloads);
        var artifacts = new Dictionary<long, Dictionary<string, long>>();
        var named = new List<(Failure, string)>();
        foreach (var f in failures)
        {
            try
            {
                if (!artifacts.TryGetValue(f.Run, out var list)) artifacts[f.Run] = list = Artifacts(gh(["api", $"repos/{repository}/actions/runs/{f.Run}/artifacts?per_page=100"]));
                if (!list.TryGetValue($"test-hang-{f.Os}-{f.Shard}", out var id)) continue;
                if (Read(id, $"PR #{f.Pr} run {f.Run} test-hang-{f.Os}-{f.Shard}", repository, download, budget) is { } results)
                    named.AddRange(results.Where(r => r.Value == "Failed").Select(r => (f, r.Key)));
            }
            catch (Exception e) when (IsReadFailure(e)) { warnings.Add($"PR #{f.Pr} run {f.Run}'s artifacts unreadable ({e.Message})."); }
        }
        notRead.AddRange(budget.NotRead);
        return named;
    }

    /// <summary>A test failing on two or more distinct PRs, with its failures, oldest first.</summary>
    internal static IReadOnlyList<(string Test, IReadOnlyList<Failure> Failures)> Group(IEnumerable<(Failure Failure, string Test)> named) =>
        [.. named.GroupBy(n => n.Test, StringComparer.Ordinal)
            .Select(g => (Test: g.Key, Failures: (IReadOnlyList<Failure>)[.. g.Select(n => n.Failure).Distinct().OrderBy(f => f.CompletedAt)]))
            .Where(g => g.Failures.Select(f => f.Pr).Distinct().Count() >= 2).OrderBy(g => g.Test, StringComparer.Ordinal)];

    /// <summary>
    /// Walk main's newest completed push runs, newest first, reading each run's artifacts until every clustered test is
    /// resolved. The newest run that has the test decides MAIN-RED when it failed there. When it passed, PR-LOCAL needs a
    /// run created before the cluster's newest PR failure that passed it (that run itself, or the next older one with the
    /// test): main was green on it when the PRs failed. A test not found, or failed on main before the PRs' newest failure
    /// and passed since, is UNKNOWN.
    /// </summary>
    static IReadOnlyList<Cluster> Classify(IReadOnlyList<(string Test, IReadOnlyList<Failure> Failures)> groups, string repository,
        Func<IReadOnlyList<string>, string> gh, Func<string, byte[]> download, List<string> warnings, List<string> notRead)
    {
        var verdict = new Dictionary<string, (string Class, long? Run)>(StringComparer.Ordinal);
        var passedSince = new Dictionary<string, long>(StringComparer.Ordinal);
        var budget = new Budget(MaxDownloads);
        if (groups.Count > 0)
        {
            try
            {
                foreach (var run in MainRunsPage(gh(["api", $"repos/{repository}/actions/workflows/ci.yml/runs?branch=main&event=push&status=completed&per_page={MainRuns}"])))
                {
                    var open = groups.Where(g => !verdict.ContainsKey(g.Test)).ToList();
                    if (open.Count == 0) break;
                    var artifacts = Artifacts(gh(["api", $"repos/{repository}/actions/runs/{run.Id}/artifacts?per_page=100"]));
                    var shards = open.SelectMany(g => g.Failures.Select(f => $"{f.Os}-{f.Shard}")).ToHashSet(StringComparer.Ordinal);
                    // Coverage holds every result of its shard; test-hang only its failures, read where coverage is missing.
                    var order = artifacts.Keys.Where(n => n.StartsWith("coverage-", StringComparison.Ordinal)
                            || (n.StartsWith("test-hang-", StringComparison.Ordinal) && !artifacts.ContainsKey("coverage-" + n["test-hang-".Length..])))
                        .OrderBy(n => shards.Contains(n[(n.StartsWith('c') ? "coverage-" : "test-hang-").Length..]) ? 0 : 1).ThenBy(n => n, StringComparer.Ordinal);
                    var seen = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var name in order)
                    {
                        if (open.All(g => seen.ContainsKey(g.Test))) break;
                        if (Read(artifacts[name], $"main run {run.Id} {name}", repository, download, budget) is not { } results) continue;
                        foreach (var g in open)
                            if (results.TryGetValue(g.Test, out var outcome) && (outcome == "Failed" || !seen.ContainsKey(g.Test))) seen[g.Test] = outcome;
                    }
                    foreach (var g in open)
                    {
                        if (!seen.TryGetValue(g.Test, out var outcome)) continue;
                        var before = run.Created < g.Failures.Max(f => f.CompletedAt);
                        if (!passedSince.ContainsKey(g.Test) && outcome == "Failed") verdict[g.Test] = ("MAIN-RED", run.Id);
                        else if (before) verdict[g.Test] = outcome == "Passed" ? ("PR-LOCAL", run.Id) : ("UNKNOWN", run.Id);
                        else passedSince.TryAdd(g.Test, run.Id);
                    }
                }
            }
            catch (Exception e) when (IsReadFailure(e)) { warnings.Add($"couldn't read main's runs ({e.Message})."); }
        }
        notRead.AddRange(budget.NotRead);
        return [.. groups.Select(g => verdict.TryGetValue(g.Test, out var v) ? new Cluster(g.Test, v.Class, g.Failures, v.Run, g.Failures[0].CompletedAt)
            : new Cluster(g.Test, "UNKNOWN", g.Failures, passedSince.TryGetValue(g.Test, out var r) ? r : null, g.Failures[0].CompletedAt))];
    }

    static IEnumerable<MainRun> MainRunsPage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return [.. doc.RootElement.GetProperty("workflow_runs").EnumerateArray()
            .Select(r => new MainRun(r.GetProperty("id").GetInt64(), r.GetProperty("created_at").GetDateTimeOffset()))
            .OrderByDescending(r => r.Created).Take(MainRuns)];
    }

    static Dictionary<string, long> Artifacts(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var named = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var a in doc.RootElement.GetProperty("artifacts").EnumerateArray().Where(a => !a.GetProperty("expired").GetBoolean()))
            named.TryAdd(a.GetProperty("name").GetString() ?? "", a.GetProperty("id").GetInt64());
        return named;
    }

    static Dictionary<string, string>? Read(long id, string what, string repository, Func<string, byte[]> download, Budget budget)
    {
        if (budget.Left <= 0) { budget.NotRead.Add(what); return null; }
        budget.Left--;
        return Outcomes(download($"repos/{repository}/actions/artifacts/{id}/zip"));
    }

    /// <summary>Each test's outcome across a zip's TRX files; a name with any Failed row is Failed.</summary>
    internal static Dictionary<string, string> Outcomes(byte[] zip)
    {
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            foreach (var result in XDocument.Load(reader).Descendants(Trx + "UnitTestResult"))
            {
                var (name, outcome) = ((string?)result.Attribute("testName") ?? "", (string?)result.Attribute("outcome") ?? "");
                if (name.Length > 0 && outcome is "Passed" or "Failed" && (outcome == "Failed" || !outcomes.ContainsKey(name))) outcomes[name] = outcome;
            }
        }
        return outcomes;
    }

    static byte[] Download(string path)
    {
        var start = new ProcessStartInfo("gh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "api", path }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start gh.");
        var error = process.StandardError.ReadToEndAsync();
        using var bytes = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(bytes);
        process.WaitForExit();
        _ = error.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidOperationException($"gh api {path} failed ({process.ExitCode}).");
        return bytes.ToArray();
    }

    static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    static string Summary(string repository, int hours, IReadOnlyList<Cluster> clusters, IReadOnlyList<string> notRead)
    {
        var text = new StringBuilder($"### CI clusters (last {hours} h, armed pull requests)\n\n");
        if (clusters.Count == 0) text.Append("No test failed on two or more armed pull requests.\n");
        else text.Append("| Test | Class | PRs | Main evidence | First seen |\n|---|---|---|---|---|\n");
        foreach (var c in clusters)
        {
            var prs = string.Join(", ", c.Failures.Select(f => f.Pr).Distinct().Select(n => $"[#{n}](https://github.com/{repository}/pull/{n})"));
            var main = c.MainRun is { } run ? $"[run {run}](https://github.com/{repository}/actions/runs/{run})" : "none";
            text.Append(CultureInfo.InvariantCulture, $"| `{c.Test.Replace("|", "\\|", StringComparison.Ordinal)}` | {c.Class} | {prs} | {main} | {Stamp(c.FirstSeen)} |\n");
        }
        if (notRead.Count > 0) text.Append(CultureInfo.InvariantCulture, $"\nNot read (past the {MaxDownloads}-download cap): {string.Join("; ", notRead)}.\n");
        return text.Append('\n').ToString();
    }

    static string Json(string repository, int hours, DateTimeOffset at, IReadOnlyList<Cluster> clusters, IReadOnlyList<string> notRead, IReadOnlyList<string> warnings) =>
        JsonSerializer.Serialize(new
        {
            repository, hours, generatedAt = at, notRead, warnings,
            clusters = clusters.Select(c => new
            {
                test = c.Test, @class = c.Class, mainRun = c.MainRun, firstSeen = c.FirstSeen,
                prs = c.Failures.Select(f => f.Pr).Distinct(),
                failures = c.Failures.Select(f => new { pr = f.Pr, os = f.Os, shard = f.Shard, run = f.Run, job = f.Job, completedAt = f.CompletedAt }),
            }),
        }, new JsonSerializerOptions { WriteIndented = true });

    [GeneratedRegex(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")] private static partial Regex RepositoryPattern();
    [GeneratedRegex(@"\Aproduct \((?<os>[A-Za-z0-9_.-]+), (?<k>[1-9][0-9]?)/(?<n>[1-9][0-9]?)\)\z")] private static partial Regex ShardPattern();
    [GeneratedRegex(@"\Ahttps://github\.com/[^/]+/[^/]+/actions/runs/(?<run>[0-9]{1,19})/job/(?<job>[0-9]{1,19})")] private static partial Regex RunUrlPattern();
}
