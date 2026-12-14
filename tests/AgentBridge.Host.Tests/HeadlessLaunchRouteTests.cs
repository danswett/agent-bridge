using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

// L3 of headless launch (inbox-contract §6): a headless request never reaches the console launcher. The host's headless path takes it, or
// it is refused; until that path is composed, the host's own refusal names agents.headless.copilot while it is off.
public sealed class HeadlessLaunchRouteTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    static LaunchRequest Request() => new() { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Headless = true, Prompt = "go" };

    sealed class Taken : IHeadlessLauncher
    {
        public readonly List<(LaunchRequest Request, string Peer)> Seen = [];
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, Guid key, string peer, CancellationToken ct)
        {
            Seen.Add((request, peer));
            return Task.FromResult(new LaunchResult(LaunchOutcome.Unconfirmed, "keeper starting"));
        }
    }

    [Fact]
    public async Task A_headless_request_goes_to_the_headless_path_and_never_starts_a_console()
    {
        var taken = new Taken();
        var result = await Launcher(Config(), headless: taken).LaunchAsync(Request(), "phone");

        Assert.Equal((LaunchOutcome.Unconfirmed, "keeper starting"), (result.Outcome, result.Reason));
        Assert.Equal("phone", Assert.Single(taken.Seen).Peer);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task Without_a_headless_path_it_is_refused_and_never_starts_a_console()
    {
        var result = await Launcher(Config()).LaunchAsync(Request(), "phone");

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("headless", result.Reason);
        Assert.Empty(starter.Specs);
    }

    [Theory]
    [InlineData(false, "agents.headless.copilot is off on this host")]
    [InlineData(true, "headless launch is not available on this host yet")]
    public async Task The_hosts_headless_path_refuses_naming_the_setting_while_it_is_off(bool on, string reason)
    {
        var result = await new HeadlessLauncher(() => on).LaunchAsync(Request(), Guid.NewGuid(), "phone", CancellationToken.None);
        Assert.Equal((LaunchOutcome.Refused, reason), (result.Outcome, result.Reason));
    }
}
