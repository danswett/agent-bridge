using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using System.Threading.Channels;
using Xunit;

public sealed class InstallReleaseWaitTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly FakeTasks tasks = new();
    readonly FakeProcesses processes = new();
    readonly string app = Path.Combine(Path.GetTempPath(), "abwait-" + Guid.NewGuid().ToString("N")[..8]);

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "runtime.dll"), "the old install");
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host"), "");
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw"), "");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await host.DisposeAsync();
        Directory.Delete(app, recursive: true);
    }

    HostManager Manager(FakeTimeProvider clock, Action<string>? log = null) =>
        new(new InstallLayout(app, host.Folder, "test"), tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock, PackageHosts = () => [], Log = log ?? (_ => { }),
            StartTimeout = TimeSpan.FromSeconds(5), StopTimeout = TimeSpan.FromSeconds(2),
            Poll = TimeSpan.FromMilliseconds(50), Elevated = () => false,
        };

    internal static async Task FinishAsync(Task work, Func<bool> advance, params FakeTimeProvider[] clocks)
    {
        await Wait.UntilAsync(() => work.IsCompleted, "the bounded installation file wait",
            TimeSpan.FromSeconds(5), null, TimeProvider.System, () =>
            {
                if (advance()) { foreach (var clock in clocks) { clock.Advance(TimeSpan.FromSeconds(1)); } }
                return Task.Delay(Wait.Look);
            });
        await work;
    }

    [Theory]
    [InlineData("a fixture holding runtime.dll")]
    [InlineData("Connected User Experiences and Telemetry (DiagTrack, pid 4242)")]
    public async Task A_holder_that_never_releases_is_waited_for_two_minutes_without_recording_or_stopping_the_install(string holder)
    {
        var clock = new InstallationReleaseClock(Make.T0);
        var begun = false;
        var applied = false;
        var probes = 0;
        var update = Manager(clock).StopAndApplyAsync(() => begun = true, () => applied = true,
            _ => { Interlocked.Increment(ref probes); return holder; });

        var failed = await Assert.ThrowsAsync<UpdateBlockedException>(() => clock.FinishAsync(update));

        Assert.True(clock.GetUtcNow() - Make.T0 >= TimeSpan.FromMinutes(2));
        Assert.True(probes > 1);
        Assert.Contains(holder, failed.Message, StringComparison.Ordinal);
        Assert.False(begun);
        Assert.False(applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Started);
        Assert.Equal("the old install", File.ReadAllText(Path.Combine(app, "runtime.dll")));
    }

    [Fact]
    public async Task An_unreadable_holder_probe_is_retried_then_allows_the_install_without_claiming_clear()
    {
        var clock = new InstallationReleaseClock(Make.T0);
        var begun = false;
        var applied = false;
        var log = new List<string>();
        var manager = Manager(clock, log.Add);
        host.StopsWhenAsked();
        host.Start();
        var update = manager.StopAndApplyAsync(() => begun = true, () => applied = true,
            _ => throw new UnauthorizedAccessException("fixture"));
        await clock.FinishAsync(update);

        Assert.True(begun);
        Assert.True(applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Contains(log, line => line.Contains("no file holder was confirmed; proceeding", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_locked_image_listing_at_the_last_check_is_bounded_and_not_a_raw_error()
    {
        var clock = new InstallationReleaseClock(Make.T0);
        var budget = new InstallationFiles.Budget(clock) { LockedFiles = () => throw new IOException("private-path") };
        var check = Manager(clock).CheckInstallationFilesAsync(_ => null, budget);

        await clock.FinishAsync(check);
        Assert.InRange(budget.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData("deadline")]
    [InlineData("timeout")]
    [InlineData("io")]
    [InlineData("access")]
    [InlineData("native")]
    [InlineData("invalid")]
    [InlineData("footprint")]
    public async Task Inconclusive_fresh_scans_invalidate_an_earlier_clear_before_the_host_stops(string failure)
    {
        var clock = new InstallationReleaseClock(Make.T0);
        var phase = 0;
        var scans = 0;
        var pending = Channel.CreateUnbounded<(CancellationToken Token, TaskCompletionSource Exited)>();
        using var release = new CancellationTokenSource();
        var budget = new InstallationFiles.Budget(clock)
        {
            LockedFiles = () => phase == 1 && failure == "footprint" ? throw new IOException("fixture") : [],
        };
        string? Probe(CancellationToken token)
        {
            Interlocked.Increment(ref scans);
            if (phase == 0) { return null; }
            if (phase == 2) { return "fixture (pid 42) holding runtime.dll"; }
            if (failure == "deadline")
            {
                var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, release.Token);
                try
                {
                    Assert.True(pending.Writer.TryWrite((token, exited)));
                    Assert.True(stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)), "fixture scan was not canceled");
                    token.ThrowIfCancellationRequested();
                    return null;
                }
                finally { exited.TrySetResult(); }
            }
            throw failure switch
            {
                "timeout" => new TimeoutException("fixture"),
                "io" => new IOException("fixture"),
                "access" => new UnauthorizedAccessException("fixture"),
                "native" => new System.ComponentModel.Win32Exception("fixture"),
                _ => new InvalidOperationException("fixture"),
            };
        }
        var manager = Manager(clock);
        Assert.Null(await budget.ProbeForInstallAsync(Probe, default));
        phase = 1;
        var check = manager.CheckInstallationFilesAsync(Probe, budget, fresh: true);
        var finish = clock.FinishAsync(check);
        try
        {
            if (failure == "deadline")
            {
                // Expire only an entered scan; no abandoned worker may advance time during the next check.
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var scan = await pending.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
                    clock.Advance(attempt == 0 ? InstallationFiles.ReleaseWait : InstallationFiles.RetryScanWait);
                    Assert.True(scan.Token.IsCancellationRequested);
                    await scan.Exited.Task.WaitAsync(TimeSpan.FromSeconds(30));
                }
            }
            await finish;
            Assert.Equal(failure == "footprint" ? 1 : 4, scans);
            Assert.Equal(failure == "deadline" ? TimeSpan.FromSeconds(132) : TimeSpan.FromSeconds(2), budget.Elapsed);
        }
        finally { await release.CancelAsync(); }
        phase = 2;
        var begun = false;
        var applied = false;
        host.StopsWhenAsked();
        host.Start();
        processes.OnStart = () => host.Start();

        var failed = await Assert.ThrowsAsync<UpdateBlockedException>(() => manager.StopAndApplyAsync(
            () => begun = true, () => applied = true, Probe, waitForFiles: false, fileBudget: budget));

        Assert.Contains("pid 42", failed.Message, StringComparison.Ordinal);
        Assert.False(begun);
        Assert.False(applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inconclusive_scans_are_retried_at_most_three_times_before_a_normal_stop_and_apply(bool alwaysUnknown)
    {
        var clock = new InstallationReleaseClock(Make.T0);
        var scans = 0;
        var applied = false;
        host.StopsWhenAsked();
        host.Start();
        var update = Manager(clock).StopAndApplyAsync(() => { }, () =>
        {
            Assert.Single(host.Sent(HostOps.Stop));
            applied = true;
        }, _ => Interlocked.Increment(ref scans) == 1 || alwaysUnknown ? InstallationFiles.Unknown : null);

        await clock.FinishAsync(update);

        Assert.True(applied);
        Assert.Equal(alwaysUnknown ? 9 : 3, scans);
        Assert.InRange(clock.GetUtcNow() - Make.T0, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task A_confirmed_holder_is_not_forgotten_when_later_scans_are_inconclusive()
    {
        var clock = new InstallationReleaseClock(Make.T0);
        var scans = 0;
        var update = Manager(clock).StopAndApplyAsync(
            () => Assert.Fail("blocked install began"), () => Assert.Fail("blocked install applied"),
            _ => Interlocked.Increment(ref scans) == 1 ? "fixture (pid 42) holding runtime.dll" : InstallationFiles.Unknown);

        var failed = await Assert.ThrowsAsync<UpdateBlockedException>(() => clock.FinishAsync(update));

        Assert.Contains("pid 42", failed.Message, StringComparison.Ordinal);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_confirmed_holder_found_after_inconclusive_retries_still_refuses_including_after_stop(bool afterStop)
    {
        var clock = new InstallationReleaseClock(Make.T0);
        var scans = 0;
        var stopped = false;
        host.StopsWhenAsked(_ => stopped = true);
        host.Start();
        processes.OnStart = () => host.Start();
        var update = Manager(clock).StopAndApplyAsync(() => { }, () => Assert.Fail("blocked install applied"),
            _ => (afterStop ? stopped : Interlocked.Increment(ref scans) >= 3)
                ? $"fixture (pid 42) holding runtime.dll; {InstallationFiles.Unknown} for 1 other" : InstallationFiles.Unknown);

        var failed = await Assert.ThrowsAsync<UpdateBlockedException>(() => clock.FinishAsync(update));

        Assert.Contains("pid 42", failed.Message, StringComparison.Ordinal);
        Assert.Equal(afterStop ? 1 : 0, host.Sent(HostOps.Stop).Count());
        Assert.Equal(afterStop ? 1 : 0, processes.Started.Count);
    }

    [Fact]
    public async Task Fake_release_time_does_not_expire_a_probe_that_has_not_finished()
    {
        var clock = new InstallationReleaseClock(Make.T0);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        var update = Manager(clock).StopAndApplyAsync(
            () => Assert.Fail("blocked install began"), () => Assert.Fail("blocked install applied"), _ =>
            {
                entered.Set();
                try
                {
                    Assert.True(release.Wait(TimeSpan.FromSeconds(30)), "fixture probe was not released");
                    return "acknowledged holder";
                }
                finally { exited.Set(); }
            });
        var finish = clock.FinishAsync(update);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)), "fixture probe did not start");
            Assert.False(finish.IsCompleted);
            Assert.Equal(Make.T0, clock.GetUtcNow());
            release.Set();
            var failure = await Assert.ThrowsAsync<UpdateBlockedException>(() => finish);
            Assert.Contains("acknowledged holder", failure.Message, StringComparison.Ordinal);
            Assert.Empty(host.Sent(HostOps.Stop));
        }
        finally
        {
            release.Set();
            Assert.True(exited.Wait(TimeSpan.FromSeconds(30)), "fixture probe did not exit");
            try { await finish; }
            catch (UpdateBlockedException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_changed_probe_gets_a_fresh_scan_deadline_and_can_be_quit(bool quitting)
    {
        var clock = new FakeTimeProvider(Make.T0);
        var manager = Manager(clock);
        var budget = new InstallationFiles.Budget(clock);
        await manager.WaitForInstallationFilesAsync(_ => null, fileBudget: budget);
        clock.Advance(TimeSpan.FromSeconds(90));
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var begun = false;
        var scans = 0;
        if (!quitting) { host.StopsWhenAsked(); host.Start(); }
        var update = manager.StopAndApplyAsync(() => begun = true, () => begun = true,
            token =>
            {
                if (Interlocked.Increment(ref scans) == 1) { entered.TrySetResult(token); release.Task.GetAwaiter().GetResult(); }
                return null;
            }, waitForFiles: false, fileBudget: budget);
        try
        {
            var scan = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (quitting) { manager.Quit(TimeSpan.FromSeconds(1), _ => { }); }
            else { clock.Advance(InstallationFiles.ReleaseWait); }
            if (quitting) { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update.WaitAsync(TimeSpan.FromSeconds(5))); }
            else
            {
                // Only fast-forward the file scan, not the fake host's asynchronous pipe stop.
                await FinishAsync(update, () => !begun, clock);
                Assert.True(begun);
                Assert.Single(host.Sent(HostOps.Stop));
            }
            // The stuck scan itself is told to stop, so it makes no further Restart Manager query.
            Assert.True(scan.IsCancellationRequested);
            if (quitting)
            {
                Assert.False(begun);
                Assert.Empty(host.Sent(HostOps.Stop));
            }
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_real_held_file_that_releases_is_rechecked_before_the_host_stops_and_the_update_continues()
    {
        var clock = new ArmedTimerClock(Make.T0);
        var file = Path.Combine(app, "runtime.dll");
        using var holder = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var probes = 0;
        var probed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? Probe()
        {
            string? reason;
            try { using var check = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); reason = null; }
            catch (IOException) { reason = "a fixture holding runtime.dll"; }
            Interlocked.Increment(ref probes);
            return reason;
        }
        Assert.NotNull(Probe());
        probes = 0;
        host.StopsWhenAsked();
        host.Start();
        var begun = false;
        var applied = false;
        // Signalled only from the update's own probe call, after the pre-call above, so it cannot be
        // satisfied before the update has seen the held file; the wait keeps the helper's patience as its bound.
        var update = Manager(clock).StopAndApplyAsync(() => begun = true, () => applied = true,
            _ => { var reason = Probe(); probed.TrySetResult(); return reason; });
        await probed.Task.WaitAsync(FakeHost.Patience);
        Assert.Empty(host.Sent(HostOps.Stop));
        holder.Dispose();

        // The fake clock moves only while the update has a timer armed to move: a tick that lands between
        // two of its waits moves nothing and used up one of FinishAsync's 250 pauses (#2558). FinishAsync's
        // own bound stays, as the watchdog.
        await FinishAsync(update, () => !begun && clock.TimersArmed > 0, clock);

        Assert.True(probes > 1);
        Assert.True(applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal("the old install", File.ReadAllText(file));
    }

    // A fake clock that knows how many wait timers are armed (created and not yet disposed), so a test can
    // advance it only when something is waiting on it. A timer due after the whole two-minute release
    // wait is a scan's own deadline (CancellationTokenSource(ReleaseWait, Time)), armed for the length of
    // every probe, so it says nothing about the update waiting: it is not counted.
    sealed class ArmedTimerClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        int armed;

        public int TimersArmed => Volatile.Read(ref armed);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var inner = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime >= InstallationFiles.ReleaseWait) { return inner; }
            Interlocked.Increment(ref armed);
            return new Counted(inner, () => Interlocked.Decrement(ref armed));
        }

        sealed class Counted(ITimer inner, Action disposed) : ITimer
        {
            int done;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                inner.Dispose();
                if (Interlocked.Exchange(ref done, 1) == 0) { disposed(); }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
