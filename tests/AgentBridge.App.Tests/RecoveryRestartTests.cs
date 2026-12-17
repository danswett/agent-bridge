using System.Runtime.InteropServices;
using AgentBridge.App.Core;
using AgentBridge.Local;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class RecoveryRestartTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly FakeTasks tasks = new();
    readonly FakeProcesses processes = new();
    readonly string app = Path.Combine(Path.GetTempPath(), "ab-restart-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(Make.T0);
    HostManager manager = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host"), "");
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw"), "");
        manager = new HostManager(new(app, host.Folder, "test"), tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(100), ct),
            userId: @"PC\test", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock,
            StartTimeout = TimeSpan.FromSeconds(2),
            RecoveryReportTimeout = TimeSpan.FromSeconds(20),
            Poll = TimeSpan.FromMilliseconds(1),
            PackageHosts = () => [],
            OtherProfiles = () => [],
            Elevated = () => false,
            Log = message => Logged?.Invoke(message),
        };
        manager.SetStartAtSignIn(true);
        return Task.CompletedTask;
    }

    Action<string>? Logged;

    public async Task DisposeAsync()
    {
        await host.DisposeAsync();
        Directory.Delete(app, recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task A_task_that_starts_between_observation_and_Run_is_reconciled_without_another_launch(bool answers)
    {
        var running = false;
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Logged = _ => reconciled.TrySetResult();
        tasks.StillRunningWhile = () => running;
        tasks.OnRun = () =>
        {
            running = true;
            if (answers) { host.Start(); }
            ran.TrySetResult();
            throw new COMException("an instance of this task is already running", unchecked((int)0x8004131F));
        };

        var start = manager.StartAsync();
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (!answers)
        {
            if (!start.IsCompleted) { await reconciled.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
            clock.Advance(TimeSpan.FromSeconds(3));
        }
        var error = await Record.ExceptionAsync(() => start.WaitAsync(TimeSpan.FromSeconds(10)));

        if (answers) { Assert.Null(error); Assert.True(await manager.IsRunningAsync()); }
        else { Assert.IsType<TimeoutException>(error); }
        Assert.Single(tasks.Ran);
        Assert.Empty(tasks.Ended);
        Assert.Empty(processes.Started);
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Failed_update_retries_a_generic_restart_failure_after_reporting_without_nesting_or_reapplying(bool laterStop)
    {
        Exception schedulerFailure = new InvalidOperationException("scheduler unavailable");
        for (var depth = 0; depth < 8; depth++) { schedulerFailure = new InvalidOperationException("restart failed", schedulerFailure); }
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStart = false;
        var attempts = 0;
        var retries = 0;
        Logged = message =>
        {
            if (message.Contains("retry", StringComparison.Ordinal))
            {
                failed.TrySetResult();
                if (Interlocked.Increment(ref retries) == 2) { failedAgain.TrySetResult(); }
            }
            if (message.Contains("did not start again", StringComparison.Ordinal)) { ended.TrySetResult(message); }
        };
        tasks.OnRun = () =>
        {
            Interlocked.Increment(ref attempts);
            if (!allowStart) { retried.TrySetResult(); throw schedulerFailure; }
            host.Start();
            healthy.TrySetResult();
        };
        host.StopsWhenAsked();
        host.Start();
        var applies = 0;
        var update = manager.StopAndApplyAsync(() => { }, () =>
        {
            applies++;
            throw new IOException("package damaged");
        }, waitForFiles: false);
        try
        {
            await retried.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(update.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref attempts));
            Assert.False(await manager.IsRunningAsync());
            Assert.Same(schedulerFailure, await Record.ExceptionAsync(() => manager.StartAsync().WaitAsync(TimeSpan.FromSeconds(2))));
            clock.Advance(manager.RecoveryReportTimeout);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => update.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("package damaged", Assert.IsType<IOException>(error.InnerException).Message);
            Assert.Contains("recovery is still waiting", error.Message);
            Assert.DoesNotContain("restart failed", error.Message);
            await failedAgain.Task.WaitAsync(TimeSpan.FromSeconds(10));

            if (laterStop) { await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            allowStart = true;
            clock.Advance(TimeSpan.FromSeconds(3));
            if (!laterStop)
            {
                await healthy.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await manager.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(await manager.IsRunningAsync());
                Assert.Equal(0, manager.StartFailures);
            }
            else
            {
                Assert.Contains("a stop was asked for", await ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.False(healthy.Task.IsCompleted);
                Assert.True(File.Exists(Path.Combine(manager.Layout.ProfileFolder, HostLauncherContract.StopMarker)));
            }
            Assert.Equal(1, applies);
            Assert.Empty(processes.Killed);
            Assert.Empty(processes.Started);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(740)]
    [InlineData(1314)]
    [InlineData(-1)]
    [Trait("Category", "Network")]
    public async Task Failed_update_does_not_retry_a_scheduler_permission_refusal(int code)
    {
        Exception refusal = code switch
        {
            0 => new COMException("denied", unchecked((int)0x80070005)),
            -1 => new InvalidOperationException("wrapped refusal", new UnauthorizedAccessException("denied")),
            _ => new System.ComponentModel.Win32Exception(code),
        };
        var retries = 0;
        Logged = message => { if (message.Contains("retry", StringComparison.Ordinal)) { retries++; } };
        tasks.OnRun = () => throw refusal;
        host.StopsWhenAsked();
        host.Start();
        // Real-time bounds for a slow shared runner (#7556, #7557); the update's own timeouts run on the fake clock.
        var slow = FakeHost.Patience * 3;

        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StopAndApplyAsync(
                () => { }, () => throw new IOException("package damaged"), waitForFiles: false).WaitAsync(slow));

            Assert.Equal("package damaged", Assert.IsType<IOException>(error.InnerException).Message);
            Assert.Contains("the host did not start again", error.Message);
            Assert.Equal(0, retries);
            Assert.Single(tasks.Ran);
        }
        finally { await manager.StopAsync().WaitAsync(slow); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [Trait("Category", "Network")]
    public async Task A_failed_apply_stays_an_internal_cancellation_only_while_recovery_is_pending(bool pending, bool timeout)
    {
        // The reporting deadline passing with recovery pending keeps the interruption (#6532); a
        // restart that failed, or an HTTP timeout, is a failure.
        Exception interrupted = timeout ? new TaskCanceledException("fake HTTP timeout") : new OperationCanceledException("fake interruption");
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Logged = message => { if (message.Contains("retry", StringComparison.Ordinal)) { retrying.TrySetResult(); } };
        tasks.OnRun = () => throw (pending ? new InvalidOperationException("scheduler unavailable") : new UnauthorizedAccessException("denied"));
        host.StopsWhenAsked();
        host.Start();
        try
        {
            var update = manager.StopAndApplyAsync(() => { }, () => throw interrupted, waitForFiles: false);
            if (pending) { await retrying.Task.WaitAsync(TimeSpan.FromSeconds(10)); clock.Advance(manager.RecoveryReportTimeout); }
            var error = await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains(pending ? "recovery is still waiting" : "the host did not start again", error!.Message);
            Assert.Equal(pending && !timeout, ObservedUpdater.InternalCancellation(error));
        }
        finally { await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "Network")]
    public async Task An_ordinary_Start_preserves_a_scheduler_failure_when_no_task_is_running(bool comFailure, bool alreadyRunning)
    {
        Exception failure = comFailure
            ? new COMException("scheduler failed", alreadyRunning ? unchecked((int)0x8004131F) : unchecked((int)0x80004005))
            : new InvalidOperationException("scheduler failed");
        tasks.OnRun = () => throw failure;

        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Record.ExceptionAsync(() => manager.StartAsync(bound.Token));

        Assert.Same(failure, error);
        Assert.Single(tasks.Ran);
        Assert.Empty(processes.Started);
        Assert.Empty(processes.Killed);
    }
}
