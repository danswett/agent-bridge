using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class LaunchReplyActivityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Proven_precreation_failure_is_distinct_from_an_uncertain_starter_exception(bool proven)
    {
        await using var r = new Rig(remote: false, startupTree: _ => new StartupTree());
        r.StartFailure = proven ? new AgentNotCreatedException(new SessionConsoleUnavailableException(new IOException())) : new IOException();
        var request = Guid.NewGuid();
        var result = await r.Launcher.LaunchAsync(new LaunchRequest { Request = request.ToString(), Agent = "copilot", Resume = Rig.Id }, "fixture");
        Assert.Equal(proven ? LaunchOutcome.Refused : LaunchOutcome.Failed, result.Outcome);
        Assert.Equal(proven ? StartupExit.NoProcess : StartupExit.AbortUnverified, r.Launcher.Startup!.Observe(request));
        if (!proven) { Assert.Equal("abort-unverified", result.Code); }
    }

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
