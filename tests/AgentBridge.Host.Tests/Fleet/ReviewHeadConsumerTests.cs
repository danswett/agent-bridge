using System.Net;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The host side of review-head hints (review-records.md S3): a hint is acted on only when one fresh read shows that head current
// and the pull request not a draft; stale, draft, unreadable and malformed hints are dropped, and a head is acted on once.
public sealed class ReviewHeadConsumerTests
{
    static readonly string Head = new('a', 40), Newer = new('b', 40);
    readonly FakeTimeProvider time = new(DateTimeOffset.UnixEpoch);
    readonly List<(string, int, string)> claimed = [];
    ReviewHeadConsumer.Head? current = new(Head, false);
    int reads;
    bool settles = true;

    ReviewHeadConsumer Consumer() => new((repo, pr, _) => { reads++; return Task.FromResult(current); },
        (repo, pr, head, _) => { claimed.Add((repo, pr, head)); return Task.FromResult(settles); }, time);

    static JsonElement Hint(string head, string repository = "danswett/agent-bridge", int pr = 7298) =>
        JsonSerializer.SerializeToElement(new { t = "review-head", repository, pr, head });

    [Fact]
    public async Task Only_a_current_non_draft_head_is_claimed_and_only_once()
    {
        var consumer = Consumer();
        Assert.True(await consumer.HandleAsync(Hint(Head)));
        Assert.False(await consumer.HandleAsync(Hint(Head)));
        Assert.Equal([("danswett/agent-bridge", 7298, Head)], claimed);
        Assert.Equal(1, reads);

        current = new(Newer, false);
        Assert.False(await consumer.HandleAsync(Hint(Head, pr: 1)));      // stale: GitHub has moved on
        current = new(Head, true);
        Assert.False(await consumer.HandleAsync(Hint(Head, pr: 2)));      // draft
        current = null;
        Assert.False(await consumer.HandleAsync(Hint(Head, pr: 3)));      // unreadable
        Assert.False(await consumer.HandleAsync(Hint(Head.ToUpperInvariant(), pr: 4)));
        Assert.False(await consumer.HandleAsync(Hint(Head, repository: "no-slash")));
        Assert.Single(claimed);

        // A dropped hint may be tried again; an acted one only after the window.
        current = new(Head, false);
        Assert.True(await consumer.HandleAsync(Hint(Head, pr: 3)));
        time.Advance(ReviewHeadConsumer.Recent);
        Assert.True(await consumer.HandleAsync(Hint(Head)));
    }

    [Fact]
    public async Task An_unsettled_claim_is_retried_by_the_next_hint_and_a_mistyped_hint_is_dropped()
    {
        var consumer = Consumer();
        settles = false;                                                  // no chief seat yet, or the relay unavailable
        Assert.False(await consumer.HandleAsync(Hint(Head)));
        settles = true;
        Assert.True(await consumer.HandleAsync(Hint(Head)));
        Assert.Equal(2, claimed.Count);
        foreach (var bad in new object[] { new { repository = "a/b", pr = "7", head = Head }, new { repository = "a/b", pr = 7, head = 7 }, new { repository = 1, pr = 7, head = Head } })
        { Assert.False(await consumer.HandleAsync(JsonSerializer.SerializeToElement(bad))); }
        Assert.Equal(2, claimed.Count);
    }

    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public HttpRequestMessage? Seen;
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            (Seen, Body) = (request, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct));
            return answer(request);
        }
    }

    static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    [Fact]
    public async Task The_head_read_is_one_graphql_query_with_the_token_and_anything_unexpected_is_unreadable()
    {
        var handler = new Handler(_ => Json(new { data = new { repository = new { pullRequest = new { headRefOid = Head.ToUpperInvariant(), isDraft = false } } } }));
        var head = await new GitHubHeadReader(handler, () => "secret-token").ReadAsync("danswett/agent-bridge", 7298, default);
        Assert.Equal(new ReviewHeadConsumer.Head(Head, false), head);
        Assert.Equal(("https://api.github.com/graphql", "Bearer", "secret-token"), (handler.Seen!.RequestUri!.ToString(), handler.Seen.Headers.Authorization!.Scheme, handler.Seen.Headers.Authorization.Parameter));
        Assert.Contains("\"number\":7298", handler.Body);

        Assert.Null(await new GitHubHeadReader(new Handler(_ => Json(new { }, HttpStatusCode.Unauthorized)), () => "t").ReadAsync("a/b", 1, default));
        Assert.Null(await new GitHubHeadReader(new Handler(_ => Json(new { data = new { repository = (object?)null } })), () => "t").ReadAsync("a/b", 1, default));
        Assert.Null(await new GitHubHeadReader(new Handler(_ => Json(new { data = (object?)null, errors = new[] { new { message = "x" } } })), () => "t").ReadAsync("a/b", 1, default));
        Assert.Null(await new GitHubHeadReader(new Handler(_ => Json(new[] { 1 })), () => "t").ReadAsync("a/b", 1, default));
        var unused = new Handler(_ => throw new InvalidOperationException("no request without a token"));
        Assert.Null(await new GitHubHeadReader(unused, () => null).ReadAsync("a/b", 1, default));
        Assert.Null(unused.Seen);
    }
}
