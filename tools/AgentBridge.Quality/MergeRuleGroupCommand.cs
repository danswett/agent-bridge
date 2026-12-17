using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Merge queue slice 2 (docs/design/merge-queue.md §3.3): a merge-queue group's head gets merge-rule success only when
// every pull request its commit carries is still open and queued with a current-generation merge-rule success on its
// own head. GitHub builds each entry's headCommit on the entries ahead of it, so the group is the matched entry and
// every entry before it. main_green is not judged again: CI on the group commit is the queue's own required check.
static partial class MergeRuleCommand
{
    internal const string MergeGroupQuery = """
        query($owner: String!, $name: String!) {
          repository(owner: $owner, name: $name) {
            main: ref(qualifiedName: "refs/heads/main") { target { ... on Commit { oid
              status { context(name: "merge-rule-generation") { state description creator { login } } } } } }
            mergeQueue(branch: "main") { entries(first: 100) { totalCount nodes { position state headCommit { oid }
              pullRequest { number state headRefOid commits(last: 1) { nodes { commit { oid
                status { context(name: "merge-rule") { state targetUrl creator { login } } } } } } } } } }
          }
        }
        """;

    internal static readonly Regex QueueRef = new(@"\Agh-readonly-queue/main/pr-([0-9]{1,9})-[0-9a-f]{40}\z", RegexOptions.CultureInvariant);

    static int RunMergeGroup(Dictionary<string, string> options, TextWriter output, IGitHub github, MergeRuleConfig config, string slug)
    {
        var sha = options["merge-group"];
        string verdict;
        var success = false;
        var unread = false;
        try
        {
            var (owner, name) = Split(slug);
            using var document = github.GraphQL(MergeGroupQuery, new Dictionary<string, object> { ["owner"] = owner, ["name"] = name });
            (success, verdict) = JudgeMergeGroup(config, document.RootElement.GetProperty("data").GetProperty("repository"),
                sha, int.Parse(QueueRef.Match(options["ref"]).Groups[1].Value, CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            (unread, verdict) = (true, $"couldn't read main's merge queue: {e.Message}");
        }
        verdict = MergeRule.Printable(verdict);
        if (verdict.Length > 140) verdict = verdict[..139] + "…";
        output.WriteLine($"merge-group {MergeRule.Short(sha)}: {(success ? "success" : "failure")} {verdict}");
        if (options.ContainsKey("post"))
            github.PostStatus(slug, sha, success ? "success" : "failure", MergeRule.StatusContext, verdict, options.GetValueOrDefault("target-url"));
        // A failure is a verdict, posted like any other; only an unread queue fails the run.
        return unread ? 1 : 0;
    }

    internal static (bool Success, string Verdict) JudgeMergeGroup(MergeRuleConfig config, JsonElement repository, string sha, int top)
    {
        var generation = ArmCheckCommand.CurrentGeneration(config, repository);
        if (generation is null)
            return (false, "main's merge-rule-generation checkpoint is missing or unreadable, so no PR's success is provably current");
        if (repository.GetProperty("mergeQueue") is not { ValueKind: JsonValueKind.Object } queue)
            return (false, "main has no merge queue");
        var entries = queue.GetProperty("entries");
        var nodes = entries.GetProperty("nodes").EnumerateArray().OrderBy(e => e.GetProperty("position").GetInt32()).ToList();
        if (entries.GetProperty("totalCount").GetInt32() != nodes.Count)
            return (false, $"main's merge queue lists {entries.GetProperty("totalCount").GetInt32()} entries, more than the {nodes.Count} read");
        var last = nodes.FindIndex(e => e.GetProperty("headCommit").ValueKind == JsonValueKind.Object
            && e.GetProperty("headCommit").GetProperty("oid").GetString() == sha);
        if (last < 0)
            return (false, $"no entry in main's merge queue is built on {MergeRule.Short(sha)}");
        if (nodes[last].GetProperty("pullRequest").GetProperty("number").GetInt32() != top)
            return (false, $"the queue ref names #{top}, but {MergeRule.Short(sha)} is #{nodes[last].GetProperty("pullRequest").GetProperty("number").GetInt32()}'s group");
        foreach (var entry in nodes.Take(last + 1))
        {
            var pr = entry.GetProperty("pullRequest");
            var number = pr.GetProperty("number").GetInt32();
            var head = pr.GetProperty("headRefOid").GetString();
            var commit = pr.GetProperty("commits").GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("commit")).FirstOrDefault();
            var status = commit.ValueKind == JsonValueKind.Object && commit.GetProperty("status") is { ValueKind: JsonValueKind.Object } s
                && s.GetProperty("context") is { ValueKind: JsonValueKind.Object } c ? c : default;
            var reason = pr.GetProperty("state").GetString() != "OPEN" ? $"is {pr.GetProperty("state").GetString()}"
                : entry.GetProperty("state").GetString() == "UNMERGEABLE" ? "is unmergeable in the queue"
                : commit.ValueKind != JsonValueKind.Object || commit.GetProperty("oid").GetString() != head ? "has a head that moved while read"
                : status.ValueKind != JsonValueKind.Object || status.GetProperty("creator").GetProperty("login").GetString() != config.StatusPoster
                    || status.GetProperty("state").GetString() != "SUCCESS" ? $"has no merge-rule success on {MergeRule.Short(head ?? "")}"
                : GenerationTag(status.GetProperty("targetUrl").GetString()) != generation
                    ? $"has a merge-rule success judged against generation {GenerationTag(status.GetProperty("targetUrl").GetString()) ?? "none"}, not main's {generation}"
                : null;
            if (reason is not null)
                return (false, $"#{number} {reason}");
        }
        return (true, $"every PR in the group ({string.Join(", ", nodes.Take(last + 1).Select(e => "#" + e.GetProperty("pullRequest").GetProperty("number").GetInt32()))}) has a current merge-rule success");
    }
}
