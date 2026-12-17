using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// merge-step (barrier slice 4): auto-arm.yml's merge step, ported with its rules for a job that runs no repository code.
// Each run here is one candidate, #7, judged by the real arm-check on its clear fixture, against a gh that answers offline.
public sealed class MergeStepTests : IDisposable
{
    const string Head = "1111111111111111111111111111111111111111", Main = "abcdefabcdefabcdefabcdefabcdefabcdefabcd", Commit = "cccccccccccccccccccccccccccccccccccccccc";
    const string Generation = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", Judged = Main + " SUCCESS " + Generation;
    const string Named = "- #7 is green by the merge rule but was not merged at " + Head + ": ";
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    readonly string summary = Path.GetTempFileName(), outputs = Path.GetTempFileName();
    readonly List<string> made = [], carries = [];

    public void Dispose() { File.Delete(summary); File.Delete(outputs); }

    // Calls names what gh was asked after the budget, the list and the snapshot; a kind in failing is refused with error.
    (int Exit, string Calls, string Log, string Summary) Run(Action<JsonNode>? change = null, string mainNow = Judged, string failing = "",
        string error = "GraphQL: refused", string? snapshotMain = Main, int points = 5000, string list = "7\n", Func<IReadOnlyList<string>, int>? carry = null,
        string previous = "src/AgentBridge.Fleet/Old.cs")
    {
        var pr = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "tests", "AgentBridge.Quality.Tests", "Fixtures", "arm-check-clear.json")))!;
        pr["id"] = "PR_x"; pr["mergeStateStatus"] = "CLEAN"; pr["autoMergeRequest"] = null;
        pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] == "merge-rule")!["targetUrl"] = "https://run/1?generation=" + Generation[..16];
        change?.Invoke(pr);
        var checkpoint = new JsonObject { ["state"] = "SUCCESS", ["description"] = Generation, ["creator"] = new JsonObject { ["login"] = "agent-bridge-merge-rule" } };
        var snapshot = new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["pullRequest"] = pr,
            ["main"] = new JsonObject { ["target"] = new JsonObject { ["oid"] = snapshotMain, ["status"] = new JsonObject { ["context"] = checkpoint } } } } } }.ToJsonString();
        (int, string, string) Gh(IReadOnlyList<string> args)
        {
            var all = string.Join(' ', args);
            var kind = all.Contains("rate_limit") ? "budget" : all.Contains("pullRequests(states: OPEN") ? "list" : all.Contains("query=@") ? "snapshot" : all.Contains("/files?") ? "files"
                : all.Contains("mergePullRequest(") ? "merge" : all.Contains("disablePullRequestAutoMerge") ? "disable" : all.Contains("refs/heads/main") ? "main" : "other";
            made.Add(kind + " " + all);
            if (failing.Split(' ').Contains(kind)) return (1, "", error);
            return (0, kind switch { "budget" => $"{points}\n", "list" => list, "snapshot" => snapshot, "main" => mainNow + "\n", "merge" => Commit + "\n",
                "files" => $$"""{"src/AgentBridge.Fleet/Launch.cs":"{{previous}}"}""" + "\n", _ => "" }, "");
        }
        made.Clear();
        carries.Clear();
        File.WriteAllText(summary, "");
        File.WriteAllText(outputs, "");
        using var log = new StringWriter();
        var exit = MergeStepCommand.Run(["--repository", "o/r", "--repo", Root, "--summary", summary, "--output", outputs, "--target-url", "https://run/9"], log, Gh,
            carry is null ? null : (args, _) => { carries.Add(string.Join(' ', args)); return carry(args); });
        Assert.DoesNotContain(made, m => m.StartsWith("other", StringComparison.Ordinal) || m.Contains("enablePullRequestAutoMerge", StringComparison.Ordinal));
        return (exit, string.Join(' ', made.Select(m => m.Split(' ')[0]).Where(k => k is not ("budget" or "list" or "snapshot"))), log.ToString().ReplaceLineEndings("\n"), File.ReadAllText(summary));
    }

    // S-A (Engineering, Dec 17: "S-A carries under conditions 2 to 5 ..."). After its own merge the run asks merge-rule to carry main's
    // generation to the merge commit, naming M, the pull request and the generation, and only then goes on, for at most 5 merges.
    [Theory]
    [InlineData("7\n8\n9\n", 0, 3, 3)]
    [InlineData("7\n8\n9\n", 1, 1, 1)]
    [InlineData("1\n2\n3\n4\n5\n6\n7\n", 0, MergeStepCommand.MaxMerges, MergeStepCommand.MaxMerges)]
    public void After_its_own_merge_it_carries_the_generation_and_goes_on_and_stops_at_a_refused_carry_or_five_merges(string list, int carry, int merges, int snapshots)
    {
        var run = Run(list: list, carry: _ => carry);

        Assert.Equal((0, string.Join(' ', Enumerable.Repeat("main merge", merges)), snapshots), (run.Exit, run.Calls, made.Count(m => m.StartsWith("snapshot ", StringComparison.Ordinal))));
        Assert.Equal(merges, carries.Count);
        Assert.Equal($"--sha {Commit} --carry {Main},{list[..1]},{Generation} --post --slug o/r --target-url https://run/9", carries[0]);
        Assert.Equal(merges, Regex.Matches(File.ReadAllText(outputs), carry == 0 ? @"""carried"":true" : @"""carried"":false").Count);
        Assert.Equal(snapshots < list.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, run.Log.Contains($"merge-step: stopping after {merges} merge(s)", StringComparison.Ordinal));
    }

    // Condition 2: "The PR touched no rule input: quality/**, tools/AgentBridge.Quality/**, .github/**, and also any file merge-rule.yml or
    // the required-jobs plan reads." Such a merge is never carried, nor one this run did not make or merge-rule could not answer for.
    [Theory]
    [InlineData("quality/merge-rule.yml", "", "", "main merge", "it touched a rule input (quality/merge-rule.yml)")]
    [InlineData("tools/AgentBridge.Quality/MergeRule.cs", "", "", "main merge", "it touched a rule input (tools/AgentBridge.Quality/MergeRule.cs)")]
    [InlineData(".github/workflows/ci.yml", "", "", "main merge", "it touched a rule input (.github/workflows/ci.yml)")]
    [InlineData(".gitattributes", "", "", "main merge", "it touched a rule input (.gitattributes)")]
    [InlineData("src/AgentBridge.Fleet/Launch.cs", "global.json", "", "files main merge", "it touched a rule input (global.json)")]
    [InlineData("src/AgentBridge.Fleet/Launch.cs", "", "merge", "main merge main merge", "")]
    [InlineData("src/AgentBridge.Fleet/Launch.cs", "", "throws", "main merge", "::warning::#7 not carried: gh: HTTP 502")]
    public void A_merge_that_touched_a_rule_input_or_was_not_this_runs_is_never_carried_and_the_run_merges_no_more(string path, string renamedFrom, string failing, string calls, string logged)
    {
        var run = Run(pr =>
        {
            pr["files"]!["nodes"]![0]!["path"] = path;
            if (renamedFrom.Length > 0) pr["files"]!["nodes"]![0]!["changeType"] = "RENAMED";
        }, failing: failing, list: "7\n8\n", previous: renamedFrom, carry: _ => failing == "throws" ? throw new InvalidOperationException("gh: HTTP 502") : 0);

        Assert.Equal((0, calls, failing == "throws" ? 1 : 0), (run.Exit, run.Calls, carries.Count));
        Assert.Contains(logged, run.Log, StringComparison.Ordinal);
        Assert.DoesNotContain(@"""carried"":true", File.ReadAllText(outputs), StringComparison.Ordinal);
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

    // The merge is one call, pinned to the head arm-check judged; what a later step needs to carry the checkpoint is handed on.
    [Fact]
    public void The_merge_is_a_squash_pinned_to_the_judged_head_and_its_facts_are_handed_on()
    {
        Assert.Equal(0, Run().Exit);

        var merge = Assert.Single(made, m => m.StartsWith("merge ", StringComparison.Ordinal));
        Assert.Contains($"-f id=PR_x -f head={Head} -f query=mutation($id: ID!, $head: GitObjectID!) {{ mergePullRequest(input: {{pullRequestId: $id, mergeMethod: SQUASH, expectedHeadOid: $head}})", merge, StringComparison.Ordinal);
        Assert.Equal($$"""merged=[{"pr":7,"head":"{{Head}}","main":"{{Main}}","generation":"{{Generation}}","commit":"{{Commit}}","carried":false}]""" + "\n", File.ReadAllText(outputs));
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
}
