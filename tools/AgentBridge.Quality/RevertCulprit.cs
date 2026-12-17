using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Missing evidence is a request, never evidence of absence. Callers perform effects separately.
static class RevertCulprit
{
    internal enum Step { Done, MainIssues, Comments, Quarantines, HeadPull, RevertPulls, CulpritIssues, Commits, Pulls, BatchPulls, Suites, PullFiles, Issue, Revert }
    // The merge queue's max_entries_to_merge (docs/design/merge-queue.md §3.1).
    internal const int BatchLimit = 5;
    internal sealed record Run(long Id, int Attempt, string? Conclusion, DateTimeOffset At, string Sha);
    internal sealed record Issue(int Number, string Author, string Body, string Title = "");
    internal sealed record Pull(int Number, bool Merged, string Base, string Sha, string Url = "");
    internal sealed record Evidence
    {
        public IReadOnlyList<Issue>? MainIssues { get; init; }
        public IReadOnlyList<Issue>? Comments { get; init; }
        public IReadOnlyList<Issue>? Quarantines { get; init; }
        public bool? HeadPullExists { get; init; }
        public IReadOnlyList<Issue>? RevertPulls { get; init; }
        public IReadOnlyList<Issue>? CulpritIssues { get; init; }
        public IReadOnlyList<int>? CommitParentCounts { get; init; }
        public IReadOnlyList<Pull>? Pulls { get; init; }
        public IReadOnlyList<string>? CommitShas { get; init; }
        public IReadOnlyList<IReadOnlyList<Pull>>? BatchPulls { get; init; }
        public IReadOnlyList<Suite>? Suites { get; init; }
        public IReadOnlyDictionary<int, IReadOnlyList<string>>? PullFiles { get; init; }
    }
    internal sealed record Result(Step Step, string? Reason = null)
    {
        public Run? FirstRed { get; init; }
        public Run? Green { get; init; }
        public Issue? MainIssue { get; init; }
        public double RedMinutes { get; init; }
        public IReadOnlyList<string> Tests { get; init; } = [];
        public Pull? Culprit { get; init; }
        public string? CulpritSha { get; init; }
        public string? CulpritParent { get; init; }
    }
    static readonly StringComparer Insensitive = StringComparer.InvariantCultureIgnoreCase;
    static readonly StringComparer Sensitive = StringComparer.InvariantCulture;
    static bool Bot(string author) => new[] { "github-actions[bot]", "app/github-actions", "github-actions" }.Contains(author, Insensitive);
    static bool Success(Run run) => Insensitive.Equals(run.Conclusion, "success");
    static bool Decisive(Run run) => Success(run) ||
        new[] { "failure", "timed_out", "startup_failure" }.Contains(run.Conclusion, Insensitive);

    internal static Result Evaluate(IEnumerable<Run> input, DateTimeOffset now, int minutes, string repository, Evidence evidence)
    {
        // Main's CI runs overlap and finish in any order, so the newest run (by id) decides, never the last to finish.
        var runs = input.Where(Decisive).OrderBy(r => r.Id).ToArray();
        if (runs.Length == 0 || Success(runs[^1])) return new(Step.Done, "main is not red");
        // A run that finished after a newer one never set main's state, so it neither ends nor restarts a spell.
        var settled = runs.Where((r, i) => runs.Skip(i + 1).All(newer => newer.At > r.At));
        // Duration ignores future runs and clips spell membership to 24h; culprit selection does neither.
        var spell = RedMinutesCommand.GetSpells(settled.Select(r => (r.At, r.Conclusion!, (string?)r.Sha, (string?)null)), now)
            .LastOrDefault(s => s.To > now.AddHours(-24)) ??
            throw new InvalidOperationException("No red spell exists within the duration window.");
        var redFor = (now - spell.From).TotalMinutes;
        if (redFor < minutes)
            return new(Step.Done, FormattableString.Invariant($"red for {Math.Floor(redFor)} of {minutes} minutes"));
        var greenIndex = Array.FindLastIndex(runs, Success);
        var first = runs[greenIndex + 1];
        var result = new Result(Step.MainIssues) { FirstRed = first, Green = greenIndex < 0 ? null : runs[greenIndex], RedMinutes = redFor };
        Result Next(Step step, string? why = null) => result with { Step = step, Reason = why };
        if (evidence.MainIssues is null) return result;
        var issue = evidence.MainIssues.FirstOrDefault(i => Bot(i.Author));
        result = result with { MainIssue = issue };
        if (issue is not null && evidence.Comments is null) return Next(Step.Comments);
        IEnumerable<string> texts = issue is null ? [] : new[] { issue.Body }.Concat(evidence.Comments!.Where(c => Bot(c.Author)).Select(c => c.Body));
        var entries = texts.Where(t => t.StartsWith("main-red: run=")).Select(t =>
        {
            var lines = Regex.Split(t, @"\r?\n");
            var tests = lines.Where(l => Regex.IsMatch(l, @"^  \S")).Select(l => l.Trim())
                .Where(t => !new[] { "no test name was found", "log was unreadable" }.Contains(t, Insensitive)).ToArray();
            return (Marker: lines[0], Tests: tests);
        }).ToArray();
        string[]? TestsFor(Run run) => entries.LastOrDefault(e =>
            e.Marker.StartsWith($"main-red: run={run.Id} attempt={run.Attempt} ")).Tests;
        var latest = TestsFor(runs[^1]);
        if (latest is null) return Next(Step.Done, "no main-red entry for the newest run");
        if (evidence.Quarantines is null) return Next(Step.Quarantines);
        var real = latest.Where(t => !Quarantined(t, evidence.Quarantines)).ToArray();
        if (real.Length == 0) return Next(Step.Done, "no failed test that is neither infra nor quarantined");
        result = result with { Tests = real };
        if (evidence.HeadPullExists is null) return Next(Step.HeadPull);
        if (evidence.HeadPullExists.Value) return Next(Step.Done, "revert PR already exists");
        if (evidence.RevertPulls is null) return Next(Step.RevertPulls);
        var marker = $"revert-culprit: first-red={first.Sha}";
        var link = Regex.Escape($"https://github.com/{repository}/issues/{issue!.Number}") + @"(?!\d)";
        bool Mine(Issue item) => Bot(item.Author) && (Regex.IsMatch(item.Body, link, RegexOptions.IgnoreCase) ||
            Regex.Split(item.Body, @"\r?\n").Contains(marker, Sensitive));
        if (evidence.RevertPulls.Any(Mine)) return Next(Step.Done, "revert PR already exists");
        if (evidence.CulpritIssues is null) return Next(Step.CulpritIssues);
        if (evidence.CulpritIssues.Any(Mine)) return Next(Step.Done, "culprit issue already exists");
        // Orchestration must require its write token here, before proof reads or either artifact path.
        var common = real;
        long? missing = null;
        foreach (var run in runs.Skip(greenIndex + 1))
        {
            var tests = TestsFor(run);
            if (tests is null) { missing = run.Id; break; }
            common = common.Where(t => tests.Contains(t, Sensitive)).ToArray();
        }
        result = result with { Tests = common.Length > 0 ? common : real };
        if (greenIndex < 0) return Next(Step.Issue, "no green main run precedes the red spell");
        if (missing is not null) return Next(Step.Issue, $"run {missing} has no main-red entry, so the culprit is unknown");
        if (common.Length == 0) return Next(Step.Issue, "no failing test has failed in every red run since the first");
        if (evidence.CommitParentCounts is null) return Next(Step.Commits);
        var commits = evidence.CommitParentCounts;
        if (commits.Count is > 1 and <= BatchLimit && commits.All(c => c == 1) && evidence.CommitShas?.Count == commits.Count)
            return Batch(result, evidence, Next);
        if (commits.Count != 1 || commits[0] != 1)
            return Next(Step.Issue, $"{commits.Count} commits (or a merge commit) landed between the last green run and the first red run");
        if (evidence.Pulls is null) return Next(Step.Pulls);
        var pulls = evidence.Pulls.Where(p => p.Merged && Insensitive.Equals(p.Base, "main") && Insensitive.Equals(p.Sha, first.Sha)).ToArray();
        return pulls.Length == 1 ? Next(Step.Revert) with { Culprit = pulls[0], CulpritSha = first.Sha, CulpritParent = runs[greenIndex].Sha } :
            Next(Step.Issue, $"the culprit commit has {pulls.Length} merged pull requests");
    }

    // A merge-queue batch lands several squash commits in one push: name the one member whose files the failing suites own.
    static Result Batch(Result result, Evidence evidence, Func<Step, string?, Result> next)
    {
        var shas = evidence.CommitShas!;
        if (evidence.BatchPulls is null) return next(Step.BatchPulls, null);
        var members = new List<Pull>();
        for (var i = 0; i < shas.Count; i++)
        {
            var found = evidence.BatchPulls[i].Where(p => p.Merged && Insensitive.Equals(p.Base, "main") && Insensitive.Equals(p.Sha, shas[i])).ToArray();
            if (found.Length != 1) return next(Step.Issue, $"batch commit {shas[i][..Math.Min(12, shas[i].Length)]} has {found.Length} merged pull requests");
            members.Add(found[0]);
        }
        if (evidence.Suites is null) return next(Step.Suites, null);
        var failing = evidence.Suites.Where(s => Regex.Matches(s.Command ?? "", @"FullyQualifiedName~([^|""&)\s]+)").Any(m =>
            result.Tests.Any(t => t.Contains(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase)))).ToArray();
        var owned = failing.SelectMany(s => s.Triggers).Select(t => new Glob(t, ignoreCase: true)).ToArray();
        if (evidence.PullFiles is null) return next(Step.PullFiles, null);
        var matches = members.Select((p, i) => (Pull: p, Index: i)).Where(m =>
            evidence.PullFiles.GetValueOrDefault(m.Pull.Number, []).Any(f => owned.Any(g => g.IsMatch(f)))).ToArray();
        if (matches.Length == 1)
        {
            var index = matches[0].Index;
            return next(Step.Revert, null) with { Culprit = matches[0].Pull, CulpritSha = shas[index], CulpritParent = index == 0 ? result.Green!.Sha : shas[index - 1] };
        }
        static string List(IEnumerable<Pull> pulls) => string.Join(", ", pulls.Select(p => $"#{p.Number}"));
        var batch = $"a merge-queue batch of {members.Count} pull requests ({List(members)}) landed between the last green run and the first red run";
        return next(Step.Issue, failing.Length == 0 ? $"{batch}, and no catalog suite's test filter names a failing test" :
            $"{batch}, and {(matches.Length == 0 ? "none" : List(matches.Select(m => m.Pull)))} changed files owned by the failing suites ({string.Join(", ", failing.Select(s => s.Id))})");
    }

    static bool Quarantined(string test, IEnumerable<Issue> issues)
    {
        var pattern = @"(?<![\w.:/])(?<!\w-)" + Regex.Escape(test) + @"(?!\w|[-/]\w|\.\w)";
        return issues.Any(i => (Bot(i.Author) || Insensitive.Equals(i.Author, "danswett")) &&
            Regex.IsMatch(i.Title + "\n" + i.Body, pattern, RegexOptions.IgnoreCase));
    }
}
