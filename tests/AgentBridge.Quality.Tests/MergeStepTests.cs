using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// merge-step (barrier slice 4): auto-arm.yml's merge step, ported with its rules for a job that runs no repository code.
// Each run here is one candidate, #7, judged by the real arm-check on its clear fixture, against a gh that answers offline.
public sealed class MergeStepTests : IDisposable
{
    const string Head = "1111111111111111111111111111111111111111", Main = "abcdefabcdefabcdefabcdefabcdefabcdefabcd", Commit = "cccccccccccccccccccccccccccccccccccccccc";
    const string Generation = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", Poster = "agent-bridge-merge-rule", Judged = Main + " SUCCESS " + Generation;
    const string Named = "- #7 is green by the merge rule but was not merged at " + Head + ": ";
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    readonly string summary = Path.GetTempFileName(), outputs = Path.GetTempFileName();
    readonly List<string> made = [];
    int recomputes;

    public MergeStepTests() => MergeStepCommand.Pause = () => { };

    public void Dispose() { File.Delete(summary); File.Delete(outputs); }

    // GitHub's whole answer to the final read, as gh hands it over unfiltered: main's commit, and its checkpoint's state,
    // generation and creator. now is "commit state generation"; a null poster is a checkpoint with no creator.
    static string MainNow(string now, string? poster)
    {
        var parts = now.Split(' ');
        var checkpoint = parts.Length < 3 ? null : new JsonObject { ["state"] = parts[1], ["description"] = parts[2], ["creator"] = poster is null ? null : new JsonObject { ["login"] = poster } };
        return new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["main"] = new JsonObject { ["target"] =
            new JsonObject { ["oid"] = parts[0], ["status"] = parts.Length < 2 ? null : new JsonObject { ["context"] = checkpoint } } } } } }.ToJsonString();
    }

    // Calls names what gh was asked after the budget, the list and the snapshot; a kind in failing is refused with error.
    (int Exit, string Calls, string Log, string Summary) Run(Action<JsonNode>? change = null, string mainNow = Judged, string failing = "",
        string error = "GraphQL: refused", string? snapshotMain = Main, int points = 5000, string list = "7\n", string? poster = Poster, string? mainRaw = null,
        IReadOnlyDictionary<string, string>? vars = null, string stack = "0\n", Func<JsonNode, string>? reread = null, string marks = "", string cancelOn = "", string recomputed = Generation, string async = "", string polls = "")
    {
        var pr = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "tests", "AgentBridge.Quality.Tests", "Fixtures", "arm-check-clear.json")))!;
        pr["id"] = "PR_x"; pr["mergeStateStatus"] = "CLEAN"; pr["autoMergeRequest"] = null;
        pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] == "merge-rule")!["targetUrl"] = "https://run/1?generation=" + Generation[..16];
        change?.Invoke(pr);
        var checkpoint = new JsonObject { ["state"] = "SUCCESS", ["description"] = Generation, ["creator"] = new JsonObject { ["login"] = Poster } };
        var snapshot = new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["pullRequest"] = pr,
            ["main"] = new JsonObject { ["target"] = new JsonObject { ["oid"] = snapshotMain, ["status"] = new JsonObject { ["context"] = checkpoint } } } } } }.ToJsonString();
        var cancel = false;
        (int, string, string) Gh(IReadOnlyList<string> args)
        {
            var all = string.Join(' ', args);
            var kind = all.Contains("rate_limit") ? "budget" : all.Contains("baseRefName: $head") ? "stack" : all.Contains("state=closed") ? "close"
                : all.Contains("state=open") ? "reopen" : all.Contains("--paginate") && all.Contains("/comments") ? "marks" : all.Contains("/comments") ? "comment" : all.Contains("pullRequests(states: OPEN") ? "list" : all.Contains("query=@") ? "snapshot" : all.Contains("/files?") ? "files"
                : all.Contains("mergePullRequest(") ? "merge" : all.Contains("disablePullRequestAutoMerge") ? "disable" : all.Contains("refs/heads/main") ? "main" : all.Contains("/merge-async/") ? "asyncpoll" : all.Contains("/merge-async") ? "async" : "other";
            made.Add(kind + " " + all);
            if (kind == cancelOn) cancel = true;
            if (kind == "snapshot" && reread is not null && made.Count(m => m.StartsWith("snapshot ", StringComparison.Ordinal)) > 1) return (0, reread(JsonNode.Parse(snapshot)!), "");
            if (failing.Split(' ').Contains(kind)) return (1, "", error);
            // async answers "exit|json"; polls is the GET answers in order, the last repeated.
            if (kind == "async") return (int.Parse(async.Split('|')[0]), async.Split('|')[1], "");
            if (kind == "asyncpoll") return (0, polls.Split(' ')[Math.Min(made.Count(m => m.StartsWith("asyncpoll ", StringComparison.Ordinal)), polls.Split(' ').Length) - 1], "");
            return (0, kind switch { "budget" => $"{points}\n", "list" => list, "snapshot" => snapshot, "main" => (mainRaw ?? MainNow(mainNow, poster)) + "\n", "merge" => Commit + "\n", "marks" => marks,
                "stack" => stack.Split('|')[Math.Min(made.Count(m => m.StartsWith("stack ", StringComparison.Ordinal)), stack.Split('|').Length) - 1],
                "files" => """{"src/AgentBridge.Fleet/Launch.cs":"src/AgentBridge.Fleet/Old.cs"}""" + "\n", _ => "" }, "");
        }
        made.Clear();
        File.WriteAllText(summary, "");
        File.WriteAllText(outputs, "");
        using var log = new StringWriter();
        var exit = MergeStepCommand.Run(["--repository", "o/r", "--repo", Root, "--summary", summary, "--output", outputs], log, Gh,
            (dir, repository) => { Assert.Equal((Root, "o/r"), (dir, repository)); recomputes++; return recomputed.Length == 0 ? null : recomputed; },
            n => vars?.GetValueOrDefault(n), () => cancel);
        Assert.DoesNotContain(made, m => m.StartsWith("other", StringComparison.Ordinal) || m.Contains("enablePullRequestAutoMerge", StringComparison.Ordinal));
        return (exit, string.Join(' ', made.Select(m => m.Split(' ')[0]).Where(k => k is not ("budget" or "list" or "snapshot"))), log.ToString().ReplaceLineEndings("\n"), File.ReadAllText(summary));
    }

    // One merge a run: the merge makes main a commit no checkpoint names yet. Even if a later candidate's snapshot were to pass
    // arm-check (here every snapshot does), nothing more is merged; it is still read, and disarmed if armed.
    [Theory]
    [InlineData(false, "main merge")]
    [InlineData(true, "disable main merge disable disable")]
    public void After_its_own_merge_it_merges_no_other_pull_request_in_the_run(bool armed, string calls)
    {
        var run = Run(pr => pr["autoMergeRequest"] = armed ? new JsonObject() : null, list: "7\n8\n9\n");

        Assert.Equal((0, calls, 3), (run.Exit, run.Calls, made.Count(m => m.StartsWith("snapshot ", StringComparison.Ordinal))));
        Assert.Contains($"#8 not merged at {Head} in this run: it already merged #7, and the new main is not recorded yet\n", run.Log, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(run.Log, "#[0-9]+ merged at "));
        Assert.StartsWith("merged=[{\"pr\":7,", File.ReadAllText(outputs), StringComparison.Ordinal);
        Assert.Contains("]\npr=7\n", File.ReadAllText(outputs), StringComparison.Ordinal);
    }

    // With the landing train on (MERGE_STEP_HOLD), a pull request the rule passes is not merged, and main is not even read
    // for it; an armed one is still disarmed, and nothing is handed on as merged.
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "disable disable")]
    public void While_it_is_held_it_merges_nothing_and_still_disarms(bool armed, string calls)
    {
        var run = Run(pr => pr["autoMergeRequest"] = armed ? new JsonObject() : null, list: "7\n8\n",
            vars: new Dictionary<string, string> { ["MERGE_STEP_HOLD"] = " the landing train is on " });

        Assert.Equal((0, calls), (run.Exit, run.Calls));
        foreach (var pr in new[] { 7, 8 }) Assert.Contains($"#{pr} not merged at {Head}: the landing train is on\n", run.Log, StringComparison.Ordinal);
        Assert.Equal((armed ? 2 : 0, 0), (System.Text.RegularExpressions.Regex.Matches(run.Log, "#[0-9]+ disarmed at ").Count, System.Text.RegularExpressions.Regex.Matches(run.Log, "#[0-9]+ merged at ").Count));
        Assert.StartsWith("merged=[]\n", File.ReadAllText(outputs), StringComparison.Ordinal);
    }

    // #10451 (b): a run merges one pull request, so the list's order is who lands first. P0s are judged first, each group
    // still oldest first; P0s #10424 and #10408 once waited behind older pull requests (Dec 28).
    [Fact]
    public void P0_pull_requests_are_judged_and_merged_before_older_ones()
    {
        var run = Run(list: "7\n8 P0\n9\n10 P0\n");

        Assert.Equal(["8", "10", "7", "9"], made.Where(m => m.StartsWith("snapshot ", StringComparison.Ordinal))
            .Select(m => System.Text.RegularExpressions.Regex.Match(m, "number=([0-9]+)").Groups[1].Value));
        Assert.StartsWith("merged=[{\"pr\":8,", File.ReadAllText(outputs), StringComparison.Ordinal);
    }

    [Fact]
    public void The_ranked_list_marks_P0_by_either_label_and_keeps_landing_plans_list_numbers_only()
    {
        Assert.StartsWith(MergeStepCommand.OpenJq[..^" | .number".Length], MergeStepCommand.RankedJq, StringComparison.Ordinal);
        Assert.EndsWith(" | .number", MergeStepCommand.OpenJq, StringComparison.Ordinal);
        Assert.Contains("""["P0", "priority:P0"]""", MergeStepCommand.RankedJq, StringComparison.Ordinal);
    }

    // Copilot on #10492: a listing of 20 labels ranked a PR whose P0 label came after its twentieth as ordinary. It reads as
    // many as the snapshot arm-check judges (GitHub's most a page), so the listing sees every label the snapshot does.
    [Fact]
    public void The_listing_reads_as_many_labels_as_the_snapshot_so_a_P0_past_the_twentieth_still_ranks_first()
    {
        static int Labels(string query) => int.Parse(Regex.Match(query, @"labels\(first: ([0-9]+)\)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

        // GitHub returns only the first N labels: a PR with twenty others before its priority:P0 still reads as P0.
        var names = Enumerable.Range(1, 20).Select(i => $"area:{i}").Append("priority:P0");
        var p0 = Regex.Matches(Regex.Match(MergeStepCommand.RankedJq, @"IN\(\[([^\]]*)\]").Groups[1].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value);
        Assert.True(names.Take(Labels(MergeStepCommand.Open)).Intersect(p0).Any(), "the listing's page of labels drops a P0 after the twentieth");

        Assert.Equal(100, Labels(File.ReadAllText(Path.Combine(Root, "quality", "auto-arm-snapshot.graphql"))));
        Assert.Equal(100, Labels(MergeStepCommand.Open));

    }

    static void Hold(JsonNode pr) => pr["labels"] = JsonNode.Parse("""{"totalCount":1,"nodes":[{"name":"hold"}]}""");

    // auto-arm.yml's theory for the step, on the port: it merges only on arm-check's yes, a CLEAN or UNSTABLE state and main
    // still the commit and generation the snapshot judged; it disarms an armed pull request; it never arms.
    [Theory]
    [InlineData(false, "CLEAN", true, Judged, "main merge", 0, "#7 merged at " + Head + " on main " + Main + "\n")]
    [InlineData(false, "UNSTABLE", true, Judged, "main merge", 0, "#7 merged at " + Head)]
    [InlineData(false, "CLEAN", true, Main + " PENDING " + Generation, "main merge", 0, "#7 merged at " + Head)]
    [InlineData(true, "CLEAN", true, Judged, "disable main merge", 0, "#7 disarmed at " + Head + ": the merge step merges, not GitHub's auto-merge\n")]
    [InlineData(false, "CLEAN", true, "fedcbafedcbafedcbafedcbafedcbafedcbafedc SUCCESS " + Generation, "main", 0, "#7 not merged at " + Head + ": main or its generation moved since the verdict was read (")]
    [InlineData(false, "CLEAN", true, Main + " SUCCESS fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210", "main", 0, "main or its generation moved")]
    [InlineData(false, "CLEAN", true, Main + " FAILURE " + Generation, "main", 0, "main or its generation moved")]
    [InlineData(false, "CLEAN", true, Main + " ", "main", 0, "main or its generation moved")]
    [InlineData(false, "BLOCKED", true, Judged, "", 0, "#7 waiting at " + Head + ": BLOCKED\n")]
    [InlineData(true, "BLOCKED", true, Judged, "disable", 0, "disarmed")]
    [InlineData(false, "CLEAN", false, Judged, "marks comment", 0, "#7 arm: no reason=hold label 'hold'\n")]
    [InlineData(true, "CLEAN", false, Judged, "disable marks comment", 0, "disarmed")]
    [InlineData(false, "CLEAN", true, "", "", 1, "::warning::#7 not merged at " + Head + ": the snapshot names no main commit or generation\n")]
    public void It_merges_only_on_arm_checks_yes_a_clean_state_and_mains_judged_commit_and_generation(
        bool armed, string state, bool yes, string mainNow, string calls, int exit, string logged)
    {
        var run = Run(pr =>
        {
            pr["mergeStateStatus"] = state; pr["autoMergeRequest"] = armed ? new JsonObject { ["enabledAt"] = "2026-12-17T00:00:00Z" } : null;
            if (!yes) Hold(pr);
        }, mainNow, snapshotMain: mainNow.Length == 0 ? null : Main);

        Assert.Equal((exit, calls), (run.Exit, run.Calls));
        Assert.Contains(logged, run.Log, StringComparison.Ordinal);
        Assert.Equal(calls.EndsWith("merge", StringComparison.Ordinal), run.Log.Contains("#7 merged", StringComparison.Ordinal));
    }

    // Review, Dec 17 (P1). Arm-check said yes on the status poster's generation (the snapshot's checkpoint is its own). The
    // evaluator then recorded a newer generation on main, and another status writer posted the old one back under the same
    // context: the final read sees the judged commit, state and generation, from someone else. No merge, and it is named.
    [Theory]
    [InlineData("PENDING", "some-other-app")]
    [InlineData("SUCCESS", "github-actions")]
    [InlineData("SUCCESS", "agent-bridge-merge-rule[bot]")]
    [InlineData("SUCCESS", "")]
    [InlineData("PENDING", null)]
    public void A_checkpoint_the_status_poster_did_not_post_never_merges_whatever_it_names(string state, string? poster)
    {
        Assert.Equal(Poster, MergeRuleConfig.Load(Path.Combine(Root, "quality", "merge-rule.yml")).StatusPoster);
        var run = Run(mainNow: $"{Main} {state} {Generation}", poster: poster);

        Assert.Equal((0, "main"), (run.Exit, run.Calls));
        Assert.Contains($"::warning::#7 not merged at {Head}: main's checkpoint was not posted by the merge rule's status poster\n", run.Log, StringComparison.Ordinal);
        Assert.Equal(Named + "main's merge-rule-generation checkpoint was not posted by the merge rule's status poster\n", run.Summary);
        Assert.Equal("merged=[]\n", File.ReadAllText(outputs));
    }

    // The final read is GitHub's whole answer, creator asked for, judged here and never by a filter: an answer that is not
    // JSON, or lacks main, fails the run as an unreadable main does.
    [Theory]
    [InlineData("abcdefabcdefabcdefabcdefabcdefabcdefabcd SUCCESS 0123")]
    [InlineData("""{"data":{"repository":{"main":null}}}""")]
    [InlineData("""{"data":{"repository":{}}}""")]
    public void The_final_read_asks_for_the_creator_unfiltered_and_an_answer_it_cannot_parse_fails_the_run(string raw)
    {
        var run = Run(mainRaw: raw);

        Assert.Equal((1, "main"), (run.Exit, run.Calls));
        Assert.Contains("main unreadable", run.Log, StringComparison.Ordinal);
        var read = Assert.Single(made, m => m.StartsWith("main ", StringComparison.Ordinal));
        Assert.DoesNotContain("--jq", read, StringComparison.Ordinal);
        Assert.Contains("""main: ref(qualifiedName: "refs/heads/main") { target { oid ... on Commit { status { context(name: "merge-rule-generation") { state description creator { login } } } } } }""", read, StringComparison.Ordinal);
    }

    // The merge is one call, pinned to the head arm-check judged; what a later step needs to carry the checkpoint is handed on.
    [Fact]
    public void The_merge_is_a_squash_pinned_to_the_judged_head_and_its_facts_are_handed_on()
    {
        Assert.Equal(0, Run().Exit);

        var merge = Assert.Single(made, m => m.StartsWith("merge ", StringComparison.Ordinal));
        Assert.Contains($"-f id=PR_x -f head={Head} -f query=mutation($id: ID!, $head: GitObjectID!) {{ mergePullRequest(input: {{pullRequestId: $id, mergeMethod: SQUASH, expectedHeadOid: $head}})", merge, StringComparison.Ordinal);
        Assert.Equal($$"""merged=[{"pr":7,"head":"{{Head}}","main":"{{Main}}","generation":"{{Generation}}","commit":"{{Commit}}"}]""" + $"\npr=7\nhead={Head}\nmain={Main}\ngeneration={Generation}\ncommit={Commit}\n", File.ReadAllText(outputs));
        Assert.Contains(" --paginate ", made[1], StringComparison.Ordinal);
        Assert.Contains("""pullRequests(states: OPEN, baseRefName: "main", first: 50, after: $endCursor,""", made[1], StringComparison.Ordinal);
        Assert.Contains("select(.isCrossRepository | not)", made[1], StringComparison.Ordinal);
        // A landing train's candidate is tested, never merged: its branch is no candidate of the merge step or of landing-plan.
        Assert.Contains(" headRefName ", made[1], StringComparison.Ordinal);
        Assert.Contains("| select(.headRefName | startswith(\"landing/\") | not) |", made[1], StringComparison.Ordinal);
    }

    // A green pull request GitHub won't merge is named in the job summary each run, a conflict or a refusal as a warning; the
    // run still passes, the merge is tried once, and nothing is handed on. UNKNOWN (GitHub still computing) is not named.
    [Theory]
    [InlineData("DIRTY", "", "", "::warning::#7 not merged at " + Head + ": it conflicts with main (DIRTY)\n", "GitHub's merge state is DIRTY")]
    [InlineData("BLOCKED", "", "", "#7 waiting at " + Head + ": BLOCKED\n", "GitHub's merge state is BLOCKED")]
    [InlineData("UNKNOWN", "", "", "#7 waiting at " + Head + ": UNKNOWN\n", null)]
    [InlineData("CLEAN", "GraphQL: Head branch was modified. Review and try the merge again.", "main merge", "::warning::#7 not merged at " + Head + ": GraphQL: Head branch was modified.", "GitHub refused the merge: GraphQL: Head branch was modified. Review and try the merge again.")]
    [InlineData("CLEAN", "HTTP 502: Bad Gateway\nmore", "main merge", "::warning::#7 not merged at " + Head + ": HTTP 502: Bad Gateway\nmore\n", "GitHub refused the merge: HTTP 502: Bad Gateway")]
    public void A_green_pull_request_that_cannot_merge_is_named_each_run_and_never_fails_it(string state, string refusal, string calls, string logged, string? named)
    {
        var run = Run(pr => pr["mergeStateStatus"] = state, failing: refusal.Length > 0 ? "merge" : "", error: refusal);

        Assert.Equal((0, calls), (run.Exit, run.Calls));
        Assert.Contains(logged, run.Log, StringComparison.Ordinal);
        Assert.Equal(named is null ? "" : Named + named + "\n", run.Summary);
        Assert.Equal("merged=[]\n", File.ReadAllText(outputs));
    }

    // A BLOCKED pull request with unresolved review threads says how many: the ruleset requires every thread resolved, and
    // arm-check (which only refuses a P1 thread) still says yes. Resolved threads are not counted; one thread reads singular.
    [Theory]
    [InlineData("true false false", "BLOCKED: 2 unresolved review threads")]
    [InlineData("false", "BLOCKED: 1 unresolved review thread")]
    [InlineData("true", "BLOCKED")]
    public void A_blocked_pull_request_names_its_unresolved_review_threads(string resolved, string why)
    {
        var run = Run(pr =>
        {
            pr["mergeStateStatus"] = "BLOCKED";
            var nodes = new JsonArray([.. resolved.Split(' ').Select(r => (JsonNode)new JsonObject { ["isResolved"] = r == "true",
                ["comments"] = new JsonObject { ["nodes"] = new JsonArray(new JsonObject { ["body"] = "a nit" }) } })]);
            pr["reviewThreads"] = new JsonObject { ["totalCount"] = nodes.Count, ["nodes"] = nodes };
        });

        Assert.Equal((0, ""), (run.Exit, run.Calls));
        Assert.Contains($"#7 waiting at {Head}: {why}\n", run.Log, StringComparison.Ordinal);
        Assert.Equal(Named + "GitHub's merge state is " + why + "\n", run.Summary);
    }

    const string StackRefused = "GraphQL: Pull request #7 is part of a stack and must be merged with the asynchronous merge REST API";
    static readonly string Pending = "0|{\"status\":\"pending\",\"details\":{\"uuid\":\"u1\",\"expected_head_sha\":\"" + Head + "\",\"merge_method\":\"squash\",\"merge_action\":\"direct_merge\"}}";

    // GitHub won't merge a native stack's member synchronously: the merge falls back to merge-async, a squash pinned to the same
    // head, and polls its request until it is merged; its merge commit is handed on as the synchronous merge's is.
    [Fact]
    public void A_stack_member_GitHub_refuses_is_merged_through_merge_async()
    {
        var run = Run(failing: "merge", error: StackRefused, async: """0|{"status":"pending","details":{"uuid":"u1"}}""",
            polls: """{"status":"pending","details":{"uuid":"u1"}} {"status":"merged","details":{"sha":"CCC"}}""".Replace("CCC", Commit));

        Assert.Equal((0, "main merge async asyncpoll asyncpoll"), (run.Exit, run.Calls));
        Assert.EndsWith($"api -X PUT repos/o/r/pulls/7/merge-async -f sha={Head} -f merge_method=squash -f merge_action=direct_merge", made.Single(m => m.StartsWith("async ", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.All(made.Where(m => m.StartsWith("asyncpoll ", StringComparison.Ordinal)), m => Assert.EndsWith("api repos/o/r/pulls/7/merge-async/u1", m, StringComparison.Ordinal));
        Assert.Contains($"#7 merged at {Head} on main {Main} (merge-async", run.Log, StringComparison.Ordinal);
        Assert.StartsWith($$"""merged=[{"pr":7,"head":"{{Head}}","main":"{{Main}}","generation":"{{Generation}}","commit":"{{Commit}}"}]""", File.ReadAllText(outputs), StringComparison.Ordinal);
        Assert.Equal("", run.Summary);
    }

    // A merge-async GitHub refuses, fails, or leaves pending is named like any refusal: the run passes and nothing is handed on.
    [Theory]
    [InlineData("""1|{"status":"failed","details":{"message":"Head sha mismatch"}}""", "", "main merge async", "failed: Head sha mismatch")]
    [InlineData("""0|{"status":"pending","details":{"uuid":"u1"}}""", """{"status":"failed","details":{"message":"conflict"}}""", "main merge async asyncpoll", "failed: conflict")]
    [InlineData("""0|{"status":"pending","details":{"uuid":"u1"}}""", """{"status":"enqueued","details":{}}""", "main merge async asyncpoll", "enqueued")]
    public void A_merge_async_that_does_not_merge_is_named_and_never_fails_the_run(string async, string polls, string calls, string why)
    {
        var run = Run(failing: "merge", error: StackRefused, async: async, polls: polls);

        Assert.Equal((0, calls), (run.Exit, run.Calls));
        Assert.Equal(Named + "GitHub refused the merge: merge-async after a stack refusal: " + why + "\n", run.Summary);
        Assert.Equal("merged=[]\n", File.ReadAllText(outputs));
    }

    // An "already merged" that doesn't prove the head is refused, never polled or handed on; the run goes on.
    [Fact]
    public void A_merged_answer_that_names_no_head_is_refused_unpolled()
    {
        var run = Run(failing: "merge", error: StackRefused, async: """0|{"status":"merged","details":{"sha":"CCC"}}""".Replace("CCC", Commit));

        Assert.Equal(0, run.Exit);
        Assert.DoesNotContain(made, m => m.StartsWith("asyncpoll ", StringComparison.Ordinal));
        Assert.Contains("merge-async after a stack refusal: a request that names no head", run.Summary, StringComparison.Ordinal);
        Assert.Equal("merged=[]\n", File.ReadAllText(outputs));
    }

    // A 409's pending request is adopted only if it is this merge: the judged head, a squash, a direct merge. One that is not,
    // or a PUT answer that can't be read, may yet merge: never polled, it stops the run with the fence kept and admits no other.
    [Theory]
    [InlineData("""1|{"status":"pending","details":{"uuid":"u2","expected_head_sha":"HHH","merge_method":"squash","merge_action":"direct_merge"}}""", "u2 (a request for another head")]
    [InlineData("""1|{"status":"pending","details":{"uuid":"u2","expected_head_sha":"JJJ","merge_method":"merge","merge_action":"direct_merge"}}""", "u2 (a request for another method")]
    [InlineData("""1|{"status":"pending","details":{"uuid":"u2"}}""", "u2 (a request that names no head")]
    [InlineData("1|", "unknown (its PUT answer could not be read: exit 1)")]
    [InlineData("0|not-json", "unknown (its PUT answer could not be read: not-json)")]
    public void A_409_not_adopted_or_an_unread_put_stops_the_run_and_admits_no_other(string async, string request)
    {
        var run = Run(failing: "merge", error: StackRefused, list: "7\n8\n",
            async: async.Replace("HHH", new string('9', 40)).Replace("JJJ", Head));

        Assert.Equal(1, run.Exit);
        Assert.DoesNotContain(made, m => m.StartsWith("asyncpoll ", StringComparison.Ordinal));
        Assert.Equal(1, made.Count(m => m.StartsWith("merge ", StringComparison.Ordinal)));
        Assert.Contains("::error::#7 not merged at " + Head + ": merge in flight, request " + request, run.Log, StringComparison.Ordinal);
        Assert.Contains("merge in flight, request " + request, run.Summary, StringComparison.Ordinal);
        Assert.Equal("merged=[]\n", File.ReadAllText(outputs));
    }

    // A request still pending after its polls, or one that can't be read, may yet merge: the run stops there, failing, with the
    // request named; no later candidate is merged (its main could move under it) and nothing is handed on.
    [Theory]
    [InlineData("""{"status":"pending","details":{"uuid":"u1"}}""", "", MergeStepCommand.AsyncPolls)]
    [InlineData("""not-json""", "", 1)]
    [InlineData("""{"status":"pending","details":{"uuid":"u1"}}""", "asyncpoll", 1)]
    public void A_merge_async_left_in_flight_stops_the_run_and_admits_no_other(string polls, string failing, int count)
    {
        var run = Run(failing: "merge " + failing, error: StackRefused, list: "7\n8\n", async: Pending, polls: polls);

        Assert.Equal(1, run.Exit);
        Assert.Equal(count, made.Count(m => m.StartsWith("asyncpoll ", StringComparison.Ordinal)));
        Assert.Contains("::error::#7 not merged at " + Head + ": merge in flight, request u1", run.Log, StringComparison.Ordinal);
        Assert.Equal(1, made.Count(m => m.StartsWith("merge ", StringComparison.Ordinal)));
        Assert.Contains("merge in flight, request u1", run.Summary, StringComparison.Ordinal);
        Assert.Equal("merged=[]\n", File.ReadAllText(outputs));
    }

    // What can't be read or undone fails the run and merges nothing: a disarm GitHub refuses (auto-merge could still merge on
    // a stale success), main unreadable, a snapshot or list that fails, a budget that can't be read. A spent budget reads nothing.
    [Theory]
    [InlineData("disable", true, 5000, 1, "disable", 4)]
    [InlineData("main", false, 5000, 1, "main", 4)]
    [InlineData("snapshot", false, 5000, 1, "", 3)]
    [InlineData("list", false, 5000, 1, "", 2)]
    [InlineData("budget", false, 5000, 1, "", 1)]
    [InlineData("", false, MergeStepCommand.MinRate - 1, 0, "", 1)]
    [InlineData("", false, MergeStepCommand.MinRate, 0, "main merge", 5)]
    public void A_failed_read_or_disarm_fails_the_run_and_a_spent_budget_reads_nothing(string failing, bool armed, int points, int exit, string calls, int asked)
    {
        var run = Run(pr => pr["autoMergeRequest"] = armed ? new JsonObject() : null, failing: failing, points: points);

        Assert.Equal((exit, calls), (run.Exit, run.Calls));
        Assert.Equal(asked, made.Count);
    }

    // Only pull requests into main are listed, and arm-check refuses any other base; a rename's previous path comes from REST
    // before arm-check judges it, which refuses a rename without one.
    [Theory]
    [InlineData("base", "", 0, "marks comment")]
    [InlineData("renamed", "", 0, "files main merge")]
    [InlineData("renamed", "files", 1, "files")]
    public void A_base_other_than_main_never_merges_and_a_rename_is_judged_with_its_previous_path(string change, string failing, int exit, string calls)
    {
        var run = Run(pr => { if (change == "base") pr["baseRefName"] = "lane/layer-1"; else pr["files"]!["nodes"]![0]!["changeType"] = "RENAMED"; }, failing: failing);

        Assert.Equal((exit, calls), (run.Exit, run.Calls));
    }

    // #10089 slice 2: a candidate arm-check refuses (not only as stale; the refresh tells those) is told why on the pull
    // request once a head: one bot comment with a head marker, edited when the reasons at that head change and left alone
    // when they don't. Nothing is posted when the earlier comments can't be read; a failed post is a warning, not a failed run.
    const string Refusal = "<!-- merge-step-refusal head=" + Head + " -->";
    const string Told = "The merge step did not merge this pull request at " + Head + ": arm-check refused it.\n\n```text\nhold label 'hold'\n```\n\n"
        + "Nothing more is posted for this head; this comment is edited if the reasons change. " + Refusal;

    static string Posted(string call) => call[(call.IndexOf(" -f body=", StringComparison.Ordinal) + 9)..];

    // #10451 (a): the refusal is named in the job summary every run too, told already or not, posted or not: P0s #10424 and
    // #10408 were refused for 30 minutes with the reason only on the pull requests (Dec 28).
    const string RefusedLine = "- #7 was not merged at " + Head + ": arm-check refused it: `hold label 'hold'`\n";

    [Fact]
    public void A_refusals_summary_line_quotes_each_reason_in_a_code_span_it_cannot_close()
    {
        Assert.Equal("arm-check refused it: `hold label 'hold'''@someone'`; `second`",
            MergeStepCommand.Refused("warning: ignored\narm: no reason=hold label 'hold```@someone'\narm: no reason=second"));
    }

    [Fact]
    public void A_refused_candidate_is_told_why_once_a_head()
    {
        var run = Run(Hold);

        Assert.Equal((0, "marks comment", RefusedLine), (run.Exit, run.Calls, run.Summary));
        var read = made.Single(m => m.StartsWith("marks ", StringComparison.Ordinal));
        Assert.Contains("repos/o/r/issues/7/comments?per_page=100", read, StringComparison.Ordinal);
        Assert.Contains($".user.type == \"Bot\" and (.body | contains(\"{Refusal}\"))) | {{id, body}}", read, StringComparison.Ordinal);
        var post = made.Single(m => m.StartsWith("comment ", StringComparison.Ordinal));
        Assert.StartsWith("comment api repos/o/r/issues/7/comments -f body=", post, StringComparison.Ordinal);
        Assert.Equal(Told, Posted(post));
        Assert.Contains($"#7 told why it was not merged at {Head}\n", run.Log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "marks", "#7 was already told why it was not merged at " + Head + "\n")]
    [InlineData(false, "marks comment", "#7 told why it was not merged at " + Head + " (its comment edited)\n")]
    public void A_rerun_at_the_same_head_leaves_or_edits_its_one_comment(bool same, string calls, string logged)
    {
        var earlier = new JsonObject { ["id"] = 42, ["body"] = same ? Told : Told.Replace("hold label", "an older reason", StringComparison.Ordinal) }.ToJsonString();
        var run = Run(Hold, marks: earlier + "\n");

        Assert.Equal((0, calls, RefusedLine), (run.Exit, run.Calls, run.Summary));
        Assert.Contains(logged, run.Log, StringComparison.Ordinal);
        if (!same)
        {
            var edit = made.Single(m => m.StartsWith("comment ", StringComparison.Ordinal));
            Assert.StartsWith("comment api -X PATCH repos/o/r/issues/comments/42 -f body=", edit, StringComparison.Ordinal);
            Assert.Equal(Told, Posted(edit));
        }
    }

    [Theory]
    [InlineData("marks", "", "marks", "its earlier comments could not be read")]
    [InlineData("", "not json\n", "marks", "its earlier comments could not be read")]
    [InlineData("comment", "", "marks comment", "the comment could not be posted")]
    public void A_refusal_comment_GitHub_refuses_is_a_warning_not_a_failed_run(string failing, string marks, string calls, string why)
    {
        var run = Run(Hold, failing: failing, marks: marks);

        Assert.Equal((0, calls, RefusedLine), (run.Exit, run.Calls, run.Summary));
        Assert.Contains($"::warning::#7 not told why it was not merged at {Head}: {why}\n", run.Log, StringComparison.Ordinal);
    }

    // A reason is quoted in a fenced block it can't close, so nothing it says is rendered or mentions anyone.
    [Fact]
    public void A_reason_cannot_close_its_fence()
    {
        var body = MergeStepCommand.Told(Head, "warning: ignored\narm: no reason=hold label 'hold```@someone'\narm: no reason=second");

        Assert.Equal(2, Regex.Matches(body, "```").Count);
        Assert.Contains("```text\nhold label 'hold'''@someone'\nsecond\n```", body, StringComparison.Ordinal);
    }

    // D6 refresh: a pull request refused only for a stale tested base (enforcement on), its CI done and older than the bound.
    static void Stale(JsonNode pr)
    {
        pr["headRefName"] = "feature";
        pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!["nodes"]![0]!["workflowRun"]!["createdAt"] = DateTimeOffset.UtcNow.AddHours(-29.5).ToString("o");
        var rule = pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] == "merge-rule")!;
        rule["state"] = "FAILURE"; rule["description"] = "Stale: tested base 30.0 h old (max 24 h)";
    }

    static Dictionary<string, string> Fresh(string? refresh = "on", string? max = null)
    {
        var vars = new Dictionary<string, string> { ["FRESHNESS_RULE"] = "on" };
        if (refresh is not null) vars["FRESHNESS_REFRESH"] = refresh;
        if (max is not null) vars["FRESHNESS_REFRESH_MAX"] = max;
        return vars;
    }

    const string Reason = "tested base 29.5 h old (over 24 h)";

    // #10451 (a), every refusal: a stale-only one is named in the summary too, refreshed or not (Copilot on #10492: one not
    // refreshed, off, at the limit or a stack base, was in the log only). It is still not told on the pull request.
    const string StaleRefused = "- #7 was not merged at " + Head + ": arm-check refused it: `stale head=" + Head + " ";

    static void StaleSummary(string summary, string after = "")
    {
        Assert.StartsWith(StaleRefused, summary, StringComparison.Ordinal);
        Assert.Equal(after, summary[(summary.IndexOf('\n', StringComparison.Ordinal) + 1)..]);
    }

    // Closed and reopened so CI runs again on today's main, with one comment and one summary line; off, it only says so.
    [Fact]
    public void A_stale_only_pull_request_is_closed_reopened_and_told_once()
    {
        var run = Run(Stale, vars: Fresh());

        Assert.Equal((0, "stack marks stack close reopen comment"), (run.Exit, run.Calls));
        Assert.Contains($"#7 refreshed at {Head}: {Reason}\n", run.Log, StringComparison.Ordinal);
        StaleSummary(run.Summary, $"- #7 refreshed at {Head}: {Reason}\n");
        Assert.Contains(made, m => m.StartsWith("close ", StringComparison.Ordinal) && m.Contains("-X PATCH repos/o/r/pulls/7 ", StringComparison.Ordinal));
        Assert.Contains(made, m => m.StartsWith("stack ", StringComparison.Ordinal) && m.Contains("head=feature", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("shadow")]
    public void With_refresh_off_it_only_says_what_it_would_refresh(string? refresh)
    {
        var run = Run(Stale, vars: Fresh(refresh));

        Assert.Equal((0, "stack marks"), (run.Exit, run.Calls));
        StaleSummary(run.Summary);
        Assert.Contains($"#7 would refresh at {Head}: {Reason} (FRESHNESS_REFRESH is off)\n", run.Log, StringComparison.Ordinal);
    }

    // Anything that is not the stale-only line, or a guard that fails or can't be read, is no refresh.
    // arm-check refuses running, unlisted and other-head itself; Refresh's own guards for them are defense in depth.
    [Theory]
    [InlineData("fresh", "0\n", "marks comment", "")]
    [InlineData("rule-off", "0\n", "marks comment", "")]
    [InlineData("stack-base", "1\n", "stack", "it is the base of another open pull request")]
    [InlineData("stack-unreadable", "x", "stack", "whether it is a stack base is unreadable")]
    [InlineData("no-branch", "0\n", "", "whether it is a stack base is unreadable")]
    [InlineData("running", "0\n", "marks comment", "")]
    [InlineData("unlisted", "0\n", "marks comment", "")]
    [InlineData("other-head", "0\n", "marks comment", "")]
    [InlineData("dirty", "0\n", "", "it conflicts with main (DIRTY)")]
    public void It_refreshes_nothing_it_cannot_show_is_safe(string shape, string stack, string calls, string why)
    {
        var vars = Fresh();
        if (shape == "rule-off") vars.Remove("FRESHNESS_RULE");
        var run = Run(pr =>
        {
            if (shape != "fresh") Stale(pr);
            var suites = pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!;
            if (shape == "no-branch") pr["headRefName"] = null;
            if (shape == "running") suites["nodes"]!.AsArray().Add(JsonNode.Parse("""{"workflowRun":{"databaseId":10,"event":"pull_request","workflow":{"name":"CI"}},"status":"QUEUED","checkRuns":{"totalCount":0,"nodes":[]}}"""));
            if (shape is "running" or "unlisted") suites["totalCount"] = 2;
            if (shape == "other-head") pr["headRefOid"] = Main;
            if (shape == "dirty") pr["mergeStateStatus"] = "DIRTY";
        }, vars: vars, stack: stack);

        Assert.Equal((0, calls), (run.Exit, run.Calls));
        // Every refusal is named in the summary (#10451): one told on the pull request, and a stale-only one that is not.
        if (calls.StartsWith("marks", StringComparison.Ordinal)) Assert.StartsWith($"- #7 was not merged at {(shape == "other-head" ? Main : Head)}: arm-check refused it: `", run.Summary, StringComparison.Ordinal);
        else StaleSummary(run.Summary);
        Assert.DoesNotContain("#7 refreshed at", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("would refresh", run.Log, StringComparison.Ordinal);
        if (why.Length > 0) Assert.Contains($"#7 not refreshed at {Head}: {why}\n", run.Log, StringComparison.Ordinal);
    }

    // At most FRESHNESS_REFRESH_MAX a run (default 2); a value that is not a count refreshes none.
    [Theory]
    [InlineData(null, 2)]
    [InlineData("1", 1)]
    [InlineData("0", 0)]
    [InlineData("two", 0)]
    public void It_refreshes_at_most_its_limit_a_run(string? max, int count)
    {
        var run = Run(Stale, vars: Fresh(max: max), list: "7\n8\n9\n");

        Assert.Equal(count, made.Count(m => m.StartsWith("reopen ", StringComparison.Ordinal)));
        Assert.Equal(3 - count, Regex.Matches(run.Log, "not refreshed at [0-9a-f]+: this run has refreshed its limit of ").Count);
        Assert.Equal(0, run.Exit);
    }

    // Not closed is a failed run; closed and not reopened is an error and a summary line naming it; an unposted comment is a warning.
    [Theory]
    [InlineData("close", 1, "stack marks stack close reopen", "::warning::#7 not refreshed at " + Head + ": GitHub did not confirm the close, so it was reopened in case\n", "")]
    [InlineData("close reopen", 1, "stack marks stack close reopen", "::error::#7 may have been closed to refresh its CI and could not be reopened: reopen it by hand\n",
        "- #7 may have been closed to refresh its CI at " + Head + " and could NOT be reopened: reopen it by hand\n")]
    [InlineData("reopen", 1, "stack marks stack close reopen", "::error::#7 was closed to refresh its CI and could not be reopened: reopen it by hand\n",
        "- #7 was closed to refresh its CI at " + Head + " and could NOT be reopened: reopen it by hand\n")]
    [InlineData("comment", 0, "stack marks stack close reopen comment", "::warning::#7 refreshed, but its comment could not be posted\n", "- #7 refreshed at " + Head + ": " + Reason + "\n")]
    public void A_refresh_GitHub_refuses_is_named(string failing, int exit, string calls, string logged, string summarised)
    {
        var run = Run(Stale, failing: failing, vars: Fresh());

        Assert.Equal((exit, calls), (run.Exit, run.Calls));
        StaleSummary(run.Summary, summarised);
        Assert.Contains(logged, run.Log, StringComparison.Ordinal);
    }

    // Review, Dec 19: a reopen that starts no CI run leaves the old suites stale, so the next run would close and reopen it
    // again. Once a head a freshness window: a bot's marker for this head younger than the bound is no refresh, and a marker
    // that can't be read is none either. The marker is in the comment posted after the reopen, and only a bot's counts.
    [Theory]
    [InlineData(-3.0, "", "it was refreshed at this head 3.0 h ago (once a head every 24 h)")]
    [InlineData(-30.0, "", "")]
    [InlineData(0, "marks", "whether it was refreshed at this head is unreadable")]
    [InlineData(1, "", "whether it was refreshed at this head is unreadable")]
    public void A_head_is_refreshed_at_most_once_a_freshness_window(double hours, string failing, string why)
    {
        var marks = hours == 1 ? "yesterday\n" : DateTimeOffset.UtcNow.AddHours(hours).ToString("o") + "\n";
        var run = Run(Stale, vars: Fresh(), failing: failing, marks: marks);

        Assert.Equal(0, run.Exit);
        Assert.Equal(why.Length == 0, made.Any(m => m.StartsWith("close ", StringComparison.Ordinal)));
        if (why.Length > 0) Assert.Contains($"#7 not refreshed at {Head}: {why}\n", run.Log, StringComparison.Ordinal);
        var read = made.Single(m => m.StartsWith("marks ", StringComparison.Ordinal));
        Assert.Contains("repos/o/r/issues/7/comments?per_page=100", read, StringComparison.Ordinal);
        Assert.Contains($".user.type == \"Bot\" and (.body | contains(\"<!-- merge-step-refresh head={Head} -->\"))", read, StringComparison.Ordinal);
        if (why.Length == 0)
            Assert.EndsWith($"Nothing is needed from you. <!-- merge-step-refresh head={Head} -->", made.Single(m => m.StartsWith("comment ", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    // Review, Dec 19 (Engineering): a cancelled run starts no close, judges no further pull request, and reopens one it closed;
    // a run whose reopen fails closes nothing more.
    [Theory]
    [InlineData("budget", "", 0, "::warning::merge-step: the run was cancelled; #7 and any after it were not judged\n")]
    [InlineData("marks", "stack marks stack", 0, "#7 not refreshed at " + Head + ": the run was cancelled (read again just before closing)\n")]
    [InlineData("close", "stack marks stack close reopen comment", 1, "::warning::merge-step: the run was cancelled; #8 and any after it were not judged\n")]
    public void A_cancelled_run_starts_no_close_and_finishes_one_it_began(string cancelOn, string calls, int reopens, string logged)
    {
        var run = Run(Stale, vars: Fresh(), list: "7\n8\n", cancelOn: cancelOn);

        Assert.Equal((0, calls, reopens), (run.Exit, run.Calls, made.Count(m => m.StartsWith("reopen ", StringComparison.Ordinal))));
        Assert.Contains(logged, run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain(made, m => m.Contains("number=8", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("reopen")]
    [InlineData("close reopen")]
    public void A_run_whose_reopen_fails_closes_nothing_more(string failing)
    {
        var run = Run(Stale, vars: Fresh(), list: "7\n8\n", failing: failing);

        Assert.Equal((1, 1), (run.Exit, made.Count(m => m.StartsWith("close ", StringComparison.Ordinal))));
        Assert.Contains($"#8 not refreshed at {Head}: this run closed a pull request it could not reopen\n", run.Log, StringComparison.Ordinal);
    }

    // Review, Dec 18 (Q2 P2, Q2 R4b P2): the pull request is read and judged again just before the close; a push, a CI run,
    // a close, a hold, a failed receipt or a new stack on it since the snapshot, or a read that fails, is no refresh.
    // GitHub's close takes no expected head, so that read is the last guard.
    [Theory]
    [InlineData("pushed", "its head is not the one judged")]
    [InlineData("ci-again", "its CI is queued or running")]
    [InlineData("closed", "it is no longer open")]
    [InlineData("drafted", "it is a draft")]
    [InlineData("unreadable", "it could not be read again")]
    [InlineData("held", "arm-check no longer refuses it only as stale (arm: no reason=")]
    [InlineData("review-failed", "arm-check no longer refuses it only as stale (arm: no reason=")]
    [InlineData("stacked", "it is the base of another open pull request")]
    [InlineData("conflicted", "it conflicts with main (DIRTY)")]
    public void A_pull_request_that_changed_since_the_snapshot_is_not_closed(string shape, string why)
    {
        var run = Run(Stale, vars: Fresh(), stack: shape == "stacked" ? "0\n|1\n" : "0\n", reread: root =>
        {
            if (shape == "unreadable") return "x";
            var pr = root["data"]!["repository"]!["pullRequest"]!;
            var suites = pr["commits"]!["nodes"]![0]!["commit"]!["checkSuites"]!;
            if (shape == "pushed") pr["headRefOid"] = Main;
            if (shape == "ci-again") suites["nodes"]![0]!["status"] = "IN_PROGRESS";
            if (shape == "closed") pr["state"] = "CLOSED";
            if (shape == "drafted") pr["isDraft"] = true;
            if (shape == "conflicted") pr["mergeStateStatus"] = "DIRTY";
            if (shape == "held") pr["labels"] = JsonNode.Parse("""{"totalCount":1,"nodes":[{"name":"hold"}]}""");
            if (shape == "review-failed")
                pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] != "merge-rule")!["state"] = "FAILURE";
            return root.ToJsonString();
        });

        Assert.Equal((0, shape == "stacked" ? "stack marks stack" : "stack marks"), (run.Exit, run.Calls));
        StaleSummary(run.Summary);
        Assert.Equal(2, made.Count(m => m.StartsWith("snapshot ", StringComparison.Ordinal)));
        Assert.Contains($"#7 not refreshed at {Head}: {why}", run.Log, StringComparison.Ordinal);
        Assert.Contains(" (read again just before closing)\n", run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain(made, m => m.StartsWith("close ", StringComparison.Ordinal));
    }

    // Late carry (Eng Lead, Dec 18): a checkpoint the status poster posted can still name a generation main has left (a late
    // G1 success over G2). Just before the merge, main's evidence is hashed again; any other generation is "superseded" and
    // not merged, and a recompute that can't be read fails the run without a merge. It is asked once, after the final read.
    [Theory]
    [InlineData("fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210", 0, "#7 not merged at " + Head + ": superseded: main's evidence now hashes to generation fedcba9876543210, not the checkpoint's 0123456789abcdef\n")]
    [InlineData("", 1, "::warning::#7 not merged at " + Head + ": main's generation could not be recomputed\n")]
    public void A_checkpoint_mains_recomputed_evidence_no_longer_hashes_to_never_merges(string recomputed, int exit, string logged)
    {
        var run = Run(recomputed: recomputed);

        Assert.Equal((exit, "main", 1), (run.Exit, run.Calls, recomputes));
        Assert.Contains(logged, run.Log, StringComparison.Ordinal);
        Assert.Equal("merged=[]\n", File.ReadAllText(outputs));
        var merged = Run();
        Assert.Equal((0, "main merge", 2), (merged.Exit, merged.Calls, recomputes));
    }

    // Fable's handover, "Recomputation": the recompute reads main with the merge job's own GITHUB_TOKEN (MERGE_STEP_READ_TOKEN),
    // never GH_TOKEN, the App's; with no read token it reads nothing and nothing merges.
    [Fact]
    public void The_recompute_reads_only_with_the_jobs_own_token()
    {
        var tokens = new List<string?>();
        (int, string, string) Exec(IReadOnlyList<string> args, string? token) { tokens.Add(token); return (1, "", "HTTP 404: Not Found"); }
        string? Variable(string name) => name switch { "MERGE_STEP_READ_TOKEN" => "job-token", "GH_TOKEN" => "app-token", _ => null };
        using var log = new StringWriter();

        Assert.Null(MergeStepCommand.Recompute(Root, "o/r", log, Variable, Exec));
        Assert.NotEmpty(tokens);
        Assert.All(tokens, token => Assert.Equal("job-token", token));
        tokens.Clear();
        Assert.Null(MergeStepCommand.Recompute(Root, "o/r", log, name => name == "GH_TOKEN" ? "app-token" : null, Exec));
        Assert.Empty(tokens);
        Assert.Contains("MERGE_STEP_READ_TOKEN is not set", log.ToString(), StringComparison.Ordinal);
    }
}
