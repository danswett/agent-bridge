using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// U4b: the old host's switch baseline lists every live session with its instance id and process, or nothing is written;
// host.restart for a switch leaves only once it is written.
public sealed class SwitchBaselineTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const string Machine = "0123456789abcdef0123456789abcdef", Txn = "fedcba9876543210fedcba9876543210";
    readonly string root = Directory.CreateTempSubdirectory("switch-baseline-").FullName;
    readonly Sessions sessions = new();

    public SwitchBaselineTests() => Pending();
    public void Dispose() => Directory.Delete(root, recursive: true);

    // The installation's durable switch transaction (update-txn.json), as the committer published it.
    // Its old host is this process, and its deadline is still ahead.
    void Pending(string? text = null) => File.WriteAllText(Path.Combine(root, "update-txn.json"), text ?? Txn7());

    static readonly (int Pid, long Started) Self = SelfNow();
    static (int, long) SelfNow()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return (process.Id, process.StartTime.ToUniversalTime().Ticks);
    }

    static string Txn7(string phase = "pending-health", int? hostPid = null, long? hostStarted = null, string deadline = "2100-01-01T00:00:00+00:00") =>
        $$"""{"Transaction":"{{Txn}}","Generation":7,"Phase":"{{phase}}","Release":"0.2.0","OldPair":{"HostPid":{{hostPid ?? Self.Pid}},"HostStarted":{{hostStarted ?? Self.Started}},"LauncherPid":77,"LauncherStarted":1},"UpdateDeadline":"{{deadline}}"}""";

    sealed class Sessions : ISessionSource
    {
        public readonly Dictionary<string, SessionProcess?> Live = [];
        public DiscoveryHeld? HeldNow;
        public bool InProgress;
        public Action? DuringPass;
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        // Only the coherent capture may be read: these change between calls while discovery runs.
        public IReadOnlyList<Session> Snapshot() => throw new InvalidOperationException("not coherent");
        public SessionStopSafetySnapshot? CaptureStopSafety()
        {
            DuringPass?.Invoke();
            return InProgress ? null : new(2, HeldNow, [.. Live.Select(e => new SessionStopSafety(S(e.Key), e.Value, true, true))]);
        }
        public Session? Get(string id) => null;
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public DiscoveryHeld? Held => throw new InvalidOperationException("not coherent");
        public SessionProcess? ProcessOf(string id) => throw new InvalidOperationException("not coherent");
    }

    static Session S(string id) => new() { Id = id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = Now, UpdatedAt = Now, Activity = new Activity() };

    SwitchHealthFiles.Baseline? Written => SwitchHealthFiles.Read<SwitchHealthFiles.Baseline>(root, SwitchHealthFiles.BaselineFile);

    // The agent-principals formula, held to a vector computed outside .NET (Python hashlib over the same framing).
    [Fact]
    public void An_instance_id_is_the_framed_hash_of_machine_session_pid_and_start()
    {
        Assert.Equal("kATvVFFBjBQO9sS8", SessionInstance.Id(Machine, "s1", 4242, 638700000000000000));
        Assert.NotEqual(SessionInstance.Id(Machine, "s1", 4242, 638700000000000000), SessionInstance.Id(Machine, "s1", 4242, 638700000000000001));
        Assert.NotEqual(SessionInstance.Id(Machine, "s1", 4242, 638700000000000000), SessionInstance.Id(Machine, "s1", 4243, 638700000000000000));
    }

    [Fact]
    public void Every_live_session_is_written_with_its_instance_id_and_process()
    {
        sessions.Live["s1"] = new(4242, Now);
        sessions.Live["s2"] = new(4343, Now.AddMinutes(1));

        Assert.Null(SwitchBaseline.Write(root, Txn, 7, Machine, sessions));

        Assert.Equivalent(new SwitchHealthFiles.Baseline(Txn, 7, [
            new("s1", SessionInstance.Id(Machine, "s1", 4242, Now.UtcTicks), 4242, Now.UtcTicks),
            new("s2", SessionInstance.Id(Machine, "s2", 4343, Now.AddMinutes(1).UtcTicks), 4343, Now.AddMinutes(1).UtcTicks)]), Written, strict: true);
    }

    // No live session is a complete account too.
    [Fact]
    public void A_host_with_no_sessions_writes_an_empty_baseline()
    {
        Assert.Null(SwitchBaseline.Write(root, Txn, 7, Machine, sessions));
        Assert.Equivalent(new SwitchHealthFiles.Baseline(Txn, 7, []), Written, strict: true);
    }

    [Theory]
    [InlineData("no-process")]
    [InlineData("no-start")]
    [InlineData("held")]
    [InlineData("in-progress")]
    [InlineData("bad-transaction")]
    [InlineData("no-generation")]
    [InlineData("no-pid")]
    [InlineData("no-root")]
    [InlineData("no-machine")]
    [InlineData("zero-start")]
    [InlineData("no-session-id")]
    public void Anything_unaccounted_for_writes_nothing(string gap)
    {
        sessions.Live["s1"] = new(4242, Now);
        sessions.Live[gap == "no-session-id" ? "" : "s2"] = gap switch { "no-process" => null, "no-start" => new(4343, null), "no-pid" => new(0, Now), "zero-start" => new(4343, DateTimeOffset.MinValue), _ => new(4343, Now) };
        if (gap == "held") { sessions.HeldNow = new("a discovery pass failed", [AgentKind.Copilot]); }
        sessions.InProgress = gap == "in-progress";

        Assert.NotNull(SwitchBaseline.Write(gap == "no-root" ? null : root, gap == "bad-transaction" ? "not-a-txn" : Txn, gap == "no-generation" ? 0 : 7, gap == "no-machine" ? "" : Machine, sessions));
        Assert.Null(Written);
    }

    [Theory]
    [InlineData(new[] { "current" }, true)]
    [InlineData(new[] { "slots", "0.2.0-abc" }, true)]
    [InlineData(new[] { "elsewhere" }, false)]
    public void The_install_root_is_found_from_a_legacy_or_slot_payload(string[] payload, bool found)
    {
        File.WriteAllText(Path.Combine(root, "Update.exe"), "");
        Assert.Equal(found ? root : null, SwitchBaseline.InstallRoot(Path.Combine([root, .. payload])));
    }

    // host.restart for a switch: the baseline first, then the restart; refused or malformed, the host stays.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""", null, true)]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""", "a session's process is unknown", false)]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""", "io", false)]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210"}}""", null, false)]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":"7"}}""", null, false)]
    [InlineData("""{"switch":true}""", null, false)]
    public async Task A_switch_restart_leaves_only_once_its_baseline_is_written(string data, string? refusal, bool leaves)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var restarted = false;
        (string, long)? asked = null;
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => restarted = true,
            SwitchBaseline = (t, g) => { asked = (t, g); return refusal == "io" ? throw new IOException("the disk is full") : refusal; },
        }, _ => { });
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(null!, control, new AppCaller(), _ => { }));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
        using var body = JsonDocument.Parse(data);

        var call = ch.CallAsync(HostOps.Restart, body.RootElement);
        if (leaves) { await call; }
        else
        {
            var refused = await Assert.ThrowsAsync<HostErrorException>(() => call);
            // Malformed, refused or failed, the category and its reason are one shape.
            Assert.Contains("switch-baseline-refused: " + (refusal switch
            {
                null => $"{HostOps.Restart} for a switch needs its transaction and generation",
                "io" => "the disk is full",
                _ => refusal,
            }), refused.Message);
        }
        await Task.Delay(200);

        Assert.Equal(leaves, restarted);
        if (refusal is not null || leaves) { Assert.Equal((Txn, 7L), asked); } else { Assert.Null(asked); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_that_cannot_write_a_baseline_refuses_every_switch()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var restarted = false;
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => restarted = true,
        }, _ => { });
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(null!, control, new AppCaller(), _ => { }));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
        using var body = JsonDocument.Parse("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""");

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Restart, body.RootElement));
        Assert.Contains("switch-baseline-refused", refused.Message);
        await Task.Delay(200);
        Assert.False(restarted);
    }

    // Program's top-level code cannot be run in a test without starting a host, so its wiring is read here.
    [Fact]
    public void The_host_writes_its_baseline_from_its_own_root_machine_and_sessions()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "AgentBridge.slnx"))) { repo = repo.Parent ?? throw new IOException("repository root not found"); }

        Assert.Contains("""
                    SwitchBaseline = (transaction, generation) => SwitchBaseline.ForSwitch(identity.Folder, SwitchBaseline.InstallRoot(AppContext.BaseDirectory),
                        transaction, generation, Wire.DeviceId(identity.Key.Public), source),
            """.Replace("\r\n", "\n"), File.ReadAllText(Path.Combine(repo.FullName, "src", "AgentBridge.Host", "Program.cs")).Replace("\r\n", "\n"));
    }

    // A refused request (a stale generation, or one sent to another profile's host) leaves the switch's marks as they were:
    // the baseline comes first, and only a written one marks the profile's next host its successor.
    [Fact]
    public void A_refused_switch_request_leaves_the_baseline_and_successor_marks_unchanged()
    {
        var profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        sessions.Live["s1"] = new(4242, Now);
        Assert.Null(SwitchBaseline.ForSwitch(profile, root, Txn, 7, Machine, sessions));
        var baseline = File.ReadAllBytes(Path.Combine(root, SwitchHealthFiles.BaselineFile));

        Assert.Contains("pending switch", SwitchBaseline.ForSwitch(profile, root, Txn, 6, Machine, sessions));
        Assert.Contains("pending switch", SwitchBaseline.ForSwitch(other, root, Txn, 8, Machine, sessions));

        Assert.Equal($"{Txn} 7", File.ReadAllText(Path.Combine(profile, "switch-successor")));
        Assert.Equal(baseline, File.ReadAllBytes(Path.Combine(root, SwitchHealthFiles.BaselineFile)));
        Assert.False(File.Exists(Path.Combine(other, "switch-successor")));
    }
    sealed class AppCaller : ICallerGuard
    {
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => new(CallerKind.App, "fixture");
    }

    // A baseline is only for this installation's own pending switch: that transaction and generation, pending health.
    [Theory]
    [InlineData(null)]
    [InlineData("{damaged")]
    [InlineData("""{"Transaction":"00000000000000000000000000000000","Generation":7,"Phase":"pending-health"}""")]
    [InlineData("""{"Transaction":"fedcba9876543210fedcba9876543210","Generation":8,"Phase":"pending-health"}""")]
    [InlineData("""{"Transaction":"fedcba9876543210fedcba9876543210","Generation":7,"Phase":"recovering"}""")]
    [InlineData("""{"Transaction":"fedcba9876543210fedcba9876543210","Generation":7}""")]
    public void A_baseline_is_only_for_the_installations_pending_switch(string? pending)
    {
        if (pending is null) { File.Delete(Path.Combine(root, "update-txn.json")); } else { Pending(pending); }

        Assert.Contains("pending switch", SwitchBaseline.Write(root, Txn, 7, Machine, sessions));
        Assert.Null(Written);
    }

    // A retried request that reaches the replacement host (or any host but the recorded old one), or one after the
    // update deadline when recovery owns the switch, writes nothing: the replacement's roster is no baseline.
    [Theory]
    [InlineData("other-pid")]
    [InlineData("other-start")]
    [InlineData("no-old-pair")]
    [InlineData("past-deadline")]
    [InlineData("no-deadline")]
    public void Only_the_old_host_before_the_deadline_writes_a_baseline(string gap)
    {
        sessions.Live["s1"] = new(4242, Now);
        Pending(gap switch
        {
            "other-pid" => Txn7(hostPid: Self.Pid + 1),
            "other-start" => Txn7(hostStarted: Self.Started + 1),
            "no-old-pair" => $$"""{"Transaction":"{{Txn}}","Generation":7,"Phase":"pending-health","UpdateDeadline":"2100-01-01T00:00:00+00:00"}""",
            "past-deadline" => Txn7(deadline: "2000-01-01T00:00:00+00:00"),
            _ => Txn7().Replace("\"UpdateDeadline\"", "\"Deadline\""),
        });

        Assert.Contains("pending switch", SwitchBaseline.Write(root, Txn, 7, Machine, sessions));
        Assert.Null(Written);
        // The same record does serve its recorded host, at a time before its deadline.
        var self = gap switch { "other-pid" => (Self.Pid + 1, Self.Started), "other-start" => (Self.Pid, Self.Started + 1), _ => Self };
        var early = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(1999, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(gap is "other-pid" or "other-start" or "past-deadline", SwitchBaseline.Write(root, Txn, 7, Machine, sessions, self, early) is null);
    }

    // Recovery taking the switch over while discovery is read: the baseline does not let the host leave.
    [Fact]
    public void A_switch_overtaken_while_its_baseline_is_written_is_refused()
    {
        sessions.Live["s1"] = new(4242, Now);
        sessions.DuringPass = () => Pending(Txn7(phase: "recovering"));

        Assert.Contains("pending switch", SwitchBaseline.Write(root, Txn, 7, Machine, sessions));
    }

    // Recovery replacing or clearing the record while the host reads it: the read shares delete, so neither fails.
    [Fact]
    public void The_pending_switch_is_read_while_recovery_holds_it_open_to_replace_it()
    {
        var record = Path.Combine(root, "update-txn.json");
        using (new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose))
        {
            Assert.Null(SwitchBaseline.Write(root, Txn, 7, Machine, sessions));
        }
        Assert.False(File.Exists(record));
    }

    // The observer asks with the installation's root launcher image: through the real guard and pipe, it reaches the switch's
    // restart and nothing else; the same image inside an agent, another image, or a restart without a switch is refused.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData("observer", true, true)]
    [InlineData("observer", false, false)]
    [InlineData("observer-in-agent", true, false)]
    [InlineData("other", true, false)]
    public async Task The_update_observer_may_ask_only_for_a_switchs_restart(string who, bool switching, bool reaches)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var observer = Path.Combine(root, "agent-bridge-hostw.exe");
        var restarted = false;
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => restarted = true,
            SwitchBaseline = (_, _) => null,
        }, _ => { });
        PeerProcess self = new(4100, Now, who == "other" ? Path.Combine(root, "other.exe") : observer);
        IReadOnlyList<PeerProcess> chain = who == "observer-in-agent" ? [self, new(4000, Now, Path.Combine(root, "copilot.exe"))] : [self, new(3900, Now, Path.Combine(root, "explorer.exe"))];
        var guard = new CallerGuard(() => [], null, ancestryOf: _ => new ProcessAncestry(chain, true), observerImage: observer);
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(null!, control, guard, _ => { }));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
        using var body = JsonDocument.Parse(switching ? """{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""" : "{}");

        if (reaches) { await ch.CallAsync(HostOps.Restart, body.RootElement); }
        else { await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Restart, body.RootElement)); }
        await Task.Delay(200);

        Assert.Equal(reaches, restarted);
    }

    // Nothing else: the observer cannot launch a session, stop the host, read its settings, status or roster, or list sessions.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(LaunchProtocol.Launch)]
    [InlineData(HostOps.Stop)]
    [InlineData(HostOps.Settings)]
    [InlineData(HostOps.Status)]
    [InlineData(HostOps.Subscribe)]
    [InlineData(HostOps.RosterStats)]
    [InlineData(Ops.SessionsList)]
    public async Task The_update_observer_may_do_nothing_else(string op)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var observer = Path.Combine(root, "agent-bridge-hostw.exe");
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new InvalidOperationException("stopped"), Restart = () => throw new InvalidOperationException("restarted"),
        }, _ => { });
        IReadOnlyList<PeerProcess> chain = [new(4100, Now, observer), new(3900, Now, Path.Combine(root, "explorer.exe"))];
        var guard = new CallerGuard(() => [], null, ancestryOf: _ => new ProcessAncestry(chain, true), observerImage: observer);
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(null!, control, guard, _ => { }, audit: new AgentAuditLog(folder)));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
        using var body = JsonDocument.Parse("{}");

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(op, body.RootElement));
        Assert.Contains(op == LaunchProtocol.Launch ? "untraceableCaller" : "this installation's update observer", refused.Message);
    }

    [Fact]
    public void The_host_knows_its_installations_observer_image()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "AgentBridge.slnx"))) { repo = repo.Parent ?? throw new IOException("repository root not found"); }

        Assert.Contains("""observerImage: OperatingSystem.IsWindows() && SwitchBaseline.InstallRoot(AppContext.BaseDirectory) is { } installation ? Path.Combine(installation, "agent-bridge-hostw.exe") : null);""",
            File.ReadAllText(Path.Combine(repo.FullName, "src", "AgentBridge.Host", "Program.cs")));
    }
}

