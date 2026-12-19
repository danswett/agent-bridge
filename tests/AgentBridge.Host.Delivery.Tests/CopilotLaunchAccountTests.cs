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

    static CopilotLaunchAccount Account(Http http, string? token = Token, List<string>? log = null, (string Login, string? Token)? cli = null) =>
        new(http, () => token, log is null ? null : log.Add, () => cli);

    const string CliToken = "fake-cli-sign-in-not-a-secret";

    // #6893: auto spends the PAT when it is set and the CLI's own sign-in when it is not; pat and cli spend only theirs.
    [Theory]
    [InlineData(CopilotAuth.Auto, Token, Token)]
    [InlineData(CopilotAuth.Auto, null, CliToken)]
    [InlineData(CopilotAuth.Cli, Token, CliToken)]
    [InlineData(CopilotAuth.Pat, Token, Token)]
    public async Task Launch_copilotAuth_picks_which_credential_the_child_spends(CopilotAuth auth, string? pat, string spent)
    {
        var http = Answers("octo-pat", "{}");
        var log = new List<string>();

        var result = await Account(http, pat, log, ("octo-pat", CliToken)).CheckAsync(null, auth, CancellationToken.None);

        Assert.Equal(spent, result.Token);
        Assert.All(http.Calls, c => Assert.Equal($"token {spent}", c.Authorization));
        Assert.Contains(spent == CliToken ? "octo-pat from the Copilot CLI's sign-in" : "octo-pat from COPILOT_GITHUB_TOKEN", Assert.Single(log));
    }

    [Fact]
    public async Task A_PAT_GitHub_refuses_is_not_swapped_for_the_CLI_sign_in()
    {
        var http = new Http(_ => new(401, "{}"));

        var result = await Account(http, cli: ("octo-pat", CliToken)).CheckAsync(null, CopilotAuth.Auto, CancellationToken.None);

        Assert.Contains("GitHub refused COPILOT_GITHUB_TOKEN (401)", result.Refusal);
        Assert.All(http.Calls, c => Assert.Equal($"token {Token}", c.Authorization));
    }

    [Theory]
    [InlineData(CopilotAuth.Auto, false, "COPILOT_GITHUB_TOKEN is not set and the Copilot CLI is not signed in, so no Copilot session was started; run copilot and sign in with /login, or set COPILOT_GITHUB_TOKEN to a token")]
    [InlineData(CopilotAuth.Cli, false, "the Copilot CLI is not signed in on this machine, so no Copilot session was started; run copilot and sign in with /login")]
    [InlineData(CopilotAuth.Auto, true, "the Copilot CLI is signed in as danswett, but its stored sign-in cannot be read here")]
    [InlineData(CopilotAuth.Pat, true, "COPILOT_GITHUB_TOKEN is not set in this user's environment and launch.copilotAuth is pat")]
    public async Task A_launch_with_no_credential_to_spend_says_which_is_missing_and_asks_GitHub_nothing(CopilotAuth auth, bool signedIn, string said)
    {
        var http = Answers("octo-pat", "{}");

        var result = await Account(http, token: null, cli: signedIn ? ("danswett", null) : null).CheckAsync(null, auth, CancellationToken.None);

        Assert.Contains(said, result.Refusal);
        Assert.Empty(http.Calls);
    }

    // The launch.copilotAccount pin holds for the CLI's sign-in too, so a CLI signed in as another login is refused, not spent.
    [Fact]
    public async Task A_CLI_signed_in_as_another_login_than_launch_copilotAccount_refuses()
    {
        var result = await Account(Answers("danswett", "{}"), token: null, cli: ("danswett", CliToken)).CheckAsync("octo-pat", CopilotAuth.Auto, CancellationToken.None);

        Assert.Contains("the Copilot CLI's sign-in belongs to danswett, not the account this host is set to launch with (octo-pat)", result.Refusal);
        Assert.Null(result.Token);
    }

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
}
