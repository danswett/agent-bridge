using AgentBridge.App.Core;
using AgentBridge.HostLauncher;
using AgentBridge.Local;
using Xunit;

// U3 of #6636: the first switch on a legacy machine stops the legacy pair with the stop marker, never with host.restart's
// 75 alone, and starts the root alias only once both the legacy launcher and its host have ended.
public sealed class LegacySwitchTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-legacy-switch-").FullName;
    string Marker => Path.Combine(folder, HostLauncherContract.StopMarker);
    public void Dispose() => Directory.Delete(folder, recursive: true);

    // A running legacy launcher: its host runs until asked to go, then exits host.restart (75), which the legacy launcher
    // would start again from its own folder were no stop standing.
    sealed class Legacy
    {
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Runs, Running;
        public Task<int> Launcher = Task.FromResult(0);
        public bool Up => !Launcher.IsCompleted || Volatile.Read(ref Running) > 0;
        public Legacy(string marker) => Launcher = new HostSupervisor
        {
            RunHost = async ct => { Interlocked.Increment(ref Runs); Interlocked.Increment(ref Running); try { await Asked.Task; return HostLauncherContract.Restart; } finally { Interlocked.Decrement(ref Running); } },
            Stopped = () => File.Exists(marker),
        }.RunAsync();
    }

    LegacySwitch Switch() => new(folder, TimeProvider.System, _ => { }) { Poll = TimeSpan.FromMilliseconds(10) };

    [Fact]
    public async Task Both_the_legacy_launcher_and_its_host_end_before_the_root_alias_starts_and_the_old_host_is_never_started_again()
    {
        var legacy = new Legacy(Marker);
        (bool Up, bool Locked)? atStart = null;
        var started = await Switch().RunAsync(7, _ => { Assert.Equal(LegacySwitch.MarkerText(7), File.ReadAllText(Marker)); legacy.Asked.SetResult(); return Task.CompletedTask; },
            () => legacy.Up, () => { using var stop = HostLauncherContract.LockStopMarker(folder, TimeSpan.Zero); atStart = (legacy.Up, stop is null); },
            // Generous: a stalled runner (24 s in #8320) passed a 10 s deadline before the pair could end.
            DateTimeOffset.UtcNow.AddSeconds(60)).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(started);
        // Started once the pair had ended, while no Stop could be written.
        Assert.Equal((false, true), atStart);
        Assert.Equal((1, HostLauncherContract.Restart), (legacy.Runs, await legacy.Launcher));
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task A_stop_a_person_asked_for_during_the_switch_stands_and_nothing_starts()
    {
        var legacy = new Legacy(Marker);
        var started = false;
        var result = await Switch().RunAsync(7, _ => { File.WriteAllText(Marker, "person"); legacy.Asked.SetResult(); return Task.CompletedTask; },
            () => legacy.Up, () => started = true, DateTimeOffset.UtcNow.AddSeconds(10)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((false, false, 1), (result, started, legacy.Runs));
        Assert.Equal("person", File.ReadAllText(Marker));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_legacy_pair_that_has_not_ended_by_the_deadline_keeps_its_stop_and_nothing_starts_whether_asking_failed_or_hung(bool hangs)
    {
        var legacy = new Legacy(Marker);
        var started = false;
        var result = await Switch().RunAsync(7, _ => hangs ? new TaskCompletionSource().Task : throw new IOException("pipe gone"), () => legacy.Up, () => started = true,
            DateTimeOffset.UtcNow.AddMilliseconds(200)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((false, false), (result, started));
        Assert.Equal(LegacySwitch.MarkerText(7), File.ReadAllText(Marker));
        // The stop stands, so the host going later is not started again.
        legacy.Asked.SetResult();
        Assert.Equal((1, HostLauncherContract.Restart), (legacy.Runs, await legacy.Launcher.WaitAsync(TimeSpan.FromSeconds(10))));
    }

    [Theory]
    [InlineData("person")]
    [InlineData("recovery-owner")]
    public async Task A_stop_already_standing_is_kept_and_no_switch_starts(string marker)
    {
        File.WriteAllText(Marker, marker);
        var asked = false;
        var result = await Switch().RunAsync(7, _ => { asked = true; return Task.CompletedTask; }, () => false, () => asked = true, DateTimeOffset.UtcNow.AddSeconds(10));

        Assert.Equal((false, false, marker), (result, asked, File.ReadAllText(Marker)));
    }

    [Fact]
    public async Task A_switch_cancelled_while_waiting_keeps_its_stop_and_starts_nothing()
    {
        using var cancel = new CancellationTokenSource();
        var started = false;
        // Cancelled once the pair has ended, while the lock is taken for the clear.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Switch().RunAsync(7, _ => Task.CompletedTask, () => { cancel.Cancel(); return false; },
            () => started = true, DateTimeOffset.UtcNow.AddSeconds(10), cancel.Token));

        Assert.Equal((false, LegacySwitch.MarkerText(7)), (started, File.ReadAllText(Marker)));
    }

    [Fact]
    public async Task A_switch_cancelled_while_it_waits_for_the_markers_lock_writes_no_marker()
    {
        using var cancel = new CancellationTokenSource();
        Task<bool> run;
        using (HostLauncherContract.LockStopMarker(folder, TimeSpan.Zero))
        {
            run = Task.Run(() => Switch().RunAsync(7, _ => Task.CompletedTask, () => false, () => { }, DateTimeOffset.UtcNow.AddSeconds(10), cancel.Token));
            await Task.Delay(100);
            cancel.Cancel();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task A_held_marker_lock_starts_no_switch()
    {
        var asked = false;
        using var held = HostLauncherContract.LockStopMarker(folder, TimeSpan.Zero);
        var result = await Switch().RunAsync(7, _ => { asked = true; return Task.CompletedTask; }, () => false, () => asked = true, DateTimeOffset.UtcNow.AddSeconds(10));

        Assert.Equal((false, false, false), (result, asked, File.Exists(Marker)));
    }
}
