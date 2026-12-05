using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentBridge.App.Core;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Installing and running the host: the logon task's definition and name, and starting,
// stopping and restarting through the pipe, the task or the launcher. Task Scheduler and
// processes are fakes: these tests never register anything on the machine they run on.
public sealed class HostManagerTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly FakeTasks tasks = new();
    readonly FakeProcesses processes = new();
    readonly string app = Path.Combine(Path.GetTempPath(), "abm-" + Guid.NewGuid().ToString("N")[..8]);
    HostManager manager = null!;

    bool elevated;

    sealed class CleanupCommands(CommandResult result) : ICommandRunner
    {
        public string? Program;
        public IReadOnlyList<string>? Arguments;
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Program = program;
            Arguments = arguments;
            return Task.FromResult(result);
        }
    }

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host"), "");
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw"), "");
        manager = new HostManager(new InstallLayout(app, host.Folder, "test"), tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(50),
            // No machine's real processes: the package is what a test says it is.
            PackageHosts = () => [],
            Elevated = () => elevated,
        };
        Hermetic(manager);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await host.DisposeAsync();
        Directory.Delete(app, recursive: true);
    }

    // A HostManager a test builds sees only what the test gives it, never the machine it runs on (#4104): an ab-ci
    // runner VM runs a real Slipgates host, which the installation's default process scan took for one of this
    // installation's and an update then waited for on a clock that never moves; and the app's elevation and the
    // machine's battery differ between hosted and self-hosted runners. Whatever a test set itself stays.
    static void Hermetic(HostManager m)
    {
        void Set(string name, Delegate value)
        {
            var property = typeof(HostManager).GetProperty(name)!;
            if (((Delegate)property.GetValue(m)!).Method.DeclaringType?.Assembly != typeof(HostManagerTests).Assembly) { property.SetValue(m, value); }
        }
        Set(nameof(HostManager.PackageHosts), new Func<IReadOnlyCollection<int>>(() => []));
        Set(nameof(HostManager.Elevated), new Func<bool>(() => false));
        Set(nameof(HostManager.LaptopReason), new Func<string?>(() => null));
    }

    // What a runner VM's real host looks like to the default scan: a process named like the host, running from this
    // installation's folder, that nothing here can hold. Windows only: a copy of cmd.exe under the host's name.
    sealed class PlantedHost : IDisposable
    {
        readonly System.Diagnostics.Process? process;
        public PlantedHost(string app)
        {
            if (!OperatingSystem.IsWindows()) { return; }
            var exe = Path.Combine(Directory.CreateDirectory(Path.Combine(app, "planted")).FullName, "agent-bridge-host.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
            process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "/c ping -n 120 127.0.0.1 >nul") { UseShellExecute = false, CreateNoWindow = true });
        }
        public void Dispose()
        {
            try { process?.Kill(entireProcessTree: true); process?.WaitForExit(); } catch (InvalidOperationException) { }
            process?.Dispose();
        }
    }
    [Fact]
    public async Task Uninstall_hook_cleanup_uses_this_apps_host_and_profile_without_guessing_agent_homes()
    {
        var commands = new CleanupCommands(new CommandResult(true, false, 0, "Owned hook cleanup finished.\n"));

        var detail = await manager.RemoveOwnedHooksAsync(commands);

        Assert.Equal("Owned hook cleanup finished.", detail);
        Assert.Equal(manager.Layout.HostExe, commands.Program);
        Assert.Equal(["hooks", "cleanup", "--profile", manager.Layout.Profile], commands.Arguments);
    }

    [Theory]
    [InlineData(false, false, -1)]
    [InlineData(true, true, -1)]
    [InlineData(true, false, 1)]
    public async Task Failed_uninstall_cleanup_is_explicit_and_never_looks_successful(bool ran, bool timedOut, int exit)
    {
        var commands = new CleanupCommands(new CommandResult(ran, timedOut, exit, "sensitive output is not included in an error"));

        Exception error = timedOut
            ? await Assert.ThrowsAsync<TimeoutException>(() => manager.RemoveOwnedHooksAsync(commands))
            : await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RemoveOwnedHooksAsync(commands));

        Assert.Contains("repair", error.Message);
        Assert.DoesNotContain("sensitive output", error.Message);
    }

    [Fact]
    public void Starting_at_sign_in_registers_an_unelevated_interactive_logon_task_that_runs_the_launcher()
    {
        manager.SetStartAtSignIn(true);

        var (name, xml) = Assert.Single(tasks.Registered);
        Assert.Equal(manager.TaskName, name);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var task = XDocument.Parse(xml).Root!;
        Assert.Equal(@"PC\dana", task.Descendants(ns + "LogonTrigger").Single().Element(ns + "UserId")!.Value);
        var principal = task.Descendants(ns + "Principal").Single();
        Assert.Equal(("InteractiveToken", "LeastPrivilege"), (principal.Element(ns + "LogonType")!.Value, principal.Element(ns + "RunLevel")!.Value));
        Assert.Equal("PT0S", task.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("false", task.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("false", task.Descendants(ns + "StopIfGoingOnBatteries").Single().Value);
        Assert.Equal(manager.Layout.LauncherExe, task.Descendants(ns + "Command").Single().Value.Trim('"'));
        Assert.Equal("serve --profile test", task.Descendants(ns + "Arguments").Single().Value);
        Assert.True(manager.StartsAtSignIn);

        manager.SetStartAtSignIn(false);
        Assert.Empty(tasks.Registered);
    }

    sealed class FakeUnattended : IUnattendedStart
    {
        public bool IsOn { get; private set; }
        public string? Account;
        public void Enable(string account) { IsOn = true; Account = account; }
        public void Disable() { IsOn = false; }
    }

    HostManager UnattendedManager(FakeUnattended fake, string? laptop = null) =>
        new(new InstallLayout(app, host.Folder, "test"), tasks, processes, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            PackageHosts = () => [],
            Elevated = () => elevated,
            Unattended = fake,
            LaptopReason = () => laptop,
        };

    [Fact]
    public void Start_unattended_is_off_until_an_approved_person_turns_it_on_and_keeps_the_logon_task()
    {
        var fake = new FakeUnattended();
        var m = UnattendedManager(fake);
        elevated = true;
        Assert.False(m.StartsUnattended);

        Assert.Throws<HostRefusedException>(() => m.SetStartUnattended(true, @"PC\svc", approvedBy: " "));
        Assert.False(fake.IsOn);

        m.SetStartUnattended(true, @"PC\svc", approvedBy: "dana");

        Assert.True(m.StartsUnattended);
        Assert.Equal(@"PC\svc", fake.Account);
        Assert.True(m.StartsAtSignIn);
    }

    [Fact]
    public void Turning_start_unattended_off_leaves_the_logon_task_so_the_machine_is_logon_only()
    {
        var fake = new FakeUnattended();
        var m = UnattendedManager(fake);
        elevated = true;
        m.SetStartUnattended(true, @"PC\svc", approvedBy: "dana");

        m.SetStartUnattended(false);

        Assert.False(m.StartsUnattended);
        Assert.True(m.StartsAtSignIn);
    }

    [Theory]
    [InlineData("this machine has a battery")]
    [InlineData("Windows Hello or PIN-only sign-in is required")]
    public void Start_unattended_is_refused_on_a_laptop_with_the_reason_and_changes_nothing(string reason)
    {
        var fake = new FakeUnattended();
        var m = UnattendedManager(fake, laptop: reason);
        elevated = true;

        var error = Assert.Throws<HostRefusedException>(() => m.SetStartUnattended(true, @"PC\svc", approvedBy: "dana"));

        Assert.Contains(reason, error.Message);
        Assert.False(fake.IsOn);
        Assert.False(m.StartsAtSignIn);
    }

    [Fact]
    public void Start_unattended_is_refused_without_elevation_or_where_it_is_not_offered()
    {
        var fake = new FakeUnattended();
        elevated = false;
        Assert.Throws<HostRefusedException>(() => UnattendedManager(fake).SetStartUnattended(true, @"PC\svc", approvedBy: "dana"));
        Assert.False(fake.IsOn);
        Assert.Throws<HostRefusedException>(() => manager.SetStartUnattended(true, @"PC\svc", approvedBy: "dana"));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void A_battery_or_hello_only_sign_in_makes_a_machine_a_laptop(bool battery, bool hello, bool refused) =>
        Assert.Equal(refused, MachineKind.LaptopReason(battery, hello) is not null);

    [Fact]
    public void The_task_is_named_for_this_product_profile_and_user_and_never_like_agent_ha_bridges()
    {
        var name = LogonTaskXml.TaskName("default", "S-1-5-21-1-2-3-1001");

        Assert.Matches("^AgentBridgeHost_default_[0-9a-f]{8}$", name);
        Assert.NotEqual(name, LogonTaskXml.TaskName("default", "S-1-5-21-1-2-3-1002"));
        // agent-ha-bridge's task names, as its G5 probe matches them.
        Assert.DoesNotMatch(new Regex("^(AgentBridgeDaemon|CopilotBridgeDaemon)(_[0-9A-Fa-f]{1,64})?$"), name);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Starting_runs_the_task_when_there_is_one_and_waits_until_the_host_answers()
    {
        manager.SetStartAtSignIn(true);
        tasks.OnRun = () => host.Start();

        await manager.StartAsync();

        Assert.Equal([manager.TaskName], tasks.Ran);
        Assert.Empty(processes.Started);
        Assert.True(await manager.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Without_a_task_starting_runs_the_launcher_with_the_profile()
    {
        processes.OnStart = () => host.Start();

        await manager.StartAsync();

        var (path, args) = Assert.Single(processes.Started);
        Assert.Equal(manager.Layout.LauncherExe, path);
        Assert.Equal(["serve", "--profile", "test"], args);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_elevated_app_starts_the_host_only_through_its_logon_task_which_runs_it_unelevated()
    {
        elevated = true;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync());
        Assert.Contains("administrator", refused.Message);
        Assert.Empty(processes.Started);

        manager.SetStartAtSignIn(true);
        tasks.OnRun = () => host.Start();
        await manager.StartAsync();
        Assert.Equal([manager.TaskName], tasks.Ran);
        Assert.Empty(processes.Started);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Starting_a_running_host_starts_nothing_more()
    {
        host.Start();

        await manager.StartAsync();

        Assert.Empty(processes.Started);
        Assert.Empty(tasks.Ran);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_that_never_answers_is_reported_rather_than_waited_on_forever()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => manager.StartAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Restarting_waits_for_the_stopped_hosts_task_run_to_end_rather_than_running_the_task_into_it()
    {
        manager.SetStartAtSignIn(true);
        host.On(HostOps.Stop, d => { _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        host.Start();
        tasks.OnRun = () => host.Start();
        // hostw outlives the host it waited for by a few looks (#280).
        tasks.StillRunningLooks = 3;

        await manager.RestartAsync();

        Assert.Empty(tasks.Ignored);
        Assert.Equal([manager.TaskName], tasks.Ran);
        Assert.True(await manager.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_update_that_fails_to_apply_starts_the_host_again_once_its_task_run_has_ended()
    {
        manager.SetStartAtSignIn(true);
        host.On(HostOps.Stop, d => { _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        host.Start();
        tasks.OnRun = () => host.Start();
        tasks.StillRunningLooks = 3;

        var failed = await Assert.ThrowsAsync<IOException>(() => manager.StopAndApplyAsync(() => { }, () => throw new IOException("the package is damaged")));

        Assert.Equal("the package is damaged", failed.Message);
        Assert.Empty(tasks.Ignored);
        Assert.True(await manager.IsRunningAsync());
    }

    sealed class PendingUsage(Task release) : IUsageCollector
    {
        public AgentKind Agent => AgentKind.Codex;
        public Task<AgentUsage?> CollectAsync(CancellationToken cancellationToken = default) => Task.FromResult<AgentUsage?>(null);
        public Task StoppingAsync() => release;
    }

    sealed class DrainingProcesses(Func<int, bool> alive, FakeTimeProvider clock, Action start, Func<int, DateTimeOffset?>? started = null) : IProcesses
    {
        int killed;
        public int Killed => Volatile.Read(ref killed);
        public int Start(string path, IReadOnlyList<string> arguments) { start(); return 99; }
        public bool IsRunning(int pid)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return alive(pid);
        }
        public DateTimeOffset? StartedAt(int pid) => started is null ? Make.T0 : started(pid);
        public bool Adopt(int pid, long startedTicks) => pid == 77 && startedTicks == Make.T0.UtcTicks && alive(pid);
        public void Kill(int pid) => Interlocked.Increment(ref killed);
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Failed_update_recovers_after_an_old_hosts_probe_drain_outlasts_stop_and_start_budgets(bool logonTask, bool markerDisappears)
    {
        var clock = new FakeTimeProvider(Make.T0);
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sessions = new SessionSource(new SessionSourceOptions { CopilotHome = app, ClaudeHome = app, CodexHome = app });
        var monitor = new UsageMonitor([new PendingUsage(probe.Task)], sessions,
            new UsageOptions { CopilotHome = app, ClaudeHome = app, CodexHome = app }, clock);
        Task? drain = null;
        var pipeDown = 0;
        var replacements = 0;
        void StartReplacement()
        {
            Interlocked.Increment(ref replacements);
            host.Status = host.Status with { ProcessId = 4343 };
            host.Start();
            Volatile.Write(ref pipeDown, 0);
        }
        var old = new DrainingProcesses(pid => pid is 4242 or 77 && Volatile.Read(ref drain) is not { IsCompleted: true }, clock, StartReplacement);
        var m = new HostManager(manager.Layout, tasks, old, async ct =>
        {
            if (Volatile.Read(ref pipeDown) == 1) { clock.Advance(TimeSpan.FromSeconds(1)); throw new IOException("the old host's pipe is closed"); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock,
            Poll = TimeSpan.FromMilliseconds(1),
        };
        Hermetic(m);
        if (markerDisappears) { m.ReadRecoveryMarker = path => { File.Delete(path); return File.ReadAllText(path); }; }
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(m.Layout.ProfileFolder, _ => { });
        Assert.True(launcherFiles.HoldRecord(77, Make.T0.UtcDateTime));
        if (logonTask) { m.SetStartAtSignIn(true); }
        tasks.StillRunningWhile = () => old.IsRunning(77);
        tasks.OnRun = StartReplacement;
        host.StopsWhenAsked(_ =>
        {
            Volatile.Write(ref drain, monitor.DisposeAsync().AsTask());
            Volatile.Write(ref pipeDown, 1);
        });
        host.Start();
        var applied = false;
        try
        {
            var error = await Record.ExceptionAsync(() => m.StopAndApplyAsync(() => { }, () => applied = true, abandonUsageProbes: true))
                .WaitAsync(TimeSpan.FromSeconds(15));
            var returnedAt = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(90));
            Assert.NotNull(drain);
            await drain.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(await m.IsRunningAsync(), "an answering replacement must follow the old host's delayed clean exit");
            Assert.Equal(4343, host.Status.ProcessId);
            Assert.IsType<HostBusyException>(error);
            Assert.False(applied);
            Assert.Equal(1, replacements);
            Assert.Empty(tasks.Ignored);
            Assert.Equal(0, old.Killed);
            Assert.False(probe.Task.IsCompleted);
            Assert.True(returnedAt - Make.T0 >= TimeSpan.FromSeconds(90));
        }
        finally
        {
            probe.TrySetResult();
            if (drain is not null) { await drain; }
            else { await monitor.DisposeAsync(); }
        }
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Update_recovery_tracks_the_original_process_and_yields_to_a_later_Stop(bool startKnown, bool reusePid)
    {
        var clock = new FakeTimeProvider(Make.T0);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeDown = 0;
        var reused = 0;
        var replacements = 0;
        var old = new DrainingProcesses(pid =>
        {
            if (pid != 4242) { return false; }
            if (clock.GetUtcNow() - Make.T0 >= TimeSpan.FromSeconds(25)) { waiting.TrySetResult(); }
            return true;
        }, clock, () =>
        {
            Interlocked.Increment(ref replacements);
            host.Status = host.Status with { ProcessId = 4343 };
            host.Start();
            Volatile.Write(ref pipeDown, 0);
        }, _ => startKnown ? Make.T0.AddSeconds(Volatile.Read(ref reused)) : null);
        var m = new HostManager(manager.Layout, tasks, old, async ct =>
        {
            if (Volatile.Read(ref pipeDown) == 1) { clock.Advance(TimeSpan.FromSeconds(1)); throw new IOException("the old host's pipe is closed"); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock,
            Poll = TimeSpan.FromMilliseconds(1),
        };
        Hermetic(m);
        host.StopsWhenAsked(_ => Volatile.Write(ref pipeDown, 1));
        host.Start();
        var applied = false;
        var update = m.StopAndApplyAsync(() => { }, () => applied = true, abandonUsageProbes: true);
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(update.IsCompleted);
            if (reusePid) { Volatile.Write(ref reused, 1); }
            else { await m.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            var error = await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5)));

            if (reusePid)
            {
                Assert.IsType<HostBusyException>(error);
                Assert.True(await m.IsRunningAsync());
                Assert.Equal(4343, host.Status.ProcessId);
            }
            else
            {
                Assert.Contains("a stop was asked for", Assert.IsType<InvalidOperationException>(error).Message);
                Assert.True(File.Exists(StopMarker));
            }
            Assert.Equal(reusePid ? 1 : 0, replacements);
            Assert.False(applied);
            Assert.Equal(0, old.Killed);
        }
        finally
        {
            if (!update.IsCompleted) { await m.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, true, true)]
    public async Task Update_recovery_preserves_a_later_Stop(bool logonTask, bool oldDeparts, bool beforeRecovery, bool quitting)
    {
        var clock = new FakeTimeProvider(Make.T0);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeDown = 0;
        var departed = 0;
        var replacements = 0;
        void StartReplacement()
        {
            Interlocked.Increment(ref replacements);
            host.Status = host.Status with { ProcessId = 4343 };
            host.Start();
            Volatile.Write(ref pipeDown, 0);
        }
        var old = new DrainingProcesses(pid =>
        {
            if (pid != 4242 || Volatile.Read(ref departed) == 1 || beforeRecovery && Volatile.Read(ref pipeDown) == 1) { return false; }
            if (clock.GetUtcNow() - Make.T0 >= TimeSpan.FromSeconds(25)) { waiting.TrySetResult(); }
            return true;
        }, clock, StartReplacement);
        async Task<LocalChannel> Connect(CancellationToken ct)
        {
            if (Volatile.Read(ref pipeDown) == 1) { clock.Advance(TimeSpan.FromSeconds(1)); throw new IOException("the old host's pipe is closed"); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }
        HostManager Manager() => new(manager.Layout, tasks, old, Connect, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock,
            Poll = TimeSpan.FromMilliseconds(1),
        };
        var m = Manager();
        var other = beforeRecovery ? m : Manager();
        Hermetic(m);
        Hermetic(other);
        if (logonTask) { m.SetStartAtSignIn(true); }
        tasks.OnRun = StartReplacement;
        host.StopsWhenAsked(_ => Volatile.Write(ref pipeDown, 1));
        host.Start();
        var applied = false;
        var checks = 0;
        var update = m.StopAndApplyAsync(() => { }, () => applied = true, _ =>
        {
            if (beforeRecovery && Interlocked.Increment(ref checks) == 2)
            {
                waiting.TrySetResult();
                release.Task.GetAwaiter().GetResult();
                throw new IOException("the post-stop file check failed");
            }
            return null;
        }, waitForFiles: false, abandonUsageProbes: true);
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(update.IsCompleted);
            await other.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var laterMarker = File.ReadAllText(StopMarker);
            if (oldDeparts) { Volatile.Write(ref departed, 1); }
            var quitLog = new List<string>();
            if (quitting) { await Task.Run(() => m.Quit(TimeSpan.FromSeconds(5), quitLog.Add)); }
            release.TrySetResult();

            var error = await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.True(File.Exists(StopMarker), "recovery must preserve the later Stop");
            Assert.Equal(laterMarker, File.ReadAllText(StopMarker));
            if (quitting) { Assert.Single(quitLog); }
            else { Assert.Contains("a stop was asked for", Assert.IsType<InvalidOperationException>(error).Message); }
            Assert.Equal(0, replacements);
            Assert.Empty(tasks.Ran);
            Assert.False(applied);
            Assert.Equal(0, old.Killed);
        }
        finally
        {
            release.TrySetResult();
            Volatile.Write(ref departed, 1);
            if (!update.IsCompleted) { await m.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Failed_update_recovery_leaves_an_answering_host_alone_when_it_refused_the_stop()
    {
        host.On(HostOps.Stop, _ => throw new InvalidOperationException("a delivery is active"));
        host.Start();

        var error = await Assert.ThrowsAsync<HostRefusedException>(() =>
            manager.StopAndApplyAsync(() => { }, () => Assert.Fail("a refused stop must not apply"), abandonUsageProbes: true));

        Assert.Contains("a delivery is active", error.Message);
        Assert.True(await manager.IsRunningAsync());
        Assert.False(File.Exists(StopMarker));
        Assert.Empty(processes.Started);
        Assert.Empty(processes.Killed);
        Assert.Empty(tasks.Ran);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Update_recovery_does_not_wait_for_a_refusing_replacement_after_the_first_host_accepted_its_stop()
    {
        await using var replacement = new FakeHost();
        replacement.Status = replacement.Status with { ProcessId = 4343 };
        replacement.On(HostOps.Stop, _ => throw new InvalidOperationException("a delivery is active"));
        replacement.Start();
        var clock = new FakeTimeProvider(Make.T0);
        var oldStopped = 0;
        var useReplacement = 0;
        var starts = 0;
        var old = new DrainingProcesses(pid => pid == 4343 || pid == 4242 && Volatile.Read(ref oldStopped) == 0,
            clock, () => Interlocked.Increment(ref starts));
        var m = new HostManager(manager.Layout, tasks, old,
            ct => LocalClient.ConnectAsync(Volatile.Read(ref useReplacement) == 1 ? replacement.Endpoint : host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock,
            Poll = TimeSpan.FromMilliseconds(1),
        };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        tasks.StillRunningWhile = () =>
        {
            if (Volatile.Read(ref oldStopped) == 1) { Volatile.Write(ref useReplacement, 1); }
            return true;
        };
        host.StopsWhenAsked(_ => Volatile.Write(ref oldStopped, 1));
        host.Start();
        var applied = false;
        var update = m.StopAndApplyAsync(() => { }, () => applied = true, abandonUsageProbes: true);
        try
        {
            var error = await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Contains("a delivery is active", Assert.IsType<HostRefusedException>(error).Message);
            Assert.Single(host.Sent(HostOps.Stop));
            Assert.Single(replacement.Sent(HostOps.Stop));
            Assert.True(await m.IsRunningAsync());
            Assert.False(m.UpdateUnderWay);
            Assert.False(applied);
            Assert.Equal(0, starts);
            Assert.Equal(0, old.Killed);
            Assert.Empty(tasks.Ended);
        }
        finally
        {
            if (!update.IsCompleted) { await Record.ExceptionAsync(() => m.StopAsync().WaitAsync(TimeSpan.FromSeconds(5))); }
            await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_task_run_that_ends_just_as_the_start_timeout_runs_out_still_gives_its_host_the_whole_timeout()
    {
        var clock = new FakeTimeProvider(Make.T0);
        var starting = false;
        // Each look at the pipe takes a second; the host a run starts answers from the second look.
        var timed = new HostManager(manager.Layout, tasks, processes, async ct =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            if (starting) { starting = false; host.Start(); throw new IOException("not listening yet"); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            Poll = TimeSpan.FromMilliseconds(10),
            Time = clock,
        };
        Hermetic(timed);
        timed.SetStartAtSignIn(true);
        tasks.OnRun = () => starting = true;
        // The first look (is it running?) moves the clock to T0+1 s, so the wait for the task ends
        // at T0+6 s, the very moment the old run is over.
        tasks.StillRunningWhile = () => clock.GetUtcNow() < Make.T0.AddSeconds(6);

        await timed.StartAsync();

        Assert.Equal([timed.TaskName], tasks.Ran);
        Assert.Empty(tasks.Ignored);
        Assert.True(await timed.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Quitting_during_an_update_brings_the_host_back_once_its_task_run_has_ended()
    {
        // The update's stop is held on a clock that never moves, so it waits for this test to let
        // the host go however slow the runner is. On the wall clock its 1 s ran out first on Arm64,
        // and the update ended in "the host did not stop" rather than the quit (#425).
        // A real host of this installation's name runs beside it, as on an ab-ci runner VM (#4104).
        using var planted = new PlantedHost(app);
        var held = new HostManager(manager.Layout, tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(50),
            Time = new FakeTimeProvider(Make.T0),
        };
        Hermetic(held);
        held.SetStartAtSignIn(true);
        var stopping = new TaskCompletionSource();
        host.On(HostOps.Stop, d => { _ = Task.Run(async () => { await stopping.Task; await host.StopAsync(); }); return new { stopping = true }; });
        host.Start();
        tasks.OnRun = () => host.Start();
        tasks.StillRunningLooks = 3;
        var applied = false;

        var update = held.StopAndApplyAsync(() => { }, () => applied = true);
        await Wait.UntilAsync(() => host.Sent(HostOps.Stop).Count == 1, "the update's stop");
        var logged = new List<string>();
        var quit = Task.Run(() => held.Quit(TimeSpan.FromSeconds(10), logged.Add));
        await Wait.UntilAsync(() => !held.UpdateUnderWay, "the quit to begin");
        stopping.SetResult();
        await quit;

        await Assert.ThrowsAsync<OperationCanceledException>(() => update.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(applied);
        Assert.Empty(logged);
        Assert.Empty(tasks.Ignored);
        Assert.True(await held.IsRunningAsync());
    }

    string StopMarker => Path.Combine(manager.Layout.ProfileFolder, HostLauncherContract.StopMarker);

    // A Stop between a launcher's look at an earlier marker's time and its delete (#478 review,
    // Copilot 4470090733). The launcher has not recorded itself yet, so the Stop finds nothing to
    // end and says the host is stopped: its marker has to outlast that delete, or the launcher's
    // look before starting the host finds none and starts it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stop_asked_for_while_a_launcher_clears_an_earlier_one_stands_and_keeps_the_host_from_starting()
    {
        var startedUtc = DateTime.UtcNow;
        Directory.CreateDirectory(manager.Layout.ProfileFolder);
        File.WriteAllText(StopMarker, "");
        File.SetLastWriteTimeUtc(StopMarker, startedUtc.AddMinutes(-5));
        // What the launcher logs: without the lock, its delete either took the new marker or failed
        // on the app's write still open, which only this tells apart from a clean pass.
        var launcherLog = new List<string>();
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, launcherLog.Add);
        Task? stop = null;
        BetweenReadAndDelete(launcherFiles, () =>
        {
            stop = Task.Run(() => manager.StopAsync());
            // Until the Stop has written its marker, or for a second: one that waits for the
            // launcher to finish is still waiting then.
            SpinWait.SpinUntil(() => File.GetLastWriteTimeUtc(StopMarker) >= startedUtc, TimeSpan.FromSeconds(1));
        });

        launcherFiles.ClearStoppedBefore(startedUtc);
        await stop!.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(File.Exists(StopMarker));
        Assert.True(launcherFiles.Stopped());
        Assert.Empty(launcherLog);
    }

    // A lock held past its 2 s (nothing holds it longer than a look and a delete) does not keep
    // the Stop from writing its marker: writing it never starts a host.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stop_writes_its_marker_even_past_a_lock_that_is_not_let_go()
    {
        var logged = new List<string>();
        var m = new HostManager(manager.Layout, tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(50),
            Log = logged.Add,
        };
        Hermetic(m);
        using var held = HostLauncherContract.LockStopMarker(manager.Layout.ProfileFolder, TimeSpan.Zero);
        Assert.NotNull(held);

        await m.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(File.Exists(StopMarker));
        Assert.Contains(logged, l => l.Contains("without its lock", StringComparison.Ordinal));
    }

    // The launcher's seam for that test, internal to it, so set by reflection: an
    // InternalsVisibleTo would show these tests the launcher's own copy of HostLauncherContract
    // beside AgentBridge.Local's.
    static void BetweenReadAndDelete(AgentBridge.HostLauncher.LauncherFiles files, Action between) =>
        typeof(AgentBridge.HostLauncher.LauncherFiles)
            .GetProperty("BetweenReadAndDelete", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(files, between);

    [Fact]
    [Trait("Category", "Network")]
    public async Task Stopping_while_the_launcher_waits_to_restart_a_crashed_host_ends_its_task_run()
    {
        var clock = new FakeTimeProvider(Make.T0);
        var timed = new HostManager(manager.Layout, tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Time = clock,
        };
        Hermetic(timed);
        timed.SetStartAtSignIn(true);
        // No host answers, while the launcher's run goes on (a launcher that never looks at the
        // marker): each look at it takes a second.
        tasks.StillRunningWhile = () => { clock.Advance(TimeSpan.FromSeconds(1)); return true; };

        await timed.StopAsync();

        Assert.Equal([timed.TaskName], tasks.Ended);
        Assert.True(File.Exists(StopMarker));
        Assert.False(await timed.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Stopping_while_the_launcher_is_still_starting_a_restarted_host_stops_that_host_once_it_answers()
    {
        manager.SetStartAtSignIn(true);
        var stopped = false;
        var started = false;
        host.On(HostOps.Stop, d => { stopped = true; _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        // The launcher's run lasts until its host ends; the host it was starting opens its pipe the
        // next time anyone looks, and does whether or not the stop waited for it.
        tasks.StillRunningWhile = () =>
        {
            if (!started && !stopped) { started = true; host.Start(); }
            return !stopped;
        };

        await manager.StopAsync();
        _ = tasks.IsRunning(manager.TaskName);

        Assert.True(stopped);
        Assert.Empty(tasks.Ended);
        Assert.False(await manager.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_is_asked_to_stop_only_once_the_stop_marker_is_there_so_a_crash_while_stopping_is_not_restarted()
    {
        var markedFirst = false;
        host.On(HostOps.Stop, d => { markedFirst = File.Exists(StopMarker); _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        host.Start();

        await manager.StopAsync();

        Assert.True(markedFirst);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Starting_again_while_a_launcher_this_app_started_waits_to_restart_its_host_starts_no_second_launcher()
    {
        var up = false;
        var crashed = false;
        // The launcher's next host comes up at the first look after the crash.
        var m = new HostManager(manager.Layout, tasks, processes, async ct =>
        {
            if (crashed) { crashed = false; up = true; host.Start(); throw new IOException("not listening yet"); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(50),
            Elevated = () => false,
        };
        Hermetic(m);
        processes.OnStart = () => { if (!up) { up = true; host.Start(); } };
        await m.StartAsync();
        // Its host crashed; the launcher (pid 99) is still there, waiting to start it again.
        processes.Alive.Add(99);
        await host.StopAsync();
        up = false;
        crashed = true;

        await m.StartAsync();

        Assert.Single(processes.Started);
        Assert.True(await m.IsRunningAsync());
    }

    [Theory]
    [Trait("Category", "Network")]
    // Refused at the stop itself, with or without its launcher there, or at a look after it (a
    // host still starting when stop came).
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_host_that_refuses_this_apps_connection_is_left_running_and_its_launcher_left_alone(bool refusedAtTheStop, bool launcherThere)
    {
        var clock = new FakeTimeProvider(Make.T0);
        var connects = 0;
        // One of the host and this app elevated, the other not: the host's pipe refuses the app.
        var m = new HostManager(manager.Layout, tasks, processes,
            _ =>
            {
                if (++connects == 1 && !refusedAtTheStop) { throw new IOException("not listening yet"); }
                throw new LocalRefusedException("the host's pipe belongs to another user, or one of the host and this app runs as administrator and the other does not");
            },
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Time = clock,
        };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        tasks.StillRunningWhile = () => { clock.Advance(TimeSpan.FromSeconds(1)); return launcherThere; };

        await Assert.ThrowsAsync<HostRefusedException>(() => m.StopAsync());

        Assert.Empty(tasks.Ended);
        Assert.False(File.Exists(StopMarker));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stop_given_up_on_a_usage_probe_still_finishing_leaves_no_stop_marker_so_a_crash_is_still_restarted()
    {
        var quick = new HostManager(manager.Layout, tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(50),
            ProbeWait = TimeSpan.FromMilliseconds(300),
            ProbePoll = TimeSpan.FromMilliseconds(50),
            PackageHosts = () => [],
        };
        Hermetic(quick);
        quick.SetStartAtSignIn(true);
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        host.Start();

        await Assert.ThrowsAsync<HostBusyException>(() => quick.StopAsync());

        Assert.False(File.Exists(StopMarker));
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.True(await quick.IsRunningAsync());
    }

    HostManager QuickProbes(TimeSpan? probeWait = null, TimeSpan? callTimeout = null) => new(manager.Layout, tasks, processes,
        ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
    {
        StartTimeout = TimeSpan.FromSeconds(5),
        StopTimeout = TimeSpan.FromSeconds(1),
        Poll = TimeSpan.FromMilliseconds(50),
        ProbeWait = probeWait ?? TimeSpan.FromSeconds(5),
        ProbePoll = TimeSpan.FromMilliseconds(50),
        ProbeCallTimeout = callTimeout ?? TimeSpan.FromSeconds(10),
        PackageHosts = () => [],
    };

    static ProbeHoldResult Finishing => new(true, "Codex's app-server is still finishing");

    // A stop that never comes back is a failure of its own, not a test that hangs.
    static async Task<T> Within<T>(Task<T> work, TimeSpan limit)
    {
        Assert.Same(work, await Task.WhenAny(work, Task.Delay(limit)));
        return await work;
    }

    static async Task Within(Task work, TimeSpan limit)
    {
        Assert.Same(work, await Task.WhenAny(work, Task.Delay(limit)));
        await work;
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_settings_stop_waiting_on_a_usage_probe_is_given_up_when_the_app_quits_and_leaves_no_marker()
    {
        var m = QuickProbes(probeWait: TimeSpan.FromMinutes(5));
        var waiting = new TaskCompletionSource();
        host.On(HostOps.ProbeHold, _ => { waiting.TrySetResult(); return Finishing; });
        host.Start();

        var stop = m.StopAsync();
        await waiting.Task;
        m.Quit(TimeSpan.FromSeconds(1), _ => { });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(stop, TimeSpan.FromSeconds(10)));
        Assert.False(File.Exists(StopMarker));
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.True(await m.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_its_launcher_brings_back_during_a_stop_is_waited_for_only_as_long_as_the_caller_allows()
    {
        // The first host stops at once; its launcher (the logon task) starts another, which is
        // still finishing a usage probe. The caller (Velopack's hook) allows 300 ms, not ProbeWait.
        var m = QuickProbes(probeWait: TimeSpan.FromMinutes(5));
        m.SetStartAtSignIn(true);
        var stopped = 0;
        host.On(HostOps.ProbeHold, _ => Volatile.Read(ref stopped) > 0 ? Finishing : new ProbeHoldResult(false, null));
        host.On(HostOps.Stop, d => { Interlocked.Increment(ref stopped); _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        var restarted = false;
        tasks.StillRunningWhile = () =>
        {
            if (Volatile.Read(ref stopped) > 0 && !restarted) { restarted = true; host.Start(); }
            return true;
        };
        host.Start();

        var why = await Within(m.StopWithinAsync(TimeSpan.FromMilliseconds(300)), TimeSpan.FromSeconds(30));

        Assert.True(restarted);
        Assert.Contains("still finishing", why, StringComparison.Ordinal);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_launcher_brought_host_still_finishing_a_probe_is_given_up_on_when_the_app_quits()
    {
        var m = QuickProbes(probeWait: TimeSpan.FromMinutes(5));
        m.SetStartAtSignIn(true);
        var stopped = 0;
        var waiting = new TaskCompletionSource();
        host.On(HostOps.ProbeHold, _ =>
        {
            if (Volatile.Read(ref stopped) == 0) { return new ProbeHoldResult(false, null); }
            waiting.TrySetResult();
            return Finishing;
        });
        host.On(HostOps.Stop, d => { Interlocked.Increment(ref stopped); _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        var restarted = false;
        tasks.StillRunningWhile = () =>
        {
            if (Volatile.Read(ref stopped) > 0 && !restarted) { restarted = true; host.Start(); }
            return true;
        };
        host.Start();

        var stop = m.StopAsync();
        await Within(waiting.Task, TimeSpan.FromSeconds(30));
        m.Quit(TimeSpan.FromSeconds(1), _ => { });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(stop, TimeSpan.FromSeconds(10)));
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Theory]
    [Trait("Category", "Network")]
    // The same process still there, or its pid since given to another.
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_update_whose_host_stops_answering_mid_stop_but_still_runs_is_refused_and_nothing_is_ended(bool pidReused)
    {
        // The host answers when the update begins, then its pipe hangs while its process runs on.
        var answering = true;
        var m = new HostManager(manager.Layout, tasks, processes,
            ct =>
            {
                if (Volatile.Read(ref answering)) { return LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct); }
                if (pidReused) { lock (processes) { processes.StartTimes[4242] = Make.T0.AddHours(1); } }
                throw new TimeoutException("the pipe did not answer");
            },
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(1),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(50),
            ProbeWait = TimeSpan.FromSeconds(5),
            ProbePoll = TimeSpan.FromMilliseconds(50),
            // A pid given to another program is no longer the package's (#3241: one from the
            // package under this host's pid was never held, and refuses the update).
            PackageHosts = () => { lock (processes) { return processes.StartTimes[4242] == Make.T0 ? [4242] : []; } },
        };
        Hermetic(m);
        processes.Alive.Add(4242);
        processes.StartTimes[4242] = Make.T0;
        host.On(HostOps.Status, _ =>
        {
            Volatile.Write(ref answering, false);
            return FakeHost.StatusOf();
        });
        host.Start();
        var applied = false;

        var update = m.StopAndApplyAsync(() => { }, () => applied = true);

        if (pidReused)
        {
            await update;
            Assert.True(applied);
        }
        else
        {
            var e = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => update);
            Assert.Contains("could not be reached to stop it and is still running", e.Message, StringComparison.Ordinal);
            Assert.False(applied);
            Assert.False(File.Exists(StopMarker));
        }
        Assert.Empty(processes.Killed);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Two_stops_waiting_on_the_same_usage_probe_both_end_with_the_host_stopped_and_the_marker_kept()
    {
        var m = QuickProbes();
        var asked = 0;
        host.On(HostOps.ProbeHold, _ => Interlocked.Increment(ref asked) > 6 ? new ProbeHoldResult(false, null) : Finishing);
        host.On(HostOps.Stop, d => { _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        host.Start();

        var first = m.StopAsync();
        var second = m.StopAsync();
        await Within(Task.WhenAll(first, second), TimeSpan.FromSeconds(30));

        Assert.True(File.Exists(StopMarker));
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.False(await m.IsRunningAsync());
    }

    [Theory]
    [Trait("Category", "Network")]
    // Its process still there, the host stops answering: a hold that never comes back, or a pipe
    // that goes. Neither is the host ending, whatever its pipe says.
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_that_stops_answering_while_a_stop_waits_for_its_usage_probe_is_said_to_be_running_not_ended(bool pipeGone)
    {
        // A 5-minute ProbeWait cannot elapse before the 500 ms call times out, whatever the runner.
        var m = QuickProbes(probeWait: TimeSpan.FromMinutes(5), callTimeout: TimeSpan.FromMilliseconds(500));
        processes.Alive.Add(4242);
        var asked = 0;
        // Held until the test ends rather than for a fixed time: on a loaded runner the call's
        // timer can fire late, after a fixed sleep had already let the answer through, and the
        // stop then went on asking until its wait ran out ("nothing was stopped: ... after 5 s").
        using var release = new ManualResetEventSlim();
        host.On(HostOps.ProbeHold, d =>
        {
            if (Interlocked.Increment(ref asked) == 2)
            {
                if (pipeGone) { _ = Task.Run(host.StopAsync); }
                else { release.Wait(TimeSpan.FromSeconds(60)); }
            }
            return Finishing;
        });
        host.Start();

        try
        {
            var e = await Assert.ThrowsAsync<HostBusyException>(() => m.StopAsync());

            Assert.StartsWith("the host could not say whether a usage probe it started is still finishing, so nothing was stopped", e.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(StopMarker));
            Assert.Empty(host.Sent(HostOps.Stop));
        }
        finally { release.Set(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task No_stop_marker_is_there_while_a_stop_waits_for_the_hosts_usage_probe_only_once_it_is_done()
    {
        var m = QuickProbes();
        var asked = 0;
        var markedWhileBusy = false;
        host.On(HostOps.ProbeHold, _ =>
        {
            markedWhileBusy |= File.Exists(StopMarker);
            return ++asked < 4 ? new ProbeHoldResult(true, "Codex's app-server is still finishing") : new ProbeHoldResult(false, null);
        });
        var markedAtStop = false;
        host.On(HostOps.Stop, d => { markedAtStop = File.Exists(StopMarker); _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        host.Start();

        await m.StopAsync();

        Assert.False(markedWhileBusy);
        Assert.True(markedAtStop);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_that_crashes_while_a_restart_waits_for_its_usage_probe_is_left_to_its_launcher_and_the_restart_says_it_ended()
    {
        var m = QuickProbes();
        m.SetStartAtSignIn(true);
        var asked = 0;
        var markedAtCrash = false;
        host.On(HostOps.ProbeHold, d =>
        {
            if (++asked == 2) { markedAtCrash = File.Exists(StopMarker); _ = Task.Run(host.StopAsync); }
            return new ProbeHoldResult(true, "Codex's app-server is still finishing");
        });
        host.Start();

        var e = await Assert.ThrowsAsync<HostBusyException>(() => m.RestartAsync());

        Assert.StartsWith("the host ended unexpectedly while the stop waited for its usage probe", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was stopped", e.Message, StringComparison.Ordinal);
        // The launcher looks at the marker the moment its host ends: none there, so it starts the
        // crashed host again, as after any crash.
        Assert.False(markedAtCrash);
        Assert.False(File.Exists(StopMarker));
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Starting_after_a_stop_clears_the_stop_marker_and_the_host_runs()
    {
        manager.SetStartAtSignIn(true);
        host.On(HostOps.Stop, d => { _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        host.Start();
        tasks.OnRun = () => host.Start();

        await manager.StopAsync();
        Assert.True(File.Exists(StopMarker));
        await manager.StartAsync();

        Assert.False(File.Exists(StopMarker));
        Assert.True(await manager.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_start_through_the_task_that_brings_no_host_up_is_still_reported_and_not_run_again()
    {
        manager.SetStartAtSignIn(true);

        var failed = await Assert.ThrowsAsync<TimeoutException>(() => manager.StartAsync());

        Assert.Equal("the host did not start; see its log", failed.Message);
        Assert.Equal([manager.TaskName], tasks.Ran);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_task_run_that_never_ends_is_reported_within_the_start_timeout()
    {
        manager.SetStartAtSignIn(true);
        tasks.StillRunningLooks = int.MaxValue;

        var failed = await Assert.ThrowsAsync<TimeoutException>(() => manager.StartAsync());

        Assert.Contains("its logon task's last run had not ended", failed.Message);
        Assert.Empty(tasks.Ran);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Stopping_does_not_forcibly_end_a_host_that_will_not_exit()
    {
        host.On(HostOps.Stop, _ => new { stopping = true });
        host.Start();

        await Assert.ThrowsAsync<HostBusyException>(() => manager.StopAsync());

        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.True(File.Exists(StopMarker));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_lost_stop_response_leaves_a_running_host_and_keeps_the_stop_marker()
    {
        processes.Alive.Add(4242);
        host.OnAsync(HostOps.Stop, async _ => { await host.StopAsync(); return new { stopping = true }; });
        host.Start();

        await Assert.ThrowsAsync<HostBusyException>(() => manager.StopAsync());

        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.True(File.Exists(StopMarker));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_whose_pipe_closes_but_process_remains_is_not_reported_stopped()
    {
        processes.Alive.Add(4242);
        host.StopsWhenAsked();
        host.Start();

        await Assert.ThrowsAsync<HostBusyException>(() => manager.StopAsync());

        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.True(File.Exists(StopMarker));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_that_refuses_to_stop_or_restart_is_left_running_and_never_ended()
    {
        host.On(HostOps.Stop, _ => throw new InvalidOperationException("refused: this connection is from pid 30, inside a copilot process (pid 20); stopping, restarting, signing in and changing settings are for the person, from the Agent Bridge app"));
        host.Start();

        var stop = await Assert.ThrowsAsync<HostRefusedException>(() => manager.StopAsync());
        var restart = await Assert.ThrowsAsync<HostRefusedException>(() => manager.RestartAsync());

        Assert.StartsWith("refused: this connection is from pid 30", stop.Message);
        Assert.Equal(stop.Message, restart.Message);
        Assert.False(File.Exists(StopMarker));
        Assert.Empty(processes.Killed);
        Assert.Empty(processes.Started);
        Assert.False(File.Exists(StopMarker));
        Assert.True(await manager.IsRunningAsync());
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_the_host_answered_keeps_the_marker_while_one_cancelled_first_leaves_none(bool cancelled)
    {
        // Answers the stop and goes on running, and ending it (a fake) changes nothing.
        host.On(HostOps.Stop, _ => new { stopping = true });
        host.Start();
        using var cancel = new CancellationTokenSource();
        if (cancelled) { await cancel.CancelAsync(); }

        await Assert.ThrowsAnyAsync<Exception>(() => manager.StopAsync(cancel.Token));

        // A stop the host answered keeps the marker (the host may be on its way out, #986); one
        // cancelled before it was asked leaves none.
        Assert.Equal(!cancelled, File.Exists(StopMarker));
        Assert.True(await manager.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stop_cancelled_while_the_launcher_is_still_starting_its_host_leaves_no_stop_marker()
    {
        // No host answers yet; the launcher's run goes on, its host on the way.
        var m = new HostManager(manager.Layout, tasks, processes, _ => throw new IOException("not listening yet"), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
        };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        using var cancel = new CancellationTokenSource();
        // Cancelled (the app closing, say) while it waits for the launcher's run to end.
        var looks = 0;
        tasks.StillRunningWhile = () =>
        {
            if (++looks == 3) { cancel.Cancel(); }
            return true;
        };

        await Assert.ThrowsAnyAsync<Exception>(() => m.StopAsync(cancel.Token));

        Assert.True(cancel.IsCancellationRequested);
        Assert.False(File.Exists(StopMarker));
        Assert.Empty(tasks.Ended);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stop_that_fails_with_task_scheduler_unavailable_keeps_the_marker_for_a_host_that_answered_it()
    {
        // Answers the stop and goes on running; and Task Scheduler cannot be asked about the task.
        host.On(HostOps.Stop, _ => new { stopping = true });
        host.Start();
        manager.SetStartAtSignIn(true);
        tasks.Unavailable = true;

        await Assert.ThrowsAnyAsync<Exception>(() => manager.StopAsync());

        // The host answered the stop, so the marker stays whatever Task Scheduler says.
        Assert.True(File.Exists(StopMarker));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_cancelled_stop_is_reported_promptly_even_when_the_hosts_pipe_never_answers()
    {
        // A pipe that takes a connection and never answers: every look waits as long as it is let.
        var m = new HostManager(manager.Layout, tasks, processes, async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new IOException("unreachable");
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
        };
        Hermetic(m);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => m.StopAsync(cancel.Token).WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Stopping_ends_both_the_logon_tasks_run_and_a_launcher_an_earlier_run_of_the_app_started()
    {
        var clock = new FakeTimeProvider(Make.T0);
        var m = new HostManager(manager.Layout, tasks, processes, _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            throw new IOException("not listening");
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Time = clock,
        };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        // The task's run and a launcher started directly by an earlier run of the app, each still
        // starting a host.
        tasks.StillRunningWhile = () => true;
        var startedUtc = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        Assert.True(launcherFiles.HoldRecord(77, startedUtc));
        processes.Alive.Add(77);
        processes.Others.Add((77, startedUtc.Ticks));

        // Bounded: without both looked for, the wait after ending the task never moves the fake
        // clock, so a regression would hang rather than fail.
        await m.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal([m.TaskName], tasks.Ended);
        Assert.Equal([77], processes.Killed);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stop_that_ends_the_launcher_returns_only_once_the_host_in_its_job_has_gone_too()
    {
        var clock = new FakeTimeProvider(Make.T0);
        var dying = false;
        var answered = 0;
        // Each look takes a second. The host comes up just as its launcher is ended, and answers
        // twice more on its way out with it.
        var m = new HostManager(manager.Layout, tasks, processes, async ct =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            if (dying && ++answered > 2)
            {
                dying = false;
                await host.StopAsync();
            }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(30),
            Poll = TimeSpan.FromMilliseconds(10),
            Time = clock,
        };
        Hermetic(m);
        var startedUtc = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        Assert.True(launcherFiles.HoldRecord(77, startedUtc));
        processes.Alive.Add(77);
        processes.Others.Add((77, startedUtc.Ticks));
        processes.OnKill = _ => { dying = true; host.Start(); };

        await m.StopAsync();

        Assert.Equal([77], processes.Killed);
        Assert.False(await m.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Stopping_after_the_launcher_this_app_started_has_ended_ends_one_that_replaced_it()
    {
        var clock = new FakeTimeProvider(Make.T0);
        var m = new HostManager(manager.Layout, tasks, processes, async ct =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Time = clock,
            Elevated = () => false,
        };
        Hermetic(m);
        processes.OnStart = () => host.Start();
        // This app's launcher (99) started its host, then ended with it; another launcher (77),
        // started since, is waiting to start the host again.
        await m.StartAsync();
        await host.StopAsync();
        var startedUtc = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        Assert.True(launcherFiles.HoldRecord(77, startedUtc));
        processes.Alive.Add(77);
        processes.Others.Add((77, startedUtc.Ticks));

        await m.StopAsync();

        Assert.Equal([77], processes.Killed);
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_with_no_task_ends_a_launcher_an_earlier_run_of_the_app_started_but_never_a_process_since_given_its_pid(bool stillThatLauncher)
    {
        var clock = new FakeTimeProvider(Make.T0);
        // No host answers: the launcher waits to restart one. Each look at the pipe takes a second.
        var m = new HostManager(manager.Layout, tasks, processes, _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            throw new IOException("not listening");
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Time = clock,
        };
        Hermetic(m);
        // Recorded by the launcher itself, as it does; the process with pid 77 now is that launcher,
        // or another that started later and was given its pid.
        var startedUtc = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        Assert.True(launcherFiles.HoldRecord(77, startedUtc));
        processes.Alive.Add(77);
        processes.Others.Add((77, stillThatLauncher ? startedUtc.Ticks : startedUtc.AddMinutes(5).Ticks));

        await m.StopAsync();

        int[] ended = stillThatLauncher ? [77] : [];
        Assert.Equal(ended, processes.Killed);
        Assert.True(File.Exists(StopMarker));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Starting_with_no_task_while_a_launcher_an_earlier_run_of_the_app_started_restarts_its_host_starts_no_second_launcher()
    {
        var looked = false;
        // That launcher's host comes up just after the first look.
        var m = new HostManager(manager.Layout, tasks, processes, async ct =>
        {
            if (!looked) { looked = true; host.Start(); throw new IOException("not listening yet"); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(50),
            Elevated = () => false,
        };
        Hermetic(m);
        var startedUtc = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        Assert.True(launcherFiles.HoldRecord(77, startedUtc));
        processes.Alive.Add(77);
        processes.Others.Add((77, startedUtc.Ticks));

        await m.StartAsync();

        Assert.Empty(processes.Started);
        Assert.True(await m.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Starting_with_no_task_while_a_launcher_an_earlier_run_of_the_app_started_is_ending_without_a_host_starts_one_fresh_launcher()
    {
        var clock = new FakeTimeProvider(Make.T0);
        var up = false;
        var looks = 0;
        // The launcher an earlier run started had already decided to end (it saw a Stop): it is
        // there when Start looks for one, ends at the look after, and no host comes up until a
        // launcher this starts brings one. Each look at the pipe takes a second, so waiting on the
        // ended one alone runs out the timeout.
        var m = new HostManager(manager.Layout, tasks, processes, async ct =>
        {
            if (!up)
            {
                if (++looks > 1) { processes.Alive.Remove(77); }
                clock.Advance(TimeSpan.FromSeconds(1));
                throw new IOException("not listening");
            }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Elevated = () => false,
            Time = clock,
        };
        Hermetic(m);
        var startedUtc = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        Assert.True(launcherFiles.HoldRecord(77, startedUtc));
        processes.Alive.Add(77);
        processes.Others.Add((77, startedUtc.Ticks));
        processes.OnStart = () => { up = true; host.Start(); };

        await m.StartAsync();

        Assert.Single(processes.Started);
        Assert.True(await m.IsRunningAsync());
    }

    [Theory]
    [Trait("Category", "Network")]
    // Stopped by this app, or by another process (Program's stop, a second app), which the first
    // cannot cancel and only its stop marker tells of.
    [InlineData(false, false)]
    [InlineData(true, false)]
    // A runner so slow that the Stop comes after the Start's 2 s on the wall clock: the Start's deadline is on the clock the test
    // freezes, so it still gives way to the Stop, and says so, rather than timing out (#3434).
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_stop_while_starting_waits_on_a_launcher_an_earlier_run_of_the_app_started_is_not_undone_by_a_fresh_launcher(bool fromElsewhere, bool slowRunner)
    {
        // Frozen, as in the update tests: the Start's 2 s and the Stop's 1 s are about the Stop reaching the launcher, not about the
        // runner's speed.
        var clock = new FakeTimeProvider(Make.T0);
        // A host that keeps crashing: the launcher an earlier run started (77) waits between
        // restarts, so no host answers, and ends at its next look once the Stop's marker is there.
        // The app's launch-time Start takes it on and waits; the person presses Stop meanwhile
        // (#478 review: a fresh launcher started then cleared the marker as older than itself, and
        // started the host after Stop had said it was stopped).
        var looks = 0;
        HostManager Manager() => new(manager.Layout, tasks, processes, _ =>
        {
            Interlocked.Increment(ref looks);
            lock (processes) { if (File.Exists(StopMarker)) { processes.Alive.Remove(77); } }
            throw new IOException("not listening");
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(2),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Elevated = () => false,
            Time = clock,
        };
        var m = Manager();
        var startedUtc = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        Assert.True(launcherFiles.HoldRecord(77, startedUtc));
        processes.Alive.Add(77);
        processes.Others.Add((77, startedUtc.Ticks));
        // A launcher started now does what a real one does first: clears a marker older than itself.
        var startedAfterStop = false;
        var stopped = false;
        processes.OnStart = () =>
        {
            startedAfterStop |= Volatile.Read(ref stopped);
            launcherFiles.ClearStoppedBefore(DateTime.UtcNow.AddSeconds(1));
        };

        // Asked for first, as at launch, and waiting on that launcher before the Stop.
        var start = m.StartAsync();
        await Wait.UntilAsync(() => Volatile.Read(ref looks) >= 3, "Start to wait on the launcher", TimeSpan.FromSeconds(30));
        if (slowRunner) { await Task.Delay(TimeSpan.FromSeconds(2.5)); }
        await (fromElsewhere ? Manager() : m).StopAsync();
        Volatile.Write(ref stopped, true);

        var ended = await Record.ExceptionAsync(() => start.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.False(startedAfterStop);
        Assert.Empty(processes.Started);
        Assert.True(File.Exists(StopMarker));
        Assert.True(launcherFiles.Stopped());
        // The Start gave way to the Stop, and says so, rather than timing out.
        Assert.IsType<OperationCanceledException>(ended);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_start_asked_for_after_a_stop_runs_only_once_that_stop_is_done()
    {
        // No host answers. What happens, in order: a look at the pipe by the Stop (its marker is
        // there) or by the Start (it cleared the marker first), and a launcher started.
        var happened = new List<string>();
        var m = new HostManager(manager.Layout, tasks, processes, _ =>
        {
            lock (happened) { happened.Add(File.Exists(StopMarker) ? "stop" : "start"); }
            throw new IOException("not listening");
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(2),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Elevated = () => false,
        };
        Hermetic(m);
        processes.OnStart = () => { lock (happened) { happened.Add("launcher"); } };
        // A Start asked for just after the Stop has let go of the lock it replaced the token that
        // cancels Starts under: a Stop that queued only then had this Start go first (Copilot
        // 4487576706). Asked for here, on the Stop's thread, StartAsync returns once it has queued
        // for its turn, or, given it at once, once it is waiting on the launcher it started.
        Task? start = null;
        m.StopQueued = () => { m.StopQueued = null; start = m.StartAsync(); };

        await m.StopAsync();
        Assert.NotNull(start);
        await Record.ExceptionAsync(() => start!.WaitAsync(TimeSpan.FromSeconds(30)));

        string[] order;
        lock (happened) { order = [.. happened]; }
        Assert.Contains("stop", order);
        Assert.Contains("launcher", order);
        // The Stop ran first, then the Start, which started a launcher: the later one wins.
        Assert.True(Array.IndexOf(order, "stop") < Array.IndexOf(order, "launcher"), string.Join(", ", order));
    }

    [Theory]
    [Trait("Category", "Network")]
    // The launcher Start starts at once, or the fresh one once a launcher it took on has ended.
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_from_another_process_as_a_launcher_is_being_started_is_kept_by_that_launcher(bool afterAnAdoptedOne)
    {
        var clock = new FakeTimeProvider(Make.T0);
        var looks = 0;
        // No host comes up. Each look at the pipe takes a second, so Start's wait runs out at once.
        var m = new HostManager(manager.Layout, tasks, processes, _ =>
        {
            if (++looks > 1) { processes.Alive.Remove(77); }
            clock.Advance(TimeSpan.FromSeconds(1));
            throw new IOException("not listening");
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Elevated = () => false,
            Time = clock,
        };
        Hermetic(m);
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        if (afterAnAdoptedOne)
        {
            var startedUtc = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);
            Assert.True(launcherFiles.HoldRecord(77, startedUtc));
            processes.Alive.Add(77);
            processes.Others.Add((77, startedUtc.Ticks));
        }
        // Another process's Stop writes its marker, as MarkStopped does, while the launcher is
        // being created; the launcher exists once Start returns, and then clears a marker older
        // than itself (#478 review: unlocked, the marker was written first, and cleared).
        Task? otherStop = null;
        var launcherStartedUtc = DateTime.MinValue;
        processes.OnStart = () =>
        {
            otherStop = Task.Run(() =>
            {
                using var held = HostLauncherContract.LockStopMarker(manager.Layout.ProfileFolder, TimeSpan.FromSeconds(10));
                File.WriteAllText(StopMarker, "");
            });
            otherStop.Wait(TimeSpan.FromMilliseconds(300));
            // A file's time is the clock's last tick (about 16 ms) but DateTime.UtcNow is precise,
            // so the launcher's start is put well clear of a marker written either side of it.
            Thread.Sleep(50);
            launcherStartedUtc = DateTime.UtcNow;
            Thread.Sleep(50);
        };

        await Record.ExceptionAsync(() => m.StartAsync());
        await otherStop!.WaitAsync(TimeSpan.FromSeconds(30));
        launcherFiles.ClearStoppedBefore(launcherStartedUtc);

        Assert.Single(processes.Started);
        Assert.True(launcherFiles.Stopped());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Starting_with_no_task_starts_no_launcher_when_the_stop_markers_lock_cannot_be_had()
    {
        var logged = new List<string>();
        var m = new HostManager(manager.Layout, tasks, processes, _ => throw new IOException("not listening"),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Elevated = () => false,
            Log = logged.Add,
        };
        Hermetic(m);
        using var held = HostLauncherContract.LockStopMarker(manager.Layout.ProfileFolder, TimeSpan.FromSeconds(1));
        Assert.NotNull(held);

        await Assert.ThrowsAsync<InvalidOperationException>(() => m.StartAsync());

        Assert.Empty(processes.Started);
        Assert.Contains(logged, l => l.Contains("was not started", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Starting_through_the_task_does_not_run_it_past_a_stop_from_another_process_since_the_start_began()
    {
        manager.SetStartAtSignIn(true);
        var looks = 0;
        // Another process's Stop writes its marker, as MarkStopped does, once this Start has
        // cleared the earlier one and looked at the pipe.
        var m = new HostManager(manager.Layout, tasks, processes, _ =>
        {
            if (++looks == 1)
            {
                using var held = HostLauncherContract.LockStopMarker(manager.Layout.ProfileFolder, TimeSpan.FromSeconds(10));
                File.WriteAllText(StopMarker, "");
            }
            throw new IOException("not listening");
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(1),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
        };
        Hermetic(m);

        var ended = await Record.ExceptionAsync(() => m.StartAsync());

        Assert.Empty(tasks.Ran);
        Assert.True(File.Exists(StopMarker));
        Assert.IsType<OperationCanceledException>(ended);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Starting_with_no_task_when_a_launcher_it_started_ends_without_a_host_fails_and_starts_no_other()
    {
        var clock = new FakeTimeProvider(Make.T0);
        var m = new HostManager(manager.Layout, tasks, processes, _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            throw new IOException("not listening");
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            Elevated = () => false,
            Time = clock,
        };
        Hermetic(m);

        await Assert.ThrowsAsync<TimeoutException>(() => m.StartAsync());

        Assert.Single(processes.Started);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Stopping_a_host_that_goes_kills_nothing()
    {
        host.On(HostOps.Stop, d => { _ = Task.Run(host.StopAsync); return new { stopping = true }; });
        host.Start();

        await manager.StopAsync();

        Assert.Empty(processes.Killed);
        Assert.False(await manager.IsRunningAsync());
    }

    [Fact]
    public void The_log_tail_is_the_end_of_the_hosts_file_even_when_the_host_is_not_running()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(manager.Layout.LogFile)!);
        File.WriteAllLines(manager.Layout.LogFile, Enumerable.Range(1, 500).Select(i => $"line {i}"));

        var tail = manager.LogTail(3);

        Assert.Equal("line 498\nline 499\nline 500", tail.Replace("\r", ""));
    }

    [Fact]
    public void A_task_scheduler_failure_reaches_callers_as_itself_not_wrapped_by_late_binding()
    {
        if (!OperatingSystem.IsWindows()) { return; }

        Assert.Throws<UnauthorizedAccessException>(() =>
        {
            if (OperatingSystem.IsWindows()) { WindowsLogonTasks.Call(new Refusing(), nameof(Refusing.RegisterTask)); }
        });
    }

    [Fact]
    public void Looking_for_or_ending_a_task_that_does_not_exist_answers_no_and_ends_nothing()
    {
        if (!OperatingSystem.IsWindows()) { return; }

        Assert.False(new WindowsLogonTasks().Exists("agent-bridge-test-" + Guid.NewGuid().ToString("N")));
        Assert.False(new WindowsLogonTasks().IsRunning("agent-bridge-test-" + Guid.NewGuid().ToString("N")));
        // Ending one that is not there ends nothing, and is no error.
        new WindowsLogonTasks().Stop("agent-bridge-test-" + Guid.NewGuid().ToString("N"));
    }

    public sealed class Refusing
    {
        public void RegisterTask() => throw new UnauthorizedAccessException("denied by policy");
    }
}
