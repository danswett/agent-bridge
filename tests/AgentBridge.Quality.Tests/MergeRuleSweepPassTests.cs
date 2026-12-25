using Xunit;

namespace AgentBridge.Quality.Tests;

// Dec 17-18: a sweep that isn't drained and has no problem to stop on judges again, and again. With stack tops judged it
// reads more per head, so a read that keeps failing would repeat the sweep until the job's timeout, never recording its
// checkpoint. Such a sweep is bounded, and ends incomplete.
public partial class MergeRuleTests
{
    [Theory]
    [InlineData(true, true)] // the re-read before every post keeps failing: three passes, then incomplete
    [InlineData(true, false)] // a healthy sweep is one pass, as ever
    [InlineData(false, false)]
    public void A_sweep_judging_stack_tops_that_never_drains_ends_incomplete_after_three_passes(bool stackTops, bool failing)
    {
        var listings = 0;
        var github = new FakeGitHub(GraphQLPullRequest(Head))
        {
            RestFor = path => path.Contains("/stacks", StringComparison.Ordinal) ? "[]" : null,
            // The light listing is the re-read's: it fails every time. Past any sane number of passes it cancels the run, so a
            // sweep with no bound fails this test at once instead of spinning.
            GraphQLFails = query => !failing || !query.Contains("nodes { number headRefOid }", StringComparison.Ordinal) ? null
                : ++listings > 12 ? new OperationCanceledException("the sweep never ended") : new InvalidOperationException("gh: HTTP 502"),
        };
        var config = WriteConfig();
        var summary = config + ".md";
        try
        {
            var output = new StringWriter();
            var exit = MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--config", config, "--post", "--summary", summary], output, github, OnMain,
                variable: name => stackTops && name == "MERGE_RULE_STACK_TOPS" ? "on" : null);
            var passes = output.ToString().Split("Timing open-list").Length - 1;

            Assert.Equal(failing ? MergeRuleCommand.SweepPasses : 1, passes);
            Assert.Equal(failing ? 1 : 0, exit);
            Assert.Equal(failing, output.ToString().Contains("::warning::merge-rule: the sweep was still not drained after 3 passes; ended incomplete, with no checkpoint.", StringComparison.Ordinal));
            Assert.Equal(failing, File.ReadAllText(summary).Contains("still not drained after 3 passes", StringComparison.Ordinal));
            // Incomplete means no success checkpoint; a healthy sweep records one.
            Assert.Equal(!failing, github.Checkpoints.Count > 0 && github.Checkpoints[^1].State == "success");
            // What was posted before the re-read failed is held, not left as a success nobody could confirm.
            if (failing)
                Assert.Contains(github.Posted, p => p.StartsWith($"{Head} pending merge-rule Couldn't re-read this head after posting", StringComparison.Ordinal));
        }
        finally { File.Delete(config); File.Delete(summary); }
    }

    [Theory]
    [InlineData("--all", false, 5, 0)] // the rule off: a sweep that needs five passes makes five and completes, as before
    [InlineData("--pr", true, 1, 0)] // a scoped run whose re-read fails holds its head and ends in one pass: never ended as a sweep is
    public void The_sweeps_bound_touches_neither_a_sweep_with_the_rule_off_nor_a_scoped_run(string scope, bool stackTops, int passes, int exit)
    {
        var listings = 0;
        var github = new FakeGitHub(GraphQLPullRequest(Head))
        {
            RestFor = path => path.Contains("/stacks", StringComparison.Ordinal) ? "[]" : null,
            // The sweep's re-read fails on its first four passes; the scoped run's every time after its first listing. A run that never ends is cancelled.
            GraphQLFails = query => !query.Contains("nodes { number headRefOid }", StringComparison.Ordinal) ? null
                : ++listings > 12 ? new OperationCanceledException("the run never ended") : (scope == "--pr" ? listings > 1 : listings <= 4) ? new InvalidOperationException("gh: HTTP 502") : null,
        };
        var config = WriteConfig();
        try
        {
            RecordMain(github, config);
            var output = new StringWriter();
            string[] args = scope == "--pr" ? ["--pr", "42", "--coalesce"] : ["--all", "--coalesce", "--force-sweep"];
            var code = MergeRuleCommand.Run([.. args, "--config", config, "--post"], output, github, OnMain, variable: name => stackTops && name == "MERGE_RULE_STACK_TOPS" ? "on" : null);

            Assert.Equal((passes, exit), (output.ToString().Split("Timing open-list").Length - 1, code));
            Assert.DoesNotContain("still not drained", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }
}

