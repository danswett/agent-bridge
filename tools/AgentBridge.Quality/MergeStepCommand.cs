using System.Globalization;
using System.Runtime.InteropServices;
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
              One arm-check refuses only as stale (FRESHNESS_RULE=on) is closed and reopened so CI retests it on
              today's main, with one comment saying why, when FRESHNESS_REFRESH=on (else the log says it would):
              never a draft, a stack base or one whose CI is running; at most FRESHNESS_REFRESH_MAX (default 2) a run.
              One arm-check refuses otherwise is told why in one comment a head (edited if the reasons change).
        """;
    internal const string Merge = "mutation($id: ID!, $head: GitObjectID!) { mergePullRequest(input: {pullRequestId: $id, mergeMethod: SQUASH, expectedHeadOid: $head}) { pullRequest { mergeCommit { oid } } } }";
    const string Disable = "mutation($id: ID!) { disablePullRequestAutoMerge(input: {pullRequestId: $id}) { clientMutationId } }";
    // Main as the snapshot names it (repository.main), creator included, so arm-check's own reading of the checkpoint judges it.
    internal const string Fresh = """query($owner: String!, $name: String!) { repository(owner: $owner, name: $name) { main: ref(qualifiedName: "refs/heads/main") { target { oid ... on Commit { status { context(name: "merge-rule-generation") { state description creator { login } } } } } } } }""";
    internal const string Open = """
        query($owner: String!, $name: String!, $endCursor: String) { repository(owner: $owner, name: $name) {
          pullRequests(states: OPEN, baseRefName: "main", first: 50, after: $endCursor, orderBy: {field: CREATED_AT, direction: ASC}) { pageInfo { hasNextPage endCursor } nodes {
            number isDraft isCrossRepository headRefName autoMergeRequest { enabledAt } labels(first: 100) { nodes { name } }
            commits(last: 1) { nodes { commit { status { context(name: "merge-rule") { state description } } } } } } } } }
        """;
    internal const string OpenJq = OpenSelect + " | .number";
    const string OpenSelect = """.data.repository.pullRequests.nodes[] | select(.isCrossRepository | not) | select(.headRefName | startswith("landing/") | not) | select(.autoMergeRequest != null or ((.isDraft | not) and ((.commits.nodes[0].commit.status.context // {}) as $v | $v.state == "SUCCESS" or ($v.state == "FAILURE" and ($v.description // "" | test("^Stale: tested base [0-9]+\\.[0-9] h old \\(max [0-9]+(\\.[0-9]+)? h\\)$"))))))""";
    // #10451 (b): the step's own list, each number marked " P0" when labelled so. A run merges one pull request, so P0s go
    // first (Dec 28: P0s #10424 and #10408 waited behind older ones). jq orders only within a page, so Run sorts. landing-plan
    // keeps OpenJq: numbers only, in created order.
    internal const string RankedJq = OpenSelect + """ | "\(.number)\(if any(.labels.nodes[]?.name; IN(["P0", "priority:P0"][])) then " P0" else "" end)" """;
    // A run reads about 1 GraphQL point a page of 50 open pull requests and about 2 a candidate (its snapshot). Below this
    // many points left this hour it reads nothing, as merge-rule-sweep's floor does, so a busy hour can't spend the budget.
    internal const int MinRate = 500;

    [QualityCommand("merge-step", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        // Review, Dec 19: the runner cancels a step with SIGINT, then SIGTERM (merge-rule.yml execs this, so they reach it).
        // Either one is caught: no further pull request is judged and no close is started, and one begun is reopened.
        using var stop = new CancellationTokenSource();
        List<PosixSignalRegistration> caught = [];
        foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM })
            try { caught.Add(PosixSignalRegistration.Create(signal, context => { context.Cancel = true; stop.Cancel(); })); }
            catch (PlatformNotSupportedException) { }
        try { return Run(args, output, a => GhCli.RunProcess(a, null),
            (dir, repository) => Recompute(dir, repository, output, Environment.GetEnvironmentVariable, GhCli.RunProcess),
            cancelled: () => stop.IsCancellationRequested); }
        finally { caught.ForEach(c => c.Dispose()); }
    }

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

    // D6 (Fable; Engineering R3, Dec 18): a pull request refused only for a stale tested base, its newest CI run done and older
    // than the bound, is closed and reopened, so its CI runs again on today's main. Never a draft, a stack base or another
    // repository's; at most FRESHNESS_REFRESH_MAX (default 2) a run, oldest first; anything unreadable is no refresh.
    // FRESHNESS_REFRESH=on acts; otherwise it only says what it would refresh.
    internal const string StackBase = "query($owner: String!, $name: String!, $head: String!) { repository(owner: $owner, name: $name) { pullRequests(states: OPEN, baseRefName: $head, first: 1) { totalCount } } }";

    static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    // #10089 slice 2: what a candidate arm-check refused is told, its reasons quoted in a fence no reason can close (so
    // nothing in one renders or mentions anyone), with the head marker that keeps it to one comment a head.
    internal static string Told(string head, string said) =>
        $"The merge step did not merge this pull request at {head}: arm-check refused it.\n\n```text\n"
        + string.Join('\n', said.Split('\n').Where(l => l.StartsWith("arm: no reason=", StringComparison.Ordinal)).Select(l => l["arm: no reason=".Length..].Replace('`', '\'')))
        + $"\n```\n\nNothing more is posted for this head; this comment is edited if the reasons change. {RefusalMarker(head)}";

    // #10451 (a): the job summary's reasons, each in a code span it can't close (as Told's fence), so none renders or mentions.
    internal static string Refused(string said) => "arm-check refused it: " + string.Join("; ",
        said.Split('\n').Where(l => l.StartsWith("arm: no reason=", StringComparison.Ordinal)).Select(l => $"`{l["arm: no reason=".Length..].Replace('`', '\'')}`"));

    internal static string RefusalMarker(string head) => $"<!-- merge-step-refusal head={head} -->";

    // What one snapshot says: the pull request's id, whether it is armed, GitHub's merge state, arm-check's exit code and
    // lines, its head, and main's commit and checkpoint generation as that snapshot read them.
    internal sealed record Judged(string Id, bool Armed, string State, int Rc, string Said, string Oid, string Main, string Generation, JsonNode? Pull = null);

    // One pull request's snapshot (a rename's previous path from REST) and main's arm-check on it, printed as "#pr verdict".
    // Null when it can't be read. It changes nothing on GitHub; landing-plan reads its candidates through it too.
    internal static Judged? Judge(Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh, string repository, string dir, string pr, TextWriter output,
        Func<string, string?>? variable = null)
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
            rc = ArmCheckCommand.Run(["--pr-json", snap, "--repo", dir], verdict, variable);
        }
        finally { File.Delete(snap); }
        var said = verdict.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
        output.WriteLine($"#{pr} {said}");
        var target = repositoryNode?["main"]?["target"];
        return new(id, pull!["autoMergeRequest"] is not null, Text(pull["mergeStateStatus"]), rc, said, Text(pull["headRefOid"]),
            Text(target?["oid"]), Text(target?["status"]?["context"]?["description"]), pull);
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
        Func<string, string, string?> recompute, Func<string, string?>? variable = null, Func<bool>? cancelled = null)
    {
        variable ??= Environment.GetEnvironmentVariable;
        cancelled ??= () => false;
        var maxAge = MergeRuleCommand.FreshnessMaxAge(variable("FRESHNESS_MAX_AGE_HOURS"));
        var refreshOn = variable("FRESHNESS_REFRESH")?.Trim().ToLowerInvariant() == "on";
        var limitText = variable("FRESHNESS_REFRESH_MAX");
        var limit = string.IsNullOrWhiteSpace(limitText) ? 2 : int.TryParse(limitText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var k) ? k : 0;
        var refreshed = 0;
        // Why this run merges nothing (merge-rule.yml sets it while the landing train is on), or empty; it still disarms and refreshes.
        var hold = variable("MERGE_STEP_HOLD")?.Trim() ?? "";
        var stuck = false;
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
        void Summary(string line)
        {
            if (options.TryGetValue("--summary", out var summary) && summary.Length > 0)
                File.AppendAllText(summary, line);
        }
        void Unmerged(string pr, string head, string reason) => Summary($"- #{pr} is green by the merge rule but was not merged at {head}: {reason}\n");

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
        var open = Gh(["api", "graphql", "--paginate", .. repo, "-f", "query=" + Open, "--jq", RankedJq]);
        if (open.Exit != 0) return 1;
        var merged = new JsonArray();
        var failed = 0;
        var stop = false;
        var lines = open.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // OrderBy is stable: each group keeps the list's created order.
        foreach (var line in lines.OrderBy(l => l.EndsWith(" P0", StringComparison.Ordinal) ? 0 : 1))
        {
            var pr = line.EndsWith(" P0", StringComparison.Ordinal) ? line[..^3] : line;
            if (!Regex.IsMatch(pr, @"\A[0-9]+\z"))
            {
                output.WriteLine($"::error::not a pull request number: {line}");
                return 1;
            }
            if (cancelled())
            {
                output.WriteLine($"::warning::merge-step: the run was cancelled; #{pr} and any after it were not judged");
                break;
            }
            if (!One(pr)) failed = 1;
            if (stop) break;
        }
        // Its one merge, for the job that carries the checkpoint to the merge commit (which validates each as untrusted text).
        if (options.TryGetValue("--output", out var outputs) && outputs.Length > 0)
            File.AppendAllText(outputs, $"merged={merged.ToJsonString()}\n" + string.Concat((merged.Count == 1 ? merged[0]!.AsObject() : []).Select(fact => $"{fact.Key}={fact.Value}\n")));
        return failed;

        // The snapshot's unresolved review threads; 0 when it doesn't carry them.
        static int Unresolved(JsonNode? pull) => pull?["reviewThreads"]?["nodes"] is JsonArray nodes ? nodes.Count(t => t?["isResolved"]?.GetValue<bool>() == false) : 0;

        // One pull request: its snapshot and main's arm-check on it (Judge), then the act and the D6 refresh.
        bool One(string pr) => Judge(gh, repository, dir, pr, output, variable) is { } j
            && Act(pr, j.Id, j.Armed, j.State, j.Rc, j.Said, j.Oid, j.Main, j.Generation, j.Pull) && Refresh(pr, j.Pull!, j.Said);

        // Only on arm-check's stale-only line. Failing to close is a failed run; closed and not reopened is an error naming it.
        static Match StaleOnly(string said) => Regex.Match(said, @"^arm: no reason=stale head=([0-9a-f]{40}) base=\S+ age-hours=([0-9]+\.[0-9]) run=[0-9]+$", RegexOptions.Multiline);

        bool Refresh(string pr, JsonNode pull, string said)
        {
            var stale = StaleOnly(said);
            if (!stale.Success) return true;
            var head = stale.Groups[1].Value;
            var why = Unsafe(pull, head) ?? (refreshed >= limit ? $"this run has refreshed its limit of {limit}" : null)
                ?? (stuck ? "this run closed a pull request it could not reopen" : null) ?? Stacked(pull) ?? Recent(pr, head);
            if (why is not null)
            {
                output.WriteLine($"#{pr} not refreshed at {head}: {why}");
                return true;
            }
            refreshed++;
            var reason = string.Create(CultureInfo.InvariantCulture, $"tested base {stale.Groups[2].Value} h old (over {maxAge:0.#} h)");
            if (!refreshOn)
            {
                output.WriteLine($"#{pr} would refresh at {head}: {reason} (FRESHNESS_REFRESH is off)");
                return true;
            }
            // Review, Dec 18 (Q2 P2, Q2 R4b P2): the guards above judged the snapshot read before arm-check. A push, a CI run,
            // a hold or a failed receipt since then must not be closed, so the pull request is read and judged again just
            // before the close: arm-check must still refuse it only as stale at the judged head, and the guards and the
            // stack-base read must still pass. Residual: GitHub's close takes no expected head, so a change between this read
            // and the close is still closed.
            var again = Judge(gh, repository, dir, pr, TextWriter.Null, variable);
            var now = again?.Pull;
            var moved = now is null ? "it could not be read again" : Text(now["state"]) != "OPEN" ? "it is no longer open"
                : Unsafe(now, head) ?? (StaleOnly(again!.Said) is { Success: true } still && still.Groups[1].Value == head ? null
                    : $"arm-check no longer refuses it only as stale ({again.Said.Split('\n').LastOrDefault(l => l.StartsWith("arm: ", StringComparison.Ordinal)) ?? again.Said.Split('\n')[^1]})") ?? Stacked(now);
            if (moved is not null || cancelled())
            {
                output.WriteLine($"#{pr} not refreshed at {head}: {moved ?? "the run was cancelled"} (read again just before closing)");
                return true;
            }
            // Review, Dec 19: the reopen follows the close at once, and a run whose reopen fails closes nothing more. The comment,
            // with the head marker Recent reads, is posted after the reopen. Residual: a runner lost between the two calls.
            // Review, Dec 21: a close gh reports failed may still have been applied (the answer lost, or gh killed by the
            // run's cancellation), so the reopen is sent either way; it changes nothing on a pull request still open.
            var endpoint = $"repos/{repository}/pulls/{pr}";
            var was = Gh("api", "-X", "PATCH", endpoint, "-f", "state=closed").Exit == 0 ? "was closed" : "may have been closed";
            if (Gh("api", "-X", "PATCH", endpoint, "-f", "state=open").Exit != 0)
            {
                stuck = true;
                output.WriteLine($"::error::#{pr} {was} to refresh its CI and could not be reopened: reopen it by hand");
                Summary($"- #{pr} {was} to refresh its CI at {head} and could NOT be reopened: reopen it by hand\n");
                return false;
            }
            if (was != "was closed")
            {
                output.WriteLine($"::warning::#{pr} not refreshed at {head}: GitHub did not confirm the close, so it was reopened in case");
                return false;
            }
            if (Gh("api", $"repos/{repository}/issues/{pr}/comments", "-f", $"body=Closed and reopened by the merge step so CI runs again on today's main: {reason}. Nothing is needed from you. {Marker(head)}").Exit != 0)
                output.WriteLine($"::warning::#{pr} refreshed, but its comment could not be posted");
            output.WriteLine($"#{pr} refreshed at {head}: {reason}");
            Summary($"- #{pr} refreshed at {head}: {reason}\n");
            return true;
        }

        static string Marker(string head) => $"<!-- merge-step-refresh head={head} -->";

        // #10089 slice 2: one comment a head saying why arm-check refused it. A bot's comment with this head's marker is left
        // alone when it says the same and edited when the reasons changed; unreadable comments post nothing (no duplicate).
        // Only a bot posts as one, so a forged marker could only keep a refusal untold. Never a failed run: it merges nothing.
        void Tell(string pr, string head, string said)
        {
            var body = Told(head, said);
            var marks = Gh("api", "--paginate", $"repos/{repository}/issues/{pr}/comments?per_page=100", "--jq",
                $".[] | select(.user.type == \"Bot\" and (.body | contains(\"{RefusalMarker(head)}\"))) | {{id, body}}");
            List<(long Id, string Body)> earlier = [];
            try
            {
                if (marks.Exit != 0) throw new JsonException();
                foreach (var line in marks.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var node = JsonNode.Parse(line);
                    earlier.Add((node!["id"]!.GetValue<long>(), node["body"]!.GetValue<string>()));
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or NullReferenceException or FormatException)
            {
                output.WriteLine($"::warning::#{pr} not told why it was not merged at {head}: its earlier comments could not be read");
                return;
            }
            if (earlier.Any(c => c.Body == body))
            {
                output.WriteLine($"#{pr} was already told why it was not merged at {head}");
                return;
            }
            var told = earlier.Count == 0 ? Gh("api", $"repos/{repository}/issues/{pr}/comments", "-f", "body=" + body)
                : Gh("api", "-X", "PATCH", $"repos/{repository}/issues/comments/{earlier[0].Id}", "-f", "body=" + body);
            output.WriteLine(told.Exit != 0 ? $"::warning::#{pr} not told why it was not merged at {head}: the comment could not be posted"
                : $"#{pr} told why it was not merged at {head}{(earlier.Count == 0 ? "" : " (its comment edited)")}");
        }

        // Review, Dec 19 (thread on e6ff20ca): a reopen that starts no CI run leaves the old suites stale, so every run would
        // close and reopen it again. D6 is once a head a freshness window: a bot's marker for this head younger than the bound
        // is no refresh. Only a bot (an App) posts as one, and a forged marker could only prevent a refresh.
        string? Recent(string pr, string head)
        {
            var marks = Gh("api", "--paginate", $"repos/{repository}/issues/{pr}/comments?per_page=100", "--jq",
                $".[] | select(.user.type == \"Bot\" and (.body | contains(\"{Marker(head)}\"))) | .created_at");
            var ages = marks.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? (DateTimeOffset.UtcNow - at).TotalHours : (double?)null).ToList();
            return marks.Exit != 0 || ages.Any(a => a is null) ? "whether it was refreshed at this head is unreadable"
                : ages.Count > 0 && ages.Min() < maxAge ? string.Create(CultureInfo.InvariantCulture, $"it was refreshed at this head {ages.Min():0.0} h ago (once a head every {maxAge:0.#} h)")
                : null;
        }

        // Why the pull request as read may be a stack base, or null when no open pull request is based on its branch.
        string? Stacked(JsonNode pull)
        {
            var branch = Text(pull["headRefName"]);
            var stack = branch.Length == 0 ? (Exit: 1, Out: "", Err: "") : Gh(["api", "graphql", .. repo, "-f", "head=" + branch, "-f", "query=" + StackBase, "--jq", ".data.repository.pullRequests.totalCount"]);
            return stack.Exit != 0 || !int.TryParse(stack.Out.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var above) ? "whether it is a stack base is unreadable"
                : above > 0 ? "it is the base of another open pull request" : null;
        }

        // Why the pull request as read is no refresh at the judged head, or null: the guards, judged on a snapshot.
        string? Unsafe(JsonNode pull, string head)
        {
            static bool Is(JsonNode? node, bool want) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b == want;
            var suites = pull["commits"]?["nodes"]?[0]?["commit"]?["checkSuites"];
            var nodes = suites?["nodes"] as JsonArray ?? [];
            var ci = nodes.Where(s => Text(s?["workflowRun"]?["event"]) == "pull_request" && Text(s?["workflowRun"]?["workflow"]?["name"]) == "CI").ToList();
            var created = ci.Select(s => DateTimeOffset.TryParse(Text(s?["workflowRun"]?["createdAt"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null).ToList();
            var hours = created.Count > 0 && created.All(a => a is not null) ? (DateTimeOffset.UtcNow - created.Max()!.Value).TotalHours : (double?)null;
            return !Is(pull["isDraft"], false) ? "it is a draft"
                : !Is(pull["isCrossRepository"], false) ? "it is from another repository"
                : Text(pull["baseRefName"]) != "main" ? "its base is not main"
                : Text(pull["headRefOid"]) != head ? "its head is not the one judged"
                : Text(pull["mergeStateStatus"]) == "DIRTY" ? "it conflicts with main (DIRTY)"
                : suites?["totalCount"] is not JsonValue total || !total.TryGetValue<int>(out var count) || count != nodes.Count ? "its CI runs could not all be read"
                : ci.Any(s => Text(s?["status"]) != "COMPLETED") ? "its CI is queued or running"
                : hours is not { } h ? "the age of its newest CI run is unreadable"
                : !(h > maxAge) ? string.Create(CultureInfo.InvariantCulture, $"its newest CI run is {h:0.0} h old (max {maxAge:0.#} h)")
                : null;
        }

        // Barrier slice 4 (Engineering, Dec 14): this step merges and GitHub's auto-merge never does, since it would merge on a
        // success main has since left. Residuals as auto-arm.yml states them: a merge outside this step between the read of
        // main and GitHub's merge, and main's CI evidence changing before a sweep records the new generation.
        bool Act(string pr, string id, bool armed, string state, int rc, string said, string oid, string main, string generation, JsonNode? pull = null)
        {
            var head = Regex.Match(said, @"^arm: yes head=([0-9a-f]{40})$", RegexOptions.Multiline).Groups[1].Value;
            if (armed)
            {
                if (Gh("api", "graphql", "-f", "id=" + id, "-f", "query=" + Disable).Exit != 0) return false;
                output.WriteLine($"#{pr} disarmed at {oid}: the merge step merges, not GitHub's auto-merge");
            }
            if (rc != 0 || head.Length == 0)
            {
                // #10451 (a): every refusal is named in the summary, a stale-only one too, refreshed or not (Copilot on #10492:
                // one not refreshed was in the log only). Only a stale-only one is not told on the pull request: Refresh says it.
                if (rc == 1 && Regex.IsMatch(oid, @"\A[0-9a-f]{40}\z"))
                {
                    Summary($"- #{pr} was not merged at {oid}: {Refused(said)}\n");
                    if (!StaleOnly(said).Success) Tell(pr, oid, said);
                }
                return true;
            }
            if (state is not ("CLEAN" or "UNSTABLE"))
            {
                // UNKNOWN is GitHub still computing. Any other state waits on a person, and nothing arms to merge it later.
                // BLOCKED with unresolved review threads names them: the ruleset requires every thread resolved.
                var why = state == "BLOCKED" && Unresolved(pull) is > 0 and var n ? $"{state}: {n} unresolved review thread{(n == 1 ? "" : "s")}" : state;
                output.WriteLine(state == "DIRTY" ? $"::warning::#{pr} not merged at {head}: it conflicts with main (DIRTY)" : $"#{pr} waiting at {head}: {why}");
                if (state != "UNKNOWN") Unmerged(pr, head, $"GitHub's merge state is {why}");
                return true;
            }
            if (!Regex.IsMatch(main, @"\A[0-9a-f]{40}\z") || !Regex.IsMatch(generation, @"\A[0-9a-f]{64}\z"))
            {
                output.WriteLine($"::warning::#{pr} not merged at {head}: the snapshot names no main commit or generation");
                return false;
            }
            if (hold.Length > 0)
            {
                output.WriteLine($"#{pr} not merged at {head}: {hold}");
                return true;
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
            // GitHub refuses the synchronous merge of a native stack's member and asks for the asynchronous REST API. The
            // candidate is based on main, so it is the stack's bottom and merge-async merges it alone.
            if (StackRefusal(error))
            {
                var (commit, why, inflight) = MergeAsync(gh, repository, pr, head);
                // A request still in flight may yet merge: keep the fence, admit no other candidate and fail the run.
                if (inflight is not null)
                {
                    output.WriteLine($"::error::#{pr} not merged at {head}: merge in flight, request {inflight}");
                    Unmerged(pr, head, "merge in flight, request " + inflight);
                    stop = true;
                    return false;
                }
                if (commit is not null)
                {
                    output.WriteLine($"#{pr} merged at {head} on main {main} (merge-async: GitHub refused the synchronous merge of a stack member)");
                    merged.Add(new JsonObject { ["pr"] = int.Parse(pr, CultureInfo.InvariantCulture), ["head"] = head, ["main"] = main, ["generation"] = generation, ["commit"] = commit });
                    return true;
                }
                error = "merge-async after a stack refusal: " + why;
            }
            output.WriteLine($"::warning::#{pr} not merged at {head}: {error}");
            Unmerged(pr, head, "GitHub refused the merge: " + error.Split('\n')[0]);
            return true;
        }
    }

    internal const int AsyncPolls = 30;
    // The wait between polls of a pending merge-async request; tests set it to nothing.
    internal static Action Pause = () => Thread.Sleep(TimeSpan.FromSeconds(2));

    internal static bool StackRefusal(string error) =>
        error.Contains("asynchronous merge", StringComparison.OrdinalIgnoreCase) || error.Contains("merge-async", StringComparison.OrdinalIgnoreCase)
        || error.Contains("part of a stack", StringComparison.OrdinalIgnoreCase);

    // PUT pulls/N/merge-async, a squash pinned to the judged head, then GET its request until it leaves pending, a bounded
    // number of times. Returns the merge commit, or why there is none; InFlight names a request that may still merge.
    static (string? Commit, string Why, string? InFlight) MergeAsync(Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> gh, string repository, string pr, string head)
    {
        var path = $"repos/{repository}/pulls/{pr}/merge-async";
        var put = gh(["api", "-X", "PUT", path, "-f", "sha=" + head, "-f", "merge_method=squash", "-f", "merge_action=direct_merge"]);
        var answer = Answer(put.Out);
        // gh exits non-zero on 409 (a request already pending) and on a refusal, and hands over the body that says which. An
        // answer that can't be read may be a request made: it is left in flight, never taken for a refusal.
        if (answer is null)
            return (null, "", "unknown (its PUT answer could not be read: " + ((put.Out + put.Err).ReplaceLineEndings("\n").Trim('\n') is { Length: > 0 } e ? e.Split('\n')[0] : $"exit {put.Exit}") + ")");
        // A request handed back (a 409 names one already made, perhaps by someone else) is adopted only if it is this merge:
        // a merged answer, or a 409's pending one, must prove it; a fresh 202 is the request just made. A 409's request not
        // adopted may still merge, so it is left in flight; a merged answer that proves nothing is a refusal.
        var a = answer.Value;
        var live = a.Status == "pending" && put.Exit != 0;
        if (a.Status == "merged" || live)
        {
            var name = a.Uuid.Length > 0 ? "request " + a.Uuid : "the request";
            string? why = a.Head.Length == 0 ? $"a request that names no head ({name})"
                : a.Head != head ? $"a request for another head ({name} is for {a.Head})"
                : a.Method != "squash" || a.Action is not ("" or "direct_merge") ? $"a request for another method ({name}: {a.Method}{(a.Action.Length > 0 ? ", " + a.Action : "")})"
                : null;
            if (why is not null) return (null, why, live ? (a.Uuid.Length > 0 ? a.Uuid : "unnamed") + " (" + why + ")" : null);
        }
        var uuid = answer.Value.Uuid.Length > 0 ? answer.Value.Uuid : "unnamed";
        for (var poll = 0; answer.Value.Status == "pending" && uuid != "unnamed" && poll < AsyncPolls; poll++)
        {
            if (poll > 0) Pause();
            var get = gh(["api", path + "/" + uuid]);
            if (get.Exit != 0 || Answer(get.Out) is not { } next)
                return (null, "its request " + uuid + " could not be read: " + (get.Out + get.Err).ReplaceLineEndings("\n").Trim('\n').Split('\n')[0], uuid);
            answer = next;
        }
        return answer.Value.Status switch
        {
            "merged" when answer.Value.Sha.Length > 0 => (answer.Value.Sha, "", null),
            "pending" => (null, $"still pending after {AsyncPolls} polls", uuid),
            var s => (null, s + (answer.Value.Message.Length > 0 ? ": " + answer.Value.Message : ""), null),
        };
    }

    static (string Status, string Uuid, string Sha, string Message, string Head, string Method, string Action)? Answer(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node?["status"]?.GetValue<string>() is not { } status) return null;
            var details = node["details"];
            string Field(string name) => details?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            return (status, Field("uuid"), Field("sha"), Field("message"), Field("expected_head_sha"), Field("merge_method"), Field("merge_action"));
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }
}
