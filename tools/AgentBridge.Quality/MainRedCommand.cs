using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static AgentBridge.Quality.MainRed;
namespace AgentBridge.Quality;
static class MainRedCommand
{
    const string Usage = """
          main-red --run-id N [--repository OWNER/REPO] [--dry-run]
              Apply main CI incident plans; dry run writes nothing, including summaries.
        """;
    [QualityCommand("main-red", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        var script = Path.GetFullPath(Path.Combine("quality", "quarantine-pr.ps1"));
        var eventJson = Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "workflow_run"
            ? File.ReadAllText(Environment.GetEnvironmentVariable("GITHUB_EVENT_PATH") ?? throw new ArgumentException("Missing event path.")) : null;
        return Run(args, output, a => GhCli.RunProcess(a, null), (id, test, repo) =>
        {
            var start = new ProcessStartInfo("pwsh") { UseShellExecute = false };
            foreach (var a in new[] { "-NoProfile", "-File", script, "-RunId", id.ToString(CultureInfo.InvariantCulture),
                "-TestName", test, "-Repository", repo, "-Hours", "24" }) start.ArgumentList.Add(a);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Quarantine generator did not start.");
            process.WaitForExit(); return process.ExitCode == 0;
        }, Environment.GetEnvironmentVariable("MAIN_RED_QUARANTINE"), File.Exists(script),
            summaryPath: Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"), eventJson: eventJson);
    }
    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh,
        Func<long, string, string, bool> request, string? enabled = null, bool generatorExists = false,
        string catalogPath = "quality/catalog.yml", string? summaryPath = null, string? eventJson = null)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var key = args[i];
            if (key is not ("--run-id" or "--repository" or "--dry-run") ||
                !options.TryAdd(key, key == "--dry-run" ? "" : ++i < args.Count ? args[i] : throw new ArgumentException("Missing option value.")))
                throw new ArgumentException("Invalid or duplicate main-red option.");
        }
        if (!long.TryParse(options.GetValueOrDefault("--run-id"), out var id) || id <= 0) throw new ArgumentException("Give a positive --run-id.");
        var repo = options.GetValueOrDefault("--repository") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
        var dry = options.ContainsKey("--dry-run");
        var github = new GhCli((a, _) => gh(a));
        var reader = new MainRedEvidence(github, repo, output);
        var trigger = eventJson is null ? reader.ReadRun(id) : EventRun(eventJson);
        if (trigger.Id != id) throw new ArgumentException("The completed event does not match RunId.");
        if (!MainPush(trigger, repo)) return 0;
        var selection = reader.Select(trigger);
        if (trigger.Id != selection.Publish.LastOrDefault()?.Id && (trigger.Conclusion is "failure" or "timed_out" or "startup_failure") && selection.Publish.Count > 0)
            output.WriteLine($"Red evidence for run={trigger.Id} attempt={trigger.Attempt} is not backfilled: newer decisive run={selection.Publish[^1].Id} attempt={selection.Publish[^1].Attempt} determines main. A missing old-run entry keeps auto-revert fail-safe.");
        string Write(params string[] a)
        {
            if (dry) { output.WriteLine("dry run: gh " + string.Join(' ', a)); return $"https://github.com/{repo}/issues/1"; }
            var body = Array.IndexOf(a, "--body"); var file = body < 0 ? null : Path.GetTempFileName();
            try
            {
                if (file is not null) {
                    File.WriteAllText(file, a[body + 1], new UTF8Encoding(false));
                    a[body] = "--body-file"; a[body + 1] = file;
                }
                var result = gh(a);
                return result.Exit == 0 ? result.Out.TrimEnd('\r', '\n') : throw new InvalidOperationException($"gh {a[0]} failed ({result.Exit}); no retry was attempted.");
            }
            finally { if (file is not null) File.Delete(file); }
        }
        foreach (var run in selection.Publish)
        {
            var evidence = reader.Gather(run, selection.Recovery, catalogPath);
            var plan = Evaluate(run, repo, selection.Recovery, evidence);
            if (plan.Step == Step.Done) continue;
            var comments = (evidence.Comments ?? []).Where(c => Bot(c.Author)).ToArray();
            var priorIssue = plan.Issue ?? evidence.Issues!.Where(i => Bot(i.Author)).OrderBy(i => i.State.Equals("CLOSED", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
            var previous = MainRedEvidence.EntryBodies(priorIssue, comments).LastOrDefault(b => b.StartsWith($"main-red: run={run.Id} attempt={run.Attempt - 1} sha=", StringComparison.Ordinal));
            var previousTests = MainRedEvidence.EntryTests(previous ?? "");
            if (plan.Step == Step.Close)
            {
                if (plan.Body is not null) Write("issue", "comment", $"{plan.Issue!.Number}", "--repo", repo, "--body", plan.Body +
                    (previousTests.Count == 0 ? "" : "\nclassification (#2558): flake confirmed, passed on retry: " + string.Join(", ", previousTests.Select(t => MainRedEvidence.SafeText(t, 160)))));
                Write("issue", "close", $"{plan.Issue!.Number}", "--repo", repo); continue;
            }
            // A closed incident was consulted only for deduplication, not for the new streak.
            if (plan.Issue is null) comments = [];
            var table = Classify(run, plan.Issue, comments, evidence.Jobs!, reader.FlakyIssues(), previousTests, selection.Recovery,
                () => selection.Publish.Count > 1 && run == selection.Publish[0] ? reader.GreenBefore(run) : selection.Recovery, github, repo);
            if (!dry && !string.IsNullOrEmpty(summaryPath))
                try { File.AppendAllText(summaryPath, $"### Main red: run {run.Id} attempt {run.Attempt}\n{table}\n"); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { output.WriteLine("main-red: step summary could not be written; incident publication continues."); }
            if (plan.Rename) Write("issue", "edit", $"{plan.Issue!.Number}", "--repo", repo, "--title", plan.Title!);
            Publish(plan, run);
            if (!dry && plan.QuarantineTest is { } test)
            {
                var completed = false;
                if (!CanRequest(enabled, generatorExists)) output.WriteLine("main-red: quarantine recorded only; flag is not on or generator is absent.");
                else try { completed = request(run.Id, test, repo); }
                    catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                    { output.WriteLine("main-red: quarantine generator refused; intent remains pending."); }
                if (completed) Write("issue", "comment", $"{plan.Issue!.Number}", "--repo", repo, "--body", plan.Completion!);
                else output.WriteLine("main-red: quarantine was not completed; intent remains pending.");
            }
            void Publish(Plan action, Run current)
            {
                var parts = new List<string>(); var part = ""; var bytes = 0;
                foreach (var line in (action.Body + "\n" + table).Split('\n'))
                {
                    var size = Encoding.UTF8.GetByteCount(line) + 1;
                    if (bytes + size > 60000)
                    {
                        parts.Add(part); part = $"classification continuation: run={current.Id} attempt={current.Attempt} part={parts.Count + 1}\n\n| job | test | verdict | evidence |\n|---|---|---|---|";
                        bytes = Encoding.UTF8.GetByteCount(part);
                    }
                    part += (part.Length == 0 ? "" : "\n") + line; bytes += size;
                }
                parts.Add(part);
                var partial = $"classification continuation: run={current.Id} attempt={current.Attempt} part=";
                if (action.Issue is { } old && old.Body.StartsWith(partial, StringComparison.Ordinal) && !parts.Contains(old.Body, StringComparer.Ordinal))
                    Write("issue", "edit", $"{old.Number}", "--repo", repo, "--body", $"classification pending: run={current.Id} attempt={current.Attempt}");
                foreach (var saved in comments.Where(c => c.Body.StartsWith(partial, StringComparison.Ordinal) && !parts.Contains(c.Body, StringComparer.Ordinal)))
                {
                    if (saved.Id <= 0) throw new InvalidOperationException("Incomplete comment identity; no replacement was published.");
                    Write("api", "-X", "DELETE", $"repos/{repo}/issues/comments/{saved.Id}");
                }
                int? number = action.Issue?.Number;
                foreach (var entry in parts.Skip(1).Append(parts[0]).Where(b => !MainRedEvidence.EntryBodies(action.Issue, comments).Contains(b, StringComparer.Ordinal)))
                    if (number is { } n) Write("issue", "comment", $"{n}", "--repo", repo, "--body", entry);
                    else
                    {
                        Write("label", "create", "main-red", "--repo", repo, "--color", "B60205", "--description", "CI is red on main", "--force");
                        var url = Write("issue", "create", "--repo", repo, "--title", action.Title!, "--label", "main-red", "--body", entry);
                        var match = Regex.Match(url, @"\Ahttps://github\.com/" + Regex.Escape(repo) + @"/issues/(\d+)\z");
                        if (!match.Success) throw new InvalidOperationException("Created main-red issue URL is unreadable; publication is incomplete.");
                        number = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    }
            }
        }
        if (dry) output.WriteLine("main-red: dry run; nothing written.");
        return 0;
    }
    static bool Bot(string author) => new[] { "github-actions[bot]", "app/github-actions", "github-actions" }.Contains(author, StringComparer.OrdinalIgnoreCase);
    static Run EventRun(string json) { using var doc = JsonDocument.Parse(json); return MainRedEvidence.ParseRun(doc.RootElement.GetProperty("workflow_run")); }
    internal static string Classify(Run run, Issue? issue, Comment[] comments, IReadOnlyList<Job> jobs, IReadOnlyList<Issue>? flakes,
        IReadOnlySet<string> previous, Run? recovery, Func<Run?> baseline, IGitHub github, string repo)
    {
        var earlier = MainRedEvidence.EntryBodies(issue, comments).Where(b => InStreak(b, recovery))
            .SelectMany(MainRedEvidence.EntryTests).GroupBy(t => t, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var rows = new List<(string Job, string Test, string Verdict, string Evidence)>();
        var open = (flakes ?? []).Select(f => new OpenIssue(f.Number, f.Title, f.Body, [], f.Author)).ToArray();
        var echoes = CiGateJobs.Echoes(jobs.Select(j => j.Name), StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            if (echoes.Contains(job.Name) || job.Name == "product-complete" && jobs.Any(j => Regex.IsMatch(j.Name, @"^product(?: \(|$)", RegexOptions.IgnoreCase)))
                rows.Add((job.Name, "", "AGGREGATE", "sums the other jobs"));
            else if (!job.LogReadable) rows.Add((job.Name, "", "INFRA", "log unreadable"));
            else if (job.Tests.Count == 0) rows.Add((job.Name, "", "INFRA", "no test failed in its log (build, timeout or runner)"));
            else foreach (var test in job.Tests)
            {
                var exact = RerunKnownFlakesCommand.FindIssue(test, open);
                var family = MainRedEvidence.TestFamily(test);
                var related = family is null ? null : (flakes ?? []).FirstOrDefault(f =>
                    (Bot(f.Author) || f.Author.Equals("danswett", StringComparison.OrdinalIgnoreCase)) &&
                    Regex.IsMatch(f.Title + "\n" + f.Body, @"(?<![\w-])" + Regex.Escape(family) + @"(?![\w-])"));
                var verdict = flakes is null ? "UNKNOWN" : exact is not null || related is not null ? "FLAKE" : "NEW";
                var why = flakes is null ? "flaky issues unreadable" : exact is not null ? $"#{exact.Number} exact" :
                    related is not null ? $"#{related.Number} class-only ({family})" : "no open flaky issue names it";
                if (previous.Contains(test)) { verdict += "-REPEATED"; why += "; failed again on retry"; }
                if (earlier.TryGetValue(test, out var count)) why += $"; also in {count} earlier entr{(count == 1 ? "y" : "ies")} of this incident";
                rows.Add((job.Name, test, verdict, why));
            }
        }
        var counts = string.Join(", ", rows.GroupBy(r => r.Verdict).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Key} {g.Count()}"));
        var text = $"\nclassification (#2558): {counts}\n\n| job | test | verdict | evidence |\n|---|---|---|---|";
        foreach (var r in rows) text += $"\n| {MainRedEvidence.SafeText(r.Job, 80)} | {(r.Test.Length == 0 ? "-" : MainRedEvidence.SafeText(r.Test, 160))} | {r.Verdict} | {MainRedEvidence.SafeText(r.Evidence, 120)} |";
        var fresh = rows.Where(r => r.Verdict.StartsWith("NEW", StringComparison.Ordinal)).Select(r => r.Test).ToArray();
        return fresh.Length == 0 ? text : text + "\n\n" + Suspects(baseline, run.Sha, fresh, github, repo);
    }
    static bool InStreak(string body, Run? recovery)
    {
        var m = Regex.Match(body, @"\Amain-red: run=(\d+) attempt=(\d+) sha=");
        return m.Success && (recovery is null || long.Parse(m.Groups[1].Value) > recovery.Id ||
            long.Parse(m.Groups[1].Value) == recovery.Id && int.Parse(m.Groups[2].Value) > recovery.Attempt);
    }
    static string Suspects(Func<Run?> resolveBaseline, string head, string[] tests, IGitHub github, string repo)
    {
        string? baseline;
        try { baseline = resolveBaseline()?.Sha; }
        catch (Exception e) when (e is InvalidOperationException or JsonException or KeyNotFoundException or IOException or UnauthorizedAccessException)
        { return "suspects: unavailable (green baseline unreadable)"; }
        if (string.IsNullOrEmpty(baseline)) return "suspects: no green main in the last 100 runs to compare with";
        if (!Regex.IsMatch(baseline, @"\A[0-9a-f]{8,40}\z") || !Regex.IsMatch(head, @"\A[0-9a-f]{8,40}\z"))
            return "suspects: unavailable (commit ids unreadable)";
        var failure = "the compare read failed";
        try
        {
            using var compare = github.Rest($"repos/{repo}/compare/{baseline}...{head}");
            var commits = compare.RootElement.GetProperty("commits").EnumerateArray().ToArray();
            if (compare.RootElement.GetProperty("total_commits").GetInt32() != commits.Length || commits.Length > 20)
                return "suspects: unavailable (comparison coverage incomplete or over 20 commits)";
            if (commits.Length == 0) return $"suspects: none (no commits since green {baseline[..8]})";
            failure = "pull request files unreadable";
            var fields = commits.Select((c, i) => $"c{i}: object(oid: {JsonSerializer.Serialize(c.GetProperty("sha").GetString())}) {{ ... on Commit {{ associatedPullRequests(first: 1) {{ nodes {{ number files(first: 100) {{ nodes {{ path }} pageInfo {{ hasNextPage }} }} }} }} }} }}");
            var names = repo.Split('/');
            using var answer = github.GraphQL($"query {{ repository(owner: \"{names[0]}\", name: \"{names[1]}\") {{ {string.Join(' ', fields)} }} }}", new Dictionary<string, object>());
            var data = answer.RootElement.GetProperty("data").GetProperty("repository");
            var ranked = new List<(int Score, int Index, string Line)>();
            for (var i = 0; i < commits.Length; i++)
            {
                var c = commits[i]; var prs = data.GetProperty($"c{i}").GetProperty("associatedPullRequests").GetProperty("nodes");
                var pr = prs.GetArrayLength() > 0 ? prs[0] : default;
                if (pr.ValueKind != JsonValueKind.Undefined && pr.GetProperty("files").GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
                    return "suspects: unavailable (pull request files incomplete)";
                var paths = pr.ValueKind == JsonValueKind.Undefined ? [] : pr.GetProperty("files").GetProperty("nodes").EnumerateArray().Select(p => p.GetProperty("path").GetString()!).ToArray();
                var score = 0; var why = "";
                // Legacy Sort-Object -Unique: the alphabetically first touched family names the commit.
                foreach (var f in tests.Select(MainRedEvidence.TestFamily).OfType<string>().Distinct(StringComparer.InvariantCultureIgnoreCase).Order(StringComparer.InvariantCultureIgnoreCase))
                {
                    var stem = Regex.Replace(Regex.Replace(f, @"\.spec\.mjs$", ""), "Tests$", "");
                    if (score < 3 && paths.Any(p => p.Contains(f, StringComparison.OrdinalIgnoreCase))) { score = 3; why = $"touches {f}"; }
                    else if (score < 2 && stem.Length >= 4 && paths.Any(p => p.Contains(stem, StringComparison.OrdinalIgnoreCase))) { score = 2; why = $"touches {stem}"; }
                }
                ranked.Add((score, i, $"- {c.GetProperty("sha").GetString()![..8]}{(pr.ValueKind == JsonValueKind.Undefined ? "" : $" #{pr.GetProperty("number")}")} " +
                    MainRedEvidence.SafeText(Regex.Split(c.GetProperty("commit").GetProperty("message").GetString()!, @"\r?\n")[0], 100) + (why.Length == 0 ? "" : $" ({why})")));
            }
            return $"suspects since green {baseline[..8]} ({commits.Length} commit(s)):\n" + string.Join('\n', ranked.OrderByDescending(r => r.Score).ThenByDescending(r => r.Index).Take(3).Select(r => r.Line));
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or KeyNotFoundException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return $"suspects: unavailable ({failure})"; }
    }
}
