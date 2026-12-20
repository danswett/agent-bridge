using System.Diagnostics;
using System.Text.Json;
using AgentBridge.HostLauncher;
using AgentBridge.Local;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using Xunit;

public sealed class SupervisorModeTests : IDisposable
{
    readonly string home = Path.Combine(Path.GetTempPath(), "ab-sup-" + Guid.NewGuid().ToString("N"));
    readonly List<string> logged = [];
    string Root => Path.Combine(home, "install");
    string Profiles => Path.Combine(home, "profiles");

    public SupervisorModeTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Profiles);
    }

    public void Dispose() { try { Directory.Delete(home, true); } catch (IOException) { } }

    // No test reaches this machine's Task Scheduler: bring-up and host ops do nothing unless a test names its own.
    Task<int> Run(CancellationToken stop) => SupervisorMode.RunAsync(Root, Profiles, m => { lock (logged) { logged.Add(m); } }, stop, (_, _, _) => Task.CompletedTask, superviseTask: () => true);

    void Own() => File.WriteAllText(Path.Combine(Root, UpdateOwner.FileName), """{"Owner":"supervisor"}""");

    // #8775 review: a host op from the installed app is still refused when an agent the supervisor knows, not by its
    // name but as a running agent process, is above it.
    [Fact]
    public void Control_from_under_a_known_agent_process_is_refused_whatever_its_name()
    {
        var app = Path.Combine(Root, "AgentBridge.exe");
        var peer = new PipePeer(10, "S-1-5-21-1", false, "x")
        {
            Ancestry = new([new PeerProcess(10, null, app), new PeerProcess(11, null, @"C:\bin\node.exe")], Complete: true),
        };

        Assert.Null(SupervisorMode.Callers(Root, () => [])(SupervisorContract.HostStop, peer));
        Assert.Contains("pid 11", SupervisorMode.Callers(Root, () => [new KnownProcess(11, null, "a claude process")])(SupervisorContract.HostStop, peer));
    }

    // #8783 review (blocking): when the running agents cannot be listed in full, a host op fails closed; reads still answer.
    [Fact]
    public void Control_is_refused_when_the_running_agents_cannot_be_listed_in_full()
    {
        var peer = new PipePeer(10, "S-1-5-21-1", false, "x")
        {
            Ancestry = new([new PeerProcess(10, null, Path.Combine(Root, "AgentBridge.exe"))], Complete: true),
        };
        var callers = SupervisorMode.Callers(Root, () => null);

        Assert.Contains("could not be listed", callers(SupervisorContract.HostStop, peer));
        Assert.Null(callers(SupervisorContract.Status, peer));

        Assert.Null(AgentBridge.App.Core.LifecycleGuard.Scan(new Inspector(listed: false)));
        Assert.Null(AgentBridge.App.Core.LifecycleGuard.Scan(new Inspector(known: false)));
        Assert.Equal([7, 7, 7], AgentBridge.App.Core.LifecycleGuard.Scan(new Inspector())!.Select(p => p.Id));
    }

    sealed class Inspector(bool listed = true, bool known = true) : AgentBridge.Host.Core.Processes.IProcessInspector
    {
        public IReadOnlyList<AgentBridge.Host.Core.Processes.AgentProcess> GetAgentProcesses(AgentBridge.Protocol.AgentKind agent) => [new(7, null, "x")];
        public AgentBridge.Host.Core.Processes.AgentProcessObservation Observe(AgentBridge.Protocol.AgentKind agent) => new(GetAgentProcesses(agent), known) { Listed = listed };
    }

    // #8401 S3c: a slot's launcher ties its host to its kill job until the supervisor owns the root, then never.
    [Fact]
    public void A_slots_launcher_ties_its_host_until_the_supervisor_owns_the_root()
    {
        var slot = Directory.CreateDirectory(Path.Combine(Root, "slots", "a")).FullName;
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "");
        Assert.True(SupervisorMode.TiesHost(slot));

        Own();

        Assert.False(SupervisorMode.TiesHost(slot));
        Assert.True(SupervisorMode.TiesHost(Directory.CreateDirectory(Path.Combine(Root, "elsewhere")).FullName));
    }

    // #8401 S3c: a slot's hostw serve brings the supervisor up, only once the supervisor owns the root; a failure is
    // logged and never stops the host.
    [Fact]
    public void A_slots_hostw_serve_ensures_the_supervisor_only_once_it_owns_the_root()
    {
        var slot = Directory.CreateDirectory(Path.Combine(Root, "slots", "a")).FullName;
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "");
        var asked = new List<string>();
        var logged = new List<string>();
        Func<string, string> ensure = r => { asked.Add(r); return "supervisor: started"; };
        SupervisorMode.EnsureSupervisor(slot, ["serve", "--profile", "p"], logged.Add, ensure);
        Assert.Empty(asked);

        Own();
        SupervisorMode.EnsureSupervisor(slot, ["status"], logged.Add, ensure);
        Assert.Empty(asked);
        SupervisorMode.EnsureSupervisor(slot, ["serve", "--profile", "p"], logged.Add, ensure);
        Assert.Equal([Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root))], asked.Select(Path.TrimEndingDirectorySeparator));
        SupervisorMode.EnsureSupervisor(slot, ["serve"], logged.Add, _ => throw new IOException("no task"));
        Assert.Equal(["supervisor: started", "supervisor: not started: no task"], logged);
    }

    [Fact]
    public void Only_the_supervise_verb_is_this_mode()
    {
        Assert.True(SupervisorMode.Requested(["supervise"]));
        Assert.False(SupervisorMode.Requested(["serve", "--profile", "supervise"]));
        Assert.False(SupervisorMode.Requested([]));
    }

    [Fact]
    public async Task Until_the_owner_is_the_supervisor_it_changes_nothing_and_serves_nothing()
    {
        File.WriteAllText(Path.Combine(Root, UpdateOwner.FileName), """{"Owner":"app"}""");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await Run(stop.Token));
        Assert.False(stop.IsCancellationRequested);
        Assert.Contains(logged, m => m.Contains(UpdateOwner.FileName, StringComparison.Ordinal));
        await Assert.ThrowsAnyAsync<IOException>(() => LocalClient.ConnectAsync(SupervisorContract.Endpoint(Root), TimeSpan.FromMilliseconds(300)));
        Assert.Equal(["install"], Directory.GetFileSystemEntries(home).Select(Path.GetFileName).Where(n => n != "profiles"));
        Assert.Equal([UpdateOwner.FileName], Directory.GetFileSystemEntries(Root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task It_reports_each_profiles_host_and_refuses_control_from_anyone_else()
    {
        Own();
        var stopped = Directory.CreateDirectory(Path.Combine(Profiles, "a")).FullName;
        File.WriteAllText(Path.Combine(stopped, HostLauncherContract.StopMarker), "");
        var running = Directory.CreateDirectory(Path.Combine(Profiles, "b")).FullName;
        using (var self = Process.GetCurrentProcess())
        {
            File.WriteAllText(Path.Combine(running, HostLauncherContract.LauncherRecord),
                HostLauncherContract.FormatLauncher(self.Id, self.StartTime.ToUniversalTime()));
        }
        var gone = Directory.CreateDirectory(Path.Combine(Profiles, "c")).FullName;
        File.WriteAllText(Path.Combine(gone, HostLauncherContract.LauncherRecord), HostLauncherContract.FormatLauncher(Environment.ProcessId, DateTime.UtcNow.AddDays(-3)));
        Directory.CreateDirectory(Path.Combine(Profiles, "not a profile!"));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serving = Run(stop.Token);
        await using (var client = await LocalClient.ConnectAsync(SupervisorContract.Endpoint(Root), TimeSpan.FromSeconds(10)))
        {
            var status = SupervisorContract.ReadStatus(await client.CallAsync(SupervisorContract.Status));
            Assert.NotNull(status);
            Assert.Equal(
                [("a", SupervisorHostState.Stopped, (int?)null), ("b", SupervisorHostState.Running, Environment.ProcessId), ("c", SupervisorHostState.NotRunning, null)],
                status.Hosts.Select(h => (h.Profile, h.State, h.Pid)));
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => client.CallAsync(SupervisorContract.HostStop, new { profile = "b" }));
            Assert.DoesNotContain("not handled", refused.Message, StringComparison.Ordinal);

            // A second supervisor for the same user and root leaves at once.
            Assert.Equal(0, await Run(stop.Token));
            Assert.Contains(logged, m => m.Contains("already", StringComparison.Ordinal));

            Assert.NotNull(SupervisorContract.ReadStatus(await client.CallAsync(SupervisorContract.Watch)));
            File.Delete(Path.Combine(stopped, HostLauncherContract.StopMarker));
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var changed = await client.Events.ReadAsync(wait.Token);
            Assert.Equal(SupervisorContract.Changed, changed.Name);
            var next = SupervisorContract.ReadStatus(changed.Data);
            Assert.Equal(SupervisorHostState.NotRunning, next!.Hosts.Single(h => h.Profile == "a").State);
        }
        await stop.CancelAsync();
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task It_starts_stops_and_restarts_a_profiles_host_one_at_a_time_and_nothing_it_does_not_know()
    {
        Own();
        Directory.CreateDirectory(Path.Combine(Profiles, "work"));
        var done = new List<(string Op, string Profile)>();
        var busy = 0;
        async Task Hosts(string op, string profile, CancellationToken ct)
        {
            if (op is SupervisorMode.AtStart or SupervisorMode.CutOver) { return; }
            Assert.Equal(1, Interlocked.Increment(ref busy));
            await Task.Delay(50, ct);
            lock (done) { done.Add((op, profile)); }
            Interlocked.Decrement(ref busy);
        }
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serving = SupervisorMode.RunAsync(Root, Profiles, m => { lock (logged) { logged.Add(m); } }, stop.Token, Hosts, (_, _) => null, () => true);
        await using (var client = await LocalClient.ConnectAsync(SupervisorContract.Endpoint(Root), TimeSpan.FromSeconds(10)))
        {
            await Task.WhenAll(
                client.CallAsync(SupervisorContract.HostStart, new { profile = "work" }),
                client.CallAsync(SupervisorContract.HostStop, new { profile = "work" }));
            Assert.NotNull(SupervisorContract.ReadStatus(await client.CallAsync(SupervisorContract.HostRestart, new { profile = "work" })));
            Assert.Equal(3, done.Count);
            Assert.Equal((SupervisorContract.HostRestart, "work"), done[2]);
            Assert.All(done, d => Assert.Equal("work", d.Profile));

            foreach (var data in new object?[] { new { profile = "nobody" }, new { profile = "not a profile!" }, new { profile = 7 }, null })
            {
                await Assert.ThrowsAnyAsync<Exception>(() => client.CallAsync(SupervisorContract.HostStart, data));
            }
            var later = await Assert.ThrowsAnyAsync<Exception>(() => client.CallAsync(SupervisorContract.WhenSet, new { when = "now" }));
            Assert.Contains("not handled", later.Message, StringComparison.Ordinal);
            Assert.Equal(3, done.Count);
        }
        await stop.CancelAsync();
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task As_it_starts_it_starts_each_host_that_is_down_and_not_stopped_and_one_failure_stops_no_other(bool superviseTask)
    {
        Own();
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Profiles, "stopped")).FullName, HostLauncherContract.StopMarker), "");
        using (var self = Process.GetCurrentProcess())
        {
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Profiles, "up")).FullName, HostLauncherContract.LauncherRecord),
                HostLauncherContract.FormatLauncher(self.Id, self.StartTime.ToUniversalTime()));
        }
        Directory.CreateDirectory(Path.Combine(Profiles, "a-down"));
        Directory.CreateDirectory(Path.Combine(Profiles, "b-down"));
        var done = new List<(string Op, string Profile)>();
        Task Hosts(string op, string profile, CancellationToken ct)
        {
            lock (done) { done.Add((op, profile)); }
            return profile == "a-down" ? Task.FromException(new IOException("no")) : Task.CompletedTask;
        }
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serving = SupervisorMode.RunAsync(Root, Profiles, m => { lock (logged) { logged.Add(m); } }, stop.Token, Hosts, (_, _) => null, () => superviseTask);
        await using (var client = await LocalClient.ConnectAsync(SupervisorContract.Endpoint(Root), TimeSpan.FromSeconds(10)))
        {
            await client.CallAsync(SupervisorContract.HostStart, new { profile = "up" });
        }
        await stop.CancelAsync();
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal([(SupervisorMode.AtStart, "a-down"), (SupervisorMode.AtStart, "b-down")], done.Where(d => d.Op == SupervisorMode.AtStart));
        Assert.Contains(logged, m => m.Contains("a-down's host was not started", StringComparison.Ordinal));
        if (!superviseTask)
        {
            // S3c: until its own sign-in task is registered and verified, no profile's task loses its trigger.
            Assert.DoesNotContain(done, d => d.Op == SupervisorMode.CutOver);
            Assert.Contains(logged, m => m.Contains("sign-in tasks keep their triggers", StringComparison.Ordinal));
            return;
        }
        // S3c: every profile's own task is cut over first, running, stopped or down, and one failure stops no other.
        Assert.All(done.Take(4), d => Assert.Equal(SupervisorMode.CutOver, d.Op));
        Assert.Equal(["a-down", "b-down", "stopped", "up"], done.Take(4).Select(d => d.Profile).Order());
        Assert.Contains(logged, m => m.Contains("a-down's sign-in task was not cut over", StringComparison.Ordinal));
    }

    // S3c: a CLI ensure-running and the sign-in start racing for one root give exactly one supervisor; the other leaves.
    [Fact]
    public async Task Two_starts_racing_for_one_root_give_exactly_one_supervisor()
    {
        Own();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var go = new Barrier(2);
        var runs = Enumerable.Range(0, 2).Select(_ => Task.Run(() => { go.SignalAndWait(stop.Token); return Run(stop.Token); })).ToArray();
        var first = await Task.WhenAny(runs).Unwrap().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, first);
        Assert.Equal(1, runs.Count(r => r.IsCompleted));
        Assert.Single(logged, m => m.Contains("a supervisor is already running", StringComparison.Ordinal));
        await using (await LocalClient.ConnectAsync(SupervisorContract.Endpoint(Root), TimeSpan.FromSeconds(10))) { }
        await stop.CancelAsync();
        var codes = await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([0, 0], codes);
        Assert.Single(logged, m => m.Contains("a supervisor is already running", StringComparison.Ordinal));
    }

    // #8783 review: a host start cancelled by something other than the supervisor's own stop (a timeout inside it) is
    // that host's failure, not the end of bring-up.
    [Fact]
    public async Task A_host_start_cancelled_by_anything_but_the_stop_does_not_skip_the_hosts_after_it()
    {
        Own();
        Directory.CreateDirectory(Path.Combine(Profiles, "a-down"));
        Directory.CreateDirectory(Path.Combine(Profiles, "b-down"));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Hosts(string op, string profile, CancellationToken ct)
        {
            if (profile == "b-down") { reached.TrySetResult(); }
            return profile == "a-down" ? Task.FromException(new TaskCanceledException("timed out")) : Task.CompletedTask;
        }
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serving = SupervisorMode.RunAsync(Root, Profiles, m => { lock (logged) { logged.Add(m); } }, stop.Token, Hosts, (_, _) => null);
        var started = await Task.WhenAny(reached.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        await stop.CancelAsync();
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Same(reached.Task, started);
        Assert.Contains(logged, m => m.Contains("a-down's host was not started", StringComparison.Ordinal));
    }
}
