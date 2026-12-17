namespace AgentBridge.Quality.Tests;

public partial class MergeRuleTests
{
    [Theory]
    [InlineData(998, "success", 999)]
    [InlineData(1000, "pending", 1000)]
    public void Mixed_case_checkpoint_contexts_share_the_reserved_invalidation_slot(int used, string state, int expectedCount)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head)) { CheckpointLimit = 1000, MixedCaseCheckpoints = true };
        github.Checkpoints.AddRange(Enumerable.Repeat((MainCommit, state, "old"), used));
        var config = WriteConfig();
        try
        {
            string[] args = ["--all", "--coalesce", "--force-sweep", "--config", config, "--post"];
            for (var pass = 0; pass < 2; pass++)
            {
                var output = new StringWriter();
                Assert.Equal(0, MergeRuleCommand.Run(args, output, github, OnMain));
                Assert.Equal(expectedCount, github.Checkpoints.Count);
                Assert.Equal("pending", github.Checkpoints.Last().State);
                Assert.Contains("status budget", output.ToString(), StringComparison.Ordinal);
            }
            // A retained checkpoint (all 1000 used) records no generation, so the head waits pending (barrier slice 3).
            Assert.Contains(github.Posted, p => p.StartsWith(used < 1000 ? $"{Head} success merge-rule "
                : $"{Head} pending merge-rule {MergeRuleCommand.UnrecordedDescription}", StringComparison.Ordinal));
        }
        finally { File.Delete(config); }
    }

    // Barrier slice 3: a retained checkpoint no longer names main's current generation, and arm-check reads it as current.
    // Verdicts are posted untagged instead (arm-check refuses them), and a success tagged earlier is replaced, never left to arm.
    [Fact]
    public void A_spent_checkpoint_budget_posts_no_success_and_replaces_a_tagged_one()
    {
        const string Success = "Copilot reviewed abcdef0; every check passed; independent review on file";
        var pr = GraphQLPullRequest(Head, extraStatuses: [new { context = "merge-rule", state = "SUCCESS", description = Success,
            createdAt = "2026-11-03T20:09:00Z", targetUrl = "https://run/0?generation=0123456789abcdef", creator = new { login = "github-actions" } }]);
        var github = new FakeGitHub(pr) { CheckpointLimit = 1000 };
        github.Checkpoints.AddRange(Enumerable.Repeat((MainCommit, "pending", "old"), 999));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--all", "--coalesce", "--force-sweep", "--post", "--target-url", "https://run/1", "--config", config], output, github, OnMain);
            Assert.Contains("status budget", output.ToString(), StringComparison.Ordinal);
            Assert.Equal($"{Head} pending merge-rule {MergeRuleCommand.UnrecordedDescription} https://run/1",
                Assert.Single(github.Posted, p => p.StartsWith(Head, StringComparison.Ordinal)));
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData(998, "success", true)]
    [InlineData(999, "success", true)]
    [InlineData(1000, "pending", true)]
    [InlineData(1000, "success", false)]
    public void Checkpoint_status_exhaustion_preserves_revocations_and_bounded_recovery(int used, string state, bool succeeds)
    {
        var recovery = GraphQLPullRequest(Head, number: 42, labels: ["fixes-main"]);
        var held = GraphQLPullRequest(Older, number: 7, labels: ["hold"]);
        var github = new FakeGitHub(recovery, listed: [recovery, held],
            byNumber: new Dictionary<int, string> { [42] = recovery, [7] = held },
            files: """{"files":[{"filename":"tests/AgentBridge.Quality.Tests/RecoveryTests.cs","additions":1,"deletions":0}]}""",
            mainRuns: MainRuns((1, "completed", "failure", 1))) { CheckpointLimit = 1000 };
        github.Checkpoints.AddRange(Enumerable.Repeat((MainCommit, state, "old"), used));
        var config = WriteConfig();
        try
        {
            string[] args = ["--all", "--coalesce", "--force-sweep", "--config", config, "--post"];
            var output = new StringWriter();
            Assert.Equal(succeeds ? 0 : 1, MergeRuleCommand.Run(args, output, github, OnMain));
            // Success only while this run could record its generation (barrier slice 3): a retained checkpoint can't.
            Assert.Equal(succeeds && used < 1000, github.Posted.Any(p => p.StartsWith($"{Head} success merge-rule ", StringComparison.Ordinal)));
            Assert.Contains(github.Posted, p => p.StartsWith($"{Older} failure merge-rule ", StringComparison.Ordinal));
            Assert.Contains("status budget", output.ToString(), StringComparison.Ordinal);
            Assert.InRange(github.Checkpoints.Count, 999, 1000);
            var slots = github.Checkpoints.Count;
            github.Posted.Clear();
            github.CurrentRuns = MainRuns((1, "completed", "success", 2));
            output = new StringWriter();
            Assert.Equal(succeeds ? 0 : 1, MergeRuleCommand.Run(args, output, github, OnMain));
            Assert.Equal(slots, github.Checkpoints.Count);
            Assert.DoesNotContain(github.Posted, p => p.StartsWith($"{Head} success merge-rule ", StringComparison.Ordinal));
            if (succeeds) Assert.Contains(github.Posted, p => p.StartsWith($"{Head} pending merge-rule {MergeRuleCommand.UnrecordedDescription}", StringComparison.Ordinal));
            Assert.Contains(github.Posted, p => p.StartsWith($"{Older} failure merge-rule ", StringComparison.Ordinal));
            if (succeeds) Assert.Equal("pending", github.Checkpoints.Last().State);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("all", true)]
    [InlineData("pr", true)]
    [InlineData("sha", true)]
    [InlineData("pr", false)]
    [InlineData("sha", false)]
    public void A_retired_generation_never_coalesces_another_drain(string mode, bool coalesce)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head),
            mainRuns: coalesce ? null : MainRuns((1, "completed", "failure", 1))) { CheckpointLimit = 1000 };
        var config = WriteConfig();
        try
        {
            string[] scope = mode switch { "pr" => ["--pr", "42"], "sha" => ["--sha", Head], _ => ["--all"] };
            string[] args = [.. scope, .. coalesce ? new[] { "--coalesce" } : [], "--config", config, "--post"];
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            var generation = github.Checkpoints.Last().Generation;
            github.Checkpoints.AddRange(Enumerable.Repeat((MainCommit, "success", generation), 999 - github.Checkpoints.Count));
            var reads = github.Queries.Count;
            var rest = github.RestPaths.Count;
            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.True(github.Queries.Count > reads);
            Assert.Equal(1000, github.Checkpoints.Count);
            Assert.Equal("pending", github.Checkpoints.Last().State);
            Assert.All(github.RestPaths.Skip(rest).Where(p => p.Contains($"/commits/{MainCommit}/statuses?per_page=100&page=", StringComparison.Ordinal))
                .GroupBy(p => p), page => Assert.Single(page));
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData(999, true)]
    [InlineData(1000, false)]
    public void Other_posters_consume_the_budget_but_cannot_supply_pending_invalidation(int used, bool succeeds)
    {
        var github = new FakeGitHub(GraphQLPullRequest(Head)) { CheckpointLimit = 1000, OldCheckpointPoster = "impostor" };
        github.Checkpoints.AddRange(Enumerable.Repeat((MainCommit, "pending", "old"), used));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            Assert.Equal(succeeds ? 0 : 1, MergeRuleCommand.Run(["--all", "--coalesce", "--config", config, "--post"], output, github, OnMain));
            Assert.Equal(succeeds, github.Posted.Any(p => p.StartsWith($"{Head} success merge-rule ", StringComparison.Ordinal)));
            Assert.Equal(1000, github.Checkpoints.Count);
            Assert.Contains("status budget", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }
}
