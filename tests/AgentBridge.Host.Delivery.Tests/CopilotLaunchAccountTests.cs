using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using Xunit;

namespace AgentBridge.Host.Delivery.Tests;

// #1518: the account check a Copilot launch makes before anything is created. Tokens are fakes.
public sealed class CopilotLaunchAccountTests
{
    const string Token = "fake-pat-not-a-secret";
    static readonly Uri Who = new("https://api.github.com/user");

    sealed class Http(Func<Uri, UsageHttpResponse> answer) : IUsageHttp
    {
        public readonly List<(Uri Uri, string Authorization)> Calls = [];
        public Task<UsageHttpResponse> GetAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken)
        {
            Calls.Add((uri, headers.First(h => h.Key == "Authorization").Value));
            return Task.FromResult(answer(uri));
        }
    }

    static UsageHttpResponse Json(string body) => new(200, body);

    static Http Answers(string login, string quota) =>
        new(uri => uri == Who ? Json($$"""{"login":"{{login}}"}""") : Json(quota));

    static CopilotLaunchAccount Account(Http http, string? token = Token, List<string>? log = null) =>
        new(http, () => token, log is null ? null : log.Add);

    [Fact]
    public async Task A_valid_token_with_quota_is_handed_back_and_both_calls_use_that_same_token()
    {
        var http = Answers("octo-pat", """{"quota_snapshots":{"premium_interactions":{"remaining":40,"entitlement":300}}}""");

        var result = await Account(http).CheckAsync(null, CancellationToken.None);

        Assert.Equal(Token, result.Token);
        Assert.Null(result.Refusal);
        Assert.Equal(2, http.Calls.Count);
        Assert.All(http.Calls, c => Assert.Equal($"token {Token}", c.Authorization));
    }

    [Fact]
    public async Task No_token_in_the_user_environment_refuses_without_calling_GitHub()
    {
        var http = Answers("octo-pat", "{}");

        var result = await Account(http, token: " ").CheckAsync(null, CancellationToken.None);

        Assert.Contains("COPILOT_GITHUB_TOKEN is not set", result.Refusal);
        Assert.Empty(http.Calls);
    }

    [Fact]
    public async Task A_token_for_another_login_than_launch_copilotAccount_refuses_but_any_login_passes_when_it_is_unset()
    {
        var quota = """{"quota_snapshots":{"premium_interactions":{"remaining":5}}}""";

        var wrong = await Account(Answers("danswett", quota)).CheckAsync("octo-pat", CancellationToken.None);
        var unset = await Account(Answers("danswett", quota)).CheckAsync(null, CancellationToken.None);
        var sameCase = await Account(Answers("Octo-Pat", quota)).CheckAsync("octo-pat", CancellationToken.None);

        Assert.Contains("belongs to danswett", wrong.Refusal);
        Assert.Equal(Token, unset.Token);
        Assert.Equal(Token, sameCase.Token);
    }

    // Owner P0, Dec 13: a quota reading never refuses; none left, or a quota answer that cannot be read, is logged and allowed.
    [Fact]
    public async Task Zero_or_unreadable_quota_is_logged_and_allowed_never_refused()
    {
        var log = new List<string>();

        var zero = await Account(Answers("octo-pat", """{"quota_snapshots":{"premium_interactions":{"remaining":0}}}"""), log: log).CheckAsync(null, CancellationToken.None);
        var absent = await Account(Answers("octo-pat", """{"quota_snapshots":{}}"""), log: log).CheckAsync(null, CancellationToken.None);
        var calls = 0;
        var noQuota = await Account(new Http(_ => ++calls == 1 ? new UsageHttpResponse(200, """{"login":"octo-pat"}""") : new UsageHttpResponse(404, "")), log: log)
            .CheckAsync(null, CancellationToken.None);

        Assert.Equal((Token, Token, Token), (zero.Token, absent.Token, noQuota.Token));
        Assert.Null(zero.Refusal);
        Assert.Contains(log, l => l.Contains("no premium interactions left this month (launching anyway)"));
        Assert.Contains(log, l => l.Contains("quota not reported"));
        Assert.Contains(log, l => l.Contains("quota could not be read"));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task A_rejected_token_refuses_and_never_falls_back(int status)
    {
        var http = new Http(_ => new UsageHttpResponse(status, ""));

        var result = await Account(http).CheckAsync(null, CancellationToken.None);

        Assert.Contains("GitHub refused COPILOT_GITHUB_TOKEN", result.Refusal);
        Assert.Single(http.Calls);
    }

    [Fact]
    public async Task A_check_that_cannot_complete_refuses_as_could_not_check_the_account()
    {
        var unreachable = new Http(_ => throw new HttpRequestException("name resolution failed for " + Token));
        var serverError = new Http(_ => new UsageHttpResponse(502, ""));

        var a = await Account(unreachable).CheckAsync(null, CancellationToken.None);
        var b = await Account(serverError).CheckAsync(null, CancellationToken.None);

        Assert.StartsWith("could not check the account", a.Refusal);
        Assert.StartsWith("could not check the account", b.Refusal);
    }

    [Fact]
    public async Task Neither_the_log_nor_a_refusal_ever_contains_the_token()
    {
        var log = new List<string>();
        var results = new[]
        {
            await Account(Answers("octo-pat", """{"quota_snapshots":{"premium_interactions":{"remaining":3}}}"""), log: log).CheckAsync(null, CancellationToken.None),
            await Account(Answers("danswett", "{}"), log: log).CheckAsync("octo-pat", CancellationToken.None),
            await Account(new Http(_ => throw new HttpRequestException(Token)), log: log).CheckAsync(null, CancellationToken.None),
        };

        Assert.DoesNotContain(log, l => l.Contains(Token));
        Assert.DoesNotContain(results, r => r.Refusal?.Contains(Token) == true);
        Assert.Contains(log, l => l.Contains("octo-pat") && l.Contains($"{Token.Length} characters"));
    }

    [Fact]
    public async Task A_named_token_is_checked_as_given_and_its_refusals_name_it_never_the_value_nor_the_environment_variable()
    {
        const string Named = "fake-named-pat-not-a-secret";
        var quota = """{"quota_snapshots":{"premium_interactions":{"remaining":5}}}""";
        var http = Answers("dswett", quota);

        var ok = await Account(http, token: null).CheckTokenAsync("work", Named, "dswett", CancellationToken.None);
        var wrong = await Account(Answers("danswett", quota), token: null).CheckTokenAsync("work", Named, "dswett", CancellationToken.None);
        var junk = await Account(http, token: null).CheckTokenAsync("work", "not a token", null, CancellationToken.None);

        Assert.Equal(Named, ok.Token);
        Assert.All(http.Calls, c => Assert.Equal($"token {Named}", c.Authorization));
        Assert.Contains("token 'work' belongs to danswett", wrong.Refusal);
        Assert.Contains("token 'work'", junk.Refusal);
        Assert.Equal(2, http.Calls.Count);
        foreach (var refusal in new[] { wrong.Refusal!, junk.Refusal! })
        {
            Assert.DoesNotContain(Named, refusal);
            Assert.DoesNotContain("COPILOT_GITHUB_TOKEN", refusal);
        }
    }

    // #8449 (#7183 CCR): every refusal of a named token's check names the token, including those where GitHub never said whose it is.
    [Theory]
    [InlineData("unreachable")]
    [InlineData("502")]
    [InlineData("unreadable")]
    [InlineData("no login")]
    public async Task A_named_tokens_check_that_cannot_complete_names_the_token(string failure)
    {
        var http = new Http(_ => failure switch
        {
            "unreachable" => throw new HttpRequestException("name resolution failed"),
            "502" => new UsageHttpResponse(502, ""),
            "unreadable" => new UsageHttpResponse(200, "not json"),
            _ => new UsageHttpResponse(200, "{}"),
        });

        var result = await Account(http, token: null).CheckTokenAsync("work", "fake-named-pat-not-a-secret", null, CancellationToken.None);

        Assert.StartsWith("could not check the account for token 'work'", result.Refusal);
    }

    [Fact]
    public async Task A_named_token_check_that_cannot_complete_names_the_token()
    {
        const string Named = "fake-named-pat-not-a-secret";
        var checks = new[]
        {
            new Http(_ => throw new TaskCanceledException("timed out")),
            new Http(_ => new UsageHttpResponse(502, "")),
            new Http(_ => Json("""{"id":1}""")),
            new Http(_ => Json("not json")),
        };

        foreach (var http in checks)
        {
            var result = await Account(http, token: null).CheckTokenAsync("work", Named, null, CancellationToken.None);

            Assert.StartsWith("could not check the account for token 'work'", result.Refusal);
            Assert.DoesNotContain(Named, result.Refusal);
        }
    }
}