using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class FullRedCommand
{
    internal const string Usage = """
          full-red --run-id N [--repository OWNER/REPO] [--summary FILE]
              Report a finished main FULL run through gh, using the workflow's existing token.
              One open issue per red job; later commits and recovery are comments.
        """;
    static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;
    static readonly Regex Marker = new("<!-- full-red-job:([^>]*?) -->");
    sealed record Cause(string Key, bool Waived, string Url, string Result, string Note = "");

    [QualityCommand("full-red", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, ExecuteGh);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not ("--run-id" or "--repository" or "--summary") || i + 1 == args.Count ||
                !options.TryAdd(args[i], args[++i])) throw new ArgumentException("full-red: invalid options.");
        }
        if (!long.TryParse(options.GetValueOrDefault("--run-id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var runId))
            throw new ArgumentException("full-red needs --run-id N.");
        var repository = options.GetValueOrDefault("--repository") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
        var summaryFile = options.GetValueOrDefault("--summary") ?? Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        var prefix = $"repos/{repository}";
        JsonElement Read(params string[] arguments)
        {
            try { using var doc = JsonDocument.Parse(gh(arguments)); return doc.RootElement.Clone(); }
            catch (JsonException e) { throw new InvalidOperationException("full-red: gh returned invalid JSON.", e); }
        }
        void Write(string method, string path, params string[] fields) =>
            gh(["api", "-X", method, path, .. fields.SelectMany(field => new[] { "-f", field })]);
        var run = Read("api", $"{prefix}/actions/runs/{runId}");
        var headRepository = run.TryGetProperty("head_repository", out var head) && head.ValueKind == JsonValueKind.Object
            ? Text(head, "full_name") : "";
        var status = Text(run, "status"); var conclusion = Text(run, "conclusion");
        var branch = Text(run, "head_branch"); var eventName = Text(run, "event");
        if (!IgnoreCase.Equals(status, "completed") || In(conclusion, "cancelled", "skipped") ||
            head.ValueKind != JsonValueKind.Object || headRepository != repository || branch != "main" || eventName is not ("workflow_run" or "workflow_dispatch"))
        {
            output.WriteLine($"Passed over: run {runId} is {status}/{conclusion}, event {eventName}, on {branch} of {headRepository}.");
            return 0;
        }
        // A workflow_run's head_sha is main's tip when it started; its title (full.yml's run-name) names the commit it tested.
        var sha = ReleaseFullRunCommand.Tested(Text(run, "display_title")) ?? Text(run, "head_sha");
        if (!Regex.IsMatch(sha, @"\A[0-9a-fA-F]{40}\z")) throw new InvalidOperationException($"run {runId} has no commit sha: '{sha}'");
        var shortSha = sha[..7]; var runUrl = Text(run, "html_url");
        // A re-run keeps its run id and counts up run_attempt, so a run is ordered by both: a later attempt is newer.
        var attempt = run.TryGetProperty("run_attempt", out var attemptValue) && attemptValue.TryGetInt64(out var attemptNumber) ? attemptNumber : 1;
        var self = (runId, attempt); var selfMarker = $"<!-- full-red-run:{runId} attempt {attempt} -->";
        var pages = Read("api", $"{prefix}/actions/runs/{runId}/attempts/{run.GetProperty("run_attempt")}/jobs?per_page=100", "--paginate", "--slurp");
        var jobs = pages.EnumerateArray().SelectMany(page => page.GetProperty("jobs").EnumerateArray()).ToArray();
        var causes = jobs.Where(job => In(Text(job, "conclusion"), "failure", "timed_out") && !In(Text(job, "name"), "trigger", "full-gate"))
            .Select(job => new Cause(Safe(Text(job, "name")), In(Text(job, "name"), "app (win-arm64)", "app-selftest (win-arm64)",
                "app-installer (win-arm64)", "product (windows-11-arm)"), Text(job, "html_url"), Text(job, "conclusion"))).ToList();
        if (causes.Count == 0 && In(conclusion, "failure", "timed_out", "startup_failure"))
            causes.Add(new("(whole run)", false, runUrl, conclusion,
                "The run failed with no failed job behind it: a startup failure, or a job it needs was skipped or cancelled."));
        var green = jobs.Where(job => IgnoreCase.Equals(Text(job, "conclusion"), "success")).Select(job => Safe(Text(job, "name"))).ToHashSet(StringComparer.Ordinal);
        var open = Read("api", $"{prefix}/issues?state=open&per_page=100", "--paginate", "--slurp")
            .EnumerateArray().SelectMany(page => page.EnumerateArray()).Where(issue =>
                !issue.TryGetProperty("pull_request", out _) && issue.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object &&
                Text(user, "login") == "github-actions[bot]" && Text(user, "type") == "Bot" && Marker.IsMatch(Text(issue, "body"))).ToArray();
        var summary = new List<string>();
        string Body(Cause cause) => string.Join(Environment.NewLine, new[]
        {
            $"<!-- full-red-job:{cause.Key} -->", $"<!-- full-red-last:{sha} -->", "<!-- full-red-state:red -->", selfMarker,
            $"FULL lane job **{cause.Key}** is red: [{cause.Result}]({cause.Url}) on commit [{shortSha}](https://github.com/{repository}/commit/{sha}), run [{runId}]({runUrl}).", "",
            cause.Waived ? "**Waived: the Arm64 self-test, tests and installer (owner, #2454). Recorded here, and publish continues.**"
                : "**Blocking: the release train will not publish a commit this is red on.**"
        }.Concat(cause.Note.Length == 0 ? [] : new[] { "", cause.Note })
            .Concat(["", "A red FULL lane never holds a merge. Each later commit it is red on is a comment here; close this when the cause is fixed."]));
        var labelReady = false;
        foreach (var cause in causes)
        {
            var issue = open.FirstOrDefault(issue => Marker.Match(Text(issue, "body")).Groups[1].Value == cause.Key);
            if (issue.ValueKind != JsonValueKind.Undefined)
            {
                // A commit already recorded adds nothing, unless a later attempt of its run went green since and this one is red again.
                var recorded = Text(issue, "body");
                if (recorded.Contains($"<!-- full-red-last:{sha} -->", StringComparison.Ordinal) &&
                    (recorded.Contains("<!-- full-red-state:red -->", StringComparison.Ordinal) || Recorded(recorded).CompareTo(self) >= 0))
                { summary.Add($"{cause.Key}: already recorded for {shortSha}."); continue; }
                var number = issue.GetProperty("number");
                // FULL runs for different commits finish in any order: the body keeps the newest run's identity, so an older failure only comments.
                if (Recorded(recorded).CompareTo(self) < 0) Write("PATCH", $"{prefix}/issues/{number}", "body=" + Body(cause));
                Write("POST", $"{prefix}/issues/{number}/comments",
                    $"body=Red again on [{shortSha}](https://github.com/{repository}/commit/{sha}): [{cause.Result}]({cause.Url}), run [{runId}]({runUrl}).");
                summary.Add($"{cause.Key}: commented on #{number}.");
                continue;
            }
            if (!labelReady)
            {
                try { Write("POST", $"{prefix}/labels", "name=full-red", "color=B60205", "description=The FULL lane (full.yml) is red for a job"); }
                catch (InvalidOperationException e) when (Regex.IsMatch(e.Message, "422|already_exists", RegexOptions.IgnoreCase)) { }
                labelReady = true;
            }
            Write("POST", $"{prefix}/issues", "title=" + (cause.Waived ? "FULL lane Arm64 result red (waived): " : "FULL lane red: ") + cause.Key,
                "body=" + Body(cause), "labels[]=full-red");
            summary.Add($"{cause.Key}: opened an issue.");
        }
        foreach (var issue in open)
        {
            var body = Text(issue, "body"); var key = Marker.Match(body).Groups[1].Value;
            if (!green.Contains(key) || causes.Any(cause => cause.Key == key)) continue;
            // FULL runs for different commits overlap: an older run finishing green after a newer one went red says nothing of now,
            // and a green run records its id too, so an older failure finishing later can't turn the issue red again.
            if (Recorded(body).CompareTo(self) >= 0) continue;
            var number = issue.GetProperty("number");
            var red = body.Contains("<!-- full-red-state:red -->", StringComparison.Ordinal);
            var marked = RunMarker.IsMatch(body) ? RunMarker.Replace(body, selfMarker) : body + Environment.NewLine + selfMarker;
            Write("PATCH", $"{prefix}/issues/{number}", "body=" + marked.Replace("<!-- full-red-state:red -->", "<!-- full-red-state:green -->", StringComparison.Ordinal));
            if (!red) continue;
            Write("POST", $"{prefix}/issues/{number}/comments",
                $"body=Green again on [{shortSha}](https://github.com/{repository}/commit/{sha}), run [{runId}]({runUrl}). Close this if the cause is fixed.");
            summary.Add($"{key}: green again, commented on #{number}.");
        }
        if (summary.Count == 0) summary.Add($"No red job in run {runId}.");
        foreach (var line in summary) output.WriteLine(line);
        if (!string.IsNullOrEmpty(summaryFile)) File.AppendAllText(summaryFile, string.Join(Environment.NewLine, summary) + Environment.NewLine);
        return 0;
    }

    static readonly Regex RunMarker = new(@"<!-- full-red-run:(\d+)(?: attempt (\d+))? -->");
    // A record from before attempts were recorded counts as attempt 0, older than any attempt of its run.
    static (long Run, long Attempt) Recorded(string body) => (RunMarker.Match(body) is { Success: true } r ? r : Regex.Match(body, @"\), run \[(\d+)\]\(")) is { Success: true } m
        ? (long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Success ? long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0) : (0, 0);
    static bool In(string value, params string[] choices) => choices.Contains(value, IgnoreCase);
    static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    static string Safe(string name)
    {
        var safe = Regex.Replace(name, "[^A-Za-z0-9 ._()/-]", "?");
        return safe[..Math.Min(80, safe.Length)];
    }
    internal static string ExecuteGh(IReadOnlyList<string> args)
    {
        // Inherit GH_TOKEN unchanged: full-red.yml grants only its existing workflow permissions.
        var start = new ProcessStartInfo("gh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start gh.");
        var error = process.StandardError.ReadToEndAsync();
        var result = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var stderr = error.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidOperationException($"gh {string.Join(' ', args)} failed: {(result + stderr).Trim()}");
        return result;
    }
}
