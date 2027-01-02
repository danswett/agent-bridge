using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// The CI cluster detector's issues, slice C1b (quality/README.md §5, "CI clusters"). Each cluster gets one open issue
/// "CI cluster: TEST", found again by exact title and marker among the bot's open <c>ci-cluster</c> issues so it's never duplicated, labelled
/// <c>ci-cluster</c> and by class (<c>pr-local</c>, <c>needs-triage</c> or <c>fixes-main</c>), and each clustered pull
/// request one comment pointing at it, marked so it's edited or left alone, never posted twice. A marked issue whose test
/// no armed pull request failed in the last 3 h closes, but only after a complete read. Nothing is rerun and no one is
/// messaged; watchers route on the labels. With dry run nothing is written; the actions are only listed.
/// </summary>
static partial class CiClusterIssue
{
    internal const string Prefix = "CI cluster: ", Bot = "github-actions[bot]";
    internal const int MaxWrites = 50; // per run, under GitHub's content-creation limits
    internal const int CloseHours = 3, MaxRows = 50, MaxPages = 10, PageSize = 100, MaxBody = 60000, MaxCell = 300;
    static readonly string[] ClassLabels = ["pr-local", "needs-triage", "fixes-main"];
    const string IssueQuery = "select(.pull_request == null and .user.login == \"" + Bot + "\") | {number, title, body, labels: [.labels[].name]}";
    const string CommentQuery = "select(.user.login == \"" + Bot + "\" and ((.body // \"\") | startswith(\"<!-- ci-cluster:\"))) | {id, body}";
    sealed record Issue(int Number, string Title, string? Body, string[] Labels);
    sealed record Comment(long Id, string Body);

    internal static string Title(string test) => Prefix + CiClusterTrx.Plain(test) is var t && t.Length > 256 ? t[..255] + "…" : t;
    // The raw name's hash keeps names that sanitise or truncate alike apart.
    internal static string Marker(string test) => $"<!-- ci-cluster:{UnsafePattern().Replace(test.Length > 200 ? test[..200] : test, "_")}:"
        + $"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(test)))[..12]} -->";
    static bool Marks(Issue i, string marker) => (i.Body ?? "").StartsWith(marker + "\n", StringComparison.Ordinal);
    static string Label(string cls) => cls switch { "PR-LOCAL" => "pr-local", "MAIN-RED" => "fixes-main", _ => "needs-triage" };

    /// <summary>
    /// Every item of a listing, one page per budgeted call (no --paginate, whose extra requests the budget wouldn't see);
    /// each page answers its size, then the selected items. Past <see cref="MaxPages"/> pages the listing counts as unread.
    /// </summary>
    static List<T> Paged<T>(CiClusterSession s, string path, string select)
    {
        var all = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var lines = s.Gh("api", $"{path}&page={page}", "--jq", $"(length | tostring), (.[] | {select} | @json)")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var size = lines.Length == 0 ? 0 : int.Parse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture);
            all.AddRange(lines.Skip(1).Select(l => JsonSerializer.Deserialize<T>(l, JsonSerializerOptions.Web)!));
            if (size < PageSize) return all;
        }
        s.Incomplete.Add($"{path} has more than {MaxPages} pages");
        throw new InvalidDataException($"{path} has more than {MaxPages} pages");
    }

    static string Clip(string text, int max) => text.Length > max ? text[..(max - 1)] + "…" : text;

    /// <summary>Opens, updates or closes the issues and marks the pull requests; returns what it did (or would do), one line each.</summary>
    internal static List<string> Publish(IReadOnlyList<CiClusterFinding> clusters, CiClusterSession s, Func<IReadOnlyList<string>, string> gh, int hours, bool dry)
    {
        var done = new List<string>();
        List<Issue> open;
        try { open = Paged<Issue>(s, $"repos/{s.Repository}/issues?state=open&labels=ci-cluster&per_page={PageSize}", IssueQuery); }
        catch (Exception e) when (CiClusterPrs.IsReadFailure(e))
        {
            s.Warnings.Add($"couldn't read the open ci-cluster issues, so none was opened, updated or closed ({e.Message}).");
            return done;
        }
        string? Write(string what, params string[] args)
        {
            if (done.Count >= MaxWrites) { if (done.Count == MaxWrites) { done.Add($"stop: the {MaxWrites}-write cap for one run"); s.Incomplete.Add($"writes stopped at the {MaxWrites}-write cap"); } return null; }
            if (dry) { done.Add("would " + what); return ""; }
            try { var answer = gh(args); done.Add(what); return answer; }
            catch (Exception e) when (CiClusterPrs.IsReadFailure(e)) { s.Warnings.Add($"couldn't {what} ({e.Message})."); return null; }
        }
        static string[] Fields(string body, IEnumerable<string> labels) => ["-f", $"body={body}", .. labels.SelectMany(l => new[] { "-f", $"labels[]={l}" })];

        // Each PR's marked comments are read once per invocation, a failed read included, so many clusters on one PR cost one read.
        var history = new Dictionary<int, List<Comment>?>();

        foreach (var c in clusters)
        {
            var (title, body) = (Title(c.Test), Body(c, s, hours));
            string[] labels = ["ci-cluster", Label(c.Class)];
            int number;
            if (open.FirstOrDefault(i => i.Title == title && Marks(i, Marker(c.Test))) is { } issue)
            {
                number = issue.Number;
                string[] wanted = [.. issue.Labels.Except(ClassLabels, StringComparer.Ordinal).Union(labels, StringComparer.Ordinal)];
                if (issue.Body != body || !wanted.ToHashSet(StringComparer.Ordinal).SetEquals(issue.Labels))
                    Write($"update issue #{number} {title} ({c.Class})", ["api", "-X", "PATCH", $"repos/{s.Repository}/issues/{number}", .. Fields(body, wanted)]);
            }
            else if (Write($"open issue {title} ({string.Join(", ", labels)})",
                ["api", "-X", "POST", $"repos/{s.Repository}/issues", "-f", $"title={title}", .. Fields(body, labels), "--jq", ".number"]) is { } made)
                number = int.TryParse(made.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            else continue; // no issue, so no comment pointing at one
            foreach (var pr in c.Failures.Select(f => f.Pr).Distinct()) Mark(pr, c, number);
        }

        void Mark(int pr, CiClusterFinding c, int number)
        {
            var marker = Marker(c.Test);
            var body = $"{marker}\nCI cluster: **{CiClusterTrx.Cell(c.Test)}** is failing on this and other auto-merge-armed pull requests ({c.Class}); "
                + (number > 0 ? $"see #{number}." : "see its CI cluster issue.");
            if (!history.TryGetValue(pr, out var comments))
            {
                try { comments = Paged<Comment>(s, $"repos/{s.Repository}/issues/{pr}/comments?per_page={PageSize}", CommentQuery); }
                catch (Exception e) when (CiClusterPrs.IsReadFailure(e)) { s.Warnings.Add($"couldn't read PR #{pr}'s comments, so it wasn't marked ({e.Message})."); comments = null; }
                history[pr] = comments;
            }
            if (comments is null) return;
            var mine = comments.FirstOrDefault(m => m.Body.StartsWith(marker, StringComparison.Ordinal));
            if (mine is null) Write($"comment on PR #{pr}", "api", "-X", "POST", $"repos/{s.Repository}/issues/{pr}/comments", "-f", $"body={body}");
            else if (mine.Body != body) Write($"update the comment on PR #{pr}", "api", "-X", "PATCH", $"repos/{s.Repository}/issues/comments/{mine.Id}", "-f", $"body={body}");
        }

        // A shorter window can't show 3 h without a failure, and an incomplete read could have missed one; any warning so far,
        // a failed issue or comment read or write included, defers closing to a clean run.
        if (hours >= CloseHours && s.Warnings.Count == 0 && s.Incomplete.Count == 0)
        {
            var failing = s.Failing.Select(Marker).ToList();
            foreach (var issue in open.Where(i => i.Title.StartsWith(Prefix, StringComparison.Ordinal) && (i.Body ?? "").StartsWith("<!-- ci-cluster:", StringComparison.Ordinal) && !failing.Any(m => Marks(i, m))))
                Write($"close issue #{issue.Number} {issue.Title}: no armed pull request failed it in {hours} h",
                    "api", "-X", "PATCH", $"repos/{s.Repository}/issues/{issue.Number}", "-f", "state=closed", "-f", "state_reason=completed");
        }
        return done;
    }

    /// <summary>The issue's body: the test, the class and main's evidence, and a row per failure (PR, head branch, run; for PR-LOCAL its first failure line).</summary>
    internal static string Body(CiClusterFinding c, CiClusterSession s, int hours)
    {
        var (repo, local) = (s.Repository, c.Class == "PR-LOCAL");
        var text = new StringBuilder(Marker(c.Test)).Append('\n').Append(CultureInfo.InvariantCulture,
            $"**{CiClusterTrx.Cell(c.Test)}** failed on {c.Failures.Select(f => f.Pr).Distinct().Count()} auto-merge-armed pull requests' product shards in the last {hours} h. Class: **{c.Class}**");
        text.Append(c.MainRun is { } run ? $"; main's evidence: [run {run}](https://github.com/{repo}/actions/runs/{run}).\n\n" : "; main has no evidence.\n\n");
        text.Append(local ? "| PR | Head branch | Run | First failure line |\n|---|---|---|---|\n" : "| PR | Head branch | Run |\n|---|---|---|\n");
        // Each cell is clipped and the rows stop short of MaxBody, well under GitHub's 65536-character issue body.
        var listed = 0;
        foreach (var f in c.Failures.Take(MaxRows))
        {
            var row = $"| #{f.Pr} | {CiClusterTrx.Cell(Clip(f.Branch, MaxCell))} | [run {f.Run} ({f.Os} {f.Shard})](https://github.com/{repo}/actions/runs/{f.Run}/job/{f.Job}) |"
                + (local ? $" {CiClusterTrx.Cell(Clip(s.FirstLines.GetValueOrDefault((f.Job, c.Test), "not recorded"), MaxCell))} |\n" : "\n");
            if (text.Length + row.Length > MaxBody) break;
            text.Append(row);
            listed++;
        }
        if (c.Failures.Count > listed) text.Append(CultureInfo.InvariantCulture, $"\n{c.Failures.Count - listed} more failures not listed.\n");
        return text.Append('\n').Append(c.Class switch
        {
            "PR-LOCAL" => "Main passed this test at a commit every pull request above includes, so each pull request's own change is the likely cause.",
            "MAIN-RED" => "Main's newest run with this test failed it: fix main.",
            _ => "Main's runs don't settle whether main or the pull requests broke it: needs triage.",
        }).Append($" This issue closes itself once no armed pull request has failed the test for {CloseHours} h.\n").ToString();
    }

    // No "-", so no "--" can end the marker's HTML comment.
    [GeneratedRegex(@"[^A-Za-z0-9_.+]")] private static partial Regex UnsafePattern();
}
