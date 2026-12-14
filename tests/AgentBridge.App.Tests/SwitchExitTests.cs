using Microsoft.Extensions.Time.Testing;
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
        var run = Exit().RunAsync(Record(legacy: false, DateTimeOffset.UtcNow.AddSeconds(10)), true, DateTimeOffset.UtcNow.AddSeconds(10), _ => { asked = true; hostUp = false; return Task.CompletedTask; },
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
        var ended = await Exit().RunAsync(Record(legacy: true, DateTimeOffset.UtcNow.AddSeconds(10)), true, DateTimeOffset.UtcNow.AddSeconds(10),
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
        var ended = await Exit().RunAsync(Record(legacy, DateTimeOffset.UtcNow.AddMilliseconds(200)), true, DateTimeOffset.UtcNow.AddSeconds(30), _ => new TaskCompletionSource().Task,
            (_, _) => true, () => rootStarted = true).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((false, false), (ended, rootStarted));
    }

    [Fact]
    public async Task Only_a_transaction_pending_health_switches()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Exit().RunAsync(Record(false, DateTimeOffset.UtcNow.AddSeconds(10), UpdateTransaction.Phase.Aborting),
            true, DateTimeOffset.UtcNow.AddSeconds(10), _ => Task.CompletedTask, (_, _) => false, () => { }));
    }

    // A slot switch whose launcher was not started by the root alias (a logon task not yet routed): 75 would be answered by
    // that launcher starting the old host again, so it leaves by the stop marker and the root alias is started.
    [Fact]
    public async Task A_slot_switch_from_a_launcher_the_root_alias_did_not_start_leaves_by_the_stop_marker()
    {
        var up = true;
        var rootStarted = false;
        var ended = await Exit().RunAsync(Record(legacy: false, DateTimeOffset.UtcNow.AddSeconds(10)), false, DateTimeOffset.UtcNow.AddSeconds(10),
            _ => { Assert.True(File.Exists(Path.Combine(folder, HostLauncherContract.StopMarker))); up = false; return Task.CompletedTask; },
            (_, _) => up, () => rootStarted = true).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((true, true), (ended, rootStarted));
    }

    // The exit's own cutoff, earlier than the transaction's deadline, leaves recovery its share: a hung pair yields at it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hung_pair_yields_at_the_exit_cutoff_while_the_transaction_still_has_time(bool legacy)
    {
        var started = DateTimeOffset.UtcNow;
        var ended = await Exit().RunAsync(Record(legacy, started.AddSeconds(30)), true, started.AddMilliseconds(200), _ => new TaskCompletionSource().Task,
            (_, _) => true, () => { }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(ended);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    // Either path: the stop marker's (a legacy layout, or a launcher that does not pass 75 up) as well as host.restart's.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_cutoff_already_past_asks_nothing_and_counts_no_exit(bool legacy, bool launcherPassesSwitch)
    {
        var (asked, rootStarted) = (false, false);
        var ended = await Exit().RunAsync(Record(legacy, DateTimeOffset.UtcNow.AddSeconds(30)), launcherPassesSwitch, DateTimeOffset.UtcNow.AddSeconds(-1),
            _ => { asked = true; return Task.CompletedTask; }, (_, _) => false, () => rootStarted = true);

        Assert.Equal((false, false, false, false), (ended, asked, rootStarted, File.Exists(Path.Combine(folder, HostLauncherContract.StopMarker))));
    }

    // Controlled time: the pair is running at the first look, then the cutoff passes before the next look finds it gone.
    [Fact]
    public async Task A_legacy_pair_that_ends_only_after_the_cutoff_starts_no_root_alias()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var cutoff = time.GetUtcNow().AddSeconds(1);
        var (up, rootStarted) = (true, false);
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = new SwitchExit(folder, time, _ => { }) { Poll = TimeSpan.FromSeconds(2) }.RunAsync(Record(legacy: true, time.GetUtcNow().AddSeconds(30)), true, cutoff,
            _ => Task.CompletedTask, (_, _) => { var now = up; looked.TrySetResult(); return now; }, () => rootStarted = true);
        await looked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        up = false;
        for (var i = 0; i < 500 && !run.IsCompleted; i++) { time.Advance(TimeSpan.FromMilliseconds(500)); await Task.Delay(10); }

        Assert.Equal((false, false), (await run.WaitAsync(TimeSpan.FromSeconds(10)), rootStarted));
        Assert.True(File.Exists(Path.Combine(folder, HostLauncherContract.StopMarker)));
    }

    // The stop marker's lock can be held for up to its wait; a deadline that passes during it writes and asks nothing.
    [Fact]
    public async Task A_legacy_switch_whose_cutoff_passes_while_it_waits_for_the_marker_lock_writes_and_asks_nothing()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var asked = false;
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Task<bool> run;
        using (HostLauncherContract.LockStopMarker(folder, TimeSpan.Zero))
        {
            var cutoff = time.GetUtcNow().AddSeconds(1);
            run = Task.Run(() => new SwitchExit(folder, time, logs.Enqueue).RunAsync(Record(legacy: true, time.GetUtcNow().AddSeconds(30)), true, cutoff,
                _ => { asked = true; return Task.CompletedTask; }, (_, _) => false, () => { }));
            await Task.Delay(100);
            time.Advance(TimeSpan.FromSeconds(2));
        }

        Assert.Equal((false, false, false), (await run.WaitAsync(TimeSpan.FromSeconds(10)), asked, File.Exists(Path.Combine(folder, HostLauncherContract.StopMarker))));
        // Refused inside the lock, not by the pre-check (which a slow start past the advance would reach instead).
        Assert.Contains("legacy switch not started: past its deadline", logs);
    }
}
