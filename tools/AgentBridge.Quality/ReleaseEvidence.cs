using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// The release ring's x64 evidence (docs/design/validation-rings-and-release-train.md §3.10, part E; Quality's ruling,
/// option (i) STRICT). A release dispatch's plan guard already requires the commit's R0 (ci.yml's push run) green. When
/// that run's plan ran the whole ring (its <c>plan-ring</c> notice says <c>whole-ring=true</c>), its x64 source jobs
/// tested this exact commit, and a family of them whose every job is there and succeeded needn't run again in the
/// release. Fail closed: a run that isn't the commit's newest R0, isn't green, has a job from another head, a plan
/// that didn't run the whole ring, or a family with a job missing, skipped, cancelled or unfinished, gives no evidence
/// for it, and the release runs it. Read failures give none at all. Critical releases never ask.
/// </summary>
static class ReleaseEvidence
{
    const string Usage = """
          release-evidence --sha SHA [--repository OWNER/REPO]
              Write the plan job's release-skip output (the x64 job families R0 ran whole
              and green at SHA, as a JSON list) and evidence-run, with a summary table.
        """;
    /// <summary>The families a release may leave to R0's evidence, and the jobs each is made of.</summary>
    internal static readonly string[] Families = ["product-x64", "light-node", "light-dotnet", "light-pwa", "ha-integration"];
    /// <summary>The x64 product shards: each system's shards are named "product (os, k/N)", k from 1 to N.</summary>
    internal static readonly string[] ProductSystems = ["ubuntu-latest", "windows-latest"];
    internal const string PlanRing = "plan-ring";

    [QualityCommand("release-evidence", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, RerunKnownFlakesCommand.ExecuteGh, Environment.GetEnvironmentVariable);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh, Func<string, string?> env)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        string sha, repository, destination;
        try
        {
            (sha, repository) = args switch
            {
                ["--sha", var s] => (s, env("GITHUB_REPOSITORY") ?? ""),
                ["--sha", var s, "--repository", var r] => (s, r),
                ["--repository", var r, "--sha", var s] => (s, r),
                _ => throw new ArgumentException("Expected --sha SHA [--repository OWNER/REPO]."),
            };
            if (!Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z")) throw new ArgumentException($"'{sha}' isn't a commit.");
            if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
                throw new ArgumentException("Give --repository OWNER/REPO (or GITHUB_REPOSITORY).");
            destination = env("GITHUB_OUTPUT") ?? "";
            if (destination.Length == 0) throw new ArgumentException("GITHUB_OUTPUT is required.");
        }
        catch (ArgumentException e) { output.WriteLine($"release-evidence: {e.Message}"); return 1; }

        (long? Run, IReadOnlyDictionary<string, string> Verdicts) result;
        try { result = Decide(sha, repository, gh); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or InvalidDataException or KeyNotFoundException
            or FormatException or System.ComponentModel.Win32Exception)
        {
            result = (null, Families.ToDictionary(f => f, _ => $"R0 unreadable ({e.Message})"));
        }
        var skip = Families.Where(f => result.Verdicts[f] == Skip).ToArray();
        try
        {
            File.AppendAllText(destination, $"release-skip={JsonSerializer.Serialize(skip)}\nevidence-run={result.Run?.ToString(CultureInfo.InvariantCulture) ?? ""}\n");
            if (env("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary) File.AppendAllText(summary, Summary(sha, repository, result.Run, result.Verdicts));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { output.WriteLine($"release-evidence: couldn't write the outputs ({e.Message})."); return 1; }
        output.WriteLine(skip.Length == 0
            ? $"release-evidence: no R0 evidence for {sha}; the release runs every x64 job."
            : $"release-evidence: R0 run {result.Run} ran {string.Join(", ", skip)} whole and green at {sha}.");
        return 0;
    }

    internal const string Skip = "skip";

    /// <summary>Each family's verdict: <see cref="Skip"/>, or why the release runs it; and the R0 run read.</summary>
    internal static (long? Run, IReadOnlyDictionary<string, string> Verdicts) Decide(string sha, string repository, Func<IReadOnlyList<string>, string> gh)
    {
        Dictionary<string, string> All(string reason) => Families.ToDictionary(f => f, _ => reason);
        using var runs = JsonDocument.Parse(gh(["api", $"repos/{repository}/actions/workflows/ci.yml/runs?head_sha={sha}&branch=main&event=push&per_page=1"]));
        var list = runs.RootElement.GetProperty("workflow_runs");
        if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("workflow_runs isn't a list.");
        if (list.GetArrayLength() == 0) return (null, All("no R0 run for this commit"));
        var run = list[0];
        var id = run.GetProperty("id").GetInt64();
        if (run.GetProperty("head_sha").GetString() != sha) return (id, All($"R0 run {id} is for another commit"));
        if (run.GetProperty("status").GetString() != "completed" || run.GetProperty("conclusion").GetString() != "success")
            return (id, All($"R0 run {id} isn't green"));

        using var page = JsonDocument.Parse(gh(["api", $"repos/{repository}/actions/runs/{id}/jobs?filter=latest&per_page=100"]));
        var jobs = page.RootElement.GetProperty("jobs");
        if (jobs.ValueKind != JsonValueKind.Array) throw new InvalidDataException("jobs isn't a list.");
        if (page.RootElement.GetProperty("total_count").GetInt32() != jobs.GetArrayLength())
            return (id, All($"R0 run {id} has more jobs than one page"));
        var named = jobs.EnumerateArray().Select(j => (Name: j.GetProperty("name").GetString() ?? "", Head: j.GetProperty("head_sha").GetString(),
            Done: j.GetProperty("status").GetString() == "completed", Conclusion: j.GetProperty("conclusion").GetString(), Id: j.GetProperty("id").GetInt64())).ToList();
        if (named.Any(j => j.Head != sha)) return (id, All($"R0 run {id} has a job from another commit"));
        var plans = named.Where(j => j.Name == "plan").ToList();
        if (plans is not [var plan] || !plan.Done || plan.Conclusion != "success") return (id, All($"R0 run {id}'s plan isn't one green job"));

        using var notes = JsonDocument.Parse(gh(["api", $"repos/{repository}/check-runs/{plan.Id}/annotations?per_page=100"]));
        if (notes.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("annotations isn't a list.");
        var ring = notes.RootElement.EnumerateArray().Where(a => a.GetProperty("title").GetString() == PlanRing)
            .Select(a => a.GetProperty("message").GetString()).ToList();
        if (ring is not ["whole-ring=true"])
            return (id, All(ring.Count == 0 ? $"R0 run {id}'s plan recorded no {PlanRing}" : $"R0 run {id} didn't run the whole ring"));

        bool Green((string Name, string? Head, bool Done, string? Conclusion, long Id) job) => job.Done && job.Conclusion == "success";
        var verdicts = new Dictionary<string, string>();
        foreach (var family in Families)
        {
            if (family == "product-x64")
            {
                verdicts[family] = Skip;
                foreach (var system in ProductSystems)
                {
                    var shards = named.Where(j => j.Name.StartsWith($"product ({system}, ", StringComparison.Ordinal)).ToList();
                    var parsed = shards.Select(j => Regex.Match(j.Name, $@"\Aproduct \({Regex.Escape(system)}, ([1-9]\d?)/([1-9]\d?)\)\z")).ToList();
                    var total = parsed.FirstOrDefault()?.Groups[2].Value;
                    var numbers = parsed.Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Order().ToList();
                    if (shards.Count == 0 || parsed.Any(m => !m.Success || m.Groups[2].Value != total) ||
                        !numbers.SequenceEqual(Enumerable.Range(1, int.Parse(total!, CultureInfo.InvariantCulture))))
                    { verdicts[family] = $"R0 run {id} doesn't have every {system} shard once"; break; }
                    if (!shards.All(Green)) { verdicts[family] = $"a {system} shard in R0 run {id} didn't succeed"; break; }
                }
                continue;
            }
            var matching = named.Where(j => j.Name == family).ToList();
            verdicts[family] = matching is not [var one] ? $"R0 run {id} doesn't have one {family} job"
                : Green(one) ? Skip : $"{family} in R0 run {id} is {one.Conclusion ?? "unfinished"}";
        }
        return (id, verdicts);
    }

    static string Summary(string sha, string repository, long? run, IReadOnlyDictionary<string, string> verdicts)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"### Release evidence for `{sha}`\n\n");
        text.Append(run is null ? "No R0 run read.\n\n" : $"R0: [run {run}](https://github.com/{repository}/actions/runs/{run}).\n\n");
        text.Append("| x64 family | Release |\n|---|---|\n");
        foreach (var family in Families)
            text.Append(CultureInfo.InvariantCulture, $"| {family} | {(verdicts[family] == Skip ? $"R0 ran it whole and green (run {run})" : $"runs: {verdicts[family]}")} |\n");
        return text.Append('\n').ToString();
    }
}
