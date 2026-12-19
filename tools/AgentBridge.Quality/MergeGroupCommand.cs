using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// merge-rule's verdict on a merge queue's group commit (#8282 slice 2, docs/design/merge-queue.md). The gate is
/// not loosened: each pull request in the group is judged again now, by merge-rule's own evaluator on its current
/// head (receipts, families, size, sensitivity, checks, main), never by a status posted earlier; each group commit
/// must be GitHub's, made after that pull request's current queue entry, so a group built from an older head fails;
/// and the group commit's own quality-gate must have passed.
/// </summary>
static partial class MergeGroupCommand
{
    internal const string Usage = """
          merge-group --sha SHA --ref REF [--slug OWNER/REPO] [--config FILE] [--post] [--target-url URL]
              merge-rule on a merge queue's group commit SHA, whose branch REF is gh-readonly-queue/<base>/pr-<N>-<sha>.
              Success only if every pull request in the group (one per commit since the queue's base, named by its
              "(#N)", made by GitHub after its current queue entry) is open, not a draft, holds no hold label, and
              passes merge-rule judged now on its current head, and SHA's quality-gate passed. A failure names the
              first pull request that fails. --post posts it as merge-rule on SHA. Exit 0 once judged, 1 if GitHub
              couldn't be read (nothing posted), 2 = usage.
        """;

    const int MaxGroup = 100;

    [GeneratedRegex(@"^gh-readonly-queue/(?<base>[^/]+)/pr-(?<pr>[1-9][0-9]*)-(?<sha>[0-9a-f]{40})$")]
    private static partial Regex QueueRef();

    [GeneratedRegex(@"\(#(?<pr>[1-9][0-9]*)\)\s*$")]
    private static partial Regex SquashTitle();

    [QualityCommand("merge-group", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, GhCli.Instance);

    /// <summary>Each pull request's head and merge-rule verdict, judged now.</summary>
    internal delegate IReadOnlyDictionary<int, (string Head, string State, string Description)> JudgeNow(
        IGitHub github, MergeRuleConfig config, string slug, string configPath, IReadOnlyList<int> numbers, TextWriter output);

    public static int Run(IReadOnlyList<string> args, TextWriter output, IGitHub github) => Run(args, output, github, MergeRuleCommand.JudgeNow);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, IGitHub github, JudgeNow judgeNow)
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
        var configPath = options.GetValueOrDefault("config") ?? Path.Combine("quality", "merge-rule.yml");
        var config = MergeRuleConfig.Load(configPath);
        var slug = options.GetValueOrDefault("slug") ?? Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "danswett/agent-bridge";
        if (named.Groups["base"].Value != config.Base)
        {
            output.WriteLine($"merge-group: {queueRef} doesn't queue into {config.Base}; nothing to judge.");
            return 2;
        }
        string verdict;
        try
        {
            verdict = Judge(github, slug, config, configPath, sha, named.Groups["sha"].Value, int.Parse(named.Groups["pr"].Value), output, judgeNow);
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
    static string Judge(IGitHub github, string slug, MergeRuleConfig config, string configPath, string sha, string queueBase, int lastPr,
        TextWriter output, JudgeNow judgeNow)
    {
        using var compare = github.Rest($"repos/{slug}/compare/{queueBase}...{sha}");
        var root = compare.RootElement;
        var commits = root.GetProperty("commits").EnumerateArray().ToList();
        if (root.GetProperty("behind_by").GetInt32() != 0 || commits.Count == 0 || commits.Count > MaxGroup
            || root.GetProperty("ahead_by").GetInt32() != commits.Count)
            return $"Merge group: {sha[..8]} isn't 1-{MaxGroup} commits straight on top of the queue's base {queueBase[..8]}";
        var prs = new List<int>();
        var made = new List<DateTimeOffset>();
        foreach (var commit in commits)
        {
            var title = (commit.GetProperty("commit").GetProperty("message").GetString() ?? "").Split('\n')[0];
            if (SquashTitle().Match(title) is not { Success: true } m || prs.Contains(int.Parse(m.Groups["pr"].Value)))
                return $"Merge group: commit {commit.GetProperty("sha").GetString()?[..8]} names no single pull request (#N)";
            // GitHub makes and signs a queue's commits; anyone can push a commit whose title says (#N).
            if (Login(commit.GetProperty("committer")) != "web-flow"
                || !commit.GetProperty("commit").GetProperty("verification").GetProperty("verified").GetBoolean())
                return $"Merge group: commit {commit.GetProperty("sha").GetString()?[..8]} wasn't made and signed by GitHub";
            prs.Add(int.Parse(m.Groups["pr"].Value));
            made.Add(commit.GetProperty("commit").GetProperty("committer").GetProperty("date").GetDateTimeOffset());
        }
        if (prs[^1] != lastPr)
            return $"Merge group: its last commit is #{prs[^1]}, but the queue's branch names #{lastPr}";
        output.WriteLine($"Group {sha}: #{string.Join(", #", prs)} on {queueBase}.");
        var heads = new Dictionary<int, string>();
        var names = slug.Split('/');
        for (var i = 0; i < prs.Count; i++)
        {
            var number = prs[i];
            using var pull = github.Rest($"repos/{slug}/pulls/{number}");
            var pr = pull.RootElement;
            heads[number] = pr.GetProperty("head").GetProperty("sha").GetString() ?? "";
            if (pr.GetProperty("state").GetString() != "open" || pr.GetProperty("base").GetProperty("ref").GetString() != config.Base)
                return $"#{number} isn't open into {config.Base}";
            if (pr.GetProperty("draft").GetBoolean())
                return $"#{number} is a draft";
            if (pr.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString())
                    .FirstOrDefault(l => config.HoldLabels.Contains(l ?? "", StringComparer.OrdinalIgnoreCase)) is { } hold)
                return $"#{number} is held ({hold})";
            // A push dequeues a pull request, and enqueuing it again is a new entry: a group commit made before the
            // current entry was built from an older head. GitHub's commit dates are whole seconds.
            using var entry = github.GraphQL(EntryQuery, new Dictionary<string, object> { ["owner"] = names[0], ["name"] = names[1], ["number"] = number });
            var queued = entry.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest");
            if (queued.GetProperty("headRefOid").GetString() != heads[number])
                return $"#{number}'s head moved while the group was read";
            if (queued.GetProperty("mergeQueueEntry") is not { ValueKind: JsonValueKind.Object } current)
                return $"#{number} isn't in the merge queue now";
            var enqueued = current.GetProperty("enqueuedAt").GetDateTimeOffset();
            if (made[i] < enqueued.AddTicks(-(enqueued.Ticks % TimeSpan.TicksPerSecond)))
                return $"Merge group: #{number} was queued again after this group was built";
        }
        var verdicts = judgeNow(github, config, slug, configPath, prs, output);
        foreach (var number in prs)
        {
            if (!verdicts.TryGetValue(number, out var now) || now.Head != heads[number])
                return $"#{number}'s head moved while the group was judged";
            if (now.State != "success")
                return $"#{number} fails merge-rule now: {now.Description}";
        }
        using var checks = github.Rest($"repos/{slug}/commits/{sha}/check-runs?check_name=quality-gate&filter=latest&per_page=100");
        if (!checks.RootElement.GetProperty("check_runs").EnumerateArray().Any(c => c.GetProperty("status").GetString() == "completed"
                && c.GetProperty("conclusion").GetString() == "success"
                && c.GetProperty("app").GetProperty("slug").GetString() == "github-actions"))
            return $"Merge group: quality-gate hasn't passed on {sha[..8]}";
        return "";
    }

    const string EntryQuery = "query($owner: String!, $name: String!, $number: Int!) { repository(owner: $owner, name: $name) "
        + "{ pullRequest(number: $number) { headRefOid mergeQueueEntry { enqueuedAt } } } }";

    static string? Login(JsonElement actor) =>
        actor.ValueKind == JsonValueKind.Object && actor.GetProperty("login").GetString() is { } login
            ? (login.EndsWith("[bot]", StringComparison.Ordinal) ? login[..^5] : login)
            : null;
}
