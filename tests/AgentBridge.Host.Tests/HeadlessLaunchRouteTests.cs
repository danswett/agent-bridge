using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// L3 of headless launch (inbox-contract §6): a headless request never reaches the console launcher. It is settled as a console launch is
// (workspace, model, permissions, the launch's Copilot account) and the host's headless path takes the result, or it is refused.
public sealed class HeadlessLaunchRouteTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    static LaunchRequest Request() => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Headless = true, Prompt = "go" };

    sealed class Taken : IHeadlessLauncher
    {
        public readonly List<HeadlessStart> Seen = [];
        public bool Composed { get; init; } = true;
        public Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct)
        {
            Seen.Add(start);
            return Task.FromResult(new LaunchResult(LaunchOutcome.Unconfirmed, "keeper starting"));
        }
    }

    sealed class Account(LaunchAccount answer) : ILaunchAccount
    {
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken) => Task.FromResult(answer);
    }

    [Fact]
    public async Task A_headless_request_is_settled_with_its_account_then_goes_to_the_headless_path_and_never_starts_a_console()
    {
        var taken = new Taken();
        var request = Request() with { Model = "auto", Permissions = LaunchProtocol.AllowAll };
        var result = await Launcher(Config(), headless: taken, account: new Account(LaunchAccount.Allowed("fake-pat-headless")))
            .LaunchAsync(request, "phone");

        Assert.Equal((LaunchOutcome.Unconfirmed, "keeper starting"), (result.Outcome, result.Reason));
        var start = Assert.Single(taken.Seen);
        Assert.Equal(("phone", Guid.Parse(request.Request), Config().Workspaces[0].Path, @"C:\fake\copilot.exe", "auto", true),
            (start.Peer, start.Key, start.Directory, start.Copilot, start.Model, start.AllowAll));
        Assert.Equal("fake-pat-headless", start.Environment["COPILOT_GITHUB_TOKEN"]);
        Assert.Null(start.Environment[Launchers.TokenVariable]);
        Assert.Empty(starter.Specs);
    }

    // The launch form offers its Headless tick only while the host has its headless path, composed, and the person's switch is on.
    [Fact]
    public async Task Launch_options_offer_headless_only_with_the_path_composed_and_the_switch_on()
    {
        Assert.True((await Launcher(Config(), headless: new Taken(), headlessOn: () => true).OptionsAsync()).Headless);
        Assert.Null((await Launcher(Config(), headless: new Taken(), headlessOn: () => false).OptionsAsync()).Headless);
        Assert.Null((await Launcher(Config(), headlessOn: () => true).OptionsAsync()).Headless);
        Assert.Null((await Launcher(Config(), headless: new Taken { Composed = false }, headlessOn: () => true).OptionsAsync()).Headless);
    }

    [Fact]
    public async Task A_headless_request_the_account_check_refuses_reaches_nothing()
    {
        var taken = new Taken();
        var result = await Launcher(Config(), headless: taken, account: new Account(LaunchAccount.Refuse("no premium interactions left"))).LaunchAsync(Request(), "phone");
        Assert.Equal((LaunchOutcome.Refused, "no premium interactions left"), (result.Outcome, result.Reason));
        Assert.Empty(taken.Seen);
        Assert.Empty(starter.Specs);
    }

    // The pilot runs a new Copilot session in a plain approved workspace; an isolated workspace, a resume or another agent is refused.
    [Theory]
    [InlineData("isolated")]
    [InlineData("agency")]
    public async Task The_pilot_takes_only_a_new_copilot_session_in_a_plain_workspace(string which)
    {
        var taken = new Taken();
        var config = which == "isolated" ? Config(c => c with { Workspaces = [c.Workspaces[0] with { Isolate = true }] }) : Config();
        var result = await Launcher(config, headless: taken).LaunchAsync(Request() with { Agent = which == "agency" ? "agency" : "copilot" }, "phone");
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(taken.Seen);
        Assert.Empty(starter.Specs);
    }

    // Not composed (its first prompt could be neither held nor delivered): refused like no path at all, before the account is checked.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_headless_path_or_with_one_not_composed_it_is_refused_and_never_starts_a_console(bool present)
    {
        var taken = new Taken { Composed = false };
        var result = await Launcher(Config(), headless: present ? taken : null, account: new Account(LaunchAccount.Refuse("account checked"))).LaunchAsync(Request(), "phone");

        Assert.Equal((LaunchOutcome.Refused, "headless launch is not available on this host"), (result.Outcome, result.Reason));
        Assert.Empty(taken.Seen);
        Assert.Empty(starter.Specs);
    }
}