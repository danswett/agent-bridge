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
        string error = "GraphQL: refused", string? snapshotMain = Main, int points = 5000, string list = "7\n", string? poster = Poster, string? mainRaw = null, string recomputed = Generation)
    {
        var pr = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "tests", "AgentBridge.Quality.Tests", "Fixtures", "arm-check-clear.json")))!;
        pr["id"] = "PR_x"; pr["mergeStateStatus"] = "CLEAN"; pr["autoMergeRequest"] = null;
        pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] == "merge-rule")!["targetUrl"] = "https://run/1?generation=" + Generation[..16];
        change?.Invoke(pr);
        var checkpoint = new JsonObject { ["state"] = "SUCCESS", ["description"] = Generation, ["creator"] = new JsonObject { ["login"] = Poster } };
        var snapshot = new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["pullRequest"] = pr,
            ["main"] = new JsonObject { ["target"] = new JsonObject { ["oid"] = snapshotMain, ["status"] = new JsonObject { ["context"] = checkpoint } } } } } }.ToJsonString();
        (int, string, string) Gh(IReadOnlyList<string> args)
        {
            var all = string.Join(' ', args);
            var kind = all.Contains("rate_limit") ? "budget" : all.Contains("pullRequests(states: OPEN") ? "list" : all.Contains("query=@") ? "snapshot" : all.Contains("/files?") ? "files"
                : all.Contains("mergePullRequest(") ? "merge" : all.Contains("disablePullRequestAutoMerge") ? "disable" : all.Contains("refs/heads/main") ? "main" : "other";
            made.Add(kind + " " + all);
            if (failing.Split(' ').Contains(kind)) return (1, "", error);
            return (0, kind switch { "budget" => $"{points}\n", "list" => list, "snapshot" => snapshot, "main" => (mainRaw ?? MainNow(mainNow, poster)) + "\n", "merge" => Commit + "\n",
                "files" => """{"src/AgentBridge.Fleet/Launch.cs":"src/AgentBridge.Fleet/Old.cs"}""" + "\n", _ => "" }, "");
        }
        made.Clear();
        File.WriteAllText(summary, "");
        File.WriteAllText(outputs, "");
        using var log = new StringWriter();
        var exit = MergeStepCommand.Run(["--repository", "o/r", "--repo", Root, "--summary", summary, "--output", outputs], log, Gh,
            (dir, repository) => { Assert.Equal((Root, "o/r"), (dir, repository)); recomputes++; return recomputed.Length == 0 ? null : recomputed; });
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
    [InlineData(false, "CLEAN", false, Judged, "", 0, "#7 arm: no reason=hold label 'hold'\n")]
    [InlineData(true, "CLEAN", false, Judged, "disable", 0, "disarmed")]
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
    [InlineData("base", "", 0, "")]
    [InlineData("renamed", "", 0, "files main merge")]
    [InlineData("renamed", "files", 1, "files")]
    public void A_base_other_than_main_never_merges_and_a_rename_is_judged_with_its_previous_path(string change, string failing, int exit, string calls)
    {
        var run = Run(pr => { if (change == "base") pr["baseRefName"] = "lane/layer-1"; else pr["files"]!["nodes"]![0]!["changeType"] = "RENAMED"; }, failing: failing);

        Assert.Equal((exit, calls), (run.Exit, run.Calls));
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
