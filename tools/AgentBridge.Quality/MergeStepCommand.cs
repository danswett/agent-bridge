using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// The merge step (publication barrier slice 4) for merge-rule.yml's merge job: a port of auto-arm.yml's sweep, arm_one and
// act with MERGE_STEP on, with the same reads in the same order, log lines, warnings, summary lines and exit code. It never
// arms. It reads GitHub through gh, as merge-rule-sweep does, and the only repository files it reads are DIR's quality/.
static class MergeStepCommand
{
    internal const string Usage = """
          merge-step --repository OWNER/REPO --repo DIR [--summary FILE] [--output FILE] [--target-url URL]
              Every open same-repository pull request into main that is armed, or ready with merge-rule green:
              disarm it if armed, and merge it (SQUASH, expectedHeadOid the head arm-check judged) only on
              arm-check's yes, a CLEAN or UNSTABLE merge state, and main's head and merge-rule-generation
              checkpoint, read again just before the merge, still those the snapshot judged. A green pull
              request GitHub won't merge is named in FILE (--summary). --output gets merged=<JSON list of
              pr, head, main, generation, commit, carried>. Exit 1 if a pull request couldn't be read or disarmed.
              After its own merge of a pull request that touched no rule input, merge-rule --carry records main's generation
              on the merge commit (URL: the run) and it goes on; it stops after a merge it could not carry, or 5 merges.
        """;
    internal const string Merge = "mutation($id: ID!, $head: GitObjectID!) { mergePullRequest(input: {pullRequestId: $id, mergeMethod: SQUASH, expectedHeadOid: $head}) { pullRequest { mergeCommit { oid } } } }";
    const string Disable = "mutation($id: ID!) { disablePullRequestAutoMerge(input: {pullRequestId: $id}) { clientMutationId } }";
    const string Fresh = """query($owner: String!, $name: String!) { repository(owner: $owner, name: $name) { ref(qualifiedName: "refs/heads/main") { target { oid ... on Commit { status { context(name: "merge-rule-generation") { state description } } } } } } }""";
    const string FreshJq = """.data.repository.ref.target | [.oid, (.status.context.state // ""), (.status.context.description // "")] | join(" ")""";
    const string Open = """
        query($owner: String!, $name: String!, $endCursor: String) { repository(owner: $owner, name: $name) {
          pullRequests(states: OPEN, baseRefName: "main", first: 50, after: $endCursor, orderBy: {field: CREATED_AT, direction: ASC}) { pageInfo { hasNextPage endCursor } nodes {
            number isDraft isCrossRepository autoMergeRequest { enabledAt }
            commits(last: 1) { nodes { commit { status { context(name: "merge-rule") { state } } } } } } } } }
        """;
    const string OpenJq = """.data.repository.pullRequests.nodes[] | select(.isCrossRepository | not) | select(.autoMergeRequest != null or ((.isDraft | not) and .commits.nodes[0].commit.status.context.state == "SUCCESS")) | .number""";
    // A run reads about 1 GraphQL point a page of 50 open pull requests and about 2 a candidate (its snapshot). Below this
    // many points left this hour it reads nothing, as merge-rule-sweep's floor does, so a busy hour can't spend the budget.
    internal const int MinRate = 500;
    // The most merges in one run: each is a snapshot, arm-check, two reads of main, the merge and the carry's re-read of main's
    // CI, 5 to 10 seconds, so five keep a run under a minute and its list fresh; the next run takes the rest.
    internal const int MaxMerges = 5;

    [QualityCommand("merge-step", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, a => GhCli.RunProcess(a, null), (a, o) => MergeRuleCommand.Run(a, o, GhCli.Instance));

    // evaluator runs merge-rule (for --carry): it reads as this command does and posts with the status poster's token
    // (MERGE_RULE_POST_TOKEN). Without one nothing is carried.
    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh,
        Func<IReadOnlyList<string>, TextWriter, int>? evaluator = null)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--repository" or "--repo" or "--summary" or "--output" or "--target-url"; i += 2)
            options.TryAdd(args[i], args[i + 1]);
        if (args.Count != options.Count * 2 || !options.TryGetValue("--repo", out var dir)
            || !options.TryGetValue("--repository", out var repository) || !Regex.IsMatch(repository, @"\A[\w.-]+/[\w.-]+\z"))
        {
            output.WriteLine("merge-step: usage: merge-step --repository OWNER/REPO --repo DIR [--summary FILE] [--output FILE] [--target-url URL]");
            return 2;
        }
        string[] repo = ["-F", "owner=" + repository.Split('/')[0], "-F", "name=" + repository.Split('/')[1]];
        (int Exit, string Out, string Err) Gh(params string[] a) => gh(a);
        static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        void Unmerged(string pr, string head, string reason)
        {
            if (options.TryGetValue("--summary", out var summary) && summary.Length > 0)
                File.AppendAllText(summary, $"- #{pr} is green by the merge rule but was not merged at {head}: {reason}\n");
        }

        var rate = Gh("api", "rate_limit", "--jq", ".resources.graphql.remaining");
        if (rate.Exit != 0 || !int.TryParse(rate.Out.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var left))
        {
            output.WriteLine("::error::merge-step: the GraphQL budget could not be read; nothing was judged");
            return 1;
        }
        if (left < MinRate)
        {
            output.WriteLine($"::warning::merge-step: only {left} GraphQL points left this hour (under {MinRate}); nothing was judged");
            return 0;
        }
        var open = Gh(["api", "graphql", "--paginate", .. repo, "-f", "query=" + Open, "--jq", OpenJq]);
        if (open.Exit != 0) return 1;
        var merged = new JsonArray();
        var (failed, stop) = (0, false);
        foreach (var pr in open.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (stop)
            {
                output.WriteLine($"merge-step: stopping after {merged.Count} merge(s): main is not carried further in this run; the next run judges the rest");
                break;
            }
            if (!Regex.IsMatch(pr, @"\A[0-9]+\z"))
            {
                output.WriteLine($"::error::not a pull request number: {pr}");
                return 1;
            }
            if (!One(pr)) failed = 1;
        }
        if (options.TryGetValue("--output", out var outputs) && outputs.Length > 0)
            File.AppendAllText(outputs, $"merged={merged.ToJsonString()}\n");
        return failed;

        // One pull request: its snapshot (a rename's previous path from REST), main's arm-check on it, then the act.
        bool One(string pr)
        {
            var read = Gh(["api", "graphql", .. repo, "-F", "number=" + pr, "-F", "query=@" + Path.Combine(dir, "quality", "auto-arm-snapshot.graphql")]);
            if (read.Exit != 0) return false;
            JsonNode? snapshot;
            try { snapshot = JsonNode.Parse(read.Out); }
            catch (JsonException) { return false; }
            var repositoryNode = snapshot?["data"]?["repository"];
            var pull = repositoryNode?["pullRequest"];
            if (pull?["files"]?["nodes"] is JsonArray files && files.Any(f => Text(f?["changeType"]) is "RENAMED" or "COPIED"))
            {
                var previous = Gh("api", "--paginate", $"repos/{repository}/pulls/{pr}/files?per_page=100", "--jq", ".[] | select(.previous_filename) | {(.filename): .previous_filename}");
                if (previous.Exit != 0) return false;
                foreach (var line in previous.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    foreach (var (path, old) in JsonNode.Parse(line)!.AsObject())
                        foreach (var file in files.Where(f => Text(f?["path"]) == path))
                            file!["previousPath"] = Text(old);
            }
            var id = Text(pull?["id"]);
            if (id.Length == 0) return false;
            var snap = Path.GetTempFileName();
            using var verdict = new StringWriter();
            int rc;
            try
            {
                File.WriteAllText(snap, snapshot!.ToJsonString());
                rc = ArmCheckCommand.Run(["--pr-json", snap, "--repo", dir], verdict);
            }
            finally { File.Delete(snap); }
            var said = verdict.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
            output.WriteLine($"#{pr} {said}");
            var target = repositoryNode?["main"]?["target"];
            var paths = (pull!["files"]?["nodes"] as JsonArray ?? []).SelectMany(f => new[] { Text(f?["path"]), Text(f?["previousPath"]) }).Where(p => p.Length > 0).ToList();
            return Act(pr, id, pull["autoMergeRequest"] is not null, Text(pull["mergeStateStatus"]), rc, said, Text(pull["headRefOid"]),
                Text(target?["oid"]), Text(target?["status"]?["context"]?["description"]), paths);
        }

        // S-A (Engineering, Dec 17: "S-A carries under conditions 2 to 5, i.e. exactly when a sweep would record the same
        // generation, and the status says carried."): only after this run's own merge, of a pull request that touched no rule
        // input (condition 2; arm-check has proved the file list whole), and only on merge-rule --carry's yes, which re-reads
        // main's CI and the commit. Anything else carries nothing, and the run merges no more.
        bool Carried(string pr, string main, string generation, string commit, List<string> paths)
        {
            if (evaluator is null) return false;
            try
            {
                var inputs = MergeRuleCommand.RuleInputs(MergeRuleConfig.Load(Path.Combine(dir, "quality", "merge-rule.yml")), Catalog.Load(Path.Combine(dir, "quality", "catalog.yml")), paths);
                if (paths.Count == 0 || inputs.Count > 0 || !Regex.IsMatch(commit, @"\A[0-9a-f]{40}\z"))
                {
                    output.WriteLine(inputs.Count > 0 ? $"#{pr} not carried: it touched a rule input ({MergeRule.Printable(inputs[0])}), so a sweep records the new main"
                        : $"#{pr} not carried: GitHub named no merge commit or no files");
                    return false;
                }
                string[] url = options.TryGetValue("--target-url", out var target) && target.Length > 0 ? ["--target-url", target] : [];
                return evaluator(["--sha", commit, "--carry", $"{main},{pr},{generation}", "--post", "--slug", repository, .. url], output) == 0;
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or JsonException or FormatException or KeyNotFoundException or IOException or TimeoutException or YamlDotNet.Core.YamlException)
            {
                output.WriteLine($"::warning::#{pr} not carried: {MergeRule.Printable(e.Message)}");
                return false;
            }
        }

        // Barrier slice 4 (Engineering, Dec 14): this step merges and GitHub's auto-merge never does, since it would merge on a
        // success main has since left. Residuals as auto-arm.yml states them: a merge outside this step between the read of
        // main and GitHub's merge, and main's CI evidence changing before a sweep records the new generation.
        bool Act(string pr, string id, bool armed, string state, int rc, string said, string oid, string main, string generation, List<string> paths)
        {
            var head = Regex.Match(said, @"^arm: yes head=([0-9a-f]{40})$", RegexOptions.Multiline).Groups[1].Value;
            if (armed)
            {
                if (Gh("api", "graphql", "-f", "id=" + id, "-f", "query=" + Disable).Exit != 0) return false;
                output.WriteLine($"#{pr} disarmed at {oid}: the merge step merges, not GitHub's auto-merge");
            }
            if (rc != 0 || head.Length == 0) return true;
            if (state is not ("CLEAN" or "UNSTABLE"))
            {
                // UNKNOWN is GitHub still computing. Any other state waits on a person, and nothing arms to merge it later.
                output.WriteLine(state == "DIRTY" ? $"::warning::#{pr} not merged at {head}: it conflicts with main (DIRTY)" : $"#{pr} waiting at {head}: {state}");
                if (state != "UNKNOWN") Unmerged(pr, head, $"GitHub's merge state is {state}");
                return true;
            }
            if (!Regex.IsMatch(main, @"\A[0-9a-f]{40}\z") || !Regex.IsMatch(generation, @"\A[0-9a-f]{64}\z"))
            {
                output.WriteLine($"::warning::#{pr} not merged at {head}: the snapshot names no main commit or generation");
                return false;
            }
            // One read: main's head now, and its merge-rule-generation checkpoint (the generation arm-check matched).
            var fresh = Gh(["api", "graphql", .. repo, "-f", "query=" + Fresh, "--jq", FreshJq]);
            if (fresh.Exit != 0)
            {
                output.WriteLine($"::warning::#{pr} not merged at {head}: main unreadable");
                return false;
            }
            var now = fresh.Out.ReplaceLineEndings("\n").TrimEnd('\n');
            if (now != $"{main} PENDING {generation}" && now != $"{main} SUCCESS {generation}")
            {
                output.WriteLine($"#{pr} not merged at {head}: main or its generation moved since the verdict was read ({main} {generation}, now {now})");
                return true;
            }
            var merge = Gh("api", "graphql", "-f", "id=" + id, "-f", "head=" + head, "-f", "query=" + Merge, "--jq", ".data.mergePullRequest.pullRequest.mergeCommit.oid // \"\"");
            if (merge.Exit == 0)
            {
                output.WriteLine($"#{pr} merged at {head} on main {main}");
                // What carrying the checkpoint to the merge commit (S-A) will need, for a later step of the same job.
                var carried = Carried(pr, main, generation, merge.Out.Trim(), paths);
                merged.Add(new JsonObject { ["pr"] = int.Parse(pr, CultureInfo.InvariantCulture), ["head"] = head, ["main"] = main, ["generation"] = generation, ["commit"] = merge.Out.Trim(), ["carried"] = carried });
                stop = !carried || merged.Count >= MaxMerges;
                return true;
            }
            var error = (merge.Out + merge.Err).ReplaceLineEndings("\n").Trim('\n');
            output.WriteLine($"::warning::#{pr} not merged at {head}: {error}");
            Unmerged(pr, head, "GitHub refused the merge: " + error.Split('\n')[0]);
            return true;
        }
    }
}
