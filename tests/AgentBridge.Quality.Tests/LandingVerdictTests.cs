namespace AgentBridge.Quality.Tests;

// landing-verdict (docs/design/landing-train.md, slice T5) against an offline GitHub that answers these reads: the
// candidate's pull request, main, GitHub's test merge commit, CI's pull request runs on the tip (before and after the
// gates) and the jobs of each run's latest attempt.
public sealed class LandingVerdictTests : IDisposable
{
    static string Hex(char c) => new(c, 40);
    static readonly string Main = Hex('a'), Tip = Hex('b'), Tree = Hex('c'), Merge = Hex('d');
    readonly string summary = Path.GetTempFileName(), outputs = Path.GetTempFileName();
    readonly List<string> calls = [];

    public void Dispose() { File.Delete(summary); File.Delete(outputs); }

    const string Green = "3 quality-gate=completed=success app-gate=completed=success";

    // pull: "state head-ref head-sha base-ref head-repo merge-sha". merge: "tree parents". runs: "run:attempt:status", and
    // rerun its second answer when that differs. jobs: what the jq prints for an attempt's jobs ("count gate=status=conclusion
    // ..."), for every attempt but those in attempts ("run/attempt/page=answer", ';' between).
    (int Exit, string Log) Run(string? pull = null, string? main = null, string? merge = null, string jobs = Green, string failing = "",
        string runs = "1:1:completed", string? rerun = null, string attempts = "")
    {
        var runsRead = 0;
        var per = attempts.Split(';', StringSplitOptions.RemoveEmptyEntries).ToDictionary(a => a.Split('=', 2)[0], a => a.Split('=', 2)[1]);
        (int, string, string) Gh(IReadOnlyList<string> a)
        {
            Assert.Equal(("api", "--jq", 4), (a[0], a[2], a.Count));
            var path = a[1]["repos/o/r/".Length..];
            var attempt = System.Text.RegularExpressions.Regex.Match(path, @"\Aactions/runs/([0-9]+)/attempts/([0-9]+)/jobs\?per_page=100&page=([0-9]+)\z");
            var kind = path == "pulls/7" ? "pull" : path == "git/ref/heads/main" ? "main" : path == "git/commits/" + Merge ? "merge"
                : path == $"actions/workflows/ci.yml/runs?head_sha={Tip}&event=pull_request&per_page=100" ? "runs" : attempt.Success ? "jobs" : "other";
            calls.Add(kind);
            if (kind == "other" || failing == kind) return (1, "", "gh: refused (HTTP 500)");
            return (0, kind switch
            {
                "pull" => pull ?? $"open landing/abc-1 {Tip} main o/r {Merge}",
                "main" => main ?? Main,
                "merge" => merge ?? $"{Tree} {Main},{Tip}",
                "runs" => runsRead++ == 0 ? runs : rerun ?? runs,
                _ => per.GetValueOrDefault($"{attempt.Groups[1].Value}/{attempt.Groups[2].Value}/{attempt.Groups[3].Value}", jobs),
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
        Assert.Equal("pull main merge runs jobs runs", string.Join(' ', calls));
    }

    [Theory]
    [InlineData("3 quality-gate=completed=failure app-gate=completed=success", "quality-gate failure")]
    [InlineData("3 quality-gate=completed=cancelled app-gate=completed=success", "quality-gate cancelled")]
    // quality-gate leaves the app's packaging and tests to app-gate: a green quality-gate alone is not green.
    [InlineData("3 quality-gate=completed=success app-gate=completed=failure", "app-gate failure")]
    [InlineData("3 quality-gate=completed=failure app-gate=completed=skipped", "quality-gate failure, app-gate skipped")]
    // An attempt with no such gate (a fast ring's gate has another name) tested less than landing needs.
    [InlineData("3 app-gate=completed=success", "no quality-gate in run 1")]
    [InlineData("3 quality-gate=completed=success", "no app-gate in run 1")]
    // A run that never started its jobs (a startup failure) has none.
    [InlineData("0", "no quality-gate in run 1, no app-gate in run 1")]
    public void A_finished_run_whose_gates_did_not_both_succeed_is_red(string jobs, string ended) =>
        Says("red", "CI on the tip ended " + ended, Run(jobs: jobs));

    [Theory]
    [InlineData("3 quality-gate=in_progress=none app-gate=completed=success", "quality-gate has not finished on the tip")]
    [InlineData("3 quality-gate=completed=success app-gate=queued=none", "app-gate has not finished on the tip")]
    public void A_gate_that_has_not_finished_is_pending_not_red(string jobs, string reason) => Says("pending", reason, Run(jobs: jobs));

    // While any run of the tip is unfinished nothing is said and no job is read: an earlier attempt's green is not green,
    // its red not red.
    [Theory]
    [InlineData("", "CI has not started on the tip")]
    [InlineData("1:2:in_progress", "CI has not finished on the tip")]
    [InlineData("1:2:queued", "CI has not finished on the tip")]
    [InlineData("2:1:pending 1:1:completed", "CI has not finished on the tip")]
    public void An_unfinished_run_is_pending_whatever_the_earlier_attempts_gates_say(string runs, string reason)
    {
        Says("pending", reason, Run(runs: runs));
        Assert.Equal("pull main merge runs", string.Join(' ', calls));
        Says("pending", reason, Run(runs: runs, jobs: "3 quality-gate=completed=failure app-gate=completed=failure"));
    }

    // The gates are the jobs of the run's latest attempt, so a re-run that was cancelled before it made its gates is red
    // although the earlier attempt's were green (#9566): attempt 1 is not read at all.
    [Fact]
    public void A_rerun_cancelled_before_its_gates_is_red_whatever_the_earlier_attempt_said()
    {
        Says("red", "CI on the tip ended no quality-gate in run 1, no app-gate in run 1", Run(runs: "1:2:completed", attempts: "1/2/1=4;1/1/1=" + Green));
        Says("red", "CI on the tip ended quality-gate cancelled, app-gate cancelled",
            Run(runs: "1:2:completed", attempts: "1/2/1=4 quality-gate=completed=cancelled app-gate=completed=cancelled;1/1/1=" + Green));
        Says("green", "quality-gate and app-gate succeeded on the tip", Run(runs: "1:2:completed", attempts: "1/1/1=3 quality-gate=completed=failure app-gate=completed=failure"));
    }

    // An attempt that started, or started and ended, between the two reads of the runs: the jobs read may be the old ones.
    [Theory]
    [InlineData("1:2:in_progress")]
    [InlineData("1:2:completed")]
    [InlineData("2:1:completed 1:1:completed")]
    [InlineData("")]
    public void A_run_that_changed_while_the_gates_were_read_is_pending(string rerun)
    {
        Says("pending", "CI was run again on the tip while its result was read", Run(rerun: rerun));
        Says("pending", "CI was run again on the tip while its result was read", Run(rerun: rerun, jobs: "3 quality-gate=completed=failure app-gate=completed=success"));
    }

    // Every run answers for itself: an older run's gates never stand in for a newer run that made none.
    [Theory]
    [InlineData("2/1/1=0", "no quality-gate in run 2, no app-gate in run 2")]
    [InlineData("2/1/1=3 quality-gate=completed=success", "no app-gate in run 2")]
    [InlineData("1/3/1=3 app-gate=completed=success", "no quality-gate in run 1")]
    [InlineData("2/1/1=3 quality-gate=completed=success app-gate=completed=failure", "app-gate failure")]
    public void A_run_without_its_own_gates_is_red_whatever_another_runs_gates_say(string attempts, string ended) =>
        Says("red", "CI on the tip ended " + ended, Run(runs: "2:1:completed 1:3:completed", attempts: attempts));

    [Fact]
    public void Two_finished_runs_that_each_made_both_gates_are_green()
    {
        Says("green", "quality-gate and app-gate succeeded on the tip", Run(runs: "2:1:completed 1:3:completed"));
        Assert.Equal("pull main merge runs jobs jobs runs", string.Join(' ', calls));
    }

    // Jobs are read to the last page GitHub counts (#9531): a gate past the first page still counts, and a count past
    // the pages it will read is no answer.
    [Fact]
    public void A_gate_on_a_later_page_of_jobs_is_read()
    {
        Says("red", "CI on the tip ended app-gate failure", Run(attempts: "1/1/1=250 quality-gate=completed=success;1/1/2=250;1/1/3=250 app-gate=completed=failure"));
        Assert.Equal("pull main merge runs jobs jobs jobs runs", string.Join(' ', calls));
        Says("red", "CI on the tip ended no app-gate in run 1", Run(attempts: "1/1/1=101 quality-gate=completed=success;1/1/2=101"));
    }

    // One page of runs is read, so a full page may be a cut one; and more jobs than it will page through is no answer.
    [Theory]
    [InlineData("runs")]
    [InlineData("jobs")]
    public void A_list_too_long_to_read_whole_is_exit_1_and_no_verdict(string list)
    {
        var run = list == "runs" ? Run(runs: string.Join(' ', Enumerable.Repeat("1:1:completed", 100))) : Run(jobs: "2001 quality-gate=completed=success app-gate=completed=success");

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
        Assert.DoesNotContain("runs", calls);
    }

    [Fact]
    public void A_test_merge_with_another_tree_than_the_candidates_is_void_even_when_the_gate_is_green()
    {
        Says("void", $"GitHub's test merge has tree {Hex('e')}, not the candidate's {Tree}", Run(merge: $"{Hex('e')} {Main},{Tip}"));
        Assert.DoesNotContain("runs", calls);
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
    [InlineData("jobs", "CI's result on the tip")]
    public void A_read_that_fails_is_exit_1_and_no_verdict(string failing, string what)
    {
        var run = Run(failing: failing);

        Assert.Equal((1, $"::error::landing-verdict: {what} could not be read; no verdict\n", "", ""), (run.Exit, run.Log, File.ReadAllText(summary), File.ReadAllText(outputs)));
    }

    [Theory]
    [InlineData("open landing/abc-1", null, null, Green, "1:1:completed", "pull request #7")]
    [InlineData(null, "main", null, Green, "1:1:completed", "main")]
    [InlineData(null, null, "tree", Green, "1:1:completed", "GitHub's test merge")]
    [InlineData(null, null, null, "3 quality-gate=completed=success {", "1:1:completed", "CI's result on the tip")]
    [InlineData(null, null, null, "quality-gate=completed=success", "1:1:completed", "CI's result on the tip")]
    [InlineData(null, null, null, "", "1:1:completed", "CI's result on the tip")]
    [InlineData(null, null, null, Green, "1:completed", "CI's result on the tip")]
    public void An_answer_that_is_not_the_expected_shape_is_exit_1_and_no_verdict(string? pull, string? main, string? merge, string jobs, string runs, string what)
    {
        var run = Run(pull, main, merge, jobs, runs: runs);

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
