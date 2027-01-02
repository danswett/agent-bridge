using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// The shared-failure detector's first slice, C1a (quality/README.md §5, "CI clusters"). CiClusterPrs finds the tests
/// failing on two or more auto-merge-armed pull requests' product shards inside the window, and CiClusterMain classifies
/// each against main's newest completed ci.yml push runs: MAIN-RED, PR-LOCAL or UNKNOWN. CiClusterIssue opens or updates
/// one issue per cluster and marks each clustered pull request (C1b). It reports a summary table, one line per cluster and
/// action, and with --out a JSON file. Every read is bounded (CiClusterSession, CiClusterTrx); read and write failures
/// warn and exit 0. Reruns come later.
/// </summary>
static partial class CiCluster
{
    const string Usage = """
          ci-cluster [--repository OWNER/REPO] [--hours 3] [--out FILE] [--dry-run]
              Report tests failing on two or more auto-merge-armed pull requests' product
              shards in the last HOURS, each classified MAIN-RED, PR-LOCAL or UNKNOWN against
              main's newest 10 CI push runs; open or update one "CI cluster: TEST" issue each,
              comment once on each of its pull requests, and close issues quiet for 3 h.
              Dry run only lists the writes. Read and write failures warn and exit 0.
        """;

    [QualityCommand("ci-cluster", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, CiClusterTrx.Api, CiClusterTrx.Download, Environment.GetEnvironmentVariable, () => DateTimeOffset.UtcNow);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh,
        Func<string, byte[]> download, Func<string, string?> env, Func<DateTimeOffset> now)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        string repository = env("GITHUB_REPOSITORY") ?? "", outFile = "";
        var hours = 3;
        var dry = false;
        try
        {
            for (var i = 0; i < args.Count; i += 2)
            {
                if (args[i] == "--dry-run") { dry = true; i--; continue; } // a flag: step one, not two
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
        catch (ArgumentException e) { output.WriteLine($"ci-cluster: {CiClusterTrx.Plain(e.Message)}"); return 1; }

        var at = now();
        var s = new CiClusterSession(repository, gh, download);
        IReadOnlyList<CiClusterFinding> clusters = [];
        try { clusters = CiClusterMain.Classify(CiClusterPrs.Clusters(s, at - TimeSpan.FromHours(hours)), s); }
        catch (Exception e) when (CiClusterPrs.IsReadFailure(e))
        {
            s.Warnings.Add($"couldn't read the armed pull requests ({e.Message}).");
            s.Incomplete.Add("the armed pull requests not read");
        }
        var actions = CiClusterIssue.Publish(clusters, s, gh, hours, dry);

        foreach (var warning in s.Warnings) output.WriteLine($"::warning::ci-cluster: {CiClusterTrx.Plain(warning)}");
        foreach (var c in clusters)
            output.WriteLine($"ci-cluster: {c.Class} {CiClusterTrx.Plain(c.Test)} on PRs {string.Join(", ", c.Failures.Select(f => $"#{f.Pr}").Distinct())}"
                + (c.MainRun is { } run ? $"; main run {run}" : "") + $"; first seen {Stamp(c.FirstSeen)}.");
        if (clusters.Count == 0) output.WriteLine($"ci-cluster: no test failed on two or more armed pull requests in the last {hours} h.");
        if (s.Incomplete.Count > 0) output.WriteLine($"ci-cluster: coverage incomplete: {CiClusterTrx.Plain(string.Join("; ", s.Incomplete))}.");
        foreach (var action in actions) output.WriteLine($"ci-cluster: {CiClusterTrx.Plain(action)}.");
        // Each output on its own, so one that can't be written never suppresses the other.
        if (env("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary) Write("the summary", () => File.AppendAllText(summary, Summary(repository, hours, clusters, s.Incomplete, actions)), output);
        if (outFile.Length > 0) Write("--out", () => File.WriteAllText(outFile, Json(repository, hours, at, clusters, s)), output);
        return 0;
    }

    static void Write(string what, Action write, TextWriter output)
    {
        try { write(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { output.WriteLine($"::warning::ci-cluster: couldn't write {what} ({CiClusterTrx.Plain(e.Message)})."); }
    }

    static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    // Under Actions' 1 MiB per-step summary limit, so a large cluster set can't make the upload fail.
    const int SummaryMaxBytes = 900_000;

    internal static string Summary(string repository, int hours, IReadOnlyList<CiClusterFinding> clusters, IReadOnlyList<string> incomplete, IReadOnlyList<string> actions, int maxBytes = SummaryMaxBytes)
    {
        var text = new StringBuilder($"### CI clusters (last {hours} h, armed pull requests)\n\n");
        if (clusters.Count == 0) text.Append("No test failed on two or more armed pull requests.\n");
        else text.Append("| Test | Class | PRs | Main evidence | First seen |\n|---|---|---|---|---|\n");
        var tail = (incomplete.Count > 0 ? $"\n**Coverage incomplete:** {CiClusterTrx.Cell(string.Join("; ", incomplete))}.\n" : "")
            + (actions.Count > 0 ? "\n**Issues and comments:**\n" + string.Concat(actions.Select(a => $"- {CiClusterTrx.Cell(a)}\n")) : "") + "\n";
        static string Omitted(int n) => $"\n{n} more clusters not shown; the job log lists every one.\n";
        var budget = maxBytes - Encoding.UTF8.GetByteCount(text.ToString()) - Encoding.UTF8.GetByteCount(tail) - Encoding.UTF8.GetByteCount(Omitted(clusters.Count));
        var shown = 0;
        foreach (var c in clusters)
        {
            var prs = string.Join(", ", c.Failures.Select(f => f.Pr).Distinct().Select(n => $"[#{n}](https://github.com/{repository}/pull/{n})"));
            var main = c.MainRun is { } run ? $"[run {run}](https://github.com/{repository}/actions/runs/{run})" : "none";
            var row = string.Create(CultureInfo.InvariantCulture, $"| {CiClusterTrx.Cell(c.Test)} | {c.Class} | {prs} | {main} | {Stamp(c.FirstSeen)} |\n");
            if ((budget -= Encoding.UTF8.GetByteCount(row)) < 0) break;
            text.Append(row);
            shown++;
        }
        if (shown < clusters.Count) text.Append(Omitted(clusters.Count - shown));
        return text.Append(tail).ToString();
    }

    static string Json(string repository, int hours, DateTimeOffset at, IReadOnlyList<CiClusterFinding> clusters, CiClusterSession s) =>
        JsonSerializer.Serialize(new
        {
            repository, hours, generatedAt = at, incomplete = s.Incomplete, warnings = s.Warnings,
            clusters = clusters.Select(c => new
            {
                test = c.Test, @class = c.Class, mainRun = c.MainRun, firstSeen = c.FirstSeen,
                prs = c.Failures.Select(f => f.Pr).Distinct(),
                failures = c.Failures.Select(f => new { pr = f.Pr, head = f.Head, os = f.Os, shard = f.Shard, run = f.Run, job = f.Job, completedAt = f.CompletedAt, branch = f.Branch }),
            }),
        }, new JsonSerializerOptions { WriteIndented = true });

    [GeneratedRegex(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")] private static partial Regex RepositoryPattern();
}
