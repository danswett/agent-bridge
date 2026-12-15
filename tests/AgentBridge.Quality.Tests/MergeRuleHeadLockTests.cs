namespace AgentBridge.Quality.Tests;

// --head-lock: a scoped writer that holds only its own head's lock (merge-rule.yml), beside the global sweeps.
public partial class MergeRuleTests
{
    // Main went red after this run last read it, and a sweep may already have posted failure here: after posting a success,
    // the run reads main again and judges the head again, so the older read never outlasts the newer verdict.
    [Fact]
    public void A_head_locked_success_is_judged_again_when_main_changed_while_it_was_posted()
    {
        FakeGitHub? github = null;
        var red = MainRuns((5, "completed", "failure", 1));
        github = new FakeGitHub(GraphQLPullRequest(Head), onPost: sha =>
        {
            if (sha == Head && github!.CurrentRuns != red) github.CurrentRuns = red;
        });
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run(["--sha", Head, "--coalesce", "--head-lock", "--post", "--config", config], output, github, OnMain);
            Assert.Equal(2, github.Posted.Count);
            Assert.StartsWith($"{Head} success merge-rule ", github.Posted[0], StringComparison.Ordinal);
            Assert.StartsWith($"{Head} failure merge-rule ", github.Posted[1], StringComparison.Ordinal);
            Assert.Contains("judging it again", output.ToString(), StringComparison.Ordinal);
            Assert.Empty(github.Checkpoints);
        }
        finally { File.Delete(config); }
    }

    // While main is red, a head-locked run judges only its own head: the drain of every other head is the sweeps' job, under
    // the global lock, so it never checkpoints a generation or posts on a head it doesn't hold.
    [Theory]
    [InlineData("--sha")]
    [InlineData("--pr")]
    public void A_head_locked_run_never_drains_or_checkpoints(string scope)
    {
        const string Success = "Copilot reviewed abcdef0; every check passed; independent review on file";
        var a = GraphQLPullRequest(Head, number: 42);
        var b = GraphQLPullRequest(Older, mergeRule: ("success", Success), number: 7);
        var github = new FakeGitHub(a, listed: [a, b], byNumber: new Dictionary<int, string> { [42] = a, [7] = b },
            mainRuns: MainRuns((5, "completed", "failure", 1)));
        var config = WriteConfig();
        try
        {
            var output = new StringWriter();
            MergeRuleCommand.Run([scope, scope == "--pr" ? "42" : Head, "--coalesce", "--head-lock", "--post", "--config", config], output, github, OnMain);
            Assert.StartsWith($"{Head} failure merge-rule ", Assert.Single(github.Posted), StringComparison.Ordinal);
            Assert.Empty(github.Checkpoints);
            Assert.DoesNotContain("judging every open pull request", output.ToString(), StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }

    [Theory]
    [InlineData("--sha", "--post")]
    [InlineData("--all", "--coalesce")]
    [InlineData("--sha", "--coalesce", "--force-sweep")]
    public void Head_lock_is_only_for_a_coalesced_scoped_writer(params string[] flags)
    {
        var config = WriteConfig();
        try
        {
            string[] args = [flags[0], .. flags[0] == "--all" ? Array.Empty<string>() : [Head], .. flags[1..], "--post", "--head-lock", "--config", config];
            Assert.Contains("--head-lock requires", Assert.Throws<ArgumentException>(() =>
                MergeRuleCommand.Run(args.Distinct().ToArray(), new StringWriter(), new FakeGitHub(GraphQLPullRequest(Head)), OnMain)).Message, StringComparison.Ordinal);
        }
        finally { File.Delete(config); }
    }
}
