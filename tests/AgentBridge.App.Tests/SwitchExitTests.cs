using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// U4a: the exit step leaves by host.restart on a slot layout and by the stop marker on a legacy first switch, and waits for
// both of the recorded pair to end by the transaction's own deadline.
public sealed class SwitchExitTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-switch-exit-").FullName;
    public void Dispose() => Directory.Delete(folder, recursive: true);
    static readonly UpdateTransaction.Pair OldPair = new(100, 200, 101, 201);
    static SlotPointer.Target Target(string version, char hex) => new(new SlotPreparation.Prepared($"slots/{version}-{new string(hex, 64)}", version,
        new(PackageDigest.Sha256, new string(hex, 64)), "identity"), $"packages/{version}.nupkg");
    static UpdateTransaction.Record Record(bool legacy, DateTimeOffset deadline, UpdateTransaction.Phase phase = UpdateTransaction.Phase.PendingHealth) =>
        new("0123456789abcdef0123456789abcdef", 3, phase, "0.2.0", Target("0.2.0", 'a'), legacy ? null : Target("0.1.0", 'b'), OldPair, deadline);
    SwitchExit Exit() => new(folder, TimeProvider.System, _ => { }) { Poll = TimeSpan.FromMilliseconds(10) };

    [Fact]
    public async Task A_slot_switch_asks_the_old_host_to_restart_and_waits_for_both_of_the_pair_to_end()
    {
        var (asked, hostUp, launcherUp, rootStarted) = (false, true, true, false);
        var run = Exit().RunAsync(Record(legacy: false, DateTimeOffset.UtcNow.AddSeconds(10)), _ => { asked = true; hostUp = false; return Task.CompletedTask; },
            (pid, _) => pid == OldPair.HostPid ? hostUp : launcherUp, () => rootStarted = true);
        await Task.Delay(100);
        Assert.False(run.IsCompleted);
        launcherUp = false;

        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal((true, false, false), (asked, rootStarted, File.Exists(Path.Combine(folder, HostLauncherContract.StopMarker))));
    }

    [Fact]
    public async Task A_legacy_first_switch_leaves_by_the_stop_marker_and_starts_the_root_alias()
    {
        var up = true;
        var rootStarted = false;
        var ended = await Exit().RunAsync(Record(legacy: true, DateTimeOffset.UtcNow.AddSeconds(10)),
            _ => { Assert.True(File.Exists(Path.Combine(folder, HostLauncherContract.StopMarker))); up = false; return Task.CompletedTask; },
            (_, _) => up, () => rootStarted = true).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((true, true), (ended, rootStarted));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pair_still_running_at_the_deadline_is_left_to_recovery(bool legacy)
    {
        var rootStarted = false;
        var ended = await Exit().RunAsync(Record(legacy, DateTimeOffset.UtcNow.AddMilliseconds(200)), _ => new TaskCompletionSource().Task,
            (_, _) => true, () => rootStarted = true).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((false, false), (ended, rootStarted));
    }

    [Fact]
    public async Task Only_a_transaction_pending_health_switches()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Exit().RunAsync(Record(false, DateTimeOffset.UtcNow.AddSeconds(10), UpdateTransaction.Phase.Aborting),
            _ => Task.CompletedTask, (_, _) => false, () => { }));
    }
}
