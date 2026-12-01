using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class RosterSnapshotJobTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "roster-job-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    readonly List<string> log = [];
    readonly Roster roster = new();
    bool enabled = true;
    string Target => Path.Combine(folder, "roster-snapshot.json");

    public RosterSnapshotJobTests() => Directory.CreateDirectory(folder);
    RosterSnapshotJob Job() => new(folder, roster, () => enabled, log.Add, time, boardOff: () => false);
    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public async Task Publishes_only_the_legacy_allow_list_and_redacts_unrecognized_names()
    {
        await using var job = Job();
        await job.CycleAsync();
        using var json = JsonDocument.Parse(File.ReadAllText(Target));
        Assert.Equal(["captured_at", "rows"], json.RootElement.EnumerateObject().Select(p => p.Name));
        var row = Assert.Single(json.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal(["short_id", "name", "state", "since", "minutes_in_state", "idle_minutes", "machine", "model", "compactions"],
            row.EnumerateObject().Select(p => p.Name));
        Assert.Equal("01234567", row.GetProperty("short_id").GetString());
        Assert.Equal("session 01234567", row.GetProperty("name").GetString());
        Assert.Equal(5, row.GetProperty("idle_minutes").GetInt32());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("model").ValueKind);
        Assert.DoesNotContain("private", File.ReadAllText(Target));
    }

    [Fact]
    public async Task Disabled_and_killed_jobs_read_nothing_and_leave_the_snapshot_untouched()
    {
        await using var job = Job();
        File.WriteAllText(Target, "previous");
        enabled = false;
        await job.CycleAsync();
        enabled = true;
        File.WriteAllText(Path.Combine(folder, "roster-snapshot.off"), "");
        await job.CycleAsync();
        await using var boardKilled = new RosterSnapshotJob(folder, roster, () => true, log.Add, time, boardOff: () => true);
        await boardKilled.CycleAsync();
        Assert.Equal(0, roster.Reads);
        Assert.Equal("previous", File.ReadAllText(Target));
    }

    [Fact]
    public async Task Empty_and_oversized_rosters_never_replace_the_last_snapshot()
    {
        await using var job = Job();
        File.WriteAllText(Target, "previous");
        roster.Machines = [];
        await job.CycleAsync();
        roster.Machines = Enumerable.Repeat(Roster.Machine, 1025).ToArray();
        await job.CycleAsync();
        Assert.Equal("previous", File.ReadAllText(Target));
        Assert.Equal(2, log.Count(s => s.Contains("refused")));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public async Task Offline_rows_are_not_presented_as_live_idle_sessions()
    {
        roster.Machines = [Roster.Machine with { Online = false }];
        await using var job = Job();
        await job.CycleAsync();
        using var json = JsonDocument.Parse(File.ReadAllText(Target));
        var row = Assert.Single(json.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal("unknown", row.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("idle_minutes").ValueKind);
    }

    [Fact]
    public async Task Overlap_cancellation_and_late_reads_never_publish_or_start_another_read()
    {
        roster.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var job = Job();
        using var stop = new CancellationTokenSource();
        var first = job.CycleAsync(stop.Token);
        await job.CycleAsync();
        Assert.Equal(1, roster.Reads);
        stop.Cancel();
        await first;
        await job.CycleAsync();
        Assert.Equal(1, roster.Reads);
        roster.Pending.SetResult(new("fixture-account", [Roster.Machine]));
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task A_kill_or_account_change_during_read_prevents_publication()
    {
        await using var job = Job();
        roster.OnRead = () => enabled = false;
        await job.CycleAsync();
        Assert.False(File.Exists(Target));
        enabled = true;
        roster.OnRead = null;
        roster.RefuseCompletion = true;
        await job.CycleAsync();
        Assert.False(File.Exists(Target));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public async Task Startup_is_once_ticks_are_one_minute_and_disposal_stops_wakes()
    {
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        roster.OnRead = () => { if (roster.Reads == 2) { second.SetResult(); } };
        await using (var job = Job())
        {
            job.Start();
            job.Start();
            Assert.Equal(1, roster.Reads);
            time.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(1, roster.Reads);
            time.Advance(TimeSpan.FromSeconds(1));
            await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(2, roster.Reads);
    }

    [Fact]
    public async Task Thirty_second_deadline_refuses_a_stuck_reader_without_retrying_it()
    {
        roster.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var job = Job();
        var cycle = job.CycleAsync();
        time.Advance(TimeSpan.FromSeconds(30));
        await cycle;
        await job.CycleAsync();
        Assert.Equal(1, roster.Reads);
        Assert.Contains(log, s => s.Contains("refused") && s.Contains("CanceledException"));
        roster.Pending.SetResult(new("fixture-account", [Roster.Machine]));
        Assert.False(File.Exists(Target));
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"fleet":{"rosterSnapshot":true}}""", true)]
    [InlineData("""{"fleet":{"rosterSnapshot":"true"}}""", false)]
    public void Export_is_opt_in_and_bad_settings_fail_closed(string json, bool expected) =>
        Assert.Equal(expected, HostSettings.Parse(json, "fixture-config").Settings.FleetRosterSnapshot);

    sealed class Roster : IScopedFleetRoster
    {
        public static readonly FleetMachine Machine = new("fixture-host", true,
            [new("agent_bridge_0123456789abcdef", "private prompt", "idle", new(2026, 12, 1, 11, 55, 0, TimeSpan.Zero))], Name: "fixture");
        public IReadOnlyList<FleetMachine> Machines = [Machine];
        public int Reads;
        public Action? OnRead;
        public bool RefuseCompletion;
        public TaskCompletionSource<FleetRosterSnapshot>? Pending;
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct)
        {
            Reads++;
            OnRead?.Invoke();
            return Pending?.Task ?? Task.FromResult(new FleetRosterSnapshot("fixture-account", Machines)
            {
                Completion = build => RefuseCompletion ? throw new InvalidOperationException("connection changed") : build(),
            });
        }
    }
}
