namespace AgentBridge.Quality.Tests;

// landing-verdict (docs/design/landing-train.md, slice T5) against an offline GitHub that answers four reads: the
// candidate's pull request, main, GitHub's test merge commit and quality-gate's check runs on the tip.
public sealed class LandingVerdictTests : IDisposable
{
    static string Hex(char c) => new(c, 40);
    static readonly string Main = Hex('a'), Tip = Hex('b'), Tree = Hex('c'), Merge = Hex('d');
    readonly string summary = Path.GetTempFileName(), outputs = Path.GetTempFileName();
    readonly List<string> calls = [];

    public void Dispose() { File.Delete(summary); File.Delete(outputs); }

    // pull: "state head-ref head-sha base-ref head-repo merge-sha". merge: "tree parents". gates: what the jq prints.
    (int Exit, string Log) Run(string? pull = null, string? main = null, string? merge = null, string gates = "completed=success", string failing = "")
    {
        (int, string, string) Gh(IReadOnlyList<string> a)
        {
            Assert.Equal(("api", "--jq", 4), (a[0], a[2], a.Count));
            var path = a[1]["repos/o/r/".Length..];
            var kind = path == "pulls/7" ? "pull" : path == "git/ref/heads/main" ? "main" : path == "git/commits/" + Merge ? "merge"
                : path == $"commits/{Tip}/check-runs?check_name=quality-gate&filter=latest&per_page=100" ? "gates" : "other";
            calls.Add(kind);
            if (kind == "other" || failing == kind) return (1, "", "gh: refused (HTTP 500)");
            return (0, kind switch
            {
                "pull" => pull ?? $"open landing/abc-1 {Tip} main o/r {Merge}",
                "main" => main ?? Main,
                "merge" => merge ?? $"{Tree} {Main},{Tip}",
                _ => gates,
            } + "\n", "");
        }
        calls.Clear();
        File.WriteAllText(summary, ""); File.WriteAllText(outputs, "");
        using var log = new StringWriter();
        var exit = LandingVerdictCommand.Run(["--repository", "o/r", "--pr", "7", "--main", Main, "--tip", Tip, "--tree", Tree, "--summary", summary, "--output", outputs], log, Gh);
        // It only reads, and only these four things.
        Assert.DoesNotContain("other", calls);
        return (exit, log.ToString().ReplaceLineEndings("\n"));
    }

    void Says(string verdict, string reason, (int Exit, string Log) run)
    {
        var line = $"landing: verdict {verdict} pr=#7 tip={Tip}: {reason}";
        Assert.Equal((0, line + "\n", $"- {line}\n", $"verdict={verdict}\n"), (run.Exit, run.Log, File.ReadAllText(summary), File.ReadAllText(outputs)));
    }

    [Fact]
    public void Green_needs_the_tested_merge_to_be_the_candidate_and_quality_gate_to_succeed()
    {
        Says("green", "quality-gate succeeded on the tip", Run());
        Assert.Equal("pull main merge gates", string.Join(' ', calls));
    }

    [Theory]
    [InlineData("completed=failure", "failure")]
    [InlineData("completed=success completed=cancelled", "cancelled")]
    [InlineData("completed=timed_out completed=failure completed=failure", "timed_out, failure")]
    public void A_finished_quality_gate_that_did_not_succeed_is_red(string gates, string ended) =>
        Says("red", "quality-gate ended " + ended, Run(gates: gates));

    [Theory]
    [InlineData("", "quality-gate has not started on the tip")]
    [InlineData("in_progress=none", "quality-gate has not finished on the tip")]
    [InlineData("completed=failure queued=none", "quality-gate has not finished on the tip")]
    public void A_quality_gate_that_has_not_finished_is_pending_not_red(string gates, string reason) => Says("pending", reason, Run(gates: gates));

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
    [InlineData("gates", "quality-gate's check runs")]
    public void A_read_that_fails_is_exit_1_and_no_verdict(string failing, string what)
    {
        var run = Run(failing: failing);

        Assert.Equal((1, $"::error::landing-verdict: {what} could not be read; no verdict\n", "", ""), (run.Exit, run.Log, File.ReadAllText(summary), File.ReadAllText(outputs)));
    }

    [Theory]
    [InlineData("open landing/abc-1", null, null, "completed=success", "pull request #7")]
    [InlineData(null, "main", null, "completed=success", "main")]
    [InlineData(null, null, "tree", "completed=success", "GitHub's test merge")]
    [InlineData(null, null, null, "completed=success {", "quality-gate's check runs")]
    public void An_answer_that_is_not_the_expected_shape_is_exit_1_and_no_verdict(string? pull, string? main, string? merge, string gates, string what)
    {
        var run = Run(pull, main, merge, gates);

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
