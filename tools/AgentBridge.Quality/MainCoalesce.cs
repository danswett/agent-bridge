using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// Merge-burst coalescing for main's R0 (docs/design/ci-runners.md, "Burst coalescing"). Every main push gets its own ci.yml run
/// that a later push never cancels, so in a burst each commit's shards queue behind the others' though the newest run's diff
/// covers them all. With <c>AB_CI_COALESCE</c> true, plan's whole-ring step relies on its first parent's run only once that run's
/// product shards have started, and this command lists the earlier runs the coalesce job cancels: a first-attempt main-push run,
/// unfinished, no product shard started, on a commit after this run's base (so this run's diff tests its change), that no run
/// left running relied on. A run relies on nothing or on its first parent's run (its plan-base record), so only the runs on a
/// candidate's child commit are read; a record that is missing, unreadable or not yet written counts as relying on it, as does a
/// child commit with no run on the page. Any failed read lists nothing.
/// </summary>
static class MainCoalesce
{
    const string Usage = """
          main-coalesce [--repository OWNER/REPO]
              Write the plan job's coalesce output: the earlier main-push ci.yml runs that
              this run's diff from PLAN_BASE covers, whose product shards haven't started
              and that no run left running relied on, for the coalesce job to cancel.
        """;
    public const string Variable = "AB_CI_COALESCE";
    const int Page = 100;
    // Jobs and annotation reads at most, inside the step's timeout; past it nothing is listed.
    internal const int MaxReads = 100;
    static readonly string[] Waiting = ["queued", "waiting", "pending", "requested"];
    static readonly Regex Sha = new(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);
    static readonly Regex PlanBase = new(@"\Abase=[0-9a-f]{40} relied-parent=(?<parent>none|[0-9a-f]{40})\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    sealed record CiRun(long Id, string Sha, string Status, long Attempt);

    [QualityCommand("main-coalesce", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, RerunKnownFlakesCommand.ExecuteGh, a => ChangedFiles.Git(Environment.CurrentDirectory, [.. a]), Environment.GetEnvironmentVariable);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh,
        Func<IReadOnlyList<string>, string> git, Func<string, string?> env)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            var repository = args switch { [] => env("GITHUB_REPOSITORY") ?? "", ["--repository", var value] => value,
                _ => throw new ArgumentException("Expected only --repository OWNER/REPO.") };
            if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
                throw new ArgumentException("Give --repository OWNER/REPO (or GITHUB_REPOSITORY).");
            if (!long.TryParse(env("GITHUB_RUN_ID"), NumberStyles.None, CultureInfo.InvariantCulture, out var runId) || runId <= 0)
                throw new ArgumentException("GITHUB_RUN_ID is required.");
            var head = env("GITHUB_SHA") ?? "";
            var from = env("PLAN_BASE") ?? "";
            if (!Sha.IsMatch(head) || !Sha.IsMatch(from)) throw new ArgumentException("GITHUB_SHA and PLAN_BASE must be full commit ids.");
            var destination = env("GITHUB_OUTPUT");
            if (string.IsNullOrEmpty(destination)) throw new ArgumentException("GITHUB_OUTPUT is required.");
            var ids = Select(repository, runId, head, from, gh, git);
            File.AppendAllText(destination, $"coalesce={string.Join(' ', ids)}\n");
            output.WriteLine(ids.Count == 0 ? "No earlier main run for the coalesce job to cancel."
                : $"The coalesce job cancels run(s) {string.Join(", ", ids)}: this run's diff from {from[..9]} covers them.");
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or IOException or
            UnauthorizedAccessException or InvalidDataException or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception)
        { output.WriteLine($"main-coalesce: {e.Message} Nothing is cancelled."); return 1; }
    }

    static IReadOnlyList<long> Select(string repository, long runId, string head, string from,
        Func<IReadOnlyList<string>, string> gh, Func<IReadOnlyList<string>, string> git)
    {
        // Each commit after the base, to its first parent.
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in git(["rev-list", "--parents", $"{from}..{head}"]).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ');
            if (parts.Length < 2 || !Sha.IsMatch(parts[0]) || !Sha.IsMatch(parts[1])) throw new InvalidDataException($"unreadable rev-list line '{line}'.");
            parents[parts[0]] = parts[1];
        }
        if (!parents.ContainsKey(head)) return [];
        var runs = Runs(gh(["api", $"repos/{repository}/actions/workflows/ci.yml/runs?branch=main&event=push&per_page={Page}"]));
        var reads = 0;
        string Read(string path) => ++reads > MaxReads ? throw new InvalidOperationException($"more than {MaxReads} reads.") : gh(["api", path]);
        var jobs = new Dictionary<long, (bool Started, long? Plan, bool PlanDone)>();
        (bool Started, long? Plan, bool PlanDone) Jobs(long id) =>
            jobs.TryGetValue(id, out var known) ? known : jobs[id] = ReadJobs(Read($"repos/{repository}/actions/runs/{id}/jobs?filter=latest&per_page=100"));

        var cancel = runs.Where(r => r.Id < runId && r.Status != "completed" && r.Attempt == 1 && r.Sha != head && parents.ContainsKey(r.Sha)
            && !Jobs(r.Id).Started).ToList();
        var relies = new Dictionary<long, bool>();
        bool Relies(CiRun run)
        {
            if (relies.TryGetValue(run.Id, out var known)) return known;
            var (_, plan, done) = Jobs(run.Id);
            if (plan is not { } planId || !done) return relies[run.Id] = true;
            using var notes = JsonDocument.Parse(Read($"repos/{repository}/check-runs/{planId}/annotations?per_page=100"));
            var records = notes.RootElement.EnumerateArray()
                .Where(n => n.TryGetProperty("title", out var title) && title.GetString() == "plan-base").ToList();
            var text = records.Count == 1 && records[0].TryGetProperty("message", out var message) ? message.GetString() ?? "" : "";
            var match = PlanBase.Match(text);
            return relies[run.Id] = !match.Success || match.Groups["parent"].Value != "none";
        }
        // A listed child still counts: it may start, or its cancel fail, before the job reaches it, and it would then rely on a cancelled parent.
        cancel.RemoveAll(candidate =>
        {
            var children = parents.Where(p => p.Value == candidate.Sha && p.Key != head).Select(p => p.Key).ToList();
            return children.Any(k => !runs.Any(r => r.Sha == k)) || runs.Where(r => children.Contains(r.Sha) && r.Id != runId).Any(Relies);
        });
        return [.. cancel.Select(r => r.Id).Order()];
    }

    static List<CiRun> Runs(string json)
    {
        using var page = JsonDocument.Parse(json);
        var runs = page.RootElement.GetProperty("workflow_runs");
        if (runs.ValueKind != JsonValueKind.Array) throw new InvalidDataException("workflow_runs isn't a list.");
        return [.. runs.EnumerateArray().Where(r => r.GetProperty("event").GetString() == "push" && r.GetProperty("head_branch").GetString() == "main")
            .Select(r => new CiRun(r.GetProperty("id").GetInt64(), r.GetProperty("head_sha").GetString() ?? "",
                r.GetProperty("status").GetString() ?? "", r.GetProperty("run_attempt").GetInt64()))];
    }

    /// <summary>
    /// Whether any product shard has left the queue (running or finished, a skipped one too), and the plan job: what the whole-ring
    /// step's started test reads the same way.
    /// </summary>
    internal static (bool Started, long? Plan, bool PlanDone) ReadJobs(string json)
    {
        using var page = JsonDocument.Parse(json);
        var jobs = page.RootElement.GetProperty("jobs");
        if (jobs.ValueKind != JsonValueKind.Array) throw new InvalidDataException("jobs isn't a list.");
        var all = jobs.EnumerateArray().ToList();
        var started = all.Any(j => j.GetProperty("name").GetString()?.StartsWith("product (", StringComparison.Ordinal) == true
            && !Waiting.Contains(j.GetProperty("status").GetString()));
        var plan = all.FirstOrDefault(j => j.GetProperty("name").GetString() == "plan");
        return plan.ValueKind == JsonValueKind.Object
            ? (started, plan.GetProperty("id").GetInt64(), plan.GetProperty("status").GetString() == "completed")
            : (started, null, false);
    }
}
