namespace AgentBridge.Quality.Tests;

// landing-verdict (docs/design/landing-train.md, slice T5) against an offline GitHub that answers these reads: the
// candidate's pull request, main, GitHub's test merge commit, CI's pull request runs on the tip (before and after the
// gates) and the quality-gate and app-gate check runs on it.
public sealed class LandingVerdictTests : IDisposable
{
    static string Hex(char c) => new(c, 40);
    static readonly string Main = Hex('a'), Tip = Hex('b'), Tree = Hex('c'), Merge = Hex('d');
    readonly string summary = Path.GetTempFileName(), outputs = Path.GetTempFileName();
    readonly List<string> calls = [];

    public void Dispose() { File.Delete(summary); File.Delete(outputs); }

    // pull: "state head-ref head-sha base-ref head-repo merge-sha". merge: "tree parents". runs ("run:attempt:status"),
    // gates and app ("status=conclusion@run"): what the jq prints; rerun is the second answer for runs, when it differs.
    (int Exit, string Log) Run(string? pull = null, string? main = null, string? merge = null, string gates = "completed=success@1", string failing = "",
        string runs = "1:1:completed", string app = "completed=success@1", string? rerun = null)
    {
        var runsRead = 0;
        (int, string, string) Gh(IReadOnlyList<string> a)
        {
            Assert.Equal(("api", "--jq", 4), (a[0], a[2], a.Count));
            var path = a[1]["repos/o/r/".Length..];
            var kind = path == "pulls/7" ? "pull" : path == "git/ref/heads/main" ? "main" : path == "git/commits/" + Merge ? "merge"
                : path == $"actions/workflows/ci.yml/runs?head_sha={Tip}&event=pull_request&per_page=100" ? "runs"
                : path == $"commits/{Tip}/check-runs?check_name=quality-gate&filter=latest&per_page=100" ? "gates"
                : path == $"commits/{Tip}/check-runs?check_name=app-gate&filter=latest&per_page=100" ? "app" : "other";
            calls.Add(kind);
            if (kind == "other" || failing == kind) return (1, "", "gh: refused (HTTP 500)");
            return (0, kind switch
            {
                "pull" => pull ?? $"open landing/abc-1 {Tip} main o/r {Merge}",
                "main" => main ?? Main,
                "merge" => merge ?? $"{Tree} {Main},{Tip}",
                "runs" => runsRead++ == 0 ? runs : rerun ?? runs,
                "app" => app,
                _ => gates,
            } + "\n", "");
        }
        calls.Clear();
        File.WriteAllText(summary, ""); File.WriteAllText(outputs, "");
        using var log = new StringWriter();
        var exit = LandingVerdictCommand.Run(["--repository", "o/r", "--pr", "7", "--main", Main, "--tip", Tip, "--tree", Tree, "--summary", summary, "--output", outputs], log, Gh);
        // It only reads, and only these things.
        Assert.DoesNotContain("other", calls);
        return (exit, log.ToString().ReplaceLineEndings("\n"));
    }

    void Says(string verdict, string reason, (int Exit, string Log) run)
    {
        var line = $"landing: verdict {verdict} pr=#7 tip={Tip}: {reason}";
        Assert.Equal((0, line + "\n", $"- {line}\n", $"verdict={verdict}\n"), (run.Exit, run.Log, File.ReadAllText(summary), File.ReadAllText(outputs)));
    }

    [Fact]
    public void Green_needs_the_tested_merge_to_be_the_candidate_and_both_gates_of_a_finished_run_to_succeed()
    {
        Says("green", "quality-gate and app-gate succeeded on the tip", Run());
        Assert.Equal("pull main merge runs gates app runs", string.Join(' ', calls));
    }

    [Theory]
    [InlineData("completed=failure@1", "completed=success@1", "quality-gate failure")]
    [InlineData("completed=success@1 completed=cancelled@1", "completed=success@1", "quality-gate cancelled")]
    [InlineData("completed=timed_out@1 completed=failure@1 completed=failure@1", "completed=success@1", "quality-gate timed_out, quality-gate failure")]
    // quality-gate leaves the app's packaging and tests to app-gate: a green quality-gate alone is not green.
    [InlineData("completed=success@1", "completed=failure@1", "app-gate failure")]
    [InlineData("completed=failure@1", "completed=cancelled@1", "quality-gate failure, app-gate cancelled")]
    // A finished run that made no such gate (a fast ring's gate has another name) tested less than landing needs.
    [InlineData("", "completed=success@1", "no quality-gate in run 1")]
    [InlineData("completed=success@1", "", "no app-gate in run 1")]
    // A gate of a run that is not one of the tip's pull request runs is no gate.
    [InlineData("completed=success@9", "completed=success@1", "no quality-gate in run 1")]
    [InlineData("completed=success@1", "completed=success@0", "no app-gate in run 1")]
    public void A_finished_run_whose_gates_did_not_both_succeed_is_red(string gates, string app, string ended) =>
        Says("red", "CI on the tip ended " + ended, Run(gates: gates, app: app));

    [Theory]
    [InlineData("in_progress=none@1", "completed=success@1", "quality-gate has not finished on the tip")]
    [InlineData("completed=failure@1 queued=none@1", "completed=success@1", "quality-gate has not finished on the tip")]
    [InlineData("completed=success@1", "in_progress=none@1", "app-gate has not finished on the tip")]
    public void A_gate_that_has_not_finished_is_pending_not_red(string gates, string app, string reason) => Says("pending", reason, Run(gates: gates, app: app));

    // A re-run keeps the earlier attempt's gates in view until the new attempt makes its own (ci.yml, quality-gate), so
    // while any run of the tip is unfinished the gates are not even read: an old green is not green, an old red not red.
    [Theory]
    [InlineData("", "CI has not started on the tip")]
    [InlineData("1:2:in_progress", "CI has not finished on the tip")]
    [InlineData("1:2:queued", "CI has not finished on the tip")]
    [InlineData("2:1:pending 1:1:completed", "CI has not finished on the tip")]
    public void An_unfinished_run_is_pending_whatever_the_earlier_attempts_gates_say(string runs, string reason)
    {
        Says("pending", reason, Run(runs: runs));
        Assert.Equal("pull main merge runs", string.Join(' ', calls));
        Says("pending", reason, Run(runs: runs, gates: "completed=failure@1"));
    }

    // An attempt that started, or started and ended, between the two reads of the runs: the gates read may be the old ones.
    [Theory]
    [InlineData("1:2:in_progress")]
    [InlineData("1:2:completed")]
    [InlineData("2:1:completed 1:1:completed")]
    [InlineData("")]
    public void A_run_that_changed_while_the_gates_were_read_is_pending(string rerun)
    {
        Says("pending", "CI was run again on the tip while its result was read", Run(rerun: rerun));
        Says("pending", "CI was run again on the tip while its result was read", Run(rerun: rerun, gates: "completed=failure@1"));
    }

    // Every run answers for itself: an older run's gates never stand in for a newer run that made none, as one that
    // ended in a startup failure with no jobs does.
    [Theory]
    [InlineData("completed=success@1", "completed=success@1", "no quality-gate in run 2, no app-gate in run 2")]
    [InlineData("completed=success@1 completed=success@2", "completed=success@1", "no app-gate in run 2")]
    [InlineData("completed=success@2", "completed=success@1 completed=success@2", "no quality-gate in run 1")]
    [InlineData("completed=success@1 completed=success@2", "completed=success@1 completed=failure@2", "app-gate failure")]
    public void A_run_without_its_own_gates_is_red_whatever_another_runs_gates_say(string gates, string app, string ended) =>
        Says("red", "CI on the tip ended " + ended, Run(runs: "2:1:completed 1:3:completed", gates: gates, app: app));

    [Fact]
    public void Two_finished_runs_that_each_made_both_gates_are_green() =>
        Says("green", "quality-gate and app-gate succeeded on the tip",
            Run(runs: "2:1:completed 1:3:completed", gates: "completed=success@1 completed=success@2", app: "completed=success@2 completed=success@1"));

    // One page of each list is read, so a full page may be a cut one: no verdict from it.
    [Theory]
    [InlineData("runs")]
    [InlineData("gates")]
    [InlineData("app")]
    public void A_full_page_of_runs_or_gates_is_exit_1_and_no_verdict(string list)
    {
        var page = string.Join(' ', Enumerable.Repeat(list == "runs" ? "1:1:completed" : "completed=success@1", 100));
        var run = list == "runs" ? Run(runs: page) : list == "gates" ? Run(gates: page) : Run(app: page);

        Assert.Equal((1, "::error::landing-verdict: CI's result on the tip could not be read; no verdict\n", ""), (run.Exit, run.Log, File.ReadAllText(outputs)));
    }

    [Fact]
    public void No_test_merge_yet_is_pending_and_the_gate_is_not_read()
    {
        Says("pending", "GitHub has not built its test merge yet", Run(pull: $"open landing/abc-1 {Tip} main o/r -"));
        Assert.Equal("pull main", string.Join(' ', calls));
    }

    // A test merge left from another main or head says nothing about this candidate, whatever the gate says.
    [Fact]
    public void A_test_merge_of_another_main_or_tip_is_pending()
    {
        Says("pending", "GitHub's test merge is not of this main and tip yet", Run(merge: $"{Tree} {Hex('e')},{Tip}"));
        Assert.DoesNotContain("gates", calls);
    }

    [Fact]
    public void A_test_merge_with_another_tree_than_the_candidates_is_void_even_when_the_gate_is_green()
    {
        Says("void", $"GitHub's test merge has tree {Hex('e')}, not the candidate's {Tree}", Run(merge: $"{Hex('e')} {Main},{Tip}"));
        Assert.DoesNotContain("gates", calls);
    }

    [Fact]
    public void A_main_that_moved_is_void()
    {
        Says("void", $"main moved from {Main} to {Hex('e')}", Run(main: Hex('e')));
        Assert.Equal("pull main", string.Join(' ', calls));
    }

    public static TheoryData<string, string> NotTheCandidate => new()
    {
        { $"closed landing/abc-1 {Tip} main o/r {Merge}", "the pull request is not open" },
        { $"open feature/x {Tip} main o/r {Merge}", "the pull request is not from a landing/ branch of this repository into main" },
        { $"open landing/abc-1 {Tip} release o/r {Merge}", "the pull request is not from a landing/ branch of this repository into main" },
        { $"open landing/abc-1 {Tip} main fork/r {Merge}", "the pull request is not from a landing/ branch of this repository into main" },
        { $"open landing/abc-1 {Tip} main - {Merge}", "the pull request is not from a landing/ branch of this repository into main" },
        { $"open landing/abc-1 {Hex('e')} main o/r {Merge}", $"the pull request's head is {Hex('e')}" },
    };

    [Theory]
    [MemberData(nameof(NotTheCandidate))]
    public void A_pull_request_that_is_not_this_candidate_is_void_and_nothing_else_is_read(string pull, string reason)
    {
        Says("void", reason, Run(pull: pull));
        Assert.Equal("pull", string.Join(' ', calls));
    }

    // Fail closed: an unreadable answer is never a verdict.
    [Theory]
    [InlineData("pull", "pull request #7")]
    [InlineData("main", "main")]
    [InlineData("merge", "GitHub's test merge")]
    [InlineData("runs", "CI's result on the tip")]
    [InlineData("gates", "CI's result on the tip")]
    [InlineData("app", "CI's result on the tip")]
    public void A_read_that_fails_is_exit_1_and_no_verdict(string failing, string what)
    {
        var run = Run(failing: failing);

        Assert.Equal((1, $"::error::landing-verdict: {what} could not be read; no verdict\n", "", ""), (run.Exit, run.Log, File.ReadAllText(summary), File.ReadAllText(outputs)));
    }

    [Theory]
    [InlineData("open landing/abc-1", null, null, "completed=success@1", "1:1:completed", "pull request #7")]
    [InlineData(null, "main", null, "completed=success@1", "1:1:completed", "main")]
    [InlineData(null, null, "tree", "completed=success@1", "1:1:completed", "GitHub's test merge")]
    [InlineData(null, null, null, "completed=success@1 {", "1:1:completed", "CI's result on the tip")]
    [InlineData(null, null, null, "completed=success", "1:1:completed", "CI's result on the tip")]
    [InlineData(null, null, null, "completed=success@1", "1:completed", "CI's result on the tip")]
    public void An_answer_that_is_not_the_expected_shape_is_exit_1_and_no_verdict(string? pull, string? main, string? merge, string gates, string runs, string what)
    {
        var run = Run(pull, main, merge, gates, runs: runs);

        Assert.Equal((1, $"::error::landing-verdict: {what} could not be read; no verdict\n", ""), (run.Exit, run.Log, File.ReadAllText(outputs)));
    }

    [Theory]
    [InlineData("--pr", "0")]
    [InlineData("--pr", "x")]
    [InlineData("--main", "main")]
    [InlineData("--tip", "abc")]
    [InlineData("--tree", "")]
    [InlineData("--repository", "o")]
    public void A_bad_argument_is_usage_and_nothing_is_read(string name, string value)
    {
        var args = new Dictionary<string, string> { ["--repository"] = "o/r", ["--pr"] = "7", ["--main"] = Main, ["--tip"] = Tip, ["--tree"] = Tree, [name] = value };
        using var log = new StringWriter();

        Assert.Equal(2, LandingVerdictCommand.Run([.. args.SelectMany(p => new[] { p.Key, p.Value })], log, _ => throw new InvalidOperationException("no read")));
        Assert.StartsWith("landing-verdict: usage:", log.ToString(), StringComparison.Ordinal);
    }
}
