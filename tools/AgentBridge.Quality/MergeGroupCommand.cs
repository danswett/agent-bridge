using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// merge-rule's verdict on a merge queue's group commit (#8282 slice 2, docs/design/merge-queue.md). The gate is
/// not loosened: each pull request in the group must still have merge-rule success, from the merge-rule App, on
/// its current head, with no hold label and not a draft, and the group commit's own quality-gate must have passed.
/// What is not asked again is main green and the receipts: both were judged on each head, and the group commit is
/// what main becomes.
/// </summary>
static partial class MergeGroupCommand
{
    internal const string Usage = """
          merge-group --sha SHA --ref REF [--slug OWNER/REPO] [--config FILE] [--post] [--target-url URL]
              merge-rule on a merge queue's group commit SHA, whose branch REF is gh-readonly-queue/<base>/pr-<N>-<sha>.
              Success only if every pull request in the group (one per commit since the queue's base, named by its
              "(#N)") is open, not a draft, holds no hold label, and has the merge-rule App's success on its current
              head, and SHA's quality-gate passed. A failure names the first pull request that fails. --post posts
              it as merge-rule on SHA. Exit 0 once judged, 1 if GitHub couldn't be read (nothing posted), 2 = usage.
        """;

    const int MaxGroup = 100;

    [GeneratedRegex(@"^gh-readonly-queue/(?<base>[^/]+)/pr-(?<pr>[1-9][0-9]*)-(?<sha>[0-9a-f]{40})$")]
    private static partial Regex QueueRef();

    [GeneratedRegex(@"\(#(?<pr>[1-9][0-9]*)\)\s*$")]
    private static partial Regex SquashTitle();

    [QualityCommand("merge-group", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, GhCli.Instance);

    public static int Run(IReadOnlyList<string> args, TextWriter output, IGitHub github)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var post = false;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--post") post = true;
            else if (args[i] is "--sha" or "--ref" or "--slug" or "--config" or "--target-url" && i + 1 < args.Count
                && options.TryAdd(args[i][2..], args[i + 1])) i++;
            else { options.Clear(); break; }
        }
        if (!options.TryGetValue("sha", out var sha) || !Regex.IsMatch(sha, "^[0-9a-f]{40}$")
            || !options.TryGetValue("ref", out var queueRef) || QueueRef().Match(queueRef) is not { Success: true } named)
        {
            output.WriteLine("merge-group: usage: merge-group --sha SHA --ref gh-readonly-queue/<base>/pr-<N>-<sha> [--slug OWNER/REPO] [--config FILE] [--post] [--target-url URL]");
            return 2;
        }
        var config = MergeRuleConfig.Load(options.GetValueOrDefault("config") ?? Path.Combine("quality", "merge-rule.yml"));
        var slug = options.GetValueOrDefault("slug") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "danswett/agent-bridge";
        if (named.Groups["base"].Value != config.Base)
        {
            output.WriteLine($"merge-group: {queueRef} doesn't queue into {config.Base}; nothing to judge.");
            return 2;
        }
        string verdict;
        try
        {
            verdict = Judge(github, slug, config, sha, named.Groups["sha"].Value, int.Parse(named.Groups["pr"].Value), output);
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or KeyNotFoundException or FormatException)
        {
            output.WriteLine($"merge-group: couldn't read the group from GitHub, so nothing is posted: {e.Message}");
            return 1;
        }
        var state = verdict.Length == 0 ? "success" : "failure";
        var description = verdict.Length == 0 ? "Merge group: every pull request passed merge-rule and quality-gate passed" : verdict;
        if (description.Length > 140) description = description[..137] + "...";
        output.WriteLine($"merge-rule on group {sha}: {state}: {description}");
        if (post) github.PostStatus(slug, sha, state, MergeRule.StatusContext, description, options.GetValueOrDefault("target-url"));
        return 0;
    }

    /// <summary>The first reason the group fails, or "" when it passes.</summary>
    static string Judge(IGitHub github, string slug, MergeRuleConfig config, string sha, string queueBase, int lastPr, TextWriter output)
    {
        using var compare = github.Rest($"repos/{slug}/compare/{queueBase}...{sha}");
        var root = compare.RootElement;
        var commits = root.GetProperty("commits").EnumerateArray().ToList();
        if (root.GetProperty("behind_by").GetInt32() != 0 || commits.Count == 0 || commits.Count > MaxGroup
            || root.GetProperty("ahead_by").GetInt32() != commits.Count)
            return $"Merge group: {sha[..8]} isn't 1-{MaxGroup} commits straight on top of the queue's base {queueBase[..8]}";
        var prs = new List<int>();
        foreach (var commit in commits)
        {
            var title = (commit.GetProperty("commit").GetProperty("message").GetString() ?? "").Split('\n')[0];
            if (SquashTitle().Match(title) is not { Success: true } m || prs.Contains(int.Parse(m.Groups["pr"].Value)))
                return $"Merge group: commit {commit.GetProperty("sha").GetString()?[..8]} names no single pull request (#N)";
            prs.Add(int.Parse(m.Groups["pr"].Value));
        }
        if (prs[^1] != lastPr)
            return $"Merge group: its last commit is #{prs[^1]}, but the queue's branch names #{lastPr}";
        output.WriteLine($"Group {sha}: #{string.Join(", #", prs)} on {queueBase}.");
        foreach (var number in prs)
        {
            using var pull = github.Rest($"repos/{slug}/pulls/{number}");
            var pr = pull.RootElement;
            var head = pr.GetProperty("head").GetProperty("sha").GetString() ?? "";
            if (pr.GetProperty("state").GetString() != "open" || pr.GetProperty("base").GetProperty("ref").GetString() != config.Base)
                return $"#{number} isn't open into {config.Base}";
            if (pr.GetProperty("draft").GetBoolean())
                return $"#{number} is a draft";
            if (pr.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString())
                    .FirstOrDefault(l => config.HoldLabels.Contains(l ?? "", StringComparer.OrdinalIgnoreCase)) is { } hold)
                return $"#{number} is held ({hold})";
            using var statuses = github.Rest($"repos/{slug}/commits/{head}/statuses?per_page=100");
            var latest = statuses.RootElement.EnumerateArray().FirstOrDefault(s => s.GetProperty("context").GetString() == MergeRule.StatusContext
                && Login(s.GetProperty("creator")) == config.StatusPoster);
            if (latest.ValueKind != JsonValueKind.Object || latest.GetProperty("state").GetString() != "success")
                return $"#{number} has no merge-rule success on its head {head[..Math.Min(8, head.Length)]}";
        }
        using var checks = github.Rest($"repos/{slug}/commits/{sha}/check-runs?check_name=quality-gate&filter=latest&per_page=100");
        if (!checks.RootElement.GetProperty("check_runs").EnumerateArray().Any(c => c.GetProperty("status").GetString() == "completed"
                && c.GetProperty("conclusion").GetString() == "success"
                && c.GetProperty("app").GetProperty("slug").GetString() == "github-actions"))
            return $"Merge group: quality-gate hasn't passed on {sha[..8]}";
        return "";
    }

    static string? Login(JsonElement actor) =>
        actor.ValueKind == JsonValueKind.Object && actor.GetProperty("login").GetString() is { } login
            ? (login.EndsWith("[bot]", StringComparison.Ordinal) ? login[..^5] : login)
            : null;
}
