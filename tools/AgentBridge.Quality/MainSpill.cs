using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// The burst valve for <c>ab-ci-main</c> (docs/design/ci-runners.md, "Burst spill"). A main push puts plan, the
/// <c>AB_CI_MAIN_PUSH_SHARDS</c> shards and product-complete on that pool, and GitHub hands a pool's queued jobs out in
/// no promised order, so in a merge burst every run's jobs interleave and none finishes (Dec 15: 17 merges in two
/// minutes, the oldest run's product-complete queued 74 minutes behind newer runs' shards). The plan job counts the
/// earlier main-push CI runs that still hold the pool: plan not finished yet, or a job labelled <c>ab-ci-main</c> not
/// finished. A run whose pool work is done (a cancelled run draining its hosted always() jobs, or one in its hosted
/// tail) doesn't count. At <c>AB_CI_MAIN_SPILL_AHEAD</c> or more, this run's shards and product-complete go hosted.
/// A failed page read writes nothing, which leaves the run on the pool as before.
/// </summary>
static class MainSpill
{
    const string Usage = """
          main-spill [--repository OWNER/REPO]
              Write the plan job's main-spill output: 'true' when AB_CI_MAIN_SPILL_AHEAD
              or more earlier main-push ci.yml runs still hold ab-ci-main, so this run's
              product shards and product-complete run hosted, not on ab-ci-main.
        """;
    public const string Variable = "AB_CI_MAIN_SPILL_AHEAD";
    // One page of the newest 100 runs, which holds this run and any newer ones too: a threshold up to 20 leaves room for 79 newer.
    const int Page = 100;
    const int MaxAhead = 20;
    // Runs whose jobs are read, newest first, at most: past twice the largest threshold (a burst's drained, cancelled runs
    // must not count) and inside the step's one-minute timeout. Any candidate past it counts as holding the pool.
    internal const int MaxReads = 40;
    const string Pool = "ab-ci-main";
    /// <summary>The ci.yml plan step that runs only when main-spill wrote true.</summary>
    internal const string Marker = "Main spilled this run hosted";
    /// <summary>The ci.yml plan step that runs only when this run's product-complete takes the release pool, not this one.</summary>
    internal const string ReleaseMarker = "Product-complete on the release pool";

    [QualityCommand("main-spill", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, RerunKnownFlakesCommand.ExecuteGh, Environment.GetEnvironmentVariable);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh, Func<string, string?> env)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            var repository = args switch { [] => env("GITHUB_REPOSITORY") ?? "", ["--repository", var value] => value,
                _ => throw new ArgumentException("Expected only --repository OWNER/REPO.") };
            if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
                throw new ArgumentException("Give --repository OWNER/REPO (or GITHUB_REPOSITORY).");
            if (!int.TryParse(env(Variable), NumberStyles.None, CultureInfo.InvariantCulture, out var ahead) || ahead is < 1 or > MaxAhead)
                throw new ArgumentException($"{Variable} must be a whole number from 1 to {MaxAhead}.");
            if (!long.TryParse(env("GITHUB_RUN_ID"), NumberStyles.None, CultureInfo.InvariantCulture, out var runId) || runId <= 0)
                throw new ArgumentException("GITHUB_RUN_ID is required.");
            var destination = env("GITHUB_OUTPUT");
            if (string.IsNullOrEmpty(destination)) throw new ArgumentException("GITHUB_OUTPUT is required.");
            var unfinished = Unfinished(gh(["api", $"repos/{repository}/actions/workflows/ci.yml/runs?branch=main&event=push&per_page={Page}"]), runId);
            var holding = 0;
            foreach (var (id, read) in unfinished.Select((id, i) => (id, i)))
            {
                if (holding >= ahead) break;
                if (read >= MaxReads || Holds(id, repository, gh, output)) holding++;
            }
            var spill = holding >= ahead;
            File.AppendAllText(destination, $"main-spill={(spill ? "true" : "false")}\n");
            output.WriteLine($"{unfinished.Count} earlier main-push run(s) unfinished, {holding} counted holding {Pool} (spill at {ahead}): "
                + (spill ? "product shards and product-complete run hosted." : "this run keeps ab-ci-main."));
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or IOException or
            UnauthorizedAccessException or InvalidDataException or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception)
        { output.WriteLine($"main-spill: {e.Message} This run keeps ab-ci-main."); return 1; }
    }

    internal static int Earlier(string json, long runId) => Unfinished(json, runId).Count;

    /// <summary>Main-push runs on the page older than <paramref name="runId"/> (a lower id) that haven't completed, newest first.</summary>
    internal static IReadOnlyList<long> Unfinished(string json, long runId)
    {
        using var page = JsonDocument.Parse(json);
        var runs = page.RootElement.GetProperty("workflow_runs");
        if (runs.ValueKind != JsonValueKind.Array) throw new InvalidDataException("workflow_runs isn't a list.");
        return [.. runs.EnumerateArray().Where(r => r.GetProperty("id").GetInt64() < runId
            && r.GetProperty("event").GetString() == "push" && r.GetProperty("head_branch").GetString() == "main"
            && r.GetProperty("status").GetString() != "completed").Select(r => r.GetProperty("id").GetInt64()).OrderDescending()];
    }

    static bool Holds(long id, string repository, Func<IReadOnlyList<string>, string> gh, TextWriter output)
    {
        try { return HoldsPool(gh(["api", $"repos/{repository}/actions/runs/{id}/jobs?filter=latest&per_page=100"])); }
        catch (Exception e) when (e is InvalidOperationException or JsonException or IOException or InvalidDataException
            or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {
            output.WriteLine($"main-spill: run {id}'s jobs unreadable ({e.Message}), so it counts as holding {Pool}.");
            return true;
        }
    }

    /// <summary>
    /// A run holds the pool until its plan has finished (its shards and product-complete aren't queued yet) and while any
    /// job labelled ab-ci-main hasn't finished. A run that didn't spill also holds it while its unfinished product shards
    /// have all started: its product-complete runs there (if: always(), so a cancelled run's too) and isn't listed until
    /// every shard finishes. A shard still waiting for a runner puts that product-complete far off, so the run
    /// doesn't count (Dec 16: such runs held the count at the threshold while hosted runners were saturated, every newer
    /// run spilled onto that same hosted queue and ab-ci-main sat idle).
    /// Plan's <see cref="Marker"/> step succeeds only in a run that spilled, whose remaining hosted jobs don't hold the pool, and
    /// its <see cref="ReleaseMarker"/> step only in one whose product-complete runs on ab-ci-release, which then holds it only
    /// through jobs labelled ab-ci-main.
    /// A run whose plan ran hosted (self-hosted CI off) never holds it.
    /// </summary>
    internal static bool HoldsPool(string json)
    {
        using var page = JsonDocument.Parse(json);
        var jobs = page.RootElement.GetProperty("jobs");
        if (jobs.ValueKind != JsonValueKind.Array) throw new InvalidDataException("jobs isn't a list.");
        static bool Done(JsonElement job) => job.GetProperty("status").GetString() == "completed";
        var all = jobs.EnumerateArray().ToList();
        var plan = all.FirstOrDefault(j => j.GetProperty("name").GetString() == "plan");
        static bool OnPool(JsonElement job) => job.GetProperty("labels").EnumerateArray().Any(l => l.GetString() == Pool);
        if (plan.ValueKind != JsonValueKind.Object) return true;
        // A main push's plan is on the pool exactly when self-hosted CI is on; a hosted plan means nothing in the run uses it.
        if (!OnPool(plan)) return false;
        if (!Done(plan) || all.Any(j => !Done(j) && OnPool(j))) return true;
        var steps = plan.TryGetProperty("steps", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        bool Succeeded(string name) => steps.Any(s => s.GetProperty("name").GetString() == name && s.GetProperty("conclusion").GetString() == "success");
        if (Succeeded(Marker) || Succeeded(ReleaseMarker)) return false;
        var shards = all.Where(j => j.GetProperty("name").GetString()?.StartsWith("product (", StringComparison.Ordinal) == true && !Done(j)).ToList();
        return shards.Count > 0 && shards.All(j => j.GetProperty("status").GetString() == "in_progress");
    }
}
