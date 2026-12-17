namespace AgentBridge.Quality.Tests;

public partial class MergeRuleTests
{
    [Theory]
    [InlineData("--pr", true, false)]
    [InlineData("--sha", true, false)]
    [InlineData("--all", true, true)]
    [InlineData("--all", false, false)]
    public async Task A_cancelled_delayed_publication_stays_incomplete_until_one_fresh_admitted_post(
        string scope, bool coalesce, bool force)
    {
        using var submitted = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var attempts = 0;
        var current = new Dictionary<int, string> { [42] = GraphQLPullRequest(Head) };
        var github = new FakeGitHub(current[42], byNumber: current, onPost: sha =>
        {
            if (sha != Head || Interlocked.Increment(ref attempts) != 1) return;
            submitted.Set();
            Assert.True(finish.Wait(TimeSpan.FromSeconds(30)), "Publication was never released.");
            throw new OperationCanceledException("delayed POST cancelled without acknowledgement");
        });
        var config = WriteConfig();
        Task<int>? run = null;
        try
        {
            string[] args = [scope, .. scope == "--all" ? Array.Empty<string>() : [scope == "--pr" ? "42" : Head],
                "--config", config, "--post", .. coalesce ? new[] { "--coalesce" } : [],
                .. force ? new[] { "--force-sweep" } : []];
            var output = new StringWriter();
            run = Task.Run(() => MergeRuleCommand.Run(args, output, github, OnMain));
            Assert.True(submitted.Wait(TimeSpan.FromSeconds(30)), "POST never started.");
            Assert.Equal("pending", github.Checkpoints.Last().State);
            Assert.Empty(github.Posted);
            // Same SHA, but no cached pre-cancellation success may survive the next admission.
            current[42] = GraphQLPullRequest(Head, labels: ["hold"]);
            github.CurrentRuns = MainRuns((2, "completed", "success", 1));
            finish.Set();
            Assert.Equal(1, await run.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(1, attempts);
            Assert.Equal("pending", github.Checkpoints.Last().State);
            Assert.Empty(github.Posted);
            Assert.Contains("publication cancelled", output.ToString(), StringComparison.Ordinal);

            Assert.Equal(0, MergeRuleCommand.Run(args, new StringWriter(), github, OnMain));
            Assert.Equal(2, attempts);
            Assert.StartsWith($"{Head} failure merge-rule Held", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Equal("success", github.Checkpoints.Last().State);
        }
        finally
        {
            finish.Set();
            try { if (run is not null) await run.WaitAsync(TimeSpan.FromSeconds(30)); }
            finally { File.Delete(config); }
        }
    }

    [Fact]
    public void A_cancelled_old_head_publication_never_redirects_to_the_new_PR_head()
    {
        var current = new Dictionary<int, string> { [42] = GraphQLPullRequest(Head) };
        var attempts = new List<string>();
        FakeGitHub? github = null;
        github = new FakeGitHub(current[42], byNumber: current, onPost: sha =>
        {
            if (sha == MainCommit) return;
            attempts.Add(sha);
            current[42] = GraphQLPullRequest(Older);
            github!.CurrentListed = [current[42]];
            throw new OperationCanceledException("old-head POST cancelled");
        });
        var config = WriteConfig();
        try
        {
            Assert.Equal(1, MergeRuleCommand.Run(["--pr", "42", "--coalesce", "--post", "--config", config],
                new StringWriter(), github, OnMain));
            Assert.Equal([Head], attempts);
            Assert.Empty(github.Posted);
            Assert.Equal("pending", github.Checkpoints.Last().State);
        }
        finally { File.Delete(config); }
    }
}
