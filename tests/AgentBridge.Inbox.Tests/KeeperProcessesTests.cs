using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using AgentBridge.Inbox.Launch;
using Xunit;

// L1b (inbox-contract f-u): the keeper outlives the host. It inherits nothing of the host (no stdio, no handles), is known by pid and
// start time, is found again by that identity after a host restart, and its exit is seen.
[SupportedOSPlatform("windows")]
public sealed class KeeperProcessesTests
{
    static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    static readonly Dictionary<string, string?> NoChange = [];

    static KeeperHandle Sleeper() =>
        KeeperProcesses.Start(Cmd, ["/d", "/c", "ping -n 60 127.0.0.1 >nul"], NoChange, Environment.SystemDirectory);

    [Fact]
    public async Task A_started_keeper_is_known_by_pid_and_start_time_and_its_exit_is_seen()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var keeper = Sleeper();
        using (var real = Process.GetProcessById(keeper.Process.Pid))
        {
            Assert.True((real.StartTime.ToUniversalTime() - keeper.Process.StartedAt.UtcDateTime).Duration() < TimeSpan.FromSeconds(1));
        }
        Assert.False(keeper.HasExited);

        Assert.True(keeper.Terminate());
        Assert.Equal(1, await keeper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(keeper.HasExited);
    }

    [Fact]
    public async Task After_a_host_restart_only_the_same_live_keeper_is_found_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var keeper = Sleeper();

        using (var again = KeeperProcesses.Open(keeper.Process))
        {
            Assert.NotNull(again);
            Assert.Equal(keeper.Process, again.Process);
            Assert.False(again.HasExited);
        }
        // The same pid with another start time is a reused id, not this keeper.
        Assert.Null(KeeperProcesses.Open(keeper.Process with { StartedAt = keeper.Process.StartedAt.AddMinutes(-5) }));

        keeper.Terminate();
        await keeper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(KeeperProcesses.Open(keeper.Process));
    }

    [Fact]
    public async Task A_keeper_that_exited_with_the_still_active_code_is_not_found_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var keeper = KeeperProcesses.Start(Cmd, ["/d", "/c", "exit 259"], NoChange, Environment.SystemDirectory);
        Assert.Equal(259, await keeper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        // Our handle keeps the exited process object, so its pid and start time still read back.
        Assert.Null(KeeperProcesses.Open(keeper.Process));
    }

    [Fact]
    public async Task The_keeper_inherits_no_handle_of_the_host()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // An inheritable read end: if the keeper inherited it, the pipe would still have a reader once ours is closed.
        using var pipe = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var keeper = Sleeper();
        pipe.DisposeLocalCopyOfClientHandle();

        Assert.ThrowsAny<IOException>(() => { pipe.Write([1]); pipe.Flush(); });
        keeper.Terminate();
        await keeper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_environment_is_the_hosts_with_the_overrides_and_a_null_removes_a_variable()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var removed = $"KEEPER_TEST_REMOVED_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(removed, "1");
        try
        {
            var set = new Dictionary<string, string?> { ["KEEPER_TEST_SET"] = "yes", [removed] = null };
            using var keeper = KeeperProcesses.Start(Cmd,
                ["/d", "/c", $"(if not %KEEPER_TEST_SET%==yes exit 2) & (if defined {removed} exit 3) & (if not defined SystemRoot exit 4) & exit 0"],
                set, Environment.SystemDirectory);
            Assert.Equal(0, await keeper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally { Environment.SetEnvironmentVariable(removed, null); }
    }
}
