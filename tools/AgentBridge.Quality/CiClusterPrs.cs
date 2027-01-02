using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace AgentBridge.Quality;

internal sealed record CiClusterFailure(int Pr, string Head, string Os, int Shard, long Run, long Job, DateTimeOffset CompletedAt, string Branch);
internal sealed record CiClusterArtifact(long Id, long Size);

/// <summary>One CI cluster invocation's reads: the call budget, both download caps, the inflated-byte cap, and what went unread.</summary>
internal sealed class CiClusterSession(string repository, Func<IReadOnlyList<string>, string> gh, Func<string, byte[]> download)
{
    internal const int MaxDownloads = 40, MaxCalls = 150;
    public string Repository { get; } = repository;
    public List<string> Warnings { get; } = [];
    public List<string> Incomplete { get; } = [];
    /// <summary>Every test failing on an armed PR in the window, clustered or not, and each failed job's first failure line for a test.</summary>
    public HashSet<string> Failing { get; } = new(StringComparer.Ordinal);
    public Dictionary<(long Job, string Test), string> FirstLines { get; } = [];
    readonly StrongBox<long> inflated = new();
    int calls, prLeft = MaxDownloads, mainLeft = MaxDownloads;

    /// <summary>Takes one call from the budget before any gh request, metadata or artifact download alike.</summary>
    void Reserve()
    {
        if (++calls <= MaxCalls) return;
        if (calls == MaxCalls + 1) Incomplete.Add($"the {MaxCalls}-call budget was spent");
        throw new InvalidOperationException($"the {MaxCalls}-call budget is spent");
    }

    public string Gh(params string[] args)
    {
        Reserve();
        return gh(args);
    }

    public JsonElement Graph(string query, params string[] variables)
    {
        var root = JsonSerializer.Deserialize<JsonElement>(Gh(["api", "graphql", "-f", $"query={query}", .. variables]));
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            throw new InvalidDataException($"GraphQL answered with errors: {errors}");
        return root.GetProperty("data");
    }

    /// <summary>
    /// An artifact's test outcomes, or null when it's past a cap, over a limit, unreadable or, when
    /// <paramref name="withheld"/>, holds a NotPublished marker (so it can't be evidence): warned and recorded as unread.
    /// </summary>
    public Dictionary<string, string>? Read(CiClusterArtifact artifact, string what, bool main, bool withheld = false, Dictionary<string, string>? firstLines = null)
    {
        if ((main ? mainLeft : prLeft) <= 0) { Incomplete.Add($"{what} not read (past the {MaxDownloads}-download cap)"); return null; }
        try
        {
            return CiClusterTrx.Read(artifact.Size, () =>
            {
                Reserve();
                if (main) mainLeft--; else prLeft--;
                return download($"repos/{Repository}/actions/artifacts/{artifact.Id}/zip");
            }, inflated, withheld, firstLines);
        }
        catch (Exception e) when (CiClusterPrs.IsReadFailure(e))
        {
            Warnings.Add($"{what} not read ({e.Message}).");
            Incomplete.Add($"{what} not read");
            return null;
        }
    }
}

/// <summary>
/// The CI cluster detector's pull request side (quality/README.md §5, "CI clusters"). GraphQL pages of the open pull
/// requests, most recently updated first, give the non-draft ones armed for auto-merge or disarmed by the merge step, and their head's failed
/// <c>product (OS, K/N)</c> checks; each failed shard's <c>test-hang-OS-K</c> artifact names its failed tests (a missing or
/// expired one names none). A test failing on two or more armed PRs inside the window is a cluster.
/// </summary>
static partial class CiClusterPrs
{
    internal const int MaxPrPages = 5, MaxContextPages = 5;
    internal const string MergeStepActor = "slipgates-automation";
    const string Checks = "pageInfo{hasNextPage endCursor} nodes{__typename ... on CheckRun{name conclusion completedAt detailsUrl}}";
    const string PrQuery = "query($owner:String!,$name:String!,$after:String){repository(owner:$owner,name:$name){pullRequests(states:OPEN,first:100,after:$after,orderBy:{field:UPDATED_AT,direction:DESC}){"
        + "pageInfo{hasNextPage endCursor} nodes{number isDraft autoMergeRequest{enabledAt} headRefOid headRefName "
        + "timelineItems(last:1,itemTypes:[AUTO_MERGE_ENABLED_EVENT,AUTO_MERGE_DISABLED_EVENT]){nodes{__typename ... on AutoMergeDisabledEvent{actor{__typename login}}}} commits(last:1){nodes{commit{oid "
        + "statusCheckRollup{id contexts(first:100){" + Checks + "}}}}}}}}}";
    const string ContextQuery = "query($id:ID!,$after:String){node(id:$id){... on StatusCheckRollup{contexts(first:100,after:$after){" + Checks + "}}}}";

    internal static bool IsReadFailure(Exception e) => e is InvalidOperationException or JsonException or IOException or InvalidDataException
        or KeyNotFoundException or FormatException or XmlException or TimeoutException or System.ComponentModel.Win32Exception;

    /// <summary>Each test failing on two or more armed PRs' product shards completed since <paramref name="since"/>, with its failures.</summary>
    internal static IReadOnlyList<(string Test, IReadOnlyList<CiClusterFailure> Failures)> Clusters(CiClusterSession s, DateTimeOffset since) =>
        Group(FailedTests(Failures(s, since), s));

    static bool More(JsonElement connection, out string after)
    {
        var page = connection.GetProperty("pageInfo");
        after = page.GetProperty("endCursor").GetString() ?? "";
        return page.GetProperty("hasNextPage").GetBoolean() && after.Length > 0;
    }

    /// <summary>
    /// A non-draft PR that is armed, or whose latest auto-merge event is the merge step's disarm (#8443): the merge step
    /// (MergeStepCommand, auto-arm.yml with MERGE_STEP on) disarms a PR with failed shards as the automation App, so a
    /// shared failure would otherwise leave the set. A human disarm, or a re-arm after the disarm, does not count. The App is
    /// shared, so a fleet tool disarming with its key counts too; that is accepted (Eng R7b), since it is one of ours.
    /// </summary>
    static bool Candidate(JsonElement pr)
    {
        if (pr.GetProperty("isDraft").GetBoolean()) return false;
        if (pr.GetProperty("autoMergeRequest").ValueKind != JsonValueKind.Null) return true;
        var last = pr.GetProperty("timelineItems").GetProperty("nodes").EnumerateArray().LastOrDefault();
        return last.ValueKind == JsonValueKind.Object && last.GetProperty("__typename").GetString() == "AutoMergeDisabledEvent"
            && last.TryGetProperty("actor", out var actor) && actor.ValueKind == JsonValueKind.Object
            && actor.GetProperty("__typename").GetString() == "Bot" && actor.GetProperty("login").GetString() == MergeStepActor;
    }

    static List<CiClusterFailure> Failures(CiClusterSession s, DateTimeOffset since)
    {
        var list = new List<CiClusterFailure>();
        var (owner, name) = (s.Repository.Split('/')[0], s.Repository.Split('/')[1]);
        var after = "";
        for (var page = 1; ; page++)
        {
            var prs = s.Graph(PrQuery, ["-f", $"owner={owner}", "-f", $"name={name}", .. after.Length > 0 ? new[] { "-f", $"after={after}" } : []])
                .GetProperty("repository").GetProperty("pullRequests");
            foreach (var pr in prs.GetProperty("nodes").EnumerateArray())
            {
                if (!Candidate(pr)) continue;
                var (number, head, branch) = (pr.GetProperty("number").GetInt32(), pr.GetProperty("headRefOid").GetString() ?? "", pr.GetProperty("headRefName").GetString() ?? "");
                foreach (var commit in pr.GetProperty("commits").GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("commit")))
                {
                    if (commit.GetProperty("oid").GetString() != head || commit.GetProperty("statusCheckRollup") is not { ValueKind: JsonValueKind.Object } rollup) continue;
                    var contexts = rollup.GetProperty("contexts");
                    for (var cp = 1; ; cp++)
                    {
                        Collect(contexts, s.Repository, (number, head, branch), since, list);
                        if (!More(contexts, out var next)) break;
                        if (cp == MaxContextPages) { s.Incomplete.Add($"PR #{number}'s checks past {MaxContextPages * 100}"); break; }
                        contexts = s.Graph(ContextQuery, "-f", $"id={rollup.GetProperty("id").GetString()}", "-f", $"after={next}").GetProperty("node").GetProperty("contexts");
                    }
                }
            }
            if (!More(prs, out after)) break;
            if (page == MaxPrPages) { s.Incomplete.Add($"open pull requests past {MaxPrPages * 100}"); break; }
        }
        return list;
    }

    static void Collect(JsonElement contexts, string repository, (int Number, string Head, string Branch) pr, DateTimeOffset since, List<CiClusterFailure> list)
    {
        foreach (var check in contexts.GetProperty("nodes").EnumerateArray())
        {
            if (!check.TryGetProperty("name", out var name) || check.GetProperty("conclusion").GetString() != "FAILURE") continue;
            var shard = ShardPattern().Match(name.GetString() ?? "");
            var url = RunUrlPattern().Match(check.GetProperty("detailsUrl").GetString() ?? "");
            // The run must be this repository's, so a check's URL can't point the reads at another repository.
            if (!shard.Success || !url.Success || !string.Equals(url.Groups["repo"].Value, repository, StringComparison.OrdinalIgnoreCase)
                || check.GetProperty("completedAt").GetString() is not { } done) continue;
            // The pattern allows 19 digits, more than a long holds; a check whose ids don't fit is skipped, not the whole scan.
            if (!long.TryParse(url.Groups["run"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var run)
                || !long.TryParse(url.Groups["job"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var job)) continue;
            var completed = DateTimeOffset.Parse(done, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            if (completed >= since)
                list.Add(new(pr.Number, pr.Head, shard.Groups["os"].Value, int.Parse(shard.Groups["k"].Value, CultureInfo.InvariantCulture), run, job, completed, pr.Branch));
        }
    }

    static List<(CiClusterFailure Failure, string Test)> FailedTests(List<CiClusterFailure> failures, CiClusterSession s)
    {
        var lists = new Dictionary<long, (Dictionary<string, CiClusterArtifact> Named, bool Partial)>();
        var named = new List<(CiClusterFailure, string)>();
        foreach (var f in failures)
        {
            try
            {
                if (!lists.TryGetValue(f.Run, out var list))
                {
                    var json = s.Gh("api", $"repos/{s.Repository}/actions/runs/{f.Run}/artifacts?per_page=100");
                    lists[f.Run] = list = (Artifacts(json), Partial(json));
                }
                var artifact = $"test-hang-{f.Os}-{f.Shard}";
                var lines = new Dictionary<string, string>(StringComparer.Ordinal);
                // A failed shard with no artifact (or none on a partial first page), or one withholding a TRX (NotPublished), is unread coverage: it blocks closing an issue.
                if (!list.Named.TryGetValue(artifact, out var a))
                {
                    s.Incomplete.Add($"PR #{f.Pr} run {f.Run} has no {artifact}" + (list.Partial ? " (past the run's first 100 artifacts)" : ""));
                    continue;
                }
                if (s.Read(a, $"PR #{f.Pr} run {f.Run} {artifact}", main: false, withheld: true, firstLines: lines) is not { } results) continue;
                foreach (var test in results.Where(r => r.Value == "Failed").Select(r => r.Key))
                {
                    named.Add((f, test));
                    s.Failing.Add(test);
                    if (lines.TryGetValue(test, out var line)) s.FirstLines.TryAdd((f.Job, test), line);
                }
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                s.Warnings.Add($"PR #{f.Pr} run {f.Run}'s artifacts unreadable ({e.Message}).");
                s.Incomplete.Add($"PR #{f.Pr} run {f.Run} test-hang-{f.Os}-{f.Shard} not read (artifact list unreadable)");
            }
        }
        return named;
    }

    static IReadOnlyList<(string Test, IReadOnlyList<CiClusterFailure> Failures)> Group(IEnumerable<(CiClusterFailure Failure, string Test)> named) =>
        [.. named.GroupBy(n => n.Test, StringComparer.Ordinal)
            .Select(g => (Test: g.Key, Failures: (IReadOnlyList<CiClusterFailure>)[.. g.Select(n => n.Failure).Distinct().OrderBy(f => f.CompletedAt)]))
            .Where(g => g.Failures.Select(f => f.Pr).Distinct().Count() >= 2).OrderBy(g => g.Test, StringComparer.Ordinal)];

    /// <summary>A run's unexpired artifacts by name.</summary>
    internal static Dictionary<string, CiClusterArtifact> Artifacts(string json)
    {
        var named = new Dictionary<string, CiClusterArtifact>(StringComparer.Ordinal);
        foreach (var a in JsonSerializer.Deserialize<JsonElement>(json).GetProperty("artifacts").EnumerateArray().Where(a => !a.GetProperty("expired").GetBoolean()))
            named.TryAdd(a.GetProperty("name").GetString() ?? "", new(a.GetProperty("id").GetInt64(), a.TryGetProperty("size_in_bytes", out var size) ? size.GetInt64() : 0));
        return named;
    }

    /// <summary>Whether a run's artifact page leaves some unlisted (<c>total_count</c> past the page).</summary>
    internal static bool Partial(string json)
    {
        var root = JsonSerializer.Deserialize<JsonElement>(json);
        return root.TryGetProperty("total_count", out var total) && total.ValueKind == JsonValueKind.Number
            && total.GetInt64() > root.GetProperty("artifacts").GetArrayLength();
    }

    [GeneratedRegex(@"\Aproduct \((?<os>[A-Za-z0-9_.-]+), (?<k>[1-9][0-9]?)/(?<n>[1-9][0-9]?)\)\z")] internal static partial Regex ShardPattern();
    [GeneratedRegex(@"\Ahttps://github\.com/(?<repo>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/actions/runs/(?<run>[0-9]{1,19})/job/(?<job>[0-9]{1,19})")] private static partial Regex RunUrlPattern();
}
