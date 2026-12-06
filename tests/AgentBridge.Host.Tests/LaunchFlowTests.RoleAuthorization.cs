using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class LaunchFlowTests
{
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public async Task Role_authorization_captures_host_provenance_for_only_the_live_credential_process(bool hasRole, int depth)
    {
        var (launcher, session) = await PersonLaunch(new { agent = "copilot", workspace = "API",
            prompt = "go", coordinatorRole = hasRole ? "Quality" : null });
        var process = source.ProcessOf(session)!;
        const string device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var folder = Directory.CreateDirectory(Path.Combine(f.Root, "role-auth")).FullName;
        var credentials = new AgentCredentials(folder, device);
        var token = credentials.Mint(session, "person-launch", process.Id, process.StartedAt!.Value,
            AgentProtocol.ScopeReadReplyLaunch, depth: depth);
        var caller = credentials.Check(token, new([new PeerProcess(process.Id, process.StartedAt.Value, "agent.exe")], true)).Accepted!;
        if (!hasRole)
        {
            Assert.Throws<FleetLaunchDenied>(() => FleetRoleAuthorization.CaptureLocal(credentials, caller, launcher, "owner", device, "quality-2"));
            return;
        }
        var captured = FleetRoleAuthorization.CaptureLocal(credentials, caller, launcher, "owner", device, "quality-2");
        Assert.Equal("Quality", captured.RecordedCoordinatorRole);
        Assert.Equal("quality-2", captured.Seat);
        Assert.Equal(session, captured.Subject.Session);
        Assert.Throws<FleetLaunchDenied>(() => FleetRoleAuthorization.CaptureLocal(credentials,
            caller with { RootPid = process.Id + 1 }, launcher, "owner", device, "quality-2"));
    }
}
