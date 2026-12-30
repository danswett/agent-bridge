using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// Main's lane yield (docs/design/ci-runners.md, "Lane yield"). With <c>AB_CI_MAIN_LANES</c>, a first-attempt main push shares one
/// of 2 or 3 concurrency groups, and GitHub keeps one run going in each with the newest waiting behind it. A run whose shards sit in
/// the hosted queue then holds its lane though a newer run of the same lane, on a later commit, already waits to test its change
/// (Dec 18: run 50432696265 held main-b about 30 minutes for hosted Ubuntu pickups, twice that day, cancelled by hand). The
/// coalesce job can't clear it: it is hosted too, and it leaves a run alone once a product shard has started.
/// This command cancels the run going in a lane (X) only when all of these hold: a newer first-attempt run of the same lane waits
/// behind it (N), X's commit is an ancestor of N's (so N's diff from the last passed base covers X's change), one of X's jobs has
/// waited at least <see cref="HostedWait"/> for a hosted runner, none of X's release jobs (<see cref="Release"/>) is listed unskipped
/// (a hosted job that gates nothing can wait while X signs or publishes, and release dispatch needs the commit's run green), and no
/// other run relied on X (a run relies only on its commit's first parent's run, so each run on a child of X's commit in the compare
/// of X and N, whatever its id, is read; its plan-base record names X's commit as relied-parent, or a missing, unfinished or
/// unreadable record counts as relying, as does a child commit, other than N's, with no run in the listing of the newest 100;
/// a compare listing fewer commits than it counts fails the read). N plans only once X is gone,
/// so it relies on nothing of X's. Right before cancelling it reads main's runs again and keeps X if any run is new or re-run, then
/// reads X, X's jobs and N, and keeps X if it finished, was re-run, got its hosted runner or listed a release job since, or if N
/// finished, started, was re-run or moved off its commit; a run with more jobs than one page lists counts as a failed read. Any
/// failed read cancels nothing.
/// </summary>
static class MainLaneYield
{
    const string Usage = """
          main-lane-yield [--repository OWNER/REPO] [--dry-run]
              Cancel a main-push ci.yml run that holds its lane (AB_CI_MAIN_LANES) while a
              job waits for a hosted runner, when a newer run of that lane, on a later
              commit, waits behind it and no other run relied on it. --dry-run only lists.
        """;
    internal static readonly TimeSpan HostedWait = TimeSpan.FromMinutes(10);
    // Job, annotation, compare and run reads at most, inside the job's timeout; past it nothing is cancelled.
    internal const int MaxReads = 60;
    static readonly string[] Waiting = ["queued", "waiting", "pending", "requested"];
    // ci.yml's release path: once one of these is listed and not skipped, its needs passed and the run may be publishing.
    internal static readonly string[] Release = ["publish-gate", "sign", "publish", "attest"];
    static readonly Regex PlanBase = new(@"\Abase=[0-9a-f]{40} relied-parent=(?<parent>none|[0-9a-f]{40})\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal sealed record CiRun(long Id, long Number, string Sha, string Status, long Attempt);

    [QualityCommand("main-lane-yield", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, RerunKnownFlakesCommand.ExecuteGh, Environment.GetEnvironmentVariable, () => DateTimeOffset.UtcNow);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh,
        Func<string, string?> env, Func<DateTimeOffset> now)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            var dryRun = args.Contains("--dry-run");
            var rest = args.Where(a => a != "--dry-run").ToList();
            var repository = rest switch { [] => env("GITHUB_REPOSITORY") ?? "", ["--repository", var value] => value,
                _ => throw new ArgumentException("Expected only --repository OWNER/REPO and --dry-run.") };
            if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
                throw new ArgumentException("Give --repository OWNER/REPO (or GITHUB_REPOSITORY).");
            var lanes = env("AB_CI_MAIN_LANES");
            if (lanes is not ("2" or "3")) { output.WriteLine("AB_CI_MAIN_LANES is neither 2 nor 3: main has no lanes to free."); return 0; }

            var reads = 0;
            string Read(string path) => ++reads > MaxReads ? throw new InvalidOperationException($"more than {MaxReads} reads.") : gh(["api", path]);
            var runs = Runs(gh(["api", $"repos/{repository}/actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100"]));
            var yields = Select(repository, runs, lanes, Read, now());
            if (yields.Count == 0) { output.WriteLine("No main lane is held by a superseded run waiting for a hosted runner."); return 0; }
            // A push that arrived while this tick read may already plan on a held run: the next tick looks again.
            var known = runs.Select(r => (r.Id, r.Attempt)).ToHashSet();
            if (Runs(Read($"repos/{repository}/actions/workflows/ci.yml/runs?branch=main&event=push&per_page=100")).Any(r => !known.Contains((r.Id, r.Attempt))))
            { output.WriteLine("Main's runs changed while this tick read them; nothing is cancelled, the next tick looks again."); return 0; }
            foreach (var (held, waiting, why) in yields)
            {
                using (var fresh = JsonDocument.Parse(Read($"repos/{repository}/actions/runs/{held.Id}")))
                {
                    var status = fresh.RootElement.GetProperty("status").GetString();
                    if (status == "completed" || fresh.RootElement.GetProperty("run_attempt").GetInt64() != 1)
                    { output.WriteLine($"Run {held.Id} finished or was re-run before its lane was freed; left alone."); continue; }
                }
                // Selecting read X's jobs earlier in the tick: a release job may have started since, or its hosted job been picked up.
                var heldJobs = Read($"repos/{repository}/actions/runs/{held.Id}/jobs?filter=latest&per_page=100");
                if (ReadJobs(heldJobs, now()).Stuck is null || Releasing(heldJobs))
                { output.WriteLine($"Run {held.Id} started its release path or got its hosted runner before its lane was freed; left alone."); continue; }
                // N covers X's change only while it still waits, unre-run, on its commit.
                using (var next = JsonDocument.Parse(Read($"repos/{repository}/actions/runs/{waiting.Id}")))
                {
                    var status = next.RootElement.GetProperty("status").GetString();
                    if (status is "completed" or "in_progress" || next.RootElement.GetProperty("run_attempt").GetInt64() != 1 ||
                        next.RootElement.GetProperty("head_sha").GetString() != waiting.Sha)
                    { output.WriteLine($"Run {waiting.Id} finished, started or was re-run before run {held.Id}'s lane was freed; left alone."); continue; }
                }
                if (dryRun) { output.WriteLine($"Would cancel run {held.Id} (#{held.Number}): {why}; run {waiting.Id} (#{waiting.Number}) waits behind it and covers its change."); continue; }
                gh(["api", "-X", "POST", $"repos/{repository}/actions/runs/{held.Id}/cancel"]);
                output.WriteLine($"Cancelled run {held.Id} (#{held.Number}): {why}; run {waiting.Id} (#{waiting.Number}) waits behind it and covers its change.");
            }
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or IOException or
            UnauthorizedAccessException or InvalidDataException or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception)
        { output.WriteLine($"main-lane-yield: {e.Message} Nothing is cancelled."); return 1; }
    }

    /// <summary>The lane ci.yml's concurrency group gives a first-attempt main push, by the last digit of its run number.</summary>
    internal static string Lane(long number, string lanes)
    {
        var digit = number % 10;
        return lanes == "2" ? (digit % 2 == 1 ? "main-b" : "main-a") : digit <= 3 ? "main-a" : digit <= 6 ? "main-b" : "main-c";
    }

    static List<(CiRun Held, CiRun Waiting, string Why)> Select(string repository, List<CiRun> runs, string lanes, Func<string, string> read, DateTimeOffset now)
    {
        var result = new List<(CiRun, CiRun, string)>();
        foreach (var lane in runs.Where(r => r.Attempt == 1 && r.Status != "completed").GroupBy(r => Lane(r.Number, lanes)))
        {
            var open = lane.OrderBy(r => r.Id).ToList();
            if (open.Count < 2) continue;
            var (held, waiting) = (open[0], open[^1]);
            if (held.Status != "in_progress" || waiting.Status == "in_progress" || held.Sha == waiting.Sha) continue;
            // A run relies only on its commit's first parent's run, so only runs on X's children can rely on X; on linear main they
            // lie between X and N. A compare listing fewer commits than it counts could miss one: the read fails.
            HashSet<string> children;
            using (var compare = JsonDocument.Parse(read($"repos/{repository}/compare/{held.Sha}...{waiting.Sha}")))
            {
                if (compare.RootElement.GetProperty("status").GetString() != "ahead") continue;
                var commits = compare.RootElement.GetProperty("commits");
                if (commits.ValueKind != JsonValueKind.Array || compare.RootElement.GetProperty("total_commits").GetInt64() > commits.GetArrayLength())
                    throw new InvalidDataException($"the compare of {held.Sha} and {waiting.Sha} lists fewer commits than it counts.");
                children = [.. commits.EnumerateArray()
                    .Where(c => c.GetProperty("parents").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } p && p.GetProperty("sha").GetString() == held.Sha)
                    .Select(c => c.GetProperty("sha").GetString() ?? "")];
            }
            var heldJobs = read($"repos/{repository}/actions/runs/{held.Id}/jobs?filter=latest&per_page=100");
            var (stuck, _, _) = ReadJobs(heldJobs, now);
            if (stuck is null || Releasing(heldJobs)) continue;
            // Another run's plan may have relied on this one: cancelling it would cost that run its green. The waiting run plans after.
            // The listing holds the newest 100 runs only: a child commit with no listed run may have one older than the page.
            var relied = children.Any(sha => sha != waiting.Sha && !runs.Any(r => r.Sha == sha)) ||
                runs.Where(r => r.Id != held.Id && r.Id != waiting.Id && children.Contains(r.Sha)).Any(r =>
            {
                var (_, otherPlan, otherDone) = ReadJobs(read($"repos/{repository}/actions/runs/{r.Id}/jobs?filter=latest&per_page=100"), now);
                if (otherPlan is not { } planId || !otherDone) return true;
                using var notes = JsonDocument.Parse(read($"repos/{repository}/check-runs/{planId}/annotations?per_page=100"));
                var records = notes.RootElement.EnumerateArray()
                    .Where(n => n.TryGetProperty("title", out var title) && title.GetString() == "plan-base").ToList();
                var text = records.Count == 1 && records[0].TryGetProperty("message", out var message) ? message.GetString() ?? "" : "";
                var match = PlanBase.Match(text);
                return !match.Success || match.Groups["parent"].Value == held.Sha;
            });
            if (!relied) result.Add((held, waiting, stuck));
        }
        return result;
    }

    static List<CiRun> Runs(string json)
    {
        using var page = JsonDocument.Parse(json);
        var runs = page.RootElement.GetProperty("workflow_runs");
        if (runs.ValueKind != JsonValueKind.Array) throw new InvalidDataException("workflow_runs isn't a list.");
        return [.. runs.EnumerateArray().Where(r => r.GetProperty("event").GetString() == "push" && r.GetProperty("head_branch").GetString() == "main")
            .Select(r => new CiRun(r.GetProperty("id").GetInt64(), r.GetProperty("run_number").GetInt64(), r.GetProperty("head_sha").GetString() ?? "",
                r.GetProperty("status").GetString() ?? "", r.GetProperty("run_attempt").GetInt64()))];
    }

    /// <summary>One page of a run's jobs; a run with more jobs than the page holds fails the read, so a release job past it can't be missed.</summary>
    static List<JsonElement> JobList(JsonDocument page)
    {
        var jobs = page.RootElement.GetProperty("jobs");
        if (jobs.ValueKind != JsonValueKind.Array) throw new InvalidDataException("jobs isn't a list.");
        var all = jobs.EnumerateArray().ToList();
        if (page.RootElement.TryGetProperty("total_count", out var total) && total.GetInt64() > all.Count)
            throw new InvalidDataException($"the run lists {total.GetInt64()} jobs, more than one page of {all.Count}.");
        return all;
    }

    /// <summary>Whether a release job is listed and not skipped: its needs passed, so the run may sign or publish.</summary>
    internal static bool Releasing(string json)
    {
        using var page = JsonDocument.Parse(json);
        return JobList(page).Any(j => Release.Contains(j.GetProperty("name").GetString()) &&
            !(j.GetProperty("status").GetString() == "completed" && j.TryGetProperty("conclusion", out var c) && c.GetString() == "skipped"));
    }

    /// <summary>Why the run is stuck on a hosted pickup (null if it isn't), and its plan job.</summary>
    internal static (string? Stuck, long? Plan, bool PlanDone) ReadJobs(string json, DateTimeOffset now)
    {
        using var page = JsonDocument.Parse(json);
        var all = JobList(page);
        string? stuck = null;
        foreach (var job in all.Where(j => Waiting.Contains(j.GetProperty("status").GetString())))
        {
            var labels = job.GetProperty("labels").EnumerateArray().Select(l => l.GetString() ?? "").ToList();
            if (labels.Count == 0 || labels.Contains("self-hosted", StringComparer.OrdinalIgnoreCase)) continue;
            var created = DateTimeOffset.Parse(job.GetProperty("created_at").GetString() ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            var waited = now - created;
            if (waited >= HostedWait)
            {
                stuck = $"'{job.GetProperty("name").GetString()}' has waited {(int)waited.TotalMinutes} min for {string.Join(',', labels)}";
                break;
            }
        }
        var plan = all.FirstOrDefault(j => j.GetProperty("name").GetString() == "plan");
        return plan.ValueKind == JsonValueKind.Object
            ? (stuck, plan.GetProperty("id").GetInt64(), plan.GetProperty("status").GetString() == "completed")
            : (stuck, null, false);
    }
}
