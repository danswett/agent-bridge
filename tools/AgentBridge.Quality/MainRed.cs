using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Pure staged decisions; the caller must persist an entry before executing its quarantine request.
static class MainRed
{
    internal sealed record Run(long Id, long Number, int Attempt, string? Conclusion, string Sha,
        string Status = "completed", string Path = ".github/workflows/ci.yml", string Event = "push",
        string Branch = "main", string Repository = "o/r");
    internal sealed record Job(string Name, string? Conclusion, IReadOnlyList<string> Tests, bool LogReadable = true);
    internal sealed record Issue(int Number, string Author, string Body, string State = "OPEN", string Title = "");
    internal sealed record Comment(string Author, string Body, DateTimeOffset? CreatedAt = null, long Id = 0);
    internal sealed record Selection(Run? MissingAttempt, IReadOnlyList<Run> Publish, Run? Recovery);
    internal enum Step { Done, Issues, Comments, Jobs, Create, Comment, Close }
    internal sealed record Evidence(IReadOnlyList<Issue>? Issues = null, IReadOnlyList<Comment>? Comments = null,
        IReadOnlyList<Job>? Jobs = null, IReadOnlyList<Suite>? Tiers = null);
    internal sealed record Plan(Step Step, Issue? Issue = null, string? Body = null, string? Title = null,
        bool Rename = false, string? QuarantineTest = null, string? Completion = null);
    static readonly StringComparer IgnoreCase = StringComparer.InvariantCultureIgnoreCase;
    static bool Eq(string? a, string? b) => IgnoreCase.Equals(a, b);
    static bool Bot(string author) => new[] { "github-actions[bot]", "app/github-actions", "github-actions" }.Contains(author, IgnoreCase);
    static bool Red(string? conclusion) => new[] { "failure", "timed_out", "startup_failure" }.Contains(conclusion, IgnoreCase);
    internal static bool MainPush(Run r, string repo) => Eq(r.Path, ".github/workflows/ci.yml") && Eq(r.Event, "push") &&
        Eq(r.Branch, "main") && Eq(r.Repository, repo) && r.Attempt >= 1;
    static bool After(long id, long attempt, Run? recovery) => recovery is null || id > recovery.Id || id == recovery.Id && attempt > recovery.Attempt;
    static readonly Regex Marker = new(@"^main-red: (green again, )?run=(\d+) attempt=(\d+),? sha=", RegexOptions.Multiline);
    static bool RedEntry(string text) => Regex.IsMatch(text, @"^main-red: run=(\d+) attempt=(\d+) sha=");
    static long Id(Match m) => long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
    static int Attempt(Match m) => int.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);

    internal static Selection Select(Run trigger, string repository, IReadOnlyList<Run> recent, IReadOnlyList<Run> attempts)
    {
        if (trigger.Id <= 0 || !Regex.IsMatch(repository, @"^[\w.-]+/[\w.-]+$")) throw new ArgumentException("Give a positive RunId and owner/repository.");
        if (!MainPush(trigger, repository)) return new(null, [], null);
        var candidates = recent.Where(r => MainPush(r, repository)).Append(trigger).ToArray();
        var known = attempts.Concat(candidates).GroupBy(r => (r.Id, r.Attempt)).ToDictionary(g => g.Key, g => g.Last());
        var ordered = candidates.GroupBy(r => r.Id).Select(g => g.OrderBy(r => r.Attempt).Last()).OrderByDescending(r => r.Number).ToArray();
        Run? verdict = null, recovery = null;
        foreach (var r in ordered)
        {
            for (var n = r.Attempt; n >= 1; n--)
            {
                if (!known.TryGetValue((r.Id, n), out var a)) return new(r with { Attempt = n }, [], null);
                if (Eq(a.Status, "completed") && (Red(a.Conclusion) || Eq(a.Conclusion, "success"))) { verdict = a; break; }
            }
            if (verdict is not null) break;
        }
        if (verdict is null) return new(null, [], null);
        if (Eq(verdict.Conclusion, "success")) recovery = verdict;
        else foreach (var r in ordered.Where(r => r.Number <= verdict.Number))
        {
            for (var n = r.Id == verdict.Id ? verdict.Attempt - 1 : r.Attempt; n >= 1; n--)
            {
                if (!known.TryGetValue((r.Id, n), out var a)) return new(r with { Attempt = n }, [], null);
                if (Eq(a.Status, "completed") && Eq(a.Conclusion, "success")) { recovery = a; break; }
            }
            if (recovery is not null) break;
        }
        return new(null, trigger.Id == verdict.Id && trigger.Attempt < verdict.Attempt && Red(trigger.Conclusion)
            ? [trigger, verdict] : [verdict], recovery);
    }

    internal static Plan Evaluate(Run run, string repository, Run? recovery, Evidence evidence)
    {
        var green = Eq(run.Conclusion, "success");
        if (!green && !Red(run.Conclusion)) return new(Step.Done);
        if (evidence.Issues is null) return new(Step.Issues);
        var issue = evidence.Issues.Where(i => Bot(i.Author) && (!green || !Eq(i.State, "CLOSED")))
            .OrderBy(i => Eq(i.State, "CLOSED")).FirstOrDefault();
        if (issue is not null && evidence.Comments is null) return new(Step.Comments, issue);
        var comments = (evidence.Comments ?? []).Where(c => Bot(c.Author)).ToArray();
        var recorded = issue is null ? [] : new[] { issue.Body }.Concat(comments.Select(c => c.Body)).ToArray();
        var greenRecorded = false;
        foreach (var m in Marker.Matches(string.Join("\n", recorded)).Cast<Match>())
        {
            if (green && m.Groups[1].Success && Id(m) == run.Id && Attempt(m) == run.Attempt) greenRecorded = true;
            else if (!After(run.Id, run.Attempt, new(Id(m), 0, Attempt(m), null, ""))) return new(Step.Done);
        }
        var sha = run.Sha[..8];
        if (green) return issue is null ? new(Step.Done) : new(Step.Close, issue,
            greenRecorded ? null : $"main-red: green again, run={run.Id} attempt={run.Attempt}, sha={sha}");
        if (issue is not null && Eq(issue.State, "CLOSED")) { issue = null; comments = []; }
        if (evidence.Jobs is null) return new(Step.Jobs, issue);
        var post = (evidence.Tiers ?? []).Where(s => Eq(s.Tier, "post-merge")).SelectMany(s => s.TierJobs).ToHashSet(StringComparer.Ordinal);
        var jobs = evidence.Jobs.Where(j => Eq(j.Conclusion, "failure") || Eq(j.Conclusion, "timed_out")).ToArray();
        var echoes = CiGateJobs.Echoes(jobs.Select(j => j.Name), StringComparer.Ordinal);
        var own = jobs.Where(j => !echoes.Contains(j.Name)).ToArray();
        var postOnly = own.Length > 0 && own.All(j => post.Contains(j.Name));
        var body = Body(run, repository, jobs, post, postOnly);
        var test = SingleTest(body);
        var generate = false;
        if (test is not null && issue is not null)
        {
            var entries = new[] { issue.Body }.Concat(comments.Select(c => c.Body)).Where(t => t.StartsWith("main-red: ", StringComparison.Ordinal));
            if (recovery is not null) entries = entries.Where(t => RedEntry(t) && After(Id(Marker.Match(t)), Attempt(Marker.Match(t)), recovery));
            var saved = entries.ToArray();
            var lines = saved.SelectMany(t => Regex.Split(t, @"\r?\n")).ToArray();
            var intent = lines.FirstOrDefault(l => l.StartsWith("quarantine-request: test=", StringComparison.Ordinal));
            var eligible = saved.Length > 0 && string.Equals(SingleTest(saved[^1]), test, StringComparison.Ordinal);
            if (eligible && intent is null)
                body += $"\nquarantine-request: test={test}\nSecond failure in a row: one draft fixes-main quarantine, 24 h expiry, refused unless " +
                    $"MAIN_RED_QUARANTINE is on: `pwsh -NoProfile -File quality/quarantine-pr.ps1 -RunId {run.Id} -TestName {test} -Repository {repository} -Hours 24`";
            generate = eligible && (intent is null || intent == $"quarantine-request: test={test}") &&
                !lines.Contains($"quarantine-completed: test={test}", StringComparer.Ordinal) && !Completed(issue, comments, test, recovery);
        }
        return new(issue is null ? Step.Create : Step.Comment, issue, body,
            postOnly ? $"Main red, post-merge tier only ({sha})" : $"Main red: CI failing on main ({sha})",
            !postOnly && issue is not null && Regex.IsMatch(issue.Title, @"^Main red, post-merge tier only \(.*\)$"),
            generate ? test : null, generate ? $"quarantine-completed: test={test} run={run.Id} attempt={run.Attempt}" : null);
    }

    static string Safe(string text)
    {
        var clean = Regex.Replace(text.Replace("@", "[at]").Replace('`', '\''), @"\p{C}", "");
        if (clean != text) clean += " [sanitized]";
        return clean.Length > 300 ? clean[..300] + " [truncated]" : clean;
    }
    internal static bool CanRequest(string? enabled, bool generatorExists) => enabled == "on" && generatorExists;
    static string Body(Run run, string repository, Job[] jobs, IReadOnlySet<string> post, bool postOnly)
    {
        var lines = new List<string> { $"main-red: run={run.Id} attempt={run.Attempt} sha={run.Sha[..8]}",
            $"CI on main: https://github.com/{repository}/actions/runs/{run.Id}" };
        if (postOnly) lines.Add("post-merge tier only: an alert; a pull request's merge verdict never counts these jobs.");
        lines.AddRange(["", "```"]);
        foreach (var j in jobs)
        {
            lines.Add($"Job{(post.Contains(j.Name) ? " (post-merge-tier)" : "")}: {Safe(j.Name)}");
            lines.AddRange(!j.LogReadable ? ["  log was unreadable"] : j.Tests.Count == 0 ? ["  no test name was found"] : j.Tests.Select(t => "  " + Safe(t)));
        }
        if (jobs.Length == 0) lines.Add("No failed jobs were reported (workflow startup failure or unavailable job evidence).");
        var text = string.Join("\n", lines);
        return (text.Length > 11500 ? text[..11500] + "\n[evidence truncated]" : text) + "\n```";
    }
    internal static string? SingleTest(string entry)
    {
        if (entry.Contains("[evidence truncated]", StringComparison.Ordinal)) return null;
        var perJob = new List<List<string>>();
        var names = Regex.Matches(entry, @"^Job(?: \(post-merge-tier\))?: (.*)$", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value.TrimEnd('\r'));
        var echoes = CiGateJobs.Echoes(names, StringComparer.Ordinal);
        var post = false;
        foreach (var line in Regex.Split(entry, @"\r?\n"))
        {
            var m = Regex.Match(line, @"^Job( \(post-merge-tier\))?: (.*)$");
            if (m.Success)
            {
                if (!echoes.Contains(m.Groups[2].Value) && !m.Groups[1].Success) return null;
                post = !echoes.Contains(m.Groups[2].Value);
                if (post) perJob.Add([]);
            }
            else if (post && Regex.IsMatch(line, @"^  \S")) perJob[^1].Add(line[2..]);
        }
        var tests = perJob.Select(t => t.Count == 1 ? t[0] : "").Distinct(StringComparer.Ordinal).ToArray();
        return tests.Length == 1 && Regex.IsMatch(tests[0], @"^(?:[A-Za-z_]\w*(?:\.[A-Za-z_]\w*){2,}|(?:[\w-]+/)*[\w-]+\.spec\.mjs:[1-9]\d*)$")
            ? tests[0] : null;
    }
    static bool Completed(Issue issue, Comment[] comments, string test, Run? recovery)
    {
        var done = false;
        foreach (var c in comments.Where(c => !c.Body.StartsWith("main-red: ", StringComparison.Ordinal)))
            foreach (var line in Regex.Split(c.Body, @"\r?\n").Where(l => l.StartsWith("quarantine-completed:", StringComparison.Ordinal)))
            {
                var m = Regex.Match(line, @"^quarantine-completed: test=(\S+) run=(\d+) attempt=(\d+)$");
                bool inStreak;
                string name;
                if (m.Success) { name = m.Groups[1].Value; inStreak = After(long.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), recovery); }
                else
                {
                    m = Regex.Match(line, @"^quarantine-completed: test=(\S+)$");
                    if (!m.Success) throw new InvalidOperationException("Refusing quarantine: malformed quarantine-completed line.");
                    name = m.Groups[1].Value;
                    inStreak = name == test && Legacy(issue, comments, Time(c), recovery);
                }
                if (inStreak && name == test) done = true;
            }
        return done;
    }
    static DateTimeOffset Time(Comment c) => c.CreatedAt is { Offset: var offset } at && offset == TimeSpan.Zero ? at :
        throw new InvalidOperationException("Refusing quarantine: quarantine-completed placement has no valid createdAt.");
    static bool Legacy(Issue issue, Comment[] comments, DateTimeOffset at, Run? recovery)
    {
        var marks = comments.Select(c => (Comment: c, Match: Marker.Match(c.Body))).Where(x => x.Match.Success && x.Match.Index == 0)
            .Select(x => (At: Time(x.Comment), Open: !x.Match.Groups[1].Success && After(Id(x.Match), Attempt(x.Match), recovery))).ToArray();
        var earlier = marks.Where(x => x.At < at).ToArray();
        var states = marks.Where(x => x.At == at || earlier.Length > 0 && x.At == earlier.Max(x => x.At)).Select(x => x.Open).ToList();
        if (earlier.Length == 0)
        {
            if (!RedEntry(issue.Body)) throw new InvalidOperationException("Refusing quarantine: quarantine-completed cannot be placed from the issue body.");
            var m = Marker.Match(issue.Body);
            states.Add(After(Id(m), Attempt(m), recovery));
        }
        if (states.Distinct().Count() != 1) throw new InvalidOperationException("Refusing quarantine: quarantine-completed shares its time with another streak.");
        return states[0];
    }
}
