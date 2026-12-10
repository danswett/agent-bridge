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

    [Fact]
    public async Task Discovery_before_readiness_keeps_verification_until_the_exited_tree_is_reconciled()
    {
        var tree = new StartupTree();
        await using var r = new Rig(remote: false, startupTree: _ => tree.Disposed ? null : tree);
        var failures = 0;
        r.Launcher.RequestFailed += _ => failures++;
        await r.BeginAsync(followed: false);
        Assert.False(tree.Disposed);
        tree.Active = 0;
        r.Gone = true;
        await r.LeaveAsync();
        await r.EndFollowingAsync();
        Assert.Equal(1, failures);
        Assert.Equal(StartupExit.Exited, r.Launcher.Startup!.Observe(r.LastRequest));
        Assert.True(tree.Disposed);
    }

    [Fact]
    public async Task Discovery_without_readiness_releases_verification_when_following_ends_without_claiming_exit()
    {
        var tree = new StartupTree();
        await using var r = new Rig(remote: false, startupTree: _ => tree.Disposed ? null : tree);
        var failures = 0;
        r.Launcher.RequestFailed += _ => failures++;
        await r.BeginAsync(followed: false);
        Assert.False(tree.Disposed);
        await r.EndFollowingAsync();
        Assert.True(tree.Disposed);
        Assert.Equal(0, failures);
        Assert.Equal(StartupExit.AbortUnverified, r.Launcher.Startup!.Observe(r.LastRequest));
    }

    [Fact]
    public async Task Missing_startup_storage_is_a_proven_precreation_failure()
    {
        await using var r = new Rig(remote: false, startupTree: _ => new StartupTree(), startupStorage: false);
        var result = await r.Launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Resume = Rig.Id }, "fixture");
        Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.NotEqual("abort-unverified", result.Code);
        Assert.Equal(default, r.LastStartedAt);
    }

    [Fact]
    public async Task Unwritable_no_process_proof_does_not_escape_the_start_failure_cleanup()
    {
        await using var r = new Rig(remote: false, startupTree: _ => new StartupTree());
        r.StartFailure = new AgentNotCreatedException(new IOException());
        var request = Guid.NewGuid();
        Directory.CreateDirectory(r.StartupFolder);
        Directory.CreateDirectory(Path.Combine(r.StartupFolder, request.ToString("N") + ".json"));
        var result = await r.Launcher.LaunchAsync(new LaunchRequest { Request = request.ToString(), Agent = "copilot", Resume = Rig.Id }, "fixture");
        Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.NotEqual("abort-unverified", result.Code);
        Assert.Contains(r.Logged, line => line.Contains("no-process proof", StringComparison.Ordinal));
    }

    sealed class StartupTree : IStartupProcessTree
    {
        public uint Active = 2;
        public bool Disposed;
        public bool Matches(Started started) => true;
        public uint? ActiveProcesses() => Active;
        public bool Terminate() { Active = 0; return true; }
        public void Dispose() { Disposed = true; }
    }
}
