using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// The Dec 17 freeze (#8341, #8345): a merge-rule run stuck 'waiting' held its admission group, every later run sat
// pending with zero jobs, and no merge-rule run succeeded for seven hours before anyone noticed. This reads merge-rule's
// own runs and fails loudly on any of the three signs; it never cancels, posts or judges anything.
static class MergeRuleFreezeCommand
{
    const string Usage = """
          merge-rule-freeze --repository OWNER/REPO [--now TIME] [--success-minutes 90] [--queued-minutes 30 (under 360)]
              Read-only merge-rule freeze alarm. Exit 1 when no merge-rule judge succeeded in
              the window, a run did not start (startup failure, or no job), or a job waited
              with no runner too long; unreadable evidence also fails. Exit 0 otherwise.
        """;
    static readonly string[] Active = ["requested", "queued", "pending", "waiting", "in_progress"];
    static readonly string[] Waiting = ["queued", "pending", "waiting"];
    static readonly string[] Judges = ["merge-rule-sweep-v1", "merge-rule-scoped-v1"];
    static readonly string[] Downstream = ["merge-step-v1", "merge-carry-v1"]; // wait on their own locks after the judge
    const int MaxRunsRead = 20;
    const int HeartbeatRunsRead = 50;
    // Dec 7 left about 30 runs 'queued' with zero jobs for good (GitHub refuses to cancel them), and the Dec 17 holder still sits
    // 'waiting'. Runs older than this are skipped as ghosts; a fresh holder trips at the queued limit, and a freeze that outlives
    // this horizon is still caught by the judge heartbeat.
    const int GhostMinutes = 360;

    [QualityCommand("merge-rule-freeze", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, null, null, Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"));

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, string?, (int Exit, string Out, string Err)>? execute = null, DateTimeOffset? now = null,
        string? summaryPath = null)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
            if (args[i] is not ("--repository" or "--now" or "--success-minutes" or "--queued-minutes") ||
                i + 1 == args.Count || !options.TryAdd(args[i], args[++i]))
                return Refuse(output);
        if (!options.TryGetValue("--repository", out var repo) ||
            !Regex.IsMatch(repo, @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]*/[A-Za-z0-9_-][A-Za-z0-9_.-]*\z") ||
            !Minutes(options, "--success-minutes", 90, out var successMinutes) ||
            !Minutes(options, "--queued-minutes", 30, out var queuedMinutes) || queuedMinutes >= GhostMinutes)
            return Refuse(output);
        var at = now ?? DateTimeOffset.UtcNow;
        if (options.TryGetValue("--now", out var stamp) &&
            !DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out at))
            return Refuse(output);
        List<string> findings = [], unknown = [];
        try { Evaluate(repo, at, successMinutes, queuedMinutes, execute ?? GhCli.RunProcess, findings, unknown); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or
            FormatException or IOException or System.ComponentModel.Win32Exception)
        {
            // An alarm that cannot read must never read as healthy; findings already confirmed are kept.
            unknown.Add($"merge-rule's runs could not be read ({e.Message}); failing closed");
        }
        if (findings.Count + unknown.Count == 0)
            return Emit(output, summaryPath, 0, "ok", [$"merge-rule is flowing: a judge succeeded within {successMinutes} min and nothing waited {queuedMinutes} min"]);
        return Emit(output, summaryPath, 1, findings.Count == 0 ? "**UNKNOWN**" : "**FROZEN**", [.. findings, .. unknown]);
    }

    static void Evaluate(string repo, DateTimeOffset now, int successMinutes, int queuedMinutes,
        Func<IReadOnlyList<string>, string?, (int Exit, string Out, string Err)> execute, List<string> findings, List<string> unknown)
    {
        JsonElement[] Read(string path, string key)
        {
            // The API answers 503 or a cut-off body now and then, and gh can die mid-read; one retry of the whole read keeps a single
            // blip from reading as a freeze, and a second failure still throws, so the alarm fails closed.
            try { return Once(path, key); }
            catch (Exception e) when (e is InvalidOperationException or JsonException or KeyNotFoundException or
                IOException or System.ComponentModel.Win32Exception) { return Once(path, key); }
        }
        JsonElement[] Once(string path, string key)
        {
            var result = execute(["api", path], null);
            if (result.Exit != 0 || string.IsNullOrWhiteSpace(result.Out)) throw new InvalidOperationException($"{path} failed ({result.Exit}) or was empty");
            using var doc = JsonDocument.Parse(result.Out);
            return doc.RootElement.GetProperty(key).EnumerateArray().Select(item => item.Clone()).ToArray();
        }
        string Runs(string query) => $"repos/{repo}/actions/workflows/merge-rule.yml/runs?{query}";
        string Jobs(JsonElement run) => $"repos/{repo}/actions/runs/{Id(run)}/jobs?filter=latest&per_page=100";
        double Age(JsonElement item, string name)
        {
            var text = item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
                throw new InvalidOperationException($"a run or job has no {name}");
            return (now - time).TotalMinutes;
        }
        // A re-run keeps created_at; its current attempt's start is what may be fresh.
        double Attempt(JsonElement run) => Text(run, "run_started_at") == "" ? Age(run, "created_at") : Age(run, "run_started_at");

        // A green run is no heartbeat: a cron run whose backstop yields skips the judge and still succeeds, and merge-rule fires on
        // every status, so many such runs can follow one judge. Read every green run updated inside the window, freshest first, and
        // stop at the first judge success there; a judge completes before its run's last update, so older runs cannot hold one.
        // The query filters on created_at, so a re-run of a run created before the window is not read: such a re-run never counts
        // as a heartbeat. That errs toward FROZEN, never toward a false ok. The window is in UTC whatever offset --now carried.
        var since = now.ToUniversalTime().AddMinutes(-(successMinutes + GhostMinutes)).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var green = Read(Runs($"status=success&per_page=100&created=>={since}"), "workflow_runs");
        double Updated(JsonElement run) => Text(run, "updated_at") == "" ? 0 : Age(run, "updated_at");
        var quiet = double.NaN;
        var read = 0;
        foreach (var run in green.OrderBy(Updated))
        {
            if (quiet <= successMinutes || Updated(run) > successMinutes || ++read > HeartbeatRunsRead) break;
            foreach (var job in Read(Jobs(run), "jobs"))
                if (Judges.Contains(Text(job, "name")) && Text(job, "conclusion") == "success" && !(Age(job, "completed_at") >= quiet))
                    quiet = Age(job, "completed_at");
        }
        if (quiet <= successMinutes) { }
        else if (read > HeartbeatRunsRead || green.Length == 100)
            unknown.Add($"no judge success was found, but not all successful merge-rule runs were read in the {successMinutes} min window");
        else if (double.IsNaN(quiet))
            findings.Add($"no merge-rule judge (merge-rule-sweep-v1 or merge-rule-scoped-v1) succeeded within {successMinutes} min");
        else
            findings.Add($"no merge-rule judge has succeeded for {Whole(quiet)} min; the limit is {successMinutes} min");
        foreach (var run in Read(Runs("status=startup_failure&per_page=10"), "workflow_runs"))
            if (Attempt(run) <= successMinutes)
                findings.Add($"run {Id(run)} did not start (startup_failure, zero jobs): merge-rule.yml may be invalid");

        var pages = Active.Select(s => Read(Runs($"status={s}&per_page=100"), "workflow_runs")).ToList();
        if (pages.Any(page => page.Length == 100))
            unknown.Add("100 or more merge-rule runs share one active status; only the newest 100 were read");
        var stale = pages.SelectMany(page => page).DistinctBy(Id)
            .Where(r => Attempt(r) is var age && age > queuedMinutes && age <= GhostMinutes).OrderByDescending(Attempt).ToList();
        if (stale.Count > MaxRunsRead)
            unknown.Add($"{stale.Count} merge-rule runs have been active for more than {queuedMinutes} min; the oldest {MaxRunsRead} were read");
        foreach (var run in stale.Take(MaxRunsRead))
        {
            var jobs = Read(Jobs(run), "jobs");
            if (jobs.Length == 0)
            {
                findings.Add($"run {Id(run)} ({Text(run, "event")}) has been {Text(run, "status")} for {Whole(Attempt(run))} min with zero jobs: admission is held");
                continue;
            }
            foreach (var job in jobs.Where(j => Waiting.Contains(Text(j, "status")) && !Downstream.Contains(Text(j, "name"))))
                if (Age(job, "created_at") is var wait && wait > queuedMinutes)
                    findings.Add($"job {Text(job, "name")} of run {Id(run)} has been {Text(job, "status")} for {Whole(wait)} min " +
                        (Text(job, "status") == "queued" ? $"with no runner (labels {string.Join(",", Labels(job))})" : "behind a concurrency lock or environment") +
                        $"; the limit is {queuedMinutes} min");
        }
    }
    static bool Minutes(Dictionary<string, string> options, string name, int fallback, out int minutes)
    {
        minutes = fallback;
        return !options.TryGetValue(name, out var text) ||
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out minutes) && minutes is > 0 and <= 1440;
    }

    static long Id(JsonElement item) =>
        item.TryGetProperty("id", out var id) && id.TryGetInt64(out var value) && value > 0
            ? value : throw new InvalidOperationException("a run has no id");
    static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    static IEnumerable<string> Labels(JsonElement job) =>
        job.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
            ? labels.EnumerateArray().Select(l => l.GetString() ?? "") : [];
    static string Whole(double minutes) => Math.Floor(minutes).ToString(CultureInfo.InvariantCulture);
    static int Refuse(TextWriter output) { output.WriteLine(Usage.Trim()); return 2; }

    static int Emit(TextWriter output, string? summaryPath, int code, string state, IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
            output.WriteLine($"::{(code == 0 ? "notice" : "error")} title=merge-rule freeze alarm::{line}");
        if (string.IsNullOrEmpty(summaryPath)) return code;
        try { File.AppendAllLines(summaryPath, lines.Select(l => $"merge-rule freeze alarm: {state}, {l}")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            output.WriteLine("::error title=merge-rule freeze alarm::step summary could not be written");
            return 1;
        }
        return code;
    }
}
