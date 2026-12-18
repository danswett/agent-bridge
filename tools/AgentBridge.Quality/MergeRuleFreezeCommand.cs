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
          merge-rule-freeze --repository OWNER/REPO [--now TIME] [--success-minutes 90] [--queued-minutes 30]
              Read-only merge-rule freeze alarm. Exit 1 when no merge-rule run succeeded in
              the window, a run did not start (startup failure, or no job), or a job waited
              with no runner too long; unreadable evidence also fails. Exit 0 otherwise.
        """;
    static readonly string[] Active = ["queued", "pending", "waiting", "in_progress"];
    static readonly string[] Waiting = ["queued", "pending", "waiting"];
    const int MaxRunsRead = 20;
    // Dec 7 left about 30 runs 'queued' with zero jobs for good (GitHub refuses to cancel them). Runs older than this are
    // such ghosts; a freeze that long is still caught by the no-success check.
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
            !Minutes(options, "--queued-minutes", 30, out var queuedMinutes))
            return Refuse(output);
        var at = now ?? DateTimeOffset.UtcNow;
        if (options.TryGetValue("--now", out var stamp) &&
            !DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out at))
            return Refuse(output);
        List<string> findings;
        try { findings = Evaluate(repo, at, successMinutes, queuedMinutes, execute ?? GhCli.RunProcess); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or
            FormatException or IOException or System.ComponentModel.Win32Exception)
        {
            // An alarm that cannot read must never read as healthy.
            return Emit(output, summaryPath, 1, [$"merge-rule's runs could not be read ({e.Message}); failing closed"]);
        }
        return findings.Count == 0
            ? Emit(output, summaryPath, 0, [$"merge-rule is flowing: a run succeeded within {successMinutes} min and nothing waited {queuedMinutes} min for a runner"])
            : Emit(output, summaryPath, 1, findings);
    }

    static List<string> Evaluate(string repo, DateTimeOffset now, int successMinutes, int queuedMinutes,
        Func<IReadOnlyList<string>, string?, (int Exit, string Out, string Err)> execute)
    {
        JsonElement[] Read(string path, string key)
        {
            var result = execute(["api", path], null);
            if (result.Exit != 0) throw new InvalidOperationException($"{path} failed ({result.Exit})");
            if (string.IsNullOrWhiteSpace(result.Out)) throw new InvalidOperationException($"{path} was empty");
            using var doc = JsonDocument.Parse(result.Out);
            return doc.RootElement.GetProperty(key).EnumerateArray().Select(item => item.Clone()).ToArray();
        }
        string Runs(string query) => $"repos/{repo}/actions/workflows/merge-rule.yml/runs?{query}";
        double Age(JsonElement item, string name)
        {
            var text = item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
                throw new InvalidOperationException($"a run or job has no {name}");
            return (now - time).TotalMinutes;
        }
        var findings = new List<string>();

        var success = Read(Runs("status=success&per_page=1"), "workflow_runs");
        if (success.Length == 0)
            findings.Add("no merge-rule run has ever succeeded");
        else if (Age(success[0], "updated_at") is var quiet && quiet > successMinutes)
            findings.Add($"no merge-rule run has succeeded for {Whole(quiet)} min (last: run {Id(success[0])}); the limit is {successMinutes} min");

        foreach (var run in Read(Runs("status=startup_failure&per_page=10"), "workflow_runs"))
            if (Age(run, "created_at") <= successMinutes)
                findings.Add($"run {Id(run)} did not start (startup_failure, zero jobs): merge-rule.yml may be invalid");

        var stale = Active.SelectMany(s => Read(Runs($"status={s}&per_page=100"), "workflow_runs"))
            .DistinctBy(Id).Where(r => Age(r, "created_at") is var age && age > queuedMinutes && age <= GhostMinutes)
            .OrderBy(r => Age(r, "created_at")).Reverse().Take(MaxRunsRead);
        foreach (var run in stale)
        {
            var runAge = Whole(Age(run, "created_at"));
            var jobs = Read($"repos/{repo}/actions/runs/{Id(run)}/jobs?filter=latest&per_page=100", "jobs");
            if (jobs.Length == 0)
            {
                findings.Add($"run {Id(run)} ({Text(run, "event")}) has been {Text(run, "status")} for {runAge} min with zero jobs: admission is held");
                continue;
            }
            foreach (var job in jobs.Where(j => Waiting.Contains(Text(j, "status"))))
                if (Age(job, "created_at") is var wait && wait > queuedMinutes)
                    findings.Add($"job {Text(job, "name")} of run {Id(run)} has been {Text(job, "status")} for {Whole(wait)} min " +
                        $"with no runner (labels {string.Join(",", Labels(job))}); the limit is {queuedMinutes} min");
        }
        return findings;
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

    static int Refuse(TextWriter output)
    {
        output.WriteLine(Usage.Trim());
        return 2;
    }

    static int Emit(TextWriter output, string? summaryPath, int code, IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
            output.WriteLine($"::{(code == 0 ? "notice" : "error")} title=merge-rule freeze alarm::{line}");
        if (string.IsNullOrEmpty(summaryPath)) return code;
        try
        {
            File.AppendAllLines(summaryPath, lines.Select(l => $"merge-rule freeze alarm: {(code == 0 ? "ok" : "**FROZEN**")}, {l}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            output.WriteLine("::error title=merge-rule freeze alarm::step summary could not be written");
            return 1;
        }
        return code;
    }
}
