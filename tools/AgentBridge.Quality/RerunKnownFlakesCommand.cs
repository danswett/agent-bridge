using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class RerunKnownFlakesCommand
{
    const string Usage = """
          rerun-known-flakes --run-id N [--repository OWNER/REPO] [--dry-run]
              Re-run failed jobs of main's first red CI attempt only for filed flakes
              or Windows timeouts; dry run makes no writes. Also accepts -RunId/-Repository/-DryRun.
        """;
    internal sealed record Match(string Job, string Test, int Issue);
    internal sealed record Decision(bool Rerun, string? Reason, IReadOnlyList<Match> Matched);
    const int IssueLimit = 1000;
    static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    static bool Red(string conclusion) => Same(conclusion, "failure") || Same(conclusion, "timed_out");
    // The typed-delivery contract stays red even with a flake issue (#4791); ProductTestRetry.cs holds the same list.
    static readonly Regex NeverRerun = new(@"(?:^|[.+])TypedDeliveryContract(?:Guard)?Tests\.[^.]+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Pacific(DateTime utc, string zone = "America/Los_Angeles")
    {
        try { return TimeZoneInfo.ConvertTimeBySystemTimeZoneId(utc, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " PT"; }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        { return utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC"; }
    }

    [QualityCommand("rerun-known-flakes", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, ExecuteGh, Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"));

    internal static string[] FailedTests(string log)
    {
        log = Regex.Replace(log, @"\x1b\[[0-9;]*[A-Za-z]", "");
        if (log.Contains('\x1b')) return [];
        return Regex.Matches(log, @"(?m)^(?:\S+Z)?[ \t]*Failed[ \t]+(?<n>[A-Za-z_][\w+]*(?:\.[\w+]+)+)")
            .Select(m => m.Groups["n"].Value)
            .Concat(Regex.Matches(log, @"(?m)^(?:\S+Z)?[ \t]*\d+\) \[[^\]\r\n]+\] › (?<f>[^\s:]+):(?<l>\d+)")
                .Select(m => $"{m.Groups["f"].Value}:{m.Groups["l"].Value}"))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    // Why a failed or timed-out job's log keeps the run red, or null. A never-retried contract failure must be
    // ruled out, so an unreadable log, or a contract line the parser cannot read, refuses (#4791).
    internal static string? ContractHold(string log, string job)
    {
        var plain = Regex.Replace(log, @"\x1b\[[0-9;]*[A-Za-z]", "");
        if (plain.Contains('\x1b')) return $"job '{job}' ended with an unreadable log; a never-retried contract failure cannot be ruled out";
        if (FailedTests(plain).FirstOrDefault(NeverRerun.IsMatch) is { } held) return $"'{held}' (job '{job}') is a never-retried contract test";
        return Regex.IsMatch(plain, @"(?im)^(?=.*TypedDeliveryContract)(?=.*\bfail).*$")
            ? $"job '{job}' has an unparsed typed-delivery contract failure line" : null;
    }

    internal static OpenIssue? FindIssue(string test, IReadOnlyList<OpenIssue> issues) =>
        issues.FirstOrDefault(issue => Trusted(issue.Author) && Names(test, issue.Title + "\n" + issue.Body));

    internal static bool Trusted(string author) =>
        new FlakeContext("", "", DateTimeOffset.UtcNow, "danswett").Trusts(author.ToLowerInvariant()) ||
        string.Equals(author, "github-actions", StringComparison.OrdinalIgnoreCase);

    // Whether the text names the test on its own, not as part of a longer name, file or path.
    internal static bool Names(string test, string text) =>
        Regex.IsMatch(text, @"(?<![\w.:/])(?<!\w-)" + Regex.Escape(test) + @"(?!\w|[-/]\w|\.\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static Decision Decide(IReadOnlyDictionary<string, string[]> failed, IReadOnlyList<OpenIssue> issues)
    {
        var matched = new List<Match>();
        string? why = failed.Count == 0 ? "no failed job" : null;
        foreach (var (job, tests) in failed)
        {
            if (tests.Length == 0) why = $"job '{job}' failed with no failed test in its log";
            foreach (var test in tests)
                if (NeverRerun.IsMatch(test)) why = $"'{test}' (job '{job}') is a never-retried contract test";
                else if (FindIssue(test, issues) is { } issue) matched.Add(new(job, test, issue.Number));
                else why = $"'{test}' (job '{job}') has no open flake issue";
        }
        return new(why is null, why, matched);
    }

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh,
        string? summaryPath = null)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i].ToLowerInvariant() switch
                { "-runid" => "--run-id", "-repository" => "--repository", "-dryrun" => "--dry-run", _ => args[i] };
                if (name is not ("--run-id" or "--repository" or "--dry-run") ||
                    !options.TryAdd(name, name == "--dry-run" ? "" :
                        ++i < args.Count ? args[i] : throw new ArgumentException("Missing option value.")))
                    throw new ArgumentException("Invalid or duplicate option.");
            }
            if (!long.TryParse(options.GetValueOrDefault("--run-id"), out var runId) || runId <= 0)
                throw new ArgumentException("Give --run-id and --repository (or GITHUB_REPOSITORY).");
            var repository = options.GetValueOrDefault("--repository") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
            if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
                throw new ArgumentException("Give --run-id and --repository (or GITHUB_REPOSITORY).");
            var dryRun = options.ContainsKey("--dry-run");
            JsonElement Read(params string[] arguments)
            { using var doc = JsonDocument.Parse(gh(arguments)); return doc.RootElement.Clone(); }
            string Text(JsonElement item, string key) => item.GetProperty(key).GetString() ?? "";
            var prefix = $"repos/{repository}";
            var run = Read("api", $"{prefix}/actions/runs/{runId}");
            Decision Leave(string reason) => new(false, reason, []);
            Decision Evaluate()
            {
                if (!Same(Text(run, "path"), ".github/workflows/ci.yml") || !Same(Text(run, "event"), "push") ||
                    !Same(Text(run, "head_branch"), "main") || !Same(Text(run.GetProperty("head_repository"), "full_name"), repository))
                    return Leave("not a push run of ci.yml on main");
                if (!Red(Text(run, "conclusion"))) return Leave("not failure or timed_out");
                if (run.GetProperty("run_attempt").GetInt32() != 1) return Leave("a run is re-run once");
                var newer = Read("api", $"{prefix}/actions/runs?branch=main&event=push&per_page=10").GetProperty("workflow_runs");
                if (newer.EnumerateArray().Any(r => Same(Text(r, "path"), ".github/workflows/ci.yml") &&
                    r.GetProperty("id").GetInt64() != runId && r.GetProperty("created_at").GetDateTimeOffset() >
                    run.GetProperty("created_at").GetDateTimeOffset())) return Leave("a newer push run of ci.yml exists on main");
                var jobs = Read("api", $"{prefix}/actions/runs/{runId}/jobs?per_page=100").GetProperty("jobs").EnumerateArray().ToArray();
                if (jobs.Any(j => Same(Text(j, "conclusion"), "cancelled"))) return Leave("a job was cancelled");
                var timeouts = jobs.Where(j => Same(Text(j, "conclusion"), "timed_out")).ToArray();
                if (timeouts.Any(j => !j.GetProperty("labels").EnumerateArray().Any(l => Same(l.GetString(), "windows-latest") || Same(l.GetString(), "windows-11-arm"))))
                    return Leave("a non-Windows job timed out");
                var gates = CiGateJobs.Echoes(jobs.Where(j => Red(Text(j, "conclusion"))).Select(j => Text(j, "name")),
                    StringComparer.OrdinalIgnoreCase);
                if (jobs.Any(j => Regex.IsMatch(Text(j, "name"), @"^product(?: \(|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                    Red(Text(j, "conclusion")))) gates.Add("product-complete");
                var failed = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var job in jobs.Where(j => Same(Text(j, "conclusion"), "failure") && !gates.Contains(Text(j, "name"))))
                {
                    var log = gh(["api", $"{prefix}/actions/jobs/{job.GetProperty("id")}/logs", "--allow-escape-sequences"]);
                    if (ContractHold(log, Text(job, "name")) is { } held) return Leave(held);
                    failed[Text(job, "name")] = FailedTests(log);
                }
                foreach (var job in timeouts)
                    if (ContractHold(gh(["api", $"{prefix}/actions/jobs/{job.GetProperty("id")}/logs", "--allow-escape-sequences"]),
                        Text(job, "name")) is { } held) return Leave(held);
                var issues = OpenIssue.Parse(gh(["issue", "list", "--repo", repository, "--label", FlakeReport.FlakyLabel,
                    "--state", "open", "--limit", IssueLimit.ToString(CultureInfo.InvariantCulture), "--json", "number,title,body,author"]));
                var timeoutsOnly = timeouts.Length > 0 && failed.Count == 0;
                // gh pages the list up to the limit; a list that reaches it may be cut short, so its failures stay red.
                if (!timeoutsOnly && issues.Count >= IssueLimit)
                    return Leave($"{issues.Count} open flaky issues reach the list's limit of {IssueLimit}, so the list may be cut short");
                var decision = timeoutsOnly ? new(true, null, Array.Empty<Match>()) : Decide(failed, issues);
                if (!decision.Rerun || dryRun) return decision;
                gh(["run", "rerun", runId.ToString(CultureInfo.InvariantCulture), "--repo", repository, "--failed"]);
                var evidence = new List<string> { $"Re-ran failed jobs of run {runId} once from attempt=1; GitHub records the next attempt. A repeated failure stays red." };
                foreach (var job in jobs.Where(j => Red(Text(j, "conclusion")) && !gates.Contains(Text(j, "name"))))
                {
                    var name = Text(job, "name");
                    var reason = Same(Text(job, "conclusion"), "timed_out") ? "Windows timeout" :
                        "known flake: " + string.Join("; ", decision.Matched.Where(m => Same(m.Job, name)).Select(m => $"{m.Test} (issue #{m.Issue})"));
                    evidence.Add($"job={job.GetProperty("id")} name={name} attempt=1 reason={reason}");
                }
                Emit(string.Join("\n", evidence), true);
                var when = Pacific(DateTime.UtcNow);
                foreach (var group in decision.Matched.GroupBy(m => m.Issue))
                {
                    var lines = group.Select(m => $"rerun-known-flakes: test={m.Test} run={runId} attempt=1 job={m.Job}");
                    var body = $"Main's CI run {Text(run, "html_url")} (`{Text(run, "head_sha")[..8]}`) failed on this known flake at {when}. " +
                        "Its failed jobs were re-run once, automatically (agent-bridge-quality rerun-known-flakes). A real failure would have stayed red.\n\n" + string.Join("\n", lines);
                    gh(["issue", "comment", group.Key.ToString(CultureInfo.InvariantCulture), "--repo", repository, "--body", body]);
                }
                return decision;
            }
            void Emit(string text, bool writeSummary)
            {
                output.WriteLine(text);
                if (writeSummary && !string.IsNullOrEmpty(summaryPath)) File.AppendAllText(summaryPath, text + Environment.NewLine);
            }
            var result = Evaluate();
            Emit(result.Rerun ? $"Covered failures: re-run the failed jobs of run {runId} once. " +
                string.Join("; ", result.Matched.Select(m => $"{m.Test} (issue #{m.Issue})")) +
                (dryRun ? " (dry run: nothing re-run)" : "") : $"Left as it is: {result.Reason}.", !dryRun);
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException
            or IOException or UnauthorizedAccessException or FormatException or System.ComponentModel.Win32Exception)
        { output.WriteLine($"rerun-known-flakes: {e.Message}"); return 2; }
    }

    internal static string ExecuteGh(IReadOnlyList<string> args)
    {
        var result = GhCli.RunProcess(args, null);
        if (result.Exit != 0) throw new InvalidOperationException($"gh {args[0]} failed ({result.Exit}); no retry was attempted.");
        return result.Out;
    }
}
