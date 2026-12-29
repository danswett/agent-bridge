using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

// landing-plan (docs/design/landing-train.md, slice T2): the batch a landing train would take. Candidates are judged by the
// real arm-check on its clear fixture, through merge-step's snapshot read, against a gh that answers offline.
public sealed class LandingPlanTests : IDisposable
{
    const string Head = "1111111111111111111111111111111111111111", Main = "abcdefabcdefabcdefabcdefabcdefabcdefabcd", Other = "dddddddddddddddddddddddddddddddddddddddd";
    const string Generation = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    static readonly string Root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
    readonly string summary = Path.GetTempFileName();
    readonly List<string> made = [];

    public void Dispose() => File.Delete(summary);

    // change edits pull request N's snapshot (its pullRequest node and main's target) before gh returns it.
    (int Exit, string Log, string Summary) Run(string list, Action<int, JsonNode, JsonNode>? change = null, string failing = "", int points = 5000, params string[] extra)
    {
        (int, string, string) Gh(IReadOnlyList<string> args)
        {
            var all = string.Join(' ', args);
            var kind = all.Contains("rate_limit") ? "budget" : all.Contains("pullRequests(states: OPEN") ? "list" : all.Contains("query=@") ? "snapshot" : "other";
            made.Add(kind);
            if (kind == "other" || failing.Split(' ').Contains(kind)) return (1, "", "refused");
            if (kind != "snapshot") return (0, kind == "budget" ? $"{points}\n" : list, "");
            var number = int.Parse(args.First(a => a.StartsWith("number=", StringComparison.Ordinal))[7..]);
            var pr = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "tests", "AgentBridge.Quality.Tests", "Fixtures", "arm-check-clear.json")))!;
            pr["id"] = "PR_" + number; pr["mergeStateStatus"] = "CLEAN"; pr["autoMergeRequest"] = null;
            pr["commits"]!["nodes"]![0]!["commit"]!["status"]!["contexts"]!.AsArray().First(s => (string?)s!["context"] == "merge-rule")!["targetUrl"] = "https://run/1?generation=" + Generation[..16];
            var target = new JsonObject { ["oid"] = Main, ["status"] = new JsonObject { ["context"] = new JsonObject { ["state"] = "SUCCESS", ["description"] = Generation, ["creator"] = new JsonObject { ["login"] = "agent-bridge-merge-rule" } } } };
            change?.Invoke(number, pr, target);
            if (failing.Split(' ').Contains("#" + number)) return (1, "", "refused");
            return (0, new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["pullRequest"] = pr, ["main"] = new JsonObject { ["target"] = target } } } }.ToJsonString(), "");
        }
        made.Clear();
        File.WriteAllText(summary, "");
        using var log = new StringWriter();
        var exit = LandingPlanCommand.Run(["--repository", "o/r", "--repo", Root, "--summary", summary, .. extra], log, Gh);
        // It only reads: the budget, the list and snapshots. Any other call (a merge, a disarm, a comment, a ref) fails the test.
        Assert.DoesNotContain("other", made);
        return (exit, log.ToString().ReplaceLineEndings("\n"), File.ReadAllText(summary));
    }

    [Fact]
    public void It_takes_the_ready_candidates_oldest_first_and_writes_the_batch()
    {
        var run = Run("7\n8\n9\n");

        var batch = $"landing: batch main={Main} generation={Generation[..16]} members=#7@{Head},#8@{Head},#9@{Head}";
        Assert.Equal((0, $"- {batch}\n"), (run.Exit, run.Summary));
        Assert.EndsWith(batch + "\n", run.Log, StringComparison.Ordinal);
        Assert.Contains($"#7 arm: yes head={Head}\n", run.Log, StringComparison.Ordinal);
    }

    // The train's own exclusions (a member that was red alone on this main): left out at that head only, named, and it
    // takes no place, so the batch is still filled from the candidates after it.
    [Fact]
    public void An_excepted_head_is_left_out_and_takes_no_place_in_the_batch()
    {
        var run = Run("7\n8\n9\n", extra: ["--max", "2", "--except", $"7@{Head},9@{Other}"]);

        Assert.Equal(0, run.Exit);
        Assert.Contains("landing: #7 left out: it is excepted at this head\n", run.Log, StringComparison.Ordinal);
        Assert.EndsWith($"landing: batch main={Main} generation={Generation[..16]} members=#8@{Head},#9@{Head}\n", run.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_full_batch_reads_no_further_candidate()
    {
        var run = Run("7\n8\n9\n", extra: ["--max", "2"]);

        Assert.EndsWith($"landing: #9 left out: the batch is full\nlanding: batch main={Main} generation={Generation[..16]} members=#7@{Head},#8@{Head}\n", run.Log, StringComparison.Ordinal);
        Assert.Equal(2, made.Count(m => m == "snapshot"));
    }

    [Theory]
    [InlineData("DIRTY", "GitHub's merge state is DIRTY")]
    [InlineData("BLOCKED", "GitHub's merge state is BLOCKED")]
    [InlineData("", "GitHub's merge state is unread")]
    public void A_candidate_GitHub_would_not_merge_is_left_out_and_named(string state, string reason)
    {
        var run = Run("7\n8\n", (n, pr, _) => { if (n == 7) pr["mergeStateStatus"] = state; });

        Assert.Contains($"landing: #7 left out: {reason}\n", run.Log, StringComparison.Ordinal);
        Assert.EndsWith($"members=#8@{Head}\n", run.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_candidate_arm_check_refuses_is_left_out()
    {
        var run = Run("7\n8\n", (n, pr, _) => { if (n == 8) pr["isDraft"] = true; });

        Assert.Contains("landing: #8 left out: arm-check did not say yes\n", run.Log, StringComparison.Ordinal);
        Assert.EndsWith($"members=#7@{Head}\n", run.Log, StringComparison.Ordinal);
    }

    // Main moved between two snapshots: the later candidate was judged against another main, so it is not mixed in.
    [Fact]
    public void A_candidate_read_on_another_main_waits_for_the_next_batch()
    {
        var run = Run("7\n8\n9\n", (n, _, target) => { if (n == 8) target["oid"] = Other; });

        Assert.Contains("landing: #8 left out: its snapshot read another main or generation than the batch's\n", run.Log, StringComparison.Ordinal);
        Assert.EndsWith($"landing: batch main={Main} generation={Generation[..16]} members=#7@{Head},#9@{Head}\n", run.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void No_ready_candidate_is_no_batch()
    {
        var run = Run("7\n", (_, pr, _) => pr["mergeStateStatus"] = "DIRTY");

        Assert.Equal((0, "- landing: no batch\n"), (run.Exit, run.Summary));
    }

    [Fact]
    public void An_unreadable_candidate_fails_the_run_but_the_rest_are_still_planned()
    {
        var run = Run("7\n8\n", failing: "#7");

        Assert.Equal(1, run.Exit);
        Assert.Contains("landing: #7 left out: it could not be read\n", run.Log, StringComparison.Ordinal);
        Assert.EndsWith($"members=#8@{Head}\n", run.Log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("budget", 5000, 1, "::error::landing-plan: the GraphQL budget could not be read; nothing was judged\n")]
    [InlineData("", 499, 0, "::warning::landing-plan: only 499 GraphQL points left this hour (under 500); nothing was judged\n")]
    [InlineData("list", 5000, 1, "")]
    public void Without_a_budget_or_a_list_nothing_is_judged(string failing, int points, int exit, string log)
    {
        var run = Run("7\n", failing: failing, points: points);

        Assert.Equal((exit, log, ""), (run.Exit, run.Log, run.Summary));
        Assert.DoesNotContain("snapshot", made);
    }

    [Theory]
    [InlineData("--max", "0")]
    [InlineData("--max", "51")]
    [InlineData("--max", "x")]
    [InlineData("--output", "f")]
    public void A_bad_argument_is_usage(string name, string value)
    {
        using var log = new StringWriter();

        Assert.Equal(2, LandingPlanCommand.Run(["--repository", "o/r", "--repo", Root, name, value], log, _ => throw new InvalidOperationException("no read")));
        Assert.StartsWith("landing-plan: usage:", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Pick_names_a_full_batch_and_a_snapshot_without_a_generation()
    {
        LandingPlanCommand.Candidate C(string pr, string generation = Generation) => new(pr, Head, "CLEAN", Main, generation, null);

        var batch = LandingPlanCommand.Pick([C("1"), C("2", ""), C("3"), C("4")], 2);

        Assert.Equal(["1", "3"], batch.Members.Select(m => m.Pr));
        Assert.Equal([("2", "the snapshot names no head, main commit or generation"), ("4", "the batch is full")], batch.Out.Select(o => (o.Candidate.Pr, o.Reason)));
    }
}
