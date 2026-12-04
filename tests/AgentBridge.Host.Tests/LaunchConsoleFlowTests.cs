using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed class LaunchConsoleFlowTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Fact]
    public async Task An_unreadable_console_observed_after_start_is_not_reported_as_ready()
    {
        starter.AfterStart = started => screens.Unreadable = pid => pid == started.ProcessId;
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), follow: TimeSpan.FromMilliseconds(200));
        var result = await launcher.LaunchAsync(
            new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task Discovery_during_console_connection_completes_before_startup_even_while_console_sizing_is_blocked()
    {
        using var requested = new ManualResetEventSlim();
        using var releaseStart = new ManualResetEventSlim();
        var sizing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sized = new TaskCompletionSource<ConsoleWidth>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanning = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = Launcher(Config());
        source.PendingCopilotLaunches = () => { requested.Set(); return launcher.PendingCopilotLaunches(); };
        starter.Registers = false;
        starter.Connecting = spec =>
        {
            var args = spec.Arguments.ToList();
            f.Processes.Run(AgentKind.Copilot, 4242, $"copilot --session-id {args[args.IndexOf("--session-id") + 1]}", DateTimeOffset.UtcNow);
            scanning.SetResult(Task.Run(() => source.RefreshAsync()));
            Assert.True(releaseStart.Wait(Patience));
            f.Processes.Exit(AgentKind.Copilot, 4242);
        };
        screens.Size = () => { sizing.TrySetResult(); return sized.Task; };
        var launch = Task.Run(() => launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture"));
        try
        {
            var scan = await scanning.Task.WaitAsync(Patience);
            Assert.True(requested.Wait(Patience));
            await scan.WaitAsync(Patience);
            Assert.Null(source.Held);
            Assert.Empty(source.Snapshot());
            releaseStart.Set();
            await sizing.Task.WaitAsync(Patience);
            Assert.Null(source.Held);
            Assert.Empty(source.Snapshot());
            starter.Exit(starter.Pids[0]);
            Assert.Empty(launcher.PendingCopilotLaunches());
        }
        finally
        {
            releaseStart.Set();
            sized.TrySetResult(new ConsoleWidth(100, null, false));
            if (starter.Specs.Count > 0) { starter.Exit(starter.Pids[0]); starter.Register(starter.Specs[0]); }
            await launch.WaitAsync(Patience);
        }
        Assert.Null(source.Held);
        Assert.Empty(launcher.PendingCopilotLaunches());
    }

    [Theory]
    [InlineData("copilot", 2)]
    [InlineData("agency", 2)]
    [InlineData("claude", 0)]
    public async Task Only_Copilot_launches_size_their_own_console_at_start_and_first_read(string agent, int attempts)
    {
        locator.Installed[agent] = @"C:\fake\agent.exe";
        var launcher = Launcher(Config());
        var result = await launcher.LaunchAsync(
            new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = agent, Workspace = "App" }, "fixture");

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        var process = Assert.Single(launcher.LaunchedProcesses());
        Assert.Equal(attempts, screens.Sizes.Count);
        Assert.All(screens.Sizes, s => Assert.Equal((process.ProcessId, process.StartedAt, 100), s));
        Assert.Empty(screens.Typed);
    }
}
