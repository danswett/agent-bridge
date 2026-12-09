using AgentBridge.Host.Delivery.Launch;
using Xunit;

public sealed partial class LaunchReplyActivityTests
{
    [Fact]
    public async Task Discovery_never_registering_does_not_prevent_durable_startup_capture_or_its_guarded_abort()
    {
        var tree = new StartupTree();
        await using var r = new Rig(remote: false, startupTree: _ => tree) { Registers = false };
        var failures = 0;
        r.Launcher.RequestFailed += _ => failures++;
        await r.BeginAsync(followed: false);
        var store = Assert.IsType<StartupLaunches>(r.Launcher.Startup);
        Assert.Equal(r.LastStartedAt, store.Identity(r.LastRequest)!.StartedAt);
        r.Gone = true;
        await r.EndFollowingAsync();
        Assert.Equal(0, failures);
        Assert.Equal(StartupExit.Kept, store.Abort(r.LastRequest, () => new(true, false)));
        Assert.Equal(StartupExit.Aborted, store.Abort(r.LastRequest, () => new(false, false)));
    }

    sealed class StartupTree : IStartupProcessTree
    {
        uint active = 2;
        public bool Matches(Started started) => true;
        public uint? ActiveProcesses() => active;
        public bool Terminate() { active = 0; return true; }
        public void Dispose() { }
    }
}
