using System.Text.Json;
using AgentBridge.HostLauncher;
using AgentBridge.Local;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using AgentBridge.Transport;
using Xunit;

// agent-bridge-hostw supervise (#8401, docs/protocol/v1-supervisor.md): dark until update-owner.json names it, then one per
// user and root, answering status and watch and checking who asks for control.
public sealed class SupervisorModeTests : IDisposable
{
    const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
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

    Task<int> Run(CancellationToken stop, Func<IReadOnlyList<HostSeen>?>? running = null) =>
        SupervisorMode.RunAsync(Root, Profiles, m => { lock (logged) { logged.Add(m); } }, stop, running ?? (() => []));

    void Own() => File.WriteAllText(Path.Combine(Root, UpdateOwner.FileName), """{"Owner":"supervisor"}""");

    string Profile(string name, bool stopped = false)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Profiles, name)).FullName;
        if (stopped) { File.WriteAllText(Path.Combine(folder, "host.stopped"), ""); }
        return folder;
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
    public async Task It_reports_the_record_and_each_profiles_host_and_refuses_control_from_anyone_else()
    {
        Own();
        var current = new VersionRef("1.2.3", $"slots/1.2.3-{Sha}", Sha);
        Assert.NotNull(InstallStateFile.Write(Root, null, new InstallState(current, null, null, 1, [])).Written);
        var stopped = Profile("a", stopped: true);
        Profile("b");
        Profile("c");
        Directory.CreateDirectory(Path.Combine(Profiles, "not a profile!"));
        var at = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        HostSeen[] b = [new("b", 42, HostStart.Of(at.UtcDateTime), "1.2.3", current.Folder)];

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serving = Run(stop.Token, () => b);
        await using (var client = await LocalClient.ConnectAsync(SupervisorContract.Endpoint(Root), TimeSpan.FromSeconds(10)))
        {
            var status = SupervisorContract.ReadStatus(await client.CallAsync(SupervisorContract.Status));
            Assert.NotNull(status);
            Assert.Equal("1.2.3", status.Current);
            Assert.Equal(
                [("a", SupervisorHostState.Stopped, (int?)null), ("b", SupervisorHostState.Running, 42), ("c", SupervisorHostState.NotRunning, null)],
                status.Hosts.Select(h => (h.Profile, h.State, h.Pid)));
            Assert.Equal(at, status.Hosts[1].StartedAt);
            // This test is no installed app: a control op is refused before it is even said to be not handled yet.
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => client.CallAsync(SupervisorContract.HostStop, new { profile = "b" }));
            Assert.DoesNotContain("not handled", refused.Message, StringComparison.Ordinal);

            // A second supervisor for the same user and root leaves at once.
            Assert.Equal(0, await Run(stop.Token));
            Assert.Contains(logged, m => m.Contains("a supervisor is already running", StringComparison.Ordinal));

            Assert.NotNull(SupervisorContract.ReadStatus(await client.CallAsync(SupervisorContract.Watch)));
            File.Delete(Path.Combine(stopped, "host.stopped"));
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var changed = await client.Events.ReadAsync(wait.Token);
            Assert.Equal(SupervisorContract.Changed, changed.Name);
            Assert.Equal(SupervisorHostState.NotRunning, SupervisorContract.ReadStatus(changed.Data)!.Hosts.Single(h => h.Profile == "a").State);
        }
        await stop.CancelAsync();
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // SupervisorHosts.Running is null when a host of this installation cannot be read whole: that is not "no host".
    [Fact]
    public void Hosts_that_could_not_be_read_whole_are_unknown_never_not_running()
    {
        Profile("a", stopped: true);
        Profile("b");
        var status = SupervisorMode.Snapshot(Root, Profiles, () => null);
        Assert.Equal([SupervisorHostState.Stopped, SupervisorHostState.Unknown], status.Hosts.Select(h => h.State));
        Assert.Null(status.Current);
    }

    static PipePeer Peer(params string[] images) =>
        new(10, "S-1-5-21-1", false, "x") { Ancestry = new([.. images.Select((image, i) => new PeerProcess(10 + i, null, image))], Complete: true) };

    // #8765 review: the supervisor knows a running agent by its process, not only by its name, and (#8783 review) a scan
    // that could not list the agents in full refuses every control op; reads still answer.
    [Fact]
    public void Control_is_refused_under_a_running_agent_whatever_its_name_and_when_the_agents_could_not_be_listed()
    {
        var peer = Peer(Path.Combine(Root, "AgentBridge.exe"), @"C:\bin\node.exe");

        Assert.Null(SupervisorMode.Callers(Root, () => [])(SupervisorContract.HostStop, peer));
        Assert.Contains("pid 11", SupervisorMode.Callers(Root, () => [new KnownProcess(11, null, "a claude process")])(SupervisorContract.HostStop, peer));
        Assert.Contains("could not be listed", SupervisorMode.Callers(Root, () => null)(SupervisorContract.HostStop, peer));
        Assert.Null(SupervisorMode.Callers(Root, () => null)(SupervisorContract.Status, peer));
    }

    // LifecycleGuard.Scan: any agent listed only in part is no list; a runtime whose script could not be read may be an
    // agent's, so it is one here (Copilot on #8783).
    [Fact]
    public void The_agent_scan_fails_closed_and_counts_an_unreadable_runtime()
    {
        Assert.Null(AgentBridge.App.Core.LifecycleGuard.Scan(new Inspector(listed: false)));
        Assert.Null(AgentBridge.App.Core.LifecycleGuard.Scan(new Inspector(known: false)));
        Assert.Equal([7, 8, 7, 8, 7, 8], AgentBridge.App.Core.LifecycleGuard.Scan(new Inspector())!.Select(p => p.Id));
    }

    sealed class Inspector(bool listed = true, bool known = true) : AgentBridge.Host.Core.Processes.IProcessInspector
    {
        public IReadOnlyList<AgentBridge.Host.Core.Processes.AgentProcess> GetAgentProcesses(AgentBridge.Protocol.AgentKind agent) => [new(7, null, "x")];
        public AgentBridge.Host.Core.Processes.AgentProcessObservation Observe(AgentBridge.Protocol.AgentKind agent) =>
            new(GetAgentProcesses(agent), known) { Listed = listed, Unidentified = [new(8, null, "node")] };
    }

    // #8805: one watcher that never takes an event is dropped within SendWithin; the others still get theirs.
    [Fact]
    public async Task A_stalled_watcher_is_dropped_and_holds_up_no_other()
    {
        var version = 0;
        var watchers = new SupervisorMode.Watchers(() => new SupervisorStatus { Current = $"1.0.{version}" }, (_, _) => null);
        Channel stalled = new(stall: true), good = new(stall: false);
        foreach (var c in new[] { stalled, good }) { watchers.Watch(c, new SupervisorStatus { Current = "1.0.0" }); }

        for (version = 1; version <= 2; version++) { await watchers.TickAsync().WaitAsync(SupervisorMode.SendWithin * 3); }

        Assert.Equal(2, good.Sent);
        Assert.Equal(1, stalled.Sent);
        await stalled.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    sealed class Channel(bool stall) : IProtocolChannel, IAsyncDisposable
    {
        readonly TaskCompletionSource closed = new();
        public int Sent;
        public TaskCompletionSource Disposed { get; } = new();
        public string PeerId => "local-1";
        public string PeerName => "test";
        public string PeerKind => "local";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;

        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref Sent);
            // A write that never ends and ignores its token: only the supervisor's own bound gets it back.
            return stall ? new TaskCompletionSource<long>().Task : Task.FromResult((long)n);
        }

        public ValueTask DisposeAsync()
        {
            closed.TrySetResult();
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
