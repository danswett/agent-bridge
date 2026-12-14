using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// U4b: a switch's new host reports its own health once the relay accepts it and discovery has a complete pass, or by
// its budget with what holds; only a slot host with a baseline in its root reports.
public sealed class SwitchHealthReportTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const string Machine = "0123456789abcdef0123456789abcdef", Txn = "fedcba9876543210fedcba9876543210";
    readonly string root = Directory.CreateTempSubdirectory("switch-health-report-").FullName;
    readonly FakeTimeProvider time = new(Now);
    readonly Sessions sessions = new();
    RelayState relay = RelayState.Connected;
    string Slot => Path.Combine(root, "slots", "0.2.0-abc");

    public SwitchHealthReportTests()
    {
        File.WriteAllText(Path.Combine(root, "Update.exe"), "");
        Directory.CreateDirectory(Slot);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    sealed class Sessions : ISessionSource
    {
        public readonly Dictionary<string, SessionProcess?> Live = [];
        public DiscoveryHeld? HeldNow;
        public bool InProgress;
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() => throw new InvalidOperationException("not coherent");
        public SessionStopSafetySnapshot? CaptureStopSafety() => InProgress ? null
            : new(2, HeldNow, [.. Live.Select(e => new SessionStopSafety(S(e.Key), e.Value, true, true))]);
        public Session? Get(string id) => null;
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    static Session S(string id) => new() { Id = id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = Now, UpdatedAt = Now, Activity = new Activity() };

    void Baseline() => Assert.Null(SwitchBaseline.Write(root, Txn, 7, Machine, sessions));

    Task<SwitchHealthFiles.Result?> Report(string? payload = null) =>
        SwitchHealthReport.RunAsync(payload ?? Slot, 300, 400, Machine, sessions, () => true, () => relay, time, _ => { }, TimeSpan.FromSeconds(20), CancellationToken.None);

    SwitchHealthFiles.Result? Written => SwitchHealthFiles.Read<SwitchHealthFiles.Result>(root, SwitchHealthFiles.ResultFile);

    // Drives fake time until the report finishes.
    async Task<SwitchHealthFiles.Result?> Drive(Task<SwitchHealthFiles.Result?> run)
    {
        for (var i = 0; i < 400 && !run.IsCompleted; i++) { time.Advance(TimeSpan.FromMilliseconds(250)); await Task.Delay(2); }
        return await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // The same sessions re-adopted after the restart: the result lists them under the ids the old host's baseline has.
    [Fact]
    public async Task A_serving_slot_host_reports_its_sessions_under_the_baselines_ids()
    {
        sessions.Live["s1"] = new(4242, Now);
        sessions.Live["s2"] = new(4343, Now.AddMinutes(1));
        Baseline();

        var result = await Drive(Report());

        var baseline = SwitchHealthFiles.Read<SwitchHealthFiles.Baseline>(root, SwitchHealthFiles.BaselineFile)!;
        Assert.Equivalent(new SwitchHealthFiles.Result(Txn, 7, "slots/0.2.0-abc", 300, 400, true, true, true, true,
            [.. baseline.Sessions.Select(s => new SwitchHealthFiles.Listed(s.SessionId, s.InstanceId))], []), Written, strict: true);
        Assert.Equivalent(Written, result, strict: true);
    }

    [Fact]
    public async Task It_waits_for_the_relay_and_reports_by_its_budget_what_holds()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        relay = RelayState.Connecting;

        var run = Report();
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        Assert.Null(Written);

        await Drive(run);
        Assert.Equal((false, true), (Written!.RelayAccepted, Written.Restored));
        Assert.True(time.GetUtcNow() >= Now.AddSeconds(20));
    }

    [Fact]
    public async Task Anything_it_could_not_settle_is_named_unresolved()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        sessions.Live["s2"] = null;
        sessions.HeldNow = new("a discovery pass failed", [AgentKind.Copilot]);

        await Drive(Report());

        Assert.Equal(["discovery held: a discovery pass failed", "session s2: its process is unknown"], Written!.Unresolved);
    }

    [Fact]
    public async Task Without_a_complete_pass_by_its_budget_restore_is_not_claimed()
    {
        Baseline();
        sessions.InProgress = true;

        await Drive(Report());

        Assert.False(Written!.Restored);
        Assert.Equal(["discovery has no complete pass"], Written.Unresolved);
    }

    [Theory]
    [InlineData("no-baseline")]
    [InlineData("legacy")]
    [InlineData("elsewhere")]
    public async Task Only_a_slot_host_with_a_switch_baseline_reports(string start)
    {
        if (start != "no-baseline") { Baseline(); }
        var payload = start switch { "legacy" => Directory.CreateDirectory(Path.Combine(root, "current")).FullName, "elsewhere" => root, _ => Slot };

        Assert.Null(await Drive(Report(payload)));
        Assert.Null(Written);
    }

    // Program's top-level code cannot be run in a test without starting a host, so its wiring is read here.
    [Fact]
    public void The_host_reports_once_it_serves_from_its_own_process_and_sessions()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "AgentBridge.slnx"))) { repo = repo.Parent ?? throw new IOException("repository root not found"); }

        Assert.Contains("""
                    _ = SwitchHealthReport.RunAsync(AppContext.BaseDirectory, self.Id, self.StartTime.ToUniversalTime().Ticks, Wire.DeviceId(identity.Key.Public), source,
                        () => local is not null, () => control.RelayNow.State, TimeProvider.System, Log, TimeSpan.FromSeconds(20), stop.Token);
            """.Replace("\r\n", "\n"), File.ReadAllText(Path.Combine(repo.FullName, "src", "AgentBridge.Host", "Program.cs")).Replace("\r\n", "\n"));
    }
}
