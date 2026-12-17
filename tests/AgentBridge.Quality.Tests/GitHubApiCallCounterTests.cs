using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class GitHubApiCallCounterTests
{
    [Fact]
    public void Transport_retries_and_failed_posts_are_counted_without_double_counting_or_changing_retries()
    {
        var attempts = 0;
        var github = new GhCli((args, _) =>
        {
            attempts++;
            if (attempts == 1) return (1, "", "HTTP 502");
            if (args.Contains("POST")) return (1, "", "HTTP 502");
            return (0, """{"data":{}}""", "");
        }, _ => { }, _ => { });
        var counted = new GitHubApiCallCounter(github);
        using var rest = counted.Rest("repos/o/r/commits/main");
        using var query = counted.GraphQL("query { viewer { login } }", new Dictionary<string, object>());
        Assert.Equal("""{"data":{}}""", counted.RestText("repos/o/r/actions/jobs/1/logs"));
        Assert.Throws<InvalidOperationException>(() => counted.PostStatus("o/r", "abc", "failure", "merge-rule", "held", null));
        Assert.Equal(5, attempts);
        Assert.Equal(5, counted.Calls);
    }

    [Fact]
    public void Concurrent_failed_client_calls_are_counted_and_preserve_the_original_error()
    {
        var counted = new GitHubApiCallCounter(new FailingGitHub());
        Parallel.For(0, 16, _ =>
            Assert.Equal("read failed", Assert.Throws<InvalidOperationException>(() => counted.Rest("repos/o/r/commits/main")).Message));
        Assert.Throws<InvalidOperationException>(() => counted.GraphQL("query {}", new Dictionary<string, object>()));
        Assert.Throws<InvalidOperationException>(() => counted.RestText("repos/o/r/actions/jobs/1/logs"));
        Assert.Throws<InvalidOperationException>(() => counted.PostStatus("o/r", "abc", "failure", "merge-rule", "held", null));
        Assert.Equal(19, counted.Calls);
    }

    sealed class FailingGitHub : IGitHub
    {
        public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables) => throw new InvalidOperationException("read failed");
        public JsonDocument Rest(string path) => throw new InvalidOperationException("read failed");
        public string RestText(string path) => throw new InvalidOperationException("read failed");
        public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl) => throw new InvalidOperationException("post failed");
    }
}
