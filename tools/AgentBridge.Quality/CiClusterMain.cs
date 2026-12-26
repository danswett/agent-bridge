using System.IO.Compression;
using System.Text.Json;
using System.Xml;

namespace AgentBridge.Quality;

internal sealed record CiClusterFinding(string Test, string Class, IReadOnlyList<CiClusterFailure> Failures, long? MainRun, DateTimeOffset FirstSeen);

/// <summary>
/// The CI cluster detector's main side (quality/README.md §5, "CI clusters"): each cluster classified MAIN-RED, PR-LOCAL
/// or UNKNOWN against main's newest completed ci.yml push runs, read through CiClusterSession's caps.
/// </summary>
static class CiClusterMain
{
    internal const int MainRuns = 10;
    sealed record MainRun(long Id, string Sha, string Conclusion, DateTimeOffset Created);

    /// <summary>
    /// Walk main's newest completed push runs, newest first. In each run a test's outcome is its worst across every shard
    /// (every shard's coverage TRX is read, a failure kept beside a passing retry in a green run counting as non-green),
    /// and Incomplete when a read was capped, too large, failed or withheld a TRX (NotPublished), or a product shard it ran left no artifact. The newest
    /// run with the test decides MAIN-RED when it failed there; any other non-green or incomplete result there or after a
    /// pass is UNKNOWN, never walked past; so is a pass in a run that didn't succeed. A pass is PR-LOCAL only in a green run created before the cluster's newest PR failure
    /// whose commit is an ancestor of every clustered PR's head (the compare API, once per commit and head); otherwise the
    /// walk goes on to older runs. Not resolved within 10 runs: UNKNOWN.
    /// </summary>
    internal static IReadOnlyList<CiClusterFinding> Classify(IReadOnlyList<(string Test, IReadOnlyList<CiClusterFailure> Failures)> groups, CiClusterSession s)
    {
        var verdict = new Dictionary<string, (string Class, long? Run)>(StringComparer.Ordinal);
        var passed = new Dictionary<string, long>(StringComparer.Ordinal);
        var ancestry = new Dictionary<(string, string), bool>();
        bool Contains(string sha, string head)
        {
            if (ancestry.TryGetValue((sha, head), out var known)) return known;
            try { known = s.Gh("api", $"repos/{s.Repository}/compare/{sha}...{head}", "--jq", ".status").Trim() is "ahead" or "identical"; }
            catch (Exception e) when (CiClusterPrs.IsReadFailure(e)) { s.Warnings.Add($"couldn't compare {sha} with {head} ({e.Message})."); known = false; }
            return ancestry[(sha, head)] = known;
        }
        if (groups.Count > 0)
        {
            try
            {
                foreach (var run in MainRunsPage(s.Gh("api", $"repos/{s.Repository}/actions/workflows/ci.yml/runs?branch=main&event=push&status=completed&per_page={MainRuns}")))
                {
                    var open = groups.Where(g => !verdict.ContainsKey(g.Test)).ToList();
                    if (open.Count == 0) break;
                    var seen = RunOutcomes(run, open, s);
                    foreach (var g in open)
                    {
                        if (!seen.TryGetValue(g.Test, out var outcome)) continue;
                        if (outcome != "Passed") { verdict[g.Test] = (outcome == "Failed" && !passed.ContainsKey(g.Test) ? "MAIN-RED" : "UNKNOWN", run.Id); continue; }
                        passed.TryAdd(g.Test, run.Id);
                        if (run.Created < g.Failures.Max(f => f.CompletedAt) && g.Failures.Select(f => f.Head).Distinct().All(h => Contains(run.Sha, h)))
                            verdict[g.Test] = ("PR-LOCAL", run.Id);
                    }
                }
            }
            catch (Exception e) when (CiClusterPrs.IsReadFailure(e)) { s.Warnings.Add($"couldn't read main's runs ({e.Message})."); }
        }
        return [.. groups.Select(g => verdict.TryGetValue(g.Test, out var v) ? new CiClusterFinding(g.Test, v.Class, g.Failures, v.Run, g.Failures[0].CompletedAt)
            : new CiClusterFinding(g.Test, "UNKNOWN", g.Failures, passed.TryGetValue(g.Test, out var r) ? r : null, g.Failures[0].CompletedAt))];
    }

    /// <summary>Each open test's worst outcome in one main run, "Incomplete" when the run's reads can't rule a failure out.</summary>
    static Dictionary<string, string> RunOutcomes(MainRun run, List<(string Test, IReadOnlyList<CiClusterFailure> Failures)> open, CiClusterSession s)
    {
        var artifacts = CiClusterPrs.Artifacts(s.Gh("api", $"repos/{s.Repository}/actions/runs/{run.Id}/artifacts?per_page=100"));
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var complete = true;
        var green = new HashSet<string>(StringComparer.Ordinal);
        bool Take(string name)
        {
            if (s.Read(artifacts[name], $"main run {run.Id} {name}", main: true, refuse: Withheld) is not { } outcomes) return complete = false;
            // A failure in a shard whose job still succeeded was retried to a pass there, even when another job turned the run red.
            var retried = green.Contains(name[(name.StartsWith("coverage-", StringComparison.Ordinal) ? "coverage-".Length : "test-hang-".Length)..]);
            foreach (var g in open)
                if (outcomes.TryGetValue(g.Test, out var o))
                    result[g.Test] = CiClusterTrx.Worse(result.GetValueOrDefault(g.Test), retried && o == "Failed" ? "Retried" : o);
            return true;
        }
        // Every shard's results, so a pass on one platform can't hide a failure on another: each coverage TRX (passed and
        // failed), and test-hang where a shard has no coverage. Every product shard the run ran, green ones too, must have left one.
        if (Unaccounted(run, artifacts, s, green)) complete = false;
        foreach (var name in artifacts.Keys.Where(n => n.StartsWith("coverage-", StringComparison.Ordinal)
                || (n.StartsWith("test-hang-", StringComparison.Ordinal) && !artifacts.ContainsKey("coverage-" + n["test-hang-".Length..])))
            .Order(StringComparer.Ordinal))
            if (!complete || !Take(name)) break;
        // A failure kept beside a passing retry (product-test-retry's known flake) left the run green; it isn't a pass, nor main red.
        foreach (var g in open)
            if (run.Conclusion == "success" && result.GetValueOrDefault(g.Test) == "Failed") result[g.Test] = "Retried";
            // A pass in a run that wasn't green proves nothing: the run's failure could hide this test's (UNKNOWN, not PR-LOCAL).
            else if (run.Conclusion != "success" && result.GetValueOrDefault(g.Test) == "Passed") result[g.Test] = "NotGreen";
        // An unread shard could hold a worse result than any seen, so even a failure seen is no MAIN-RED evidence.
        if (!complete)
            foreach (var g in open)
                if (result.GetValueOrDefault(g.Test) is not "Retried") result[g.Test] = "Incomplete";
        return result;
    }

    /// <summary>
    /// Why a main run's artifact can't be evidence, or null: stage-ci-diagnostics withheld a TRX it refused to publish and
    /// left a <c>not-published-N.trx</c> entry holding <c>&lt;NotPublished /&gt;</c> in its place, so a result (a first
    /// attempt that failed before a passing retry, say) is missing. A refused artifact makes the run incomplete: UNKNOWN.
    /// </summary>
    internal static string? Withheld(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count > CiClusterTrx.MaxEntries) return null; // CiClusterTrx refuses it anyway
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1 << 20 };
        foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)))
        {
            if (Path.GetFileName(entry.FullName).StartsWith("not-published-", StringComparison.OrdinalIgnoreCase)) return $"it holds {entry.FullName}, a TRX withheld as NotPublished";
            using var reader = XmlReader.Create(entry.Open(), settings);
            try { if (reader.MoveToContent() == XmlNodeType.Element && reader.LocalName == "NotPublished") return $"{entry.FullName} is a NotPublished marker"; }
            catch (XmlException) { } // not a marker; parsing it is CiClusterTrx's job
        }
        return null;
    }

    /// <summary>
    /// Whether a product shard the run ran (passed or not), or one past the jobs page, left no coverage or test-hang artifact to read.
    /// Fills <paramref name="green"/> with the shard keys whose job succeeded.
    /// </summary>
    static bool Unaccounted(MainRun run, Dictionary<string, CiClusterArtifact> artifacts, CiClusterSession s, HashSet<string> green)
    {
        var page = JsonSerializer.Deserialize<JsonElement>(s.Gh("api", $"repos/{s.Repository}/actions/runs/{run.Id}/jobs?filter=latest&per_page=100"));
        var jobs = page.GetProperty("jobs");
        if (page.GetProperty("total_count").GetInt32() > jobs.GetArrayLength()) return true;
        foreach (var job in jobs.EnumerateArray())
        {
            var name = job.GetProperty("name").GetString() ?? "";
            if (!name.StartsWith("product (", StringComparison.Ordinal) || job.GetProperty("conclusion").GetString() == "skipped") continue;
            var shard = CiClusterPrs.ShardPattern().Match(name);
            var key = shard.Success ? $"{shard.Groups["os"].Value}-{shard.Groups["k"].Value}" : name["product (".Length..^1] + "-1";
            if (job.GetProperty("conclusion").GetString() == "success") green.Add(key);
            if (!artifacts.ContainsKey("test-hang-" + key) && !artifacts.ContainsKey("coverage-" + key))
                return true;
        }
        return false;
    }

    static IEnumerable<MainRun> MainRunsPage(string json) =>
        [.. JsonSerializer.Deserialize<JsonElement>(json).GetProperty("workflow_runs").EnumerateArray()
            .Select(r => new MainRun(r.GetProperty("id").GetInt64(), r.GetProperty("head_sha").GetString() ?? "", r.GetProperty("conclusion").GetString() ?? "",
                r.GetProperty("created_at").GetDateTimeOffset()))
            .OrderByDescending(r => r.Created).Take(MainRuns)];
}
