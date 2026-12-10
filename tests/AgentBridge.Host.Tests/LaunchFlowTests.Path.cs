using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class PathLaunchFlowTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Fact]
    public async Task A_host_launched_session_disables_dotnet_first_run_user_PATH_writes()
    {
        var result = await Launcher(Config()).LaunchAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App",
        }, "phone");

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal("0", Assert.Single(starter.Specs).Environment!.GetValueOrDefault("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"));
    }
}
