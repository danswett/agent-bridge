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

    const string Stored = "fake-cli-sign-in-not-a-secret";

    // cli is the CLI's lastLoggedInUser login; stored is the token its /login stored, under that login only.
    static CopilotLaunchAccount Account(Http http, string? token = Token, List<string>? log = null, string? cli = null, string? host = "https://github.com",
        string? stored = Stored, Func<string?>? read = null) =>
        new(http, read ?? (() => token), log is null ? null : log.Add, () => cli is null ? null : (cli, host), login => login == cli ? stored : null, machine: "Lab");

    // #6893: auto spends the PAT when it is set and the CLI's own sign-in when it is not; cli ignores the PAT. Either token
    // is checked with GitHub the same way and handed to the child as COPILOT_GITHUB_TOKEN; neither is logged.
    [Theory]
    [InlineData(CopilotAuth.Auto, Token, true)]
    [InlineData(CopilotAuth.Auto, null, false)]
    [InlineData(CopilotAuth.Cli, Token, false)]
    [InlineData(CopilotAuth.Pat, Token, true)]
    public async Task Launch_copilotAuth_picks_which_credential_the_child_spends(CopilotAuth auth, string? pat, bool spendsPat)
    {
        var http = Answers("octo-pat", "{}");
        var log = new List<string>();

        var result = await Account(http, pat, log, cli: "octo-pat").CheckAsync("octo-pat", auth, CancellationToken.None);

        var spent = spendsPat ? Token : Stored;
        Assert.Equal((spent, (string?)null), (result.Token, result.Refusal));
        Assert.Equal(2, http.Calls.Count);
        Assert.All(http.Calls, c => Assert.Equal($"token {spent}", c.Authorization));
        var said = Assert.Single(log);
        Assert.Contains(spendsPat ? "octo-pat from COPILOT_GITHUB_TOKEN" : "octo-pat from the Copilot CLI's sign-in", said);
        Assert.DoesNotContain(Token, said);
        Assert.DoesNotContain(Stored, said);
    }

    // cli mode never reads the PAT: one that cannot be read does not refuse a good sign-in.
    [Fact]
    public async Task Cli_mode_never_reads_the_PAT()
    {
        var result = await Account(Answers("octo-pat", "{}"), cli: "octo-pat", read: () => throw new InvalidOperationException("read"))
            .CheckAsync(null, CopilotAuth.Cli, CancellationToken.None);

        Assert.Equal(Stored, result.Token);
    }

    [Fact]
    public async Task A_PAT_GitHub_refuses_in_auto_is_not_swapped_for_the_CLI_sign_in()
    {
        var http = new Http(_ => new(401, "{}"));

        var result = await Account(http, cli: "octo-pat").CheckAsync(null, CopilotAuth.Auto, CancellationToken.None);

        Assert.Contains("COPILOT_GITHUB_TOKEN on Lab was rejected by GitHub (401)", result.Refusal);
        Assert.All(http.Calls, c => Assert.Equal($"token {Token}", c.Authorization));
    }

    // The launch.copilotAccount pin is checked against the CLI's lastLoggedInUser before its token is read: another login
    // or none refuses, names the fix and asks GitHub nothing.
    [Theory]
    [InlineData(CopilotAuth.Cli, "OCTO-PAT", null)]
    [InlineData(CopilotAuth.Cli, "danswett", "the Copilot CLI is signed in as danswett, not the account this host is set to launch with (octo-pat); no Copilot session was started; run copilot and /login as octo-pat")]
    [InlineData(CopilotAuth.Auto, "danswett", "the Copilot CLI is signed in as danswett, not the account this host is set to launch with (octo-pat)")]
    [InlineData(CopilotAuth.Cli, null, "the Copilot CLI is not signed in on this machine (its config.json names no lastLoggedInUser), so no Copilot session was started; run copilot and /login as octo-pat")]
    [InlineData(CopilotAuth.Auto, null, "COPILOT_GITHUB_TOKEN is not set and the Copilot CLI is not signed in, so no Copilot session was started; run copilot and /login as octo-pat, or set COPILOT_GITHUB_TOKEN to a token")]
    public async Task The_CLI_sign_in_is_pinned_by_its_login(CopilotAuth auth, string? signedIn, string? said)
    {
        var http = Answers("octo-pat", "{}");

        var result = await Account(http, token: null, cli: signedIn).CheckAsync("octo-pat", auth, CancellationToken.None);

        if (said is null) { Assert.Equal((Stored, (string?)null), (result.Token, result.Refusal)); }
        else { Assert.Contains(said, result.Refusal); Assert.Empty(http.Calls); }
    }

    // The stored token's owner, as GitHub says, must be the login it is stored under and the pin: a mismatch refuses.
    [Theory]
    [InlineData(null)]
    [InlineData("octo-pat")]
    public async Task A_CLI_sign_in_whose_token_GitHub_says_is_another_account_is_refused(string? pin)
    {
        var result = await Account(Answers("someone-else", "{}"), token: null, cli: "octo-pat").CheckAsync(pin, CopilotAuth.Cli, CancellationToken.None);

        Assert.Equal("the Copilot CLI's sign-in belongs to someone-else, not the account this host is set to launch with (octo-pat); no Copilot session was started", result.Refusal);
    }

    // #9624 review: a token pasted into launch.copilotAccount is login-shaped yet never echoed in the refusal or the log.
    [Theory]
    [InlineData("sk-short1")]
    [InlineData("a1B2c3D4e5F6g7H8i9J0k1L2m3N4o5P6")]
    public async Task A_secret_shaped_pin_is_withheld_from_the_refusal_and_the_log(string pin)
    {
        var log = new List<string>();

        var pat = await Account(Answers("octo-pat", "{}"), log: log).CheckAsync(pin, CopilotAuth.Pat, CancellationToken.None);
        var cli = await Account(Answers("octo-pat", "{}"), token: null, log: log, cli: "octo-pat").CheckAsync(pin, CopilotAuth.Cli, CancellationToken.None);

        Assert.All(new[] { pat.Refusal, cli.Refusal }, r => { Assert.Contains("(not a GitHub login,", r); Assert.DoesNotContain(pin, r); });
        Assert.DoesNotContain(log, l => l.Contains(pin, StringComparison.Ordinal));
    }

    // A stored sign-in that is missing or not a token refuses, never falls back to the PAT, and asks GitHub nothing; one
    // GitHub refuses is named as the sign-in.
    [Theory]
    [InlineData(null, "the Copilot CLI is signed in as octo-pat, but its stored sign-in cannot be read here, so no Copilot session was started; run copilot and /login")]
    [InlineData("not a token", "the Copilot CLI is signed in as octo-pat, but its stored sign-in cannot be read here")]
    public async Task A_CLI_sign_in_whose_token_cannot_be_read_is_refused(string? stored, string said)
    {
        var http = Answers("octo-pat", "{}");

        var result = await Account(http, cli: "octo-pat", stored: stored).CheckAsync(null, CopilotAuth.Cli, CancellationToken.None);

        Assert.Contains(said, result.Refusal);
        Assert.Empty(http.Calls);
        var refused = await Account(new Http(_ => new(401, "{}")), token: null, cli: "octo-pat").CheckAsync(null, CopilotAuth.Auto, CancellationToken.None);
        Assert.Contains("the Copilot CLI's sign-in on Lab was rejected by GitHub (401)", refused.Refusal);
    }

    // Q6: the pin names a github.com account. A GHE sign-in with the same login, or one whose host is not named, is refused
    // before any stored token is read.
    [Theory]
    [InlineData("https://ghe.example", "signed in as octo-pat on https://ghe.example, not github.com")]
    [InlineData(null, "signed in as octo-pat on a host its config.json does not name, not github.com")]
    public async Task A_CLI_sign_in_not_on_github_com_is_refused_whatever_its_login(string? host, string said)
    {
        var http = Answers("octo-pat", "{}");

        var result = await Account(http, token: null, cli: "octo-pat", host: host).CheckAsync("octo-pat", CopilotAuth.Cli, CancellationToken.None);

        Assert.Contains(said, result.Refusal);
        Assert.Empty(http.Calls);
    }

    [Fact]
    public async Task Pat_mode_with_no_token_refuses_and_never_uses_the_CLI_sign_in()
    {
        var result = await Account(Answers("octo-pat", "{}"), token: null, cli: "octo-pat").CheckAsync(null, CopilotAuth.Pat, CancellationToken.None);

        Assert.Contains("COPILOT_GITHUB_TOKEN is not set in this user's environment and launch.copilotAuth is pat", result.Refusal);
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
        var log = new List<string>();

        var result = await Account(http, log: log).CheckAsync(null, CancellationToken.None);

        // #9088: the refusal names the credential, the host and GitHub's answer, so the sender knows what to fix; never the token.
        Assert.Contains($"COPILOT_GITHUB_TOKEN on Lab was rejected by GitHub ({status})", result.Refusal);
        Assert.DoesNotContain(Token, result.Refusal);
        Assert.DoesNotContain(log, l => l.Contains(Token));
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

    // #9088: a token pasted into launch.copilotAccount, or a CLI login or host that is not one, is never echoed in a refusal.
    [Fact]
    public async Task A_token_pasted_as_the_pin_login_or_host_is_described_never_echoed()
    {
        const string Pasted = "ghp_0123456789abcdefghijklmnopqrstuvwxyzAB";

        var refusals = new[]
        {
            (await Account(Answers("danswett", "{}")).CheckAsync(Pasted, CancellationToken.None)).Refusal,
            (await Account(Answers("octo-pat", "{}"), token: null, cli: "octo-pat").CheckAsync(Pasted, CopilotAuth.Cli, CancellationToken.None)).Refusal,
            (await Account(Answers("octo-pat", "{}"), token: null, cli: Pasted).CheckAsync("octo-pat", CopilotAuth.Cli, CancellationToken.None)).Refusal,
            (await Account(Answers("octo-pat", "{}"), token: null, cli: "octo-pat", host: Pasted).CheckAsync(null, CopilotAuth.Cli, CancellationToken.None)).Refusal,
        };

        Assert.All(refusals, r => Assert.DoesNotContain(Pasted, r));
        Assert.All(refusals, r => Assert.Contains($"{Pasted.Length} characters", r));
        Assert.Contains("(not a host URL", refusals[3]);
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

    [Fact]
    public async Task A_token_shaped_name_is_withheld_from_every_refusal_and_log_line()
    {
        var pasted = "ghp_" + new string('a', 18) + new string('1', 18);
        var log = new List<string>();
        var quota = """{"quota_snapshots":{"premium_interactions":{"remaining":5}}}""";

        var results = new[]
        {
            await Account(Answers("dswett", quota), token: null, log: log).CheckTokenAsync(pasted, "fake-named-pat-not-a-secret", null, CancellationToken.None),
            await Account(Answers("danswett", quota), token: null, log: log).CheckTokenAsync(pasted, "fake-named-pat-not-a-secret", "dswett", CancellationToken.None),
            await Account(Answers("dswett", quota), token: null, log: log).CheckTokenAsync(pasted, "not a token", null, CancellationToken.None),
            await Account(new Http(_ => new UsageHttpResponse(502, "")), token: null, log: log).CheckTokenAsync(pasted, "fake-named-pat-not-a-secret", null, CancellationToken.None),
        };

        Assert.DoesNotContain(log, l => l.Contains(pasted));
        Assert.DoesNotContain(results, r => r.Refusal?.Contains(pasted) == true);
        Assert.Contains(results, r => r.Refusal?.Contains("(withheld: not a token name)") == true);
    }

    // Q35 P1 on #10115: a token pasted into expectedLogin is withheld from the mismatch refusal and the log, never repeated.
    [Theory]
    [InlineData("ghp_aaaaaaaaaaaaaaaaaa111111111111111111")]
    [InlineData("sk-short1")]
    public async Task A_token_shaped_expected_login_is_withheld_from_the_mismatch_refusal(string pasted)
    {
        var log = new List<string>();
        var quota = """{"quota_snapshots":{"premium_interactions":{"remaining":5}}}""";
        var result = await Account(Answers("danswett", quota), token: null, log: log).CheckTokenAsync("work", "fake-named-pat-not-a-secret", pasted, CancellationToken.None);

        Assert.Contains("token 'work' belongs to danswett", result.Refusal);
        Assert.Contains($"(not a GitHub login, {pasted.Length} characters)", result.Refusal);
        Assert.DoesNotContain(pasted, result.Refusal);
        Assert.DoesNotContain(log, l => l.Contains(pasted));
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