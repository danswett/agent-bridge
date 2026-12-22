using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// docs/design/agent-accounts.md slice 3: a launch may name its own account, from what launch.options offers.
public sealed partial class LaunchFlowTests
{
    LaunchConfig WithTokens(params AgentToken[] tokens) => Config(c => c with { CopilotAccount = "octo-pat", Tokens = tokens });

    [Fact]
    public async Task Options_offer_login_and_the_Copilot_and_Agency_tokens_to_those_two_only_and_say_each_default()
    {
        locator.Installed["agency"] = @"C:\fake\agency.exe";
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var config = WithAccount("agency", new(false, "work"), new AgentToken("work", "copilot", null), new AgentToken("spare", "agency", null), new AgentToken("claude-key", "claude", null));

        var options = await Launcher(config, tokenStore: new FakeTokenStore([])).OptionsAsync();
        var noStore = await Launcher(config).OptionsAsync();

        var copilot = options.Agents.Single(a => a.Id == "copilot");
        var agency = options.Agents.Single(a => a.Id == "agency");
        Assert.Equal(["login", "work", "spare"], copilot.Accounts);
        Assert.Equal(["login", "work", "spare"], agency.Accounts);
        Assert.Null(options.Agents.Single(a => a.Id == "claude").Accounts);
        Assert.Null(copilot.Defaults!.Account);
        Assert.Equal("work", agency.Defaults!.Account);
        Assert.Equal(["login"], noStore.Agents.Single(a => a.Id == "copilot").Accounts);
    }

    [Fact]
    public async Task A_launch_naming_a_token_uses_it_over_the_configured_source_and_says_so_in_launched()
    {
        var account = new FakeAccount(LaunchAccount.Allowed("unused"));
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/work"] = "fake-work-pat" });

        var result = await Launcher(WithTokens(new AgentToken("work", "copilot", "dswett")), account: account, tokenStore: store)
            .LaunchAsync(LaunchOf() with { Account = "work" }, "phone");

        Assert.Equal("fake-work-pat", Assert.Single(starter.Specs).Environment!["COPILOT_GITHUB_TOKEN"]);
        Assert.Equal([("work", "fake-work-pat", (string?)"dswett")], account.Named);
        Assert.Empty(account.Asked);
        Assert.Equal("work", result.Launched?.Account);
    }

    [Fact]
    public async Task A_launch_naming_login_skips_the_check_and_clears_every_token_override_in_the_child()
    {
        var account = new FakeAccount(LaunchAccount.Refuse("never"));

        var result = await Launcher(WithAccount("copilot", new(false, "work"), new AgentToken("work", "copilot", null)), account: account)
            .LaunchAsync(LaunchOf() with { Account = "login" }, "phone");

        var environment = Assert.Single(starter.Specs).Environment!;
        Assert.All(new[] { "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" }, name => Assert.Null(environment[name]));
        Assert.Empty(account.Asked);
        Assert.Empty(account.Named);
        Assert.Equal("login", result.Launched?.Account);
    }

    [Theory]
    [InlineData("copilot", "nope")]
    [InlineData("copilot", "claude-key")]
    [InlineData("claude", "login")]
    public async Task A_launch_naming_an_account_its_agent_does_not_offer_is_refused_before_any_store_read_or_process(string agent, string name)
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var store = new FakeTokenStore(new() { ["AgentBridge/agent-token/" + name] = "fake-pat" });
        var account = new FakeAccount(LaunchAccount.Allowed("unused"));

        var result = await Launcher(WithTokens(new AgentToken("claude-key", "claude", null)), account: account, tokenStore: store)
            .LaunchAsync(LaunchOf(agent) with { Account = name }, "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("account not offered", result.Reason);
        Assert.Empty(store.Reads);
        Assert.Empty(account.Named);
        Assert.Empty(starter.Specs);
    }

    [Theory]
    [InlineData("work\nlaunch forged line")]
    [InlineData("-work")]
    [InlineData("")]
    [InlineData("Login")]
    [InlineData("default")]
    [InlineData("DEFAULT")]
    public async Task A_malformed_account_is_refused_before_anything_logs_it(string account)
    {
        var result = await Launcher(WithTokens(new AgentToken("work", "copilot", null)), account: new FakeAccount(LaunchAccount.Allowed("unused")))
            .LaunchAsync(LaunchOf() with { Account = account }, "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("the account is not login or a token name", result.Reason);
        Assert.DoesNotContain(logged, l => l.Contains("forged"));
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public void An_agent_launch_may_name_an_account()
    {
        using var request = System.Text.Json.JsonDocument.Parse("""{"request":"6f1c2b9e-1d2a-4c3b-8e7f-0a1b2c3d4e5f","agent":"copilot","workspace":"App","permissions":"ask","account":"work"}""");

        Assert.Null(AgentLaunchRequestCheck.Check(request.RootElement, []));
    }
}
