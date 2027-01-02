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
public sealed partial class HostManagerTests : IAsyncLifetime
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
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_TPM_not_ready_host_is_alive_not_started_twice_and_never_reported_stopped(bool update, bool pathWarning)
    {
        var m = new HostManager(manager.Layout, tasks, processes,
            _ => throw new HostErrorException("TPM not ready (0x80090030)" + (pathWarning ? "; PATH overflow: process length 33000" : "")), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        { StopTimeout = TimeSpan.FromMilliseconds(50) };
        Hermetic(m);
        Assert.True(await m.IsRunningAsync());
        await m.StartAsync();
        Assert.Empty(processes.Started);
        var applied = false;
        await Assert.ThrowsAsync<HostRefusedException>(() => update
            ? m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false) : m.StopAsync());
        Assert.False(applied);
        Assert.False(File.Exists(Path.Combine(m.Layout.ProfileFolder, HostLauncherContract.StopMarker)));
    }

    [Fact]
    public async Task A_TPM_wait_discovered_while_stopping_a_launcher_leaves_it_alone()
    {
        var clock = new FakeTimeProvider(Make.T0);
        var connects = 0;
        var m = new HostManager(manager.Layout, tasks, processes, _ =>
        {
            if (++connects <= 2) { throw new IOException("not listening yet"); }
            throw new HostErrorException("TPM not ready (0x80090030)");
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001") { Time = clock, Poll = TimeSpan.FromMilliseconds(1) };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        tasks.StillRunningWhile = () => { clock.Advance(TimeSpan.FromSeconds(1)); return true; };
        await Assert.ThrowsAsync<HostRefusedException>(() => m.StopAsync());
        Assert.Empty(tasks.Ended);
        Assert.False(File.Exists(StopMarker));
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
    public async Task A_start_asked_for_before_a_stop_that_finished_first_starts_nothing()
    {
        processes.OnStart = () => host.Start();
        var asked = manager.Stops;
        await manager.StopAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => manager.StartAsync(asked));
        Assert.Empty(processes.Started);

        await manager.StartAsync(manager.Stops);
        Assert.Single(processes.Started);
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
        host.StopsWhenAsked();
        host.Start();
        tasks.OnRun = () => host.Start();
        // hostw outlives the host it waited for by a few looks (#280).
        tasks.StillRunningLooks = 3;

        await manager.RestartAsync();

        Assert.Empty(tasks.Ignored);
        Assert.Equal([manager.TaskName], tasks.Ran);
        Assert.True(await manager.IsRunningAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_planned_stop_targets_only_the_host_pipe_recorded_launcher_and_profile_task(bool endLauncher)
    {
        var clock = new FakeTimeProvider(Make.T0);
        var stopping = 0;
        var probes = 0;
        DateTimeOffset? launcherWait = null;
        DateTimeOffset? killedAt = null;
        var otherTask = LogonTaskXml.TaskName("other", "S-1-5-21-1-2-3-1001");
        var m = new HostManager(manager.Layout, tasks, processes, async ct =>
        {
            if (endLauncher)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                throw new IOException("launcher between host runs");
            }
            var channel = await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
            // Keep the fake host alive through normal post-stop liveness probes, without a sleep.
            if (Volatile.Read(ref stopping) != 0 && ++probes == 3) { await host.StopAsync(); }
            return channel;
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5), StopTimeout = TimeSpan.FromSeconds(endLauncher ? 1 : 5),
            Poll = TimeSpan.FromMilliseconds(10), Time = endLauncher ? clock : TimeProvider.System,
            PackageHosts = () => [700],
        };
        Hermetic(m);
        processes.Alive.Add(700);
        tasks.Register(otherTask, LogonTaskXml.Build(@"PC\dana", m.Layout.LauncherExe,
            ["serve", "--profile", "other"], "Other profile"));
        tasks.StillRunningLooks = int.MaxValue;
        Assert.True(processes.IsRunning(700));
        Assert.True(tasks.IsRunning(otherTask));
        using var record = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        if (endLauncher)
        {
            m.SetStartAtSignIn(true);
            tasks.StillRunningWhile = () => { launcherWait ??= clock.GetUtcNow(); return true; };
            processes.OnKill = pid => { if (pid == 77) { killedAt = clock.GetUtcNow(); } };
            Assert.True(record.HoldRecord(77, Make.T0.UtcDateTime));
            processes.Alive.Add(77);
            processes.Others.Add((77, Make.T0.UtcTicks));
        }
        else
        {
            host.On(HostOps.Stop, _ => { Interlocked.Exchange(ref stopping, 1); return new { stopping = true }; });
            host.Start();
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await m.StopAsync(deadline.Token);

        Assert.Equal(endLauncher ? [77] : Array.Empty<int>(), processes.Killed);
        Assert.Equal(endLauncher ? [LogonTaskXml.TaskName("test", "S-1-5-21-1-2-3-1001")] : Array.Empty<string>(), tasks.Ended);
        Assert.True(processes.IsRunning(700));
        Assert.True(tasks.IsRunning(otherTask));
        if (endLauncher)
        {
            Assert.NotNull(launcherWait);
            Assert.NotNull(killedAt);
            Assert.True(killedAt - launcherWait >= m.StartTimeout);
        }
        else { Assert.Equal(3, probes); }
        Assert.All(host.Received, r => Assert.Contains(r.Op, new[] { Ops.Hello, HostOps.Status, HostOps.ProbeHold, HostOps.Stop }));
        Assert.Equal(endLauncher ? 0 : 1, host.Received.Count(r => r.Op == HostOps.Stop));
    }

    [Theory]
    [InlineData("running")]
    [InlineData("probe-failure")]
    [InlineData("launcher")]
    [InlineData("crashed")]
    [InlineData("stopped-meanwhile")]
    [Trait("Category", "Network")]
    public async Task An_update_that_fails_to_apply_restores_the_host_it_saw_unless_stopped_meanwhile(string state)
    {
        var connects = 0;
        manager = new(manager.Layout, tasks, processes, async ct =>
        {
            if (++connects == 1 && state == "probe-failure") { throw new IOException("fake initial probe failure"); }
            if (connects == 2 && state == "crashed") { await host.StopAsync(); throw new IOException("fake crash after the host was seen"); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, "test", "test") { OtherProfiles = () => { if (connects == 1 && state == "stopped-meanwhile") { manager.StopAsync().GetAwaiter().GetResult(); } return []; }, PackageHosts = () => [], Elevated = () => false };
        manager.SetStartAtSignIn(true);
        host.StopsWhenAsked();
        if (state != "launcher") { host.Start(); }
        tasks.OnRun = () => host.Start();
        tasks.StillRunningLooks = state is "probe-failure" or "crashed" or "stopped-meanwhile" ? 0 : 3;

        if (state == "stopped-meanwhile")
        {
            // A Stop made mid-update changes the installation's stop marker: the update gives way
            // before applying (#6755) and does not undo that Stop (#6608).
            await Assert.ThrowsAsync<OperationCanceledException>(() => manager.StopAndApplyAsync(() => { }, () => throw new IOException("the package is damaged")));
        }
        else
        {
            var failed = await Assert.ThrowsAsync<IOException>(() => manager.StopAndApplyAsync(() => { }, () => throw new IOException("the package is damaged")));
            Assert.Equal("the package is damaged", failed.Message);
        }

        Assert.Empty(tasks.Ignored);
        Assert.Equal(state != "stopped-meanwhile", await manager.IsRunningAsync());
    }

    sealed class PendingUsage(Task release) : IUsageCollector
    {
        public AgentKind Agent => AgentKind.Codex;
        public Task<AgentUsage?> CollectAsync(CancellationToken cancellationToken = default) => Task.FromResult<AgentUsage?>(null);
        public Task StoppingAsync() => release;
    }

    // An old host that outlasts its stop: these tests take the stop's window as the 10 s StopTimeout, not the 90 s replacement fence.
    HostManager RecoveryManager(IProcesses old, FakeTimeProvider clock, Func<bool> pipeDown, Func<LocalEndpoint>? endpoint = null, TimeSpan? exitWait = null)
    {
        var m = new HostManager(manager.Layout, tasks, old, ct =>
        {
            if (pipeDown()) { throw new IOException("the old host's pipe is closed"); }
            return LocalClient.ConnectAsync(endpoint?.Invoke() ?? host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        { Time = clock, Poll = TimeSpan.FromMilliseconds(1), InstallHostImage = _ => manager.Layout.HostExe, ReplacementExitWait = exitWait ?? TimeSpan.FromSeconds(10) };
        Hermetic(m);
        return m;
    }

    void RestartFakeHost(ref int replacements, ref int pipeDown, TaskCompletionSource? recovered = null)
    {
        Interlocked.Increment(ref replacements);
        host.Status = host.Status with { ProcessId = 4343 };
        host.Start();
        Volatile.Write(ref pipeDown, 0);
        recovered?.TrySetResult();
    }

    sealed class DrainingProcesses(Func<int, bool> alive, FakeTimeProvider clock, Action start, Func<int, DateTimeOffset?>? started = null, Task? pauseClock = null) : IProcesses
    {
        int killed;
        public int Killed => Volatile.Read(ref killed);
        public int Start(string path, IReadOnlyList<string> arguments) { start(); return 99; }
        public bool IsRunning(int pid)
        {
            if (pauseClock?.IsCompleted != true) { clock.Advance(TimeSpan.FromSeconds(1)); }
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
        // Real-time bounds for a slow shared runner (#6926, #7246); the update's own timeouts run on the fake clock.
        var slow = FakeHost.Patience * 3;
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sessions = new SessionSource(new SessionSourceOptions { CopilotHome = app, ClaudeHome = app, CodexHome = app });
        var monitor = new UsageMonitor([new PendingUsage(probe.Task)], sessions,
            new UsageOptions { CopilotHome = app, ClaudeHome = app, CodexHome = app }, clock);
        Task? drain = null;
        int pipeDown = 0, replacements = 0;
        var old = new DrainingProcesses(pid => pid is 4242 or 77 && Volatile.Read(ref drain) is not { IsCompleted: true }, clock,
            () => RestartFakeHost(ref replacements, ref pipeDown));
        var m = RecoveryManager(old, clock, () => Volatile.Read(ref pipeDown) == 1);
        if (markerDisappears) { m.ReadRecoveryMarker = path => { File.Delete(path); return File.ReadAllText(path); }; }
        using var launcherFiles = new AgentBridge.HostLauncher.LauncherFiles(m.Layout.ProfileFolder, _ => { });
        Assert.True(launcherFiles.HoldRecord(77, Make.T0.UtcDateTime));
        if (logonTask) { m.SetStartAtSignIn(true); }
        tasks.StillRunningWhile = () => old.IsRunning(77);
        tasks.OnRun = () => RestartFakeHost(ref replacements, ref pipeDown);
        host.StopsWhenAsked(_ =>
        {
            Volatile.Write(ref drain, monitor.DisposeAsync().AsTask());
            Volatile.Write(ref pipeDown, 1);
        });
        host.Start();
        var applied = false;
        try
        {
            var error = await Record.ExceptionAsync(() => m.StopAndApplyAsync(() => { }, () => applied = true, abandonUsageProbes: true)).WaitAsync(slow);
            var returnedAt = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(90));
            Assert.NotNull(drain);
            await drain.WaitAsync(slow);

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
    [InlineData(true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, true, true)]
    public async Task Update_recovery_tracks_the_original_process_and_yields_to_a_later_Stop(bool startKnown, bool reusePid, bool stuck = false, bool retryQuit = false)
    {
        var clock = new FakeTimeProvider(Make.T0);
        // Real-time bounds for a slow shared runner (#6793, #7086-#7089); the update's own timeouts run on the fake clock.
        var slow = FakeHost.Patience * 3;
        TaskCompletionSource waiting = Signal(), recovered = Signal(), retryQueued = Signal(), retryRelease = Signal();
        int pipeDown = 0, reused = 0, departed = 0, replacements = 0;
        Task? exiting = null;
        var old = new DrainingProcesses(pid =>
        {
            if (pid != 4242 || Volatile.Read(ref departed) == 1) { return false; }
            if (clock.GetUtcNow() - Make.T0 >= TimeSpan.FromSeconds(25)) { waiting.TrySetResult(); }
            return true;
        }, clock, () => RestartFakeHost(ref replacements, ref pipeDown, recovered),
            _ => startKnown ? Make.T0.AddSeconds(Volatile.Read(ref reused)) : null, waiting.Task);
        var m = RecoveryManager(old, clock, () => Volatile.Read(ref pipeDown) == 1);
        host.StopsWhenAsked(_ => Volatile.Write(ref pipeDown, 1));
        host.Start();
        var applied = false;
        var update = m.StopAndApplyAsync(() => { }, () => applied = true, abandonUsageProbes: true);
        try
        {
            await waiting.Task.WaitAsync(slow);
            Assert.False(update.IsCompleted);
            if (reusePid) { Volatile.Write(ref reused, 1); }
            else if (!stuck) { await m.StopAsync().WaitAsync(slow); }
            else { clock.Advance(m.RecoveryReportTimeout); }
            var error = await Record.ExceptionAsync(() => update.WaitAsync(slow));

            if (stuck)
            {
                Assert.IsType<InvalidOperationException>(error);
                Assert.Equal(0, replacements);
                Assert.True(File.Exists(StopMarker));
                Assert.False(m.UpdateUnderWay);
                if (retryQuit)
                {
                    m.StopQueued = () => { retryQueued.TrySetResult(); retryRelease.Task.GetAwaiter().GetResult(); };
                    var retry = m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false, abandonUsageProbes: true);
                    await retryQueued.Task.WaitAsync(slow);
                    var quitLog = new List<string>();
                    exiting = Task.Run(() => m.Quit(slow, quitLog.Add));
                    await Wait.UntilAsync(() => !m.UpdateUnderWay && m.CheckInstallationFilesAsync(null, new(clock)).IsCanceled, "Quit to cancel the retry's waits");
                    retryRelease.TrySetResult();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry.WaitAsync(slow));
                    Volatile.Write(ref departed, 1);
                    await exiting;
                    Assert.True(await m.IsRunningAsync(), "Quit must recover this retry, not await an older canceled restart");
                    Assert.Empty(quitLog);
                }
                Volatile.Write(ref departed, 1);
                await recovered.Task.WaitAsync(slow);
            }
            if (reusePid) { Assert.IsType<HostBusyException>(error); }
            if (!stuck && !reusePid)
            {
                Assert.Contains("a stop was asked for", Assert.IsType<InvalidOperationException>(error).Message);
                Assert.True(File.Exists(StopMarker));
            }
            Assert.Equal(stuck || reusePid, await m.IsRunningAsync());
            Assert.Equal(stuck || reusePid ? 4343 : 4242, host.Status.ProcessId);
            Assert.Equal(stuck || reusePid ? 1 : 0, replacements);
            Assert.False(applied);
            Assert.Equal(0, old.Killed);
        }
        finally
        {
            m.StopQueued = null;
            retryRelease.TrySetResult();
            await (exiting ?? m.StopAsync()).WaitAsync(slow);
            await Record.ExceptionAsync(() => update.WaitAsync(slow));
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
    [InlineData(false, true, true, false, true)]
    [InlineData(true, false, false, false, false, true)]
    public async Task Update_recovery_preserves_a_later_Stop(bool logonTask, bool oldDeparts, bool beforeRecovery, bool quitting, bool lostReply = false, bool foregroundExpired = false)
    {
        var clock = new FakeTimeProvider(Make.T0);
        // Real-time bounds for a slow shared runner (#6947); the update's own timeouts run on the fake clock.
        var slow = FakeHost.Patience * 3;
        TaskCompletionSource waiting = Signal(), release = Signal();
        int pipeDown = 0, departed = 0, replacements = 0;
        var old = new DrainingProcesses(pid =>
        {
            if (pid != 4242 || Volatile.Read(ref departed) == 1 || beforeRecovery && Volatile.Read(ref pipeDown) == 1) { return false; }
            if (clock.GetUtcNow() - Make.T0 >= TimeSpan.FromSeconds(25)) { waiting.TrySetResult(); }
            return true;
        }, clock, () => RestartFakeHost(ref replacements, ref pipeDown), pauseClock: waiting.Task);
        var m = RecoveryManager(old, clock, () => Volatile.Read(ref pipeDown) == 1);
        if (beforeRecovery && !lostReply) { m.ReadRecoveryMarker = path => { File.Delete(path); return File.ReadAllText(path); }; }
        var other = beforeRecovery && !lostReply ? m : RecoveryManager(old, clock, () => Volatile.Read(ref pipeDown) == 1);
        if (logonTask) { m.SetStartAtSignIn(true); }
        tasks.OnRun = () => RestartFakeHost(ref replacements, ref pipeDown);
        host.StopsWhenAsked(_ => Volatile.Write(ref pipeDown, 1));
        string? overlappedMarker = null;
        if (lostReply)
        {
            host.OnAsync(HostOps.Stop, async _ =>
            {
                Volatile.Write(ref pipeDown, 1);
                await other.StopAsync();
                overlappedMarker = File.ReadAllText(StopMarker);
                await host.StopAsync();
                return new { stopping = true };
            });
        }
        host.Start();
        var applied = false;
        var checks = 0;
        var update = m.StopAndApplyAsync(() => { }, () => applied = true, _ =>
        {
            if (beforeRecovery && Interlocked.Increment(ref checks) == 2)
            {
                waiting.TrySetResult();
                release.Task.GetAwaiter().GetResult();
                return "a process holds the installation files";
            }
            return null;
        }, waitForFiles: false, abandonUsageProbes: true);
        try
        {
            await waiting.Task.WaitAsync(slow);
            Assert.False(update.IsCompleted);
            if (foregroundExpired)
            {
                clock.Advance(m.RecoveryReportTimeout);
                await Assert.ThrowsAsync<InvalidOperationException>(() => update.WaitAsync(slow));
            }
            if (!lostReply) { await other.StopAsync().WaitAsync(slow); }
            var laterMarker = lostReply ? Assert.IsType<string>(overlappedMarker) : File.ReadAllText(StopMarker);
            if (oldDeparts) { Volatile.Write(ref departed, 1); }
            var quitLog = new List<string>();
            if (quitting) { await Task.Run(() => m.Quit(TimeSpan.FromSeconds(5), quitLog.Add)); }
            release.TrySetResult();

            var error = await Record.ExceptionAsync(() => update.WaitAsync(slow));

            Assert.True(File.Exists(StopMarker), "recovery must preserve the later Stop");
            Assert.Equal(laterMarker, File.ReadAllText(StopMarker));
            if (quitting) { Assert.Single(quitLog); }
            else { Assert.Contains(foregroundExpired ? "recovery is still waiting" : "a stop was asked for", Assert.IsType<InvalidOperationException>(error).Message); }
            Assert.Equal(0, replacements);
            Assert.Empty(tasks.Ran);
            Assert.False(applied);
            Assert.Equal(0, old.Killed);
        }
        finally
        {
            release.TrySetResult();
            Volatile.Write(ref departed, 1);
            if (!quitting) { await m.StopAsync().WaitAsync(slow); }
            await Record.ExceptionAsync(() => update.WaitAsync(slow));
        }
    }

    // A host the update reaches only once its launcher brings it up is told the same: a planned
    // replacement (#6882), so it hands its approvals over too.
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_update_stop_through_the_launcher_still_asks_for_a_planned_replacement()
    {
        var failures = 0;
        var up = false;
        var stopped = false;
        bool? planned = null;
        var m = new HostManager(manager.Layout, tasks, processes, ct => !up && ++failures > 0
            ? throw new IOException("launcher between host runs")
            : LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        { StartTimeout = TimeSpan.FromSeconds(5), Poll = TimeSpan.FromMilliseconds(10), PackageHosts = () => [] };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        // Down for the update's first read, its stop and that stop's wait; the launcher brings it up after.
        tasks.StillRunningWhile = () => { up |= failures >= 3; return !stopped; };
        host.StopsWhenAsked(data => { planned = data.GetProperty("plannedReplacement").GetBoolean(); stopped = true; });
        host.Start();
        var applied = false;

        await m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false, abandonUsageProbes: true);

        Assert.True(applied);
        Assert.True(planned);
    }

    // One VM, 0.1.15455 -> 0.1.15813: a host still starting accepted the update's stop, answered on its pipe while it finished starting,
    // then exited 71 s later. The app waited its 10 s StopTimeout and failed the install. An accepted update stop is waited for up to
    // the replacement fence; past it, the stop fails as before, and nothing is forcibly ended.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(30, true)]
    [InlineData(95, false)]
    public async Task An_update_stop_the_host_accepted_waits_up_to_the_replacement_fence_for_it_to_exit(int exitsAfter, bool installs)
    {
        var clock = new FakeTimeProvider(Make.T0);
        var slow = FakeHost.Patience * 3;
        long accepted = 0;
        int pipeDown = 0, replacements = 0;
        var exiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Exited()
        {
            var at = Interlocked.Read(ref accepted);
            if (at == 0 || clock.GetUtcNow().UtcTicks - at < TimeSpan.FromSeconds(exitsAfter).Ticks) { return false; }
            exiting.TrySetResult();
            return true;
        }
        var old = new DrainingProcesses(pid => pid == 4242 && !Exited(), clock, () => RestartFakeHost(ref replacements, ref pipeDown));
        // The old run's pipe answers until it exits; each look at it is a second on the update's clock.
        var m = RecoveryManager(old, clock, () => { clock.Advance(TimeSpan.FromSeconds(1)); _ = Exited(); return false; }, exitWait: HostStopRequest.ReplacementFence);
        host.HoldStop = exiting;
        host.StopsWhenAsked(data =>
        {
            Assert.True(data.GetProperty("plannedReplacement").GetBoolean());
            Interlocked.Exchange(ref accepted, clock.GetUtcNow().UtcTicks);
        });
        host.Start();
        var applied = false;

        var error = await Record.ExceptionAsync(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false, abandonUsageProbes: true)).WaitAsync(slow);

        if (installs) { Assert.Null(error); }
        else { Assert.Contains("did not exit after stopping", Assert.IsType<HostBusyException>(error).Message, StringComparison.Ordinal); }
        Assert.Equal(installs, applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal(0, old.Killed);
    }
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_persons_update_asks_the_host_to_let_turns_finish_and_an_automatic_one_does_not()
    {
        var asked = new List<string?>();
        host.On(HostOps.Stop, data =>
        {
            asked.Add(data.TryGetProperty("turnWait", out var wait) && wait.ValueKind == System.Text.Json.JsonValueKind.String ? wait.GetString() : null);
            throw new InvalidOperationException(HostStopRequest.DeliveryBusy);
        });
        host.Start();

        await Assert.ThrowsAsync<HostRefusedException>(() =>
            manager.StopAndApplyAsync(() => { }, () => Assert.Fail("a refused stop must not apply"), abandonUsageProbes: true, turnWait: HostStopRequest.PersonTurnWait, overTurns: true));
        await Assert.ThrowsAsync<HostRefusedException>(() =>
            manager.StopAndApplyAsync(() => { }, () => Assert.Fail("a refused stop must not apply"), abandonUsageProbes: true));

        Assert.Equal(["00:10:00", null], asked);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Failed_update_recovery_leaves_an_answering_host_alone_when_it_refused_the_stop()
    {
        host.On(HostOps.Stop, data =>
        {
            Assert.True(data.GetProperty("plannedReplacement").GetBoolean());
            throw new InvalidOperationException("a delivery is active");
        });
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
        int oldStopped = 0, useReplacement = 0, starts = 0;
        var old = new DrainingProcesses(pid => pid == 4343 || pid == 4242 && Volatile.Read(ref oldStopped) == 0,
            clock, () => Interlocked.Increment(ref starts));
        var m = RecoveryManager(old, clock, () => false, () => Volatile.Read(ref useReplacement) == 1 ? replacement.Endpoint : host.Endpoint);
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
        var markerWritten = Signal();
        var m = new HostManager(manager.Layout, tasks, processes, _ => throw new IOException("not listening"),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Log = line => { if (line.Contains("written without its lock", StringComparison.Ordinal)) { markerWritten.TrySetResult(); } },
        };
        Hermetic(m);
        Task? stop = null;
        BetweenReadAndDelete(launcherFiles, () =>
        {
            using var competing = HostLauncherContract.LockStopMarker(manager.Layout.ProfileFolder, TimeSpan.Zero);
            Assert.Null(competing);
            stop = Task.Run(() => m.StopAsync());
            // The fallback log follows the write: let the launcher delete that new marker,
            // then the stop must restore it after acquiring the released lock.
            markerWritten.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            Assert.True(File.Exists(StopMarker));
            File.SetLastWriteTimeUtc(StopMarker, startedUtc.AddMinutes(1));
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
        host.StopsWhenAsked(_ => stopped = true);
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
        host.StopsWhenAsked(_ => markedFirst = File.Exists(StopMarker));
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
        var clock = new FakeTimeProvider(Make.T0);
        var quick = QuickProbes(probeWait: TimeSpan.FromMilliseconds(300), clock: clock);
        Hermetic(quick);
        quick.SetStartAtSignIn(true);
        host.On(HostOps.ProbeHold, _ => { clock.Advance(quick.ProbeWait); return Finishing; });
        host.Start();

        await Assert.ThrowsAsync<HostBusyException>(() => Within(quick.StopAsync(), TimeSpan.FromSeconds(30)));

        Assert.False(File.Exists(StopMarker));
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.True(await quick.IsRunningAsync());
    }

    HostManager QuickProbes(TimeSpan? probeWait = null, TimeSpan? callTimeout = null, FakeTimeProvider? clock = null, TimeProvider? callClock = null, TimeSpan? probePoll = null) => new(manager.Layout, tasks, processes,
        async ct =>
        {
            var ch = await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(5), ct);
            if (callClock is not null)
            {
                typeof(LocalChannel).GetProperty("Time", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(ch, callClock);
            }
            return ch;
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
    {
        StartTimeout = TimeSpan.FromSeconds(5),
        StopTimeout = TimeSpan.FromSeconds(1),
        Poll = TimeSpan.FromMilliseconds(50),
        ProbeWait = probeWait ?? TimeSpan.FromSeconds(5),
        ProbePoll = probePoll ?? TimeSpan.FromMilliseconds(50),
        ProbeCallTimeout = callTimeout ?? TimeSpan.FromSeconds(10),
        PackageHosts = () => [],
        Time = clock ?? new FakeTimeProvider(Make.T0),
    };

    static ProbeHoldResult Finishing => new(true, "Codex's app-server is still finishing");
    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    sealed class ProbeGate
    {
        public readonly TaskCompletionSource Waiting = Signal();
        readonly TaskCompletionSource done = Signal();
        int calls;
        public async Task<object?> Answer()
        {
            if (Interlocked.Increment(ref calls) == 1) { return Finishing; }
            Waiting.TrySetResult();
            // Held until Finish, which every test using it calls in its finally: a wall-clock 30 s
            // here could have the host answer the held probe with an error on a slow runner,
            // racing the tests' own 30 s bounds.
            await done.Task;
            return new ProbeHoldResult(false, null);
        }
        public void Finish() => done.TrySetResult();
    }

    // Task.WaitAsync arms no timeout for a reply already in, as the first hold's quick answer often
    // was on a slow runner, so waiting for a second timer to be made waited 30 s for one that never
    // came (main red, windows 4/4). Nor is a timer not yet let go a call still out: the wait is
    // completed before its timer is disposed. So a call is out while the wait its timer guards,
    // which Task.WaitAsync hands the timer as its state, has not completed.
    sealed class ProbeCallClock(TimeSpan timeout) : FakeTimeProvider(Make.T0)
    {
        readonly List<Task> calls = [];
        TaskCompletionSource? armed;
        // Once the hold that never answers is in, the one before it has returned, so a call out is it.
        public Task CallOutArmed()
        {
            lock (calls) { return calls.Exists(c => !c.IsCompleted) ? Task.CompletedTask : (armed ??= Signal()).Task; }
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == timeout)
            {
                var call = state as Task ?? throw new InvalidOperationException("Task.WaitAsync no longer hands its timer the wait it guards");
                lock (calls) { calls.Add(call); armed?.TrySetResult(); }
            }
            return timer;
        }
    }

    // A stop that never comes back is a failure of its own, not a test that hangs.
    static async Task<T> Within<T>(Task<T> work, TimeSpan limit)
    {
        return await work.WaitAsync(limit);
    }

    static async Task Within(Task work, TimeSpan limit)
    {
        await work.WaitAsync(limit);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_settings_stop_waiting_on_a_usage_probe_is_given_up_when_the_app_quits_and_leaves_no_marker()
    {
        var m = QuickProbes(probeWait: TimeSpan.FromMinutes(5));
        var probe = new ProbeGate();
        host.OnAsync(HostOps.ProbeHold, _ => probe.Answer());
        host.Start();

        var stop = m.StopAsync();
        try
        {
            await probe.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            m.Quit(TimeSpan.FromSeconds(1), _ => { });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(stop, TimeSpan.FromSeconds(10)));
            Assert.False(File.Exists(StopMarker));
            Assert.Empty(host.Sent(HostOps.Stop));
            Assert.True(await m.IsRunningAsync());
        }
        finally { probe.Finish(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_its_launcher_brings_back_during_a_stop_is_waited_for_only_as_long_as_the_caller_allows()
    {
        // The first host stops at once; its launcher (the logon task) starts another, which is
        // still finishing a usage probe. The caller (Velopack's hook) allows 300 ms, not ProbeWait.
        var clock = new FakeTimeProvider(Make.T0);
        var m = QuickProbes(probeWait: TimeSpan.FromMinutes(5), clock: clock);
        m.SetStartAtSignIn(true);
        var stopped = 0;
        host.On(HostOps.ProbeHold, _ =>
        {
            if (Volatile.Read(ref stopped) == 0) { return new ProbeHoldResult(false, null); }
            clock.Advance(TimeSpan.FromMilliseconds(300));
            return Finishing;
        });
        var hostStopped = Signal();
        host.StopsWhenAsked(_ => { }, () =>
        {
            Interlocked.Increment(ref stopped);
            hostStopped.TrySetResult();
        });
        var restarted = false;
        tasks.StillRunningWhile = () =>
        {
            if (hostStopped.Task.IsCompletedSuccessfully && !restarted) { restarted = true; host.Start(); }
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
        var probe = new ProbeGate();
        host.OnAsync(HostOps.ProbeHold, _ =>
        {
            return Volatile.Read(ref stopped) == 0
                ? Task.FromResult<object?>(new ProbeHoldResult(false, null)) : probe.Answer();
        });
        var hostStopped = Signal();
        host.StopsWhenAsked(_ => { }, () =>
        {
            Interlocked.Increment(ref stopped);
            hostStopped.TrySetResult();
        });
        var restarted = false;
        tasks.StillRunningWhile = () =>
        {
            if (hostStopped.Task.IsCompletedSuccessfully && !restarted) { restarted = true; host.Start(); }
            return true;
        };
        host.Start();

        var stop = m.StopAsync();
        try
        {
            await Within(probe.Waiting.Task, TimeSpan.FromSeconds(30));
            m.Quit(TimeSpan.FromSeconds(1), _ => { });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(stop, TimeSpan.FromSeconds(10)));
            Assert.Single(host.Sent(HostOps.Stop));
        }
        finally { probe.Finish(); }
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
        var retries = 0;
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
            Log = message => { if (message.Contains("recovery will retry", StringComparison.Ordinal)) { Interlocked.Increment(ref retries); } },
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
            await Within(update, FakeHost.Patience * 3);
            Assert.True(applied);
        }
        else
        {
            var e = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Within(update, FakeHost.Patience * 3));
            Assert.Contains("could not be reached to stop it and is still running", e.Message, StringComparison.Ordinal);
            Assert.False(applied);
            Assert.False(File.Exists(StopMarker));
        }
        Assert.Empty(processes.Killed);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal(0, Volatile.Read(ref retries));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Two_stops_waiting_on_the_same_usage_probe_both_end_with_the_host_stopped_and_the_marker_kept()
    {
        var m = QuickProbes();
        var probe = new ProbeGate();
        host.OnAsync(HostOps.ProbeHold, _ => probe.Answer());
        host.StopsWhenAsked();
        host.Start();

        var first = m.StopAsync();
        try
        {
            await probe.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var secondQueued = Signal();
            m.StopQueued = () => secondQueued.TrySetResult();
            var second = m.StopAsync();
            await secondQueued.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(File.Exists(StopMarker));
            Assert.Empty(host.Sent(HostOps.Stop));
            probe.Finish();
            await Within(Task.WhenAll(first, second), TimeSpan.FromSeconds(30));

            Assert.True(File.Exists(StopMarker));
            Assert.Single(host.Sent(HostOps.Stop));
            Assert.False(await m.IsRunningAsync());
        }
        finally { probe.Finish(); }
    }

    [Theory]
    [Trait("Category", "Network")]
    // Its process still there, the host stops answering: a hold that never comes back, or a pipe
    // that goes. Neither is the host ending, whatever its pipe says.
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_that_stops_answering_while_a_stop_waits_for_its_usage_probe_is_said_to_be_running_not_ended(bool pipeGone)
    {
        var timeout = TimeSpan.FromMilliseconds(500);
        var clock = new ProbeCallClock(timeout);
        // No wall-clock pause between the two holds: the second is asked as soon as the first answers.
        var m = QuickProbes(probeWait: TimeSpan.FromMinutes(5), callTimeout: timeout, callClock: clock, probePoll: TimeSpan.Zero);
        processes.Alive.Add(4242);
        var probe = new ProbeGate();
        host.OnAsync(HostOps.ProbeHold, _ => probe.Answer());
        host.Start();

        var stop = m.StopAsync();
        try
        {
            await probe.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await clock.CallOutArmed().WaitAsync(TimeSpan.FromSeconds(30));
            if (pipeGone) { await Within(host.StopAsync(), TimeSpan.FromSeconds(30)); }
            else { clock.Advance(timeout); }
            var e = await Assert.ThrowsAsync<HostBusyException>(() => Within(stop, TimeSpan.FromSeconds(30)));

            Assert.StartsWith("the host could not say whether a usage probe it started is still finishing, so nothing was stopped", e.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(StopMarker));
            Assert.Empty(host.Sent(HostOps.Stop));
        }
        finally { probe.Finish(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task No_stop_marker_is_there_while_a_stop_waits_for_the_hosts_usage_probe_only_once_it_is_done()
    {
        var m = QuickProbes();
        var probe = new ProbeGate();
        host.OnAsync(HostOps.ProbeHold, _ => probe.Answer());
        var markedAtStop = false;
        host.StopsWhenAsked(_ => markedAtStop = File.Exists(StopMarker));
        host.Start();

        var stop = m.StopAsync();
        try
        {
            await probe.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(File.Exists(StopMarker));
            Assert.Empty(host.Sent(HostOps.Stop));
            probe.Finish();
            await Within(stop, TimeSpan.FromSeconds(30));

            Assert.True(markedAtStop);
        }
        finally { probe.Finish(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_that_crashes_while_a_restart_waits_for_its_usage_probe_is_left_to_its_launcher_and_the_restart_says_it_ended()
    {
        var m = QuickProbes();
        m.SetStartAtSignIn(true);
        var asked = 0;
        var markedAtCrash = false;
        host.OnAsync(HostOps.ProbeHold, async d =>
        {
            if (++asked == 2) { markedAtCrash = File.Exists(StopMarker); await host.StopAsync(); }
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
        host.StopsWhenAsked();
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_task_run_that_never_ends_names_the_launcher_and_task_state(bool recordedProcesses)
    {
        var clock = new FakeTimeProvider(Make.T0) { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };
        var logged = new List<string>();
        var m = new HostManager(manager.Layout, tasks, processes, _ => throw new IOException("not listening"),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock, StartTimeout = TimeSpan.FromSeconds(2), Poll = TimeSpan.FromMilliseconds(1),
            Log = logged.Add, PackageHosts = () => recordedProcesses ? [4242] : [],
        };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        tasks.StillRunningLooks = int.MaxValue;
        using var record = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        if (recordedProcesses)
        {
            Assert.True(record.HoldRecord(77, Make.T0.UtcDateTime));
            processes.Others.Add((77, Make.T0.UtcTicks));
            processes.Alive.UnionWith([4242, 77]);
        }

        var failed = await Assert.ThrowsAsync<TimeoutException>(() => m.StartAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains("its logon task's last run had not ended after 2 s", failed.Message);
        Assert.Contains(recordedProcesses ? "host pid 4242 alive True" : "host pid unknown alive unknown", failed.Message);
        Assert.Contains(recordedProcesses ? "launcher pid 77 alive True" : "launcher pid unknown alive unknown", failed.Message);
        Assert.Contains("task running True", failed.Message);
        Assert.Matches(@"elapsed wait [1-9]\d*(?:\.\d+)? s", failed.Message);
        Assert.Equal(failed.Message, Assert.Single(logged));
        Assert.Empty(tasks.Ran);
        Assert.Empty(tasks.Ended);
        Assert.Empty(processes.Started);
        Assert.Empty(processes.Killed);
    }

    // One VM, Dec 20 (#8992): the host replayed a 22.7k-record journal and answered on its pipe 30 s after it started;
    // the app had given up at 20 s, logged "the host did not start", and the update tick then refused it NotRunning.
    // The default start timeout covers a host that slow, as AutoUpdater.HostStartWait already does.
    [Fact]
    public async Task A_host_that_answers_30_s_after_its_start_has_started()
    {
        var clock = new FakeTimeProvider(Make.T0) { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };
        var m = new HostManager(manager.Layout, tasks, processes,
            ct => clock.GetUtcNow() < Make.T0 + TimeSpan.FromSeconds(30)
                ? throw new IOException("not listening")
                : LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        { Time = clock, Poll = TimeSpan.FromMilliseconds(1) };
        Hermetic(m);
        processes.OnStart = () => host.Start();
        tasks.OnRun = () => host.Start();

        await m.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(m.StartTimeout >= AutoUpdater.HostStartWait);
        Assert.True(await m.IsRunningAsync());
    }

    sealed class UnreadableTaskState(ILogonTasks inner, Exception failure) : ILogonTasks
    {
        public bool Exists(string name) => inner.Exists(name);
        public void Register(string name, string xml) => inner.Register(name, xml);
        public void Delete(string name) => inner.Delete(name);
        public void Run(string name) => inner.Run(name);
        public bool IsRunning(string name) => throw failure;
        public void Stop(string name) => inner.Stop(name);
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, nameof(InvalidOperationException))]
    [InlineData(true, nameof(System.Runtime.InteropServices.COMException))]
    [InlineData(true, nameof(InvalidCastException))]
    [InlineData(true, nameof(MissingMethodException))]
    public async Task A_host_that_will_not_exit_names_the_launcher_and_task_state_in_the_busy_error(bool pipeOpen, string? taskFailure)
    {
        var clock = new FakeTimeProvider(Make.T0) { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };
        var logged = new List<string>();
        var stopping = false;
        Exception? inspectionError = taskFailure switch
        {
            nameof(InvalidOperationException) => new InvalidOperationException("private scheduler detail"),
            nameof(System.Runtime.InteropServices.COMException) => new System.Runtime.InteropServices.COMException("private RPC detail"),
            nameof(InvalidCastException) => new InvalidCastException("private scheduler cast detail"),
            nameof(MissingMethodException) => new MissingMethodException("private scheduler member detail"),
            _ => null,
        };
        var m = new HostManager(manager.Layout, inspectionError is null ? tasks : new UnreadableTaskState(tasks, inspectionError), processes, ct =>
        {
            if (stopping && !pipeOpen) { throw new IOException("pipe closed"); }
            return LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock, StopTimeout = TimeSpan.FromSeconds(2), Poll = TimeSpan.FromMilliseconds(1),
            Log = logged.Add, PackageHosts = () => [],
        };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        tasks.StillRunningLooks = int.MaxValue;
        using var record = new AgentBridge.HostLauncher.LauncherFiles(manager.Layout.ProfileFolder, _ => { });
        Assert.True(record.HoldRecord(77, Make.T0.UtcDateTime));
        processes.Others.Add((77, Make.T0.UtcTicks));
        processes.Alive.UnionWith([4242, 77]);
        host.On(HostOps.Stop, _ => { stopping = true; return new { stopping = true }; });
        host.Start();

        var failed = await Assert.ThrowsAsync<HostBusyException>(() => m.StopAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.StartsWith("the host (pid 4242) did not exit after stopping", failed.Message, StringComparison.Ordinal);
        Assert.Contains("host pid 4242 alive True", failed.Message);
        Assert.Contains("launcher pid 77 alive True", failed.Message);
        Assert.Contains(taskFailure is null ? "task running True" : $"task running unknown ({taskFailure})", failed.Message);
        Assert.DoesNotContain("private", failed.Message, StringComparison.Ordinal);
        Assert.Matches(@"elapsed wait [1-9]\d*(?:\.\d+)? s", failed.Message);
        Assert.Equal(failed.Message, Assert.Single(logged));
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(tasks.Ended);
        Assert.Empty(processes.Killed);
        Assert.True(File.Exists(StopMarker));
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(unchecked((int)0x800706BA), false)]
    [InlineData(unchecked((int)0x80070005), false)]
    [InlineData(unchecked((int)0x800706BA), true)]
    public async Task A_task_scheduler_lookup_failure_is_unknown_in_the_busy_error(int error, bool stateFailure)
    {
        if (!OperatingSystem.IsWindows()) { return; }

        var clock = new FakeTimeProvider(Make.T0) { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };
        var logged = new List<string>();
        var folder = stateFailure ? new ObservedTaskFolder(stateError: error) : new ObservedTaskFolder(lookupError: error);
        var scheduler = new WindowsLogonTasks(folder);
        var m = new HostManager(manager.Layout, scheduler, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock, StopTimeout = TimeSpan.FromSeconds(2), Poll = TimeSpan.FromMilliseconds(1),
            Log = logged.Add, PackageHosts = () => [],
        };
        Hermetic(m);
        processes.Alive.Add(4242);
        host.On(HostOps.Stop, _ => new { stopping = true });
        host.Start();

        var failed = await Assert.ThrowsAsync<HostBusyException>(() => m.StopAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains("task running unknown (COMException)", failed.Message);
        Assert.DoesNotContain("private", failed.Message, StringComparison.Ordinal);
        Assert.Equal(failed.Message, Assert.Single(logged));
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.True(File.Exists(StopMarker));
        if (!stateFailure)
        {
            Assert.False(scheduler.Exists(m.TaskName));
            Assert.False(scheduler.IsRunning(m.TaskName));
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_unknown_scheduler_state_is_unknown_in_the_busy_error_without_changing_lifecycle_checks()
    {
        if (!OperatingSystem.IsWindows()) { return; }

        var clock = new FakeTimeProvider(Make.T0) { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };
        var logged = new List<string>();
        var scheduler = new WindowsLogonTasks(new ObservedTaskFolder(state: 0));
        var m = new HostManager(manager.Layout, scheduler, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock, StopTimeout = TimeSpan.FromSeconds(2), Poll = TimeSpan.FromMilliseconds(1),
            Log = logged.Add, PackageHosts = () => [],
        };
        Hermetic(m);
        processes.Alive.Add(4242);
        host.On(HostOps.Stop, _ => new { stopping = true });
        host.Start();

        var failed = await Assert.ThrowsAsync<HostBusyException>(() => m.StopAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains("task running unknown (InvalidOperationException)", failed.Message);
        Assert.Equal(failed.Message, Assert.Single(logged));
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.True(File.Exists(StopMarker));
        Assert.False(scheduler.IsRunning(m.TaskName));
        Assert.True(scheduler.Exists(m.TaskName));
    }

    public sealed class ObservedTaskFolder(int? lookupError = null, int state = 4, int? stateError = null, bool enabled = true)
    {
        public ObservedTask GetTask(string name) => lookupError is { } error
            ? throw new System.Runtime.InteropServices.COMException("private scheduler lookup detail", error)
            : new ObservedTask(state, stateError) { Enabled = enabled };
    }

    public sealed class ObservedTask(int state, int? error)
    {
        public bool Enabled { get; init; } = true;
        public int State => error is { } failure
            ? throw new System.Runtime.InteropServices.COMException("private scheduler state detail", failure)
            : state;
    }

    [Theory]
    [InlineData(unchecked((int)0x80070002), 4, false)]
    [InlineData(null, 3, false)]
    [InlineData(null, 4, true)]
    public void Task_diagnostics_distinguish_a_missing_or_ready_task_from_a_running_task(int? error, int state, bool running)
    {
        if (!OperatingSystem.IsWindows()) { return; }

        ILogonTasks scheduler = new WindowsLogonTasks(new ObservedTaskFolder(error, state));

        Assert.Equal(running, scheduler.ObserveRunning("test"));
        Assert.Equal(running, scheduler.IsRunning("test"));
        Assert.Equal(error is null, scheduler.Exists("test"));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070002), true, false)]
    [InlineData(null, false, false)]
    [InlineData(null, true, true)]
    public void A_task_a_person_disabled_or_that_is_gone_is_not_enabled(int? error, bool enabled, bool expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }

        ILogonTasks scheduler = new WindowsLogonTasks(new ObservedTaskFolder(error, enabled: enabled));

        Assert.Equal(expected, scheduler.IsEnabled("test"));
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
    // A pipe look held until Stop, instead of a guessed delay on a slow runner (#3434).
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_stop_while_starting_waits_on_a_launcher_an_earlier_run_of_the_app_started_is_not_undone_by_a_fresh_launcher(bool fromElsewhere, bool heldLook)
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
        var waiting = Signal();
        var resume = Signal();
        HostManager Manager() => new(manager.Layout, tasks, processes, async ct =>
        {
            if (Interlocked.Increment(ref looks) == 3)
            {
                waiting.TrySetResult();
                if (heldLook) { await resume.Task.WaitAsync(ct); }
            }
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
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
        try { await (fromElsewhere ? Manager() : m).StopAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { resume.TrySetResult(); }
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
            using var competing = HostLauncherContract.LockStopMarker(manager.Layout.ProfileFolder, TimeSpan.Zero);
            Assert.Null(competing);
            var stopAttempted = Signal();
            launcherStartedUtc = Make.T0.UtcDateTime;
            otherStop = Task.Run(() =>
            {
                stopAttempted.TrySetResult();
                using var held = HostLauncherContract.LockStopMarker(manager.Layout.ProfileFolder, TimeSpan.FromSeconds(10));
                Assert.NotNull(held);
                File.WriteAllText(StopMarker, "");
                File.SetLastWriteTimeUtc(StopMarker, Make.T0.AddMinutes(1).UtcDateTime);
            });
            stopAttempted.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        };

        await Record.ExceptionAsync(() => m.StartAsync());
        await otherStop!.WaitAsync(TimeSpan.FromSeconds(30));
        launcherFiles.ClearStoppedBefore(launcherStartedUtc);

        Assert.Single(processes.Started);
        Assert.True(launcherFiles.Stopped());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_stop_marker_lock_miss_starts_no_launcher_and_names_the_refused_operation(bool update)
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

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => update
            ? m.StopAndApplyAsync(() => Assert.Fail("begin ran without the lock"), () => Assert.Fail("apply ran without the lock"))
            : m.StartAsync());

        Assert.Empty(processes.Started);
        var reason = update ? "was not updated" : "was not started";
        Assert.Contains(logged, l => l.Contains(reason, StringComparison.Ordinal));
        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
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
        host.StopsWhenAsked();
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
