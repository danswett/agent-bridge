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
          merge-step --repository OWNER/REPO --repo DIR [--summary FILE] [--output FILE]
              Every open same-repository pull request into main that is armed, or ready with merge-rule green:
              disarm it if armed, and merge it (SQUASH, expectedHeadOid the head arm-check judged) only on
              arm-check's yes, a CLEAN or UNSTABLE merge state, and main's head and merge-rule-generation
              checkpoint, read again just before the merge, still those the snapshot judged, and main's generation,
              recomputed from its CI evidence with MERGE_STEP_READ_TOKEN (never GH_TOKEN), still the checkpoint's. A green pull
              request GitHub won't merge is named in FILE (--summary). --output gets merged=<JSON list of
              pr, head, main, generation, commit> and those five of its one merge. It merges one pull request a run:
              the new main has no checkpoint until it is recorded. Exit 1 if a pull request couldn't be read or disarmed,
              or main's generation couldn't be recomputed.
        """;
    internal const string Merge = "mutation($id: ID!, $head: GitObjectID!) { mergePullRequest(input: {pullRequestId: $id, mergeMethod: SQUASH, expectedHeadOid: $head}) { pullRequest { mergeCommit { oid } } } }";
    const string Disable = "mutation($id: ID!) { disablePullRequestAutoMerge(input: {pullRequestId: $id}) { clientMutationId } }";
    // Main as the snapshot names it (repository.main), creator included, so arm-check's own reading of the checkpoint judges it.
    internal const string Fresh = """query($owner: String!, $name: String!) { repository(owner: $owner, name: $name) { main: ref(qualifiedName: "refs/heads/main") { target { oid ... on Commit { status { context(name: "merge-rule-generation") { state description creator { login } } } } } } } }""";
    internal const string Open = """
        query($owner: String!, $name: String!, $endCursor: String) { repository(owner: $owner, name: $name) {
          pullRequests(states: OPEN, baseRefName: "main", first: 50, after: $endCursor, orderBy: {field: CREATED_AT, direction: ASC}) { pageInfo { hasNextPage endCursor } nodes {
            number isDraft isCrossRepository autoMergeRequest { enabledAt }
            commits(last: 1) { nodes { commit { status { context(name: "merge-rule") { state } } } } } } } } }
        """;
    internal const string OpenJq = """.data.repository.pullRequests.nodes[] | select(.isCrossRepository | not) | select(.autoMergeRequest != null or ((.isDraft | not) and .commits.nodes[0].commit.status.context.state == "SUCCESS")) | .number""";
    // A run reads about 1 GraphQL point a page of 50 open pull requests and about 2 a candidate (its snapshot). Below this
    // many points left this hour it reads nothing, as merge-rule-sweep's floor does, so a busy hour can't spend the budget.
    internal const int MinRate = 500;

    [QualityCommand("merge-step", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, a => GhCli.RunProcess(a, null), (dir, repository) => Recompute(dir, repository, output, Environment.GetEnvironmentVariable, GhCli.RunProcess));

    // Late carry (Fable's handover, "Recomputation"): main's generation recomputed from its CI evidence just before a merge,
    // read with the merge job's own GITHUB_TOKEN (MERGE_STEP_READ_TOKEN; actions, checks and statuses: read), never GH_TOKEN,
    // the App's. Null, so no merge, when the token is missing or main's CI can't be read.
    internal static string? Recompute(string dir, string repository, TextWriter output, Func<string, string?> variable,
        Func<IReadOnlyList<string>, string?, (int Exit, string Out, string Err)> exec)
    {
        if (variable("MERGE_STEP_READ_TOKEN") is not { Length: > 0 } token)
        {
            output.WriteLine("::warning::merge-step: MERGE_STEP_READ_TOKEN is not set, so main's generation can't be recomputed");
            return null;
        }
        try
        {
            return MergeRuleCommand.MainGeneration(new GhCli((a, _) => exec(a, token), log: output.WriteLine), Path.Combine(dir, "quality", "merge-rule.yml"), repository, variable, output);
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or KeyNotFoundException or FormatException or IOException
            or UnauthorizedAccessException or YamlDotNet.Core.YamlException)
        {
            output.WriteLine($"::warning::merge-step: main's generation could not be recomputed ({e.Message})");
            return null;
        }
    }

    static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    // What one snapshot says: the pull request's id, whether it is armed, GitHub's merge state, arm-check's exit code and
    // lines, its head, and main's commit and checkpoint generation as that snapshot read them.
    internal sealed record Judged(string Id, bool Armed, string State, int Rc, string Said, string Oid, string Main, string Generation);

    // One pull request's snapshot (a rename's previous path from REST) and main's arm-check on it, printed as "#pr verdict".
    // Null when it can't be read. It changes nothing on GitHub; landing-plan reads its candidates through it too.
    internal static Judged? Judge(Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh, string repository, string dir, string pr, TextWriter output)
    {
        string[] repo = ["-F", "owner=" + repository.Split('/')[0], "-F", "name=" + repository.Split('/')[1]];
        var read = gh(["api", "graphql", .. repo, "-F", "number=" + pr, "-F", "query=@" + Path.Combine(dir, "quality", "auto-arm-snapshot.graphql")]);
        if (read.Exit != 0) return null;
        JsonNode? snapshot;
        try { snapshot = JsonNode.Parse(read.Out); }
        catch (JsonException) { return null; }
        var repositoryNode = snapshot?["data"]?["repository"];
        var pull = repositoryNode?["pullRequest"];
        if (pull?["files"]?["nodes"] is JsonArray files && files.Any(f => Text(f?["changeType"]) is "RENAMED" or "COPIED"))
        {
            var previous = gh(["api", "--paginate", $"repos/{repository}/pulls/{pr}/files?per_page=100", "--jq", ".[] | select(.previous_filename) | {(.filename): .previous_filename}"]);
            if (previous.Exit != 0) return null;
            foreach (var line in previous.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                foreach (var (path, old) in JsonNode.Parse(line)!.AsObject())
                    foreach (var file in files.Where(f => Text(f?["path"]) == path))
                        file!["previousPath"] = Text(old);
        }
        var id = Text(pull?["id"]);
        if (id.Length == 0) return null;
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
        return new(id, pull!["autoMergeRequest"] is not null, Text(pull["mergeStateStatus"]), rc, said, Text(pull["headRefOid"]),
            Text(target?["oid"]), Text(target?["status"]?["context"]?["description"]));
    }
    // Why nothing may merge on main now, or null when main is still the commit and generation a snapshot judged. Warn and
    // Read are how merge-step reports it (a warning; whether the pull request counts as read); Unmerged is its summary line.
    internal sealed record NotNow(string Text, bool Warn, bool Read, string? Unmerged = null);

    internal static NotNow? MainStill(Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh, string repository, string dir, string main, string generation,
        Func<string, string, string?> recompute)
    {
        // One read: main's head now, and its merge-rule-generation checkpoint (the generation arm-check matched) with its
        // poster. Review, Dec 17: this read took any writer's checkpoint, so after the evaluator recorded a new generation
        // another status writer could post the old one back and the step merged on it. The poster is now judged by the
        // code that judged the snapshot (ArmCheckCommand.CurrentGeneration, against DIR's status_poster).
        var fresh = gh(["api", "graphql", "-F", "owner=" + repository.Split('/')[0], "-F", "name=" + repository.Split('/')[1], "-f", "query=" + Fresh]);
        string now;
        bool posters;
        try
        {
            if (fresh.Exit != 0) throw new JsonException();
            using var read = JsonDocument.Parse(fresh.Out);
            var repositoryNow = read.RootElement.GetProperty("data").GetProperty("repository");
            var target = repositoryNow.GetProperty("main").GetProperty("target");
            var checkpoint = target.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object
                && status.TryGetProperty("context", out var context) && context.ValueKind == JsonValueKind.Object ? context : default;
            string Field(string name) => checkpoint.ValueKind == JsonValueKind.Object && checkpoint.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            now = $"{target.GetProperty("oid").GetString()} {Field("state")} {Field("description")}";
            posters = ArmCheckCommand.CurrentGeneration(MergeRuleConfig.Load(Path.Combine(dir, "quality", "merge-rule.yml")), repositoryNow) == generation[..16];
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException
            or ArgumentException or FormatException or YamlDotNet.Core.YamlException)
        {
            return new("main unreadable", true, false);
        }
        if (now != $"{main} PENDING {generation}" && now != $"{main} SUCCESS {generation}")
            return new($"main or its generation moved since the verdict was read ({main} {generation}, now {now})", false, true);
        if (!posters)
            return new("main's checkpoint was not posted by the merge rule's status poster", true, true, "main's merge-rule-generation checkpoint was not posted by the merge rule's status poster");
        // Late carry: a checkpoint can name a generation main has left (a late G1 posted over G2). Merge only when main's
        // evidence, recomputed now, still hashes to it; otherwise the sweep restores the recomputed one.
        var recomputed = recompute(dir, repository);
        if (recomputed is null) return new("main's generation could not be recomputed", true, false);
        return recomputed == generation ? null
            : new($"superseded: main's evidence now hashes to generation {MergeRule.Printable(recomputed[..Math.Min(16, recomputed.Length)])}, not the checkpoint's {generation[..16]}", false, true);
    }
    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh,
        Func<string, string, string?> recompute)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Count && args[i] is "--repository" or "--repo" or "--summary" or "--output"; i += 2)
            options.TryAdd(args[i], args[i + 1]);
        if (args.Count != options.Count * 2 || !options.TryGetValue("--repo", out var dir)
            || !options.TryGetValue("--repository", out var repository) || !Regex.IsMatch(repository, @"\A[\w.-]+/[\w.-]+\z"))
        {
            output.WriteLine("merge-step: usage: merge-step --repository OWNER/REPO --repo DIR [--summary FILE] [--output FILE]");
            return 2;
        }
        string[] repo = ["-F", "owner=" + repository.Split('/')[0], "-F", "name=" + repository.Split('/')[1]];
        (int Exit, string Out, string Err) Gh(params string[] a) => gh(a);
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
        var failed = 0;
        foreach (var pr in open.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Regex.IsMatch(pr, @"\A[0-9]+\z"))
            {
                output.WriteLine($"::error::not a pull request number: {pr}");
                return 1;
            }
            if (!One(pr)) failed = 1;
        }
        // Its one merge, for the job that carries the checkpoint to the merge commit (which validates each as untrusted text).
        if (options.TryGetValue("--output", out var outputs) && outputs.Length > 0)
            File.AppendAllText(outputs, $"merged={merged.ToJsonString()}\n" + string.Concat((merged.Count == 1 ? merged[0]!.AsObject() : []).Select(fact => $"{fact.Key}={fact.Value}\n")));
        return failed;

        // One pull request: its snapshot and main's arm-check on it (Judge), then the act.
        bool One(string pr) => Judge(gh, repository, dir, pr, output) is { } j
            && Act(pr, j.Id, j.Armed, j.State, j.Rc, j.Said, j.Oid, j.Main, j.Generation);

        // Barrier slice 4 (Engineering, Dec 14): this step merges and GitHub's auto-merge never does, since it would merge on a
        // success main has since left. Residuals as auto-arm.yml states them: a merge outside this step between the read of
        // main and GitHub's merge, and main's CI evidence changing before a sweep records the new generation.
        bool Act(string pr, string id, bool armed, string state, int rc, string said, string oid, string main, string generation)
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
            // One merge a run: after it, main is a commit no checkpoint names yet, so nothing more is merged here, whatever is
            // read; the candidates after it are still read, disarmed and named as before.
            if (merged.Count > 0)
            {
                output.WriteLine($"#{pr} not merged at {head} in this run: it already merged #{merged[0]!["pr"]}, and the new main is not recorded yet");
                return true;
            }
            if (MainStill(gh, repository, dir, main, generation, recompute) is { } no)
            {
                output.WriteLine($"{(no.Warn ? "::warning::" : "")}#{pr} not merged at {head}: {no.Text}");
                if (no.Unmerged is { } why) Unmerged(pr, head, why);
                return no.Read;
            }
            var merge = Gh("api", "graphql", "-f", "id=" + id, "-f", "head=" + head, "-f", "query=" + Merge, "--jq", ".data.mergePullRequest.pullRequest.mergeCommit.oid // \"\"");
            if (merge.Exit == 0)
            {
                output.WriteLine($"#{pr} merged at {head} on main {main}");
                // What carrying the checkpoint to the merge commit (S-A) will need, for a later step of the same job.
                merged.Add(new JsonObject { ["pr"] = int.Parse(pr, CultureInfo.InvariantCulture), ["head"] = head, ["main"] = main, ["generation"] = generation, ["commit"] = merge.Out.Trim() });
                return true;
            }
            var error = (merge.Out + merge.Err).ReplaceLineEndings("\n").Trim('\n');
            output.WriteLine($"::warning::#{pr} not merged at {head}: {error}");
            Unmerged(pr, head, "GitHub refused the merge: " + error.Split('\n')[0]);
            return true;
        }
    }
}
