using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Pure staged decisions; main-red records evidence and never quarantines or skips a test (#3073).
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
        bool Rename = false);
    static readonly StringComparer IgnoreCase = StringComparer.InvariantCultureIgnoreCase;
    static bool Eq(string? a, string? b) => IgnoreCase.Equals(a, b);
    static bool Bot(string author) => new[] { "github-actions[bot]", "app/github-actions", "github-actions" }.Contains(author, IgnoreCase);
    static bool Red(string? conclusion) => new[] { "failure", "timed_out", "startup_failure" }.Contains(conclusion, IgnoreCase);
    internal static bool MainPush(Run r, string repo) => Eq(r.Path, ".github/workflows/ci.yml") && Eq(r.Event, "push") &&
        Eq(r.Branch, "main") && Eq(r.Repository, repo) && r.Attempt >= 1;
    static bool After(long id, long attempt, Run? recovery) => recovery is null || id > recovery.Id || id == recovery.Id && attempt > recovery.Attempt;
    static readonly Regex Marker = new(@"^main-red: (green again, )?run=(\d+) attempt=(\d+),? sha=", RegexOptions.Multiline);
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
        return new(issue is null ? Step.Create : Step.Comment, issue, body,
            postOnly ? $"Main red, post-merge tier only ({sha})" : $"Main red: CI failing on main ({sha})",
            !postOnly && issue is not null && Regex.IsMatch(issue.Title, @"^Main red, post-merge tier only \(.*\)$"));
    }

    static string Safe(string text)
    {
        var clean = Regex.Replace(text.Replace("@", "[at]").Replace('`', '\''), @"\p{C}", "");
        if (clean != text) clean += " [sanitized]";
        return clean.Length > 300 ? clean[..300] + " [truncated]" : clean;
    }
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
}
