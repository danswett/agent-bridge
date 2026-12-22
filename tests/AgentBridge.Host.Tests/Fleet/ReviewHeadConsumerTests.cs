using System.Net;
using System.Text;
using System.Text.Json;
using AgentBridge.Host;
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

// S4a-2: as the chief seat holder, a current head's needed families are claimed for handover; final and live-claimed ones are not.
public sealed class ReviewNeedClaimerTests
{
    static readonly string Head = new('a', 40);
    readonly List<JsonElement> sent = [];
    object[] records = [];
    string? coordinator = "chief-1";
    Func<string, string?> claimError = _ => null;

    ReviewNeedClaimer Claimer(params string[] families) => new((message, _) =>
    {
        var m = JsonSerializer.SerializeToElement(message(sent.Count + 1));
        sent.Add(m);
        object reply = m.GetProperty("t").GetString() == "review-read"
            ? new { t = "review-result", id = sent.Count, error = (string?)null, head = Head, records }
            : new { t = "review-result", id = sent.Count, error = claimError(m.GetProperty("family").GetString()!) };
        return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(reply));
    }, () => coordinator, families.Length == 0 ? ["gpt", "claude"] : families, new Dictionary<string, string> { ["gpt"] = "gpt-6.1-sol", ["claude"] = "claude-sonnet-5.5" });

    static (string, bool) Of(ReviewNeedClaimer.Outcome o) => (string.Join(",", o.Claimed), o.Settled);

    [Fact]
    public async Task Each_needed_family_is_claimed_for_handover_as_the_chief_seat_holder()
    {
        records = [new { family = "gpt", state = "needed" }];
        var outcome = await Claimer().ClaimAsync("danswett/agent-bridge", 7300, Head);
        Assert.Equal(("gpt,claude", true), Of(outcome));
        Assert.Equal("chief-1", sent[0].GetProperty("readerSession").GetString());
        var claims = sent.Skip(1).ToList();
        Assert.All(claims, c => Assert.True(c.GetProperty("handover").GetBoolean() && c.GetProperty("readerSession").GetString() == "chief-1" && c.GetProperty("head").GetString() == Head));
        Assert.Equal(["gpt-6.1-sol", "claude-sonnet-5.5"], claims.Select(c => c.GetProperty("model").GetString()));
    }

    [Fact]
    public async Task Final_and_claimed_families_another_hosts_claim_and_no_chief_seat_claim_nothing()
    {
        records = [new { family = "gpt", state = "final" }, new { family = "claude", state = "claimed" }];
        Assert.Equal(("", true), Of(await Claimer().ClaimAsync("danswett/agent-bridge", 7300, Head)));
        Assert.Single(sent);
        records = [];
        claimError = f => f == "gpt" ? "held" : null;                    // another host's claim: settled, nothing to retry
        Assert.Equal(("claude", true), Of(await Claimer().ClaimAsync("danswett/agent-bridge", 7300, Head)));
        Assert.Equal(("", true), Of(await Claimer("gpt").ClaimAsync("danswett/agent-bridge", 7300, Head))); // only the configured families
        claimError = f => f == "gpt" ? "unavailable" : null;             // retryable
        Assert.Equal(("claude", false), Of(await Claimer().ClaimAsync("danswett/agent-bridge", 7300, Head)));
        coordinator = null;
        sent.Clear();
        Assert.Equal(("", false), Of(await Claimer().ClaimAsync("danswett/agent-bridge", 7300, Head)));
        Assert.Empty(sent);
    }
}

public sealed class ReviewSettingsTests
{
    static (ReviewSettings Settings, IReadOnlyList<string> Problems) Read(string json) => ReviewSettings.Read(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void The_consumer_is_on_only_with_a_model_for_every_family_and_otherwise_off_with_the_reason()
    {
        Assert.False(ReviewSettings.Read(null).Settings.Consumer);
        var on = Read("""{"consumer":true,"models":{"gpt":"g","claude":"c"}}""");
        Assert.Equal((true, 0), (on.Settings.Consumer, on.Problems.Count));
        Assert.Equal(["gpt", "claude"], on.Settings.Families);
        Assert.Equal(["gpt"], Read("""{"consumer":true,"families":["gpt"],"models":{"gpt":"g"}}""").Settings.Families);
        foreach (var bad in new[]
        {
            """{"consumer":true,"models":{"gpt":"g"}}""", """{"consumer":"yes","models":{"gpt":"g","claude":"c"}}""",
            """{"consumer":true,"families":["gpt","gpt"],"models":{"gpt":"g"}}""", """{"consumer":true,"families":["opus"],"models":{"gpt":"g"}}""",
            """{"consumer":true,"families":[],"models":{"gpt":"g"}}""", """{"consumer":true,"models":{"gpt":"g","claude":7}}""",
            """{"consumer":true,"models":{"gpt":"g","claude":"c","opus":"o"}}""", """{"consumer":true,"models":{"gpt":"g","claude":"c"},"other":1}""",
            """{"consumer":true,"models":{"gpt":"g","gpt":"h","claude":"c"}}""", "[]",
            """{"consumer":false,"consumer":true,"models":{"gpt":"g","claude":"c"}}""",
        })
        {
            var (settings, problems) = Read(bad);
            Assert.False(settings.Consumer, bad);
            Assert.NotEmpty(problems);
        }
    }

    [Fact]
    public void The_reader_workspace_is_an_optional_label_and_a_bad_one_turns_the_consumer_off()
    {
        Assert.Null(Read("""{"consumer":true,"models":{"gpt":"g","claude":"c"}}""").Settings.Workspace);
        Assert.Equal("reviews", Read("""{"consumer":true,"models":{"gpt":"g","claude":"c"},"workspace":"reviews"}""").Settings.Workspace);
        foreach (var bad in new[] { "\"\"", "\" reviews\"", "7", "\"a\\u0001b\"", $"\"{new string('w', 129)}\"" })
        {
            var (settings, problems) = Read($$"""{"consumer":true,"models":{"gpt":"g","claude":"c"},"workspace":{{bad}}}""");
            Assert.False(settings.Consumer, bad);
            Assert.Null(settings.Workspace);
            Assert.Contains(problems, p => p.StartsWith("review.workspace", StringComparison.Ordinal));
        }
    }
}