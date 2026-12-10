using AgentBridge.Protocol;
using Xunit;

public sealed class LaunchLifecycleFlowTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_follower_that_expires_reports_its_observed_session_without_claiming_a_process_failure(bool registers)
    {
        starter.Registers = registers;
        screens.Rows = null;
        var launcher = Launcher(Config(), wait: TimeSpan.FromSeconds(1), readyWait: TimeSpan.FromSeconds(1), follow: TimeSpan.FromSeconds(2));
        var ended = new TaskCompletionSource<(Guid Request, string? Session)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = 0;
        launcher.RequestFollowingEnded += (id, session) => ended.TrySetResult((id, session));
        launcher.RequestFailed += _ => Interlocked.Increment(ref failures);
        var id = Guid.NewGuid();

        var result = await launcher.LaunchAsync(new LaunchRequest
        { Request = id.ToString("D"), Agent = "copilot", Workspace = "App" }, "fixture");

        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        var finished = await ended.Task.WaitAsync(Patience);
        Assert.Equal(id, finished.Request);
        Assert.Equal(registers, finished.Session is not null);
        if (registers) { Assert.NotNull(source.Get(finished.Session!)); }
        Assert.Equal(0, failures);
        Assert.Single(launcher.LaunchedProcesses());
    }
}
