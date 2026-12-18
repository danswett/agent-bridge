using AgentBridge.App.Core;
using AgentBridge.Host.Core.Processes;
using Xunit;

// A stop that nothing answered was taken for "no host running". A host with no launcher (started by hand, or outliving one)
// whose pipe is gone or hung is still there, and Settings then said Stopped over a running host.
public sealed partial class HostManagerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stop_nothing_answered_is_not_called_stopped_while_this_profiles_host_still_runs(bool stays)
    {
        var looks = 0;
        manager.ProfileHosts = () => stays || ++looks < 3 ? [4242] : [];

        if (!stays)
        {
            // On its way out: gone within the wait, and the stop is a stop.
            await manager.StopAsync();
            Assert.True(File.Exists(StopMarker));
            return;
        }
        var refused = await Assert.ThrowsAsync<HostBusyException>(() => manager.StopAsync());

        Assert.Contains("this profile's host (pid 4242) is still running but nothing answers on its pipe", refused.Message, StringComparison.Ordinal);
        Assert.Contains("it is NOT stopped", refused.Message, StringComparison.Ordinal);
        Assert.Contains("end agent-bridge-host.exe (pid 4242) in Task Manager", refused.Message, StringComparison.Ordinal);
        // Nothing is ended, and no marker is left to keep a launcher from restarting a host that was not stopped.
        Assert.Empty(processes.Killed);
        Assert.False(File.Exists(StopMarker));
    }

    // Which processes are this profile's host: this installation's program, whose own command line is exactly `serve --profile
    // <this>`. Another profile's, another installation's, a keeper, one written any other way or unreadable is not counted.
    [Fact]
    public void Only_this_installations_host_serving_this_profile_is_counted_as_this_profiles_host()
    {
        var root = Path.Combine(app, "install");
        var image = Path.Combine(root, "slots", "0.1.1-a", "agent-bridge-host.exe");
        NativeHostProcesses.Observed Is(int pid, string? at, string? arguments) => new(pid, at, at is null || arguments is null ? null : $"\"{at}\" {arguments}", Make.T0);

        var found = HostManager.ServingProfile(root, ["serve", "--profile", "test"],
        [
            Is(1, image, "serve --profile test"),
            Is(2, Path.Combine(root, "current", "agent-bridge-host.exe"), "serve  --profile TEST"),
            Is(3, image, "serve --profile other"),
            Is(4, Path.Combine(app, "elsewhere", "agent-bridge-host.exe"), "serve --profile test"),
            Is(5, image, "keeper --profile test"),
            Is(6, image, "serve --profile \"test\""),
            Is(7, image, "serve --profile test --local-only"),
            Is(8, null, "serve --profile test"),
            Is(9, image, null),
        ]);

        Assert.Equal([1, 2], found);
    }
}
