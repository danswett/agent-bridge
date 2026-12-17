using System.Text.Json;

namespace AgentBridge.Quality;

sealed class GitHubApiCallCounter : IGitHub
{
    readonly IGitHub client;
    readonly bool countsAttempts;
    long calls;

    internal GitHubApiCallCounter(IGitHub github)
    {
        // Count gh's transport attempts rather than double-counting its retries as one client call.
        countsAttempts = github is GhCli;
        client = github is GhCli gh ? gh.ObserveApiCalls(Increment) : github;
    }

    internal long Calls => Interlocked.Read(ref calls);

    void Increment() => Interlocked.Increment(ref calls);

    void CountClientCall()
    {
        if (!countsAttempts) Increment();
    }

    public JsonDocument GraphQL(string query, IReadOnlyDictionary<string, object> variables)
    {
        CountClientCall();
        return client.GraphQL(query, variables);
    }

    public JsonDocument Rest(string path)
    {
        CountClientCall();
        return client.Rest(path);
    }

    public string RestText(string path)
    {
        CountClientCall();
        return client.RestText(path);
    }

    public void PostStatus(string slug, string sha, string state, string context, string description, string? targetUrl)
    {
        CountClientCall();
        client.PostStatus(slug, sha, state, context, description, targetUrl);
    }
}
