using System.Collections.Concurrent;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class RosterSnapshotJobTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "roster-job-" + Guid.NewGuid().ToString("N"));
    readonly WakeClock time = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    readonly List<string> log = [];
    readonly Roster roster = new();
    readonly TaskCompletionSource refused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource published = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool enabled = true;
    string Target => Path.Combine(folder, "roster-snapshot.json");

    public RosterSnapshotJobTests() => Directory.CreateDirectory(folder);
    void Log(string message)
    {
        log.Add(message);
        if (message.Contains("refused")) { refused.TrySetResult(); }
        if (message.Contains("published")) { published.TrySetResult(); }
    }
    RosterSnapshotJob Job() => new(folder, roster, () => enabled, Log, time, boardOff: () => false);
    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Awaiting_answer_survives_the_optional_snapshot_without_becoming_idle_or_unknown(bool formWait)
    {
        // The board keeps printing awaitingAnswer for a form wait (Decision 4).
        var session = formWait ? Roster.Machine.Sessions[0] with { State = "waiting", Wait = new(RosterWait.Form, Roster.Machine.Sessions[0].Since) }
            : Roster.Machine.Sessions[0] with { State = "awaitingAnswer" };
        roster.Machines = [Roster.Machine with { Sessions = [session] }];
        await using var job = Job();
        await job.CycleAsync();
        using var json = JsonDocument.Parse(File.ReadAllText(Target));
        var row = Assert.Single(json.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal("awaitingAnswer", row.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("idle_minutes").ValueKind);
    }

    [Theory, InlineData("claude-opus-5.5", "claude-opus-5.5"), InlineData("not a model!", null)]
    public async Task Model_and_compactions_reach_the_snapshot_as_fleet_list_shows_them(string model, string? expected)
    {
        var session = Roster.Machine.Sessions[0] with { Model = model };
        roster.Machines = [Roster.Machine with { Sessions = [session with { HealthData = new(3, null, null, null, null) }] }];
        await using var job = Job();
        await job.CycleAsync();
        using var json = JsonDocument.Parse(File.ReadAllText(Target));
        var row = Assert.Single(json.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal(expected, row.GetProperty("model").GetString());
        Assert.Equal(3, row.GetProperty("compactions").GetInt32());
    }

    [Fact]
    public async Task Publishes_only_the_legacy_allow_list_and_redacts_unrecognized_names()
    {
        roster.Machines = [Roster.Machine with { HasRegistryRecord = true }];
        await using var job = Job();
        await job.CycleAsync();
        using var json = JsonDocument.Parse(File.ReadAllText(Target));
        Assert.Equal(["captured_at", "rows", "machines"], json.RootElement.EnumerateObject().Select(p => p.Name));
        var machine = Assert.Single(json.RootElement.GetProperty("machines").EnumerateArray());
        Assert.Equal(["machine", "online", "sessions"], machine.EnumerateObject().Select(p => p.Name));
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

    [Theory]
    [InlineData("setting")]
    [InlineData("board")]
    [InlineData("file")]
    public async Task Revocation_after_admission_prevents_the_queued_read_and_a_later_cycle_recovers(string source)
    {
        var boardOff = false;
        var revoke = true;
        var kill = Path.Combine(folder, "roster-snapshot.off");
        void Observe(string message)
        {
            Log(message);
            if (!revoke || message != "roster snapshot: attempted") { return; }
            if (source == "setting") { enabled = false; }
            else if (source == "board") { boardOff = true; }
            else { File.WriteAllText(kill, ""); }
        }
        await using var job = new RosterSnapshotJob(folder, roster, () => enabled, Observe, time, boardOff: () => boardOff);
        File.WriteAllText(Target, "previous");
        await job.CycleAsync();

        Assert.Equal(0, roster.Reads);
        Assert.Equal("previous", File.ReadAllText(Target));
        Assert.Contains("roster snapshot: refused (InvalidOperationException); no immediate retry", log);
        Assert.DoesNotContain("roster snapshot: published", log);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));

        revoke = false;
        enabled = true;
        boardOff = false;
        File.Delete(kill);
        await job.CycleAsync();
        Assert.Equal(1, roster.Reads);
        Assert.Contains("roster snapshot: published", log);
        Assert.NotEqual("previous", File.ReadAllText(Target));
    }

    [Fact]
    public async Task Unevidenced_empty_and_oversized_rosters_never_replace_the_last_snapshot()
    {
        await using var job = Job();
        File.WriteAllText(Target, "previous");
        roster.Machines = [];
        await job.CycleAsync();
        roster.Machines = [Roster.Machine with { Sessions = [], HasRegistryRecord = true, Online = false }, Roster.Machine with { Sessions = [] }];
        await job.CycleAsync();
        // Bytes, not rows, bound the export (#6407): over 4 MiB the old file stays rather than a truncated one.
        var session = Roster.Machine.Sessions[0];
        roster.Machines = [Roster.Machine with { Sessions = [.. Enumerable.Range(0, 30_000).Select(i => session with { Node = $"agent_bridge_{i:x16}" })] }];
        await job.CycleAsync();
        Assert.Equal("previous", File.ReadAllText(Target));
        Assert.Equal(3, log.Count(s => s.Contains("refused")));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    // #6407: a lossless paged roster of more than 1024 sessions still exports, and a live machine's complete record with no
    // sessions publishes an empty roster instead of keeping a stale one.
    [Fact]
    public async Task More_than_1024_rows_and_a_complete_empty_roster_are_published()
    {
        await using var job = Job();
        var session = Roster.Machine.Sessions[0];
        roster.Machines = [Roster.Machine with { Sessions = [.. Enumerable.Range(0, 1025).Select(i => session with { Node = $"agent_bridge_{i:x16}" })] }];
        await job.CycleAsync();
        using (var json = JsonDocument.Parse(File.ReadAllText(Target))) { Assert.Equal(1025, json.RootElement.GetProperty("rows").GetArrayLength()); }
        roster.Machines = [Roster.Machine with { Sessions = [], HasRegistryRecord = true }];
        await job.CycleAsync();
        using (var json = JsonDocument.Parse(File.ReadAllText(Target))) { Assert.Equal(0, json.RootElement.GetProperty("rows").GetArrayLength()); }
        Assert.Equal(2, log.Count(s => s == "roster snapshot: published"));
    }

    // #6407 R-F09: a healthy live machine with no sessions is in the same export as the rows, so a reader never loses it. A live machine
    // with no registry record (presence only) is left out: its session count is unknown, not 0.
    [Fact]
    public async Task Machines_with_no_sessions_are_exported_from_the_same_read_as_the_rows()
    {
        roster.Machines =
        [
            Roster.Machine with { HasRegistryRecord = true },
            Roster.Machine with { Id = "empty-host", Name = "empty", Sessions = [], HasRegistryRecord = true },
            Roster.Machine with { Id = "gone-host", Name = "gone", Sessions = [], Online = false },
            Roster.Machine with { Id = "bad-label", Name = "bad label!", Sessions = [], HasRegistryRecord = true },
            Roster.Machine with { Id = "presence-host", Name = "presence", Sessions = [] },
        ];
        await using var job = Job();
        await job.CycleAsync();
        using var json = JsonDocument.Parse(File.ReadAllText(Target));
        Assert.Single(json.RootElement.GetProperty("rows").EnumerateArray());
        var machines = json.RootElement.GetProperty("machines").EnumerateArray()
            .Select(m => (m.GetProperty("machine").GetString(), m.GetProperty("online").GetBoolean(), m.GetProperty("sessions").GetInt32())).ToList();
        Assert.Equal([("fixture", true, 1), ("empty", true, 0), ("gone", false, 0), (null, true, 0)], machines);
        Assert.Equal(1, roster.Reads);
    }

    [Theory]
    [InlineData("roster")]
    [InlineData("config")]
    [InlineData("node")]
    [InlineData("state")]
    public async Task Invalid_roster_fields_or_config_are_logged_and_the_next_tick_recovers(string failure)
    {
        var invalid = true;
        var session = Roster.Machine.Sessions[0];
        roster.Machines = [Roster.Machine with { Sessions = [session with {
            Node = failure == "node" ? null! : session.Node, State = failure == "state" ? null! : session.State }] }];
        roster.OnRead = () => { if (invalid && failure == "roster") { throw new InvalidDataException("invalid roster"); } };
        await using var job = new RosterSnapshotJob(folder, roster,
            () => failure == "config" && invalid ? throw new InvalidDataException("invalid config") : enabled, Log, time, boardOff: () => false);
        File.WriteAllText(Target, "previous");
        job.Start();
        await refused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("previous", File.ReadAllText(Target));
        invalid = false;
        roster.Machines = [Roster.Machine];
        time.Advance(TimeSpan.FromMinutes(1));
        await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(log, s => s.Contains("refused (InvalidDataException)"));
        Assert.NotEqual("previous", File.ReadAllText(Target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Truncated_machines_even_without_sessions_preserve_the_snapshot(bool empty)
    {
        roster.Machines = [Roster.Machine, Roster.Machine with { Truncated = true, Sessions = empty ? [] : Roster.Machine.Sessions }];
        await using var job = Job();
        File.WriteAllText(Target, "previous");
        await job.CycleAsync();
        Assert.Equal("previous", File.ReadAllText(Target));
        Assert.Contains(log, s => s.Contains("refused"));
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
    public async Task Cancellation_before_admission_is_audited_and_a_later_cycle_recovers()
    {
        await using var job = Job();
        using var stop = new CancellationTokenSource();
        File.WriteAllText(Target, "previous");
        stop.Cancel();

        await job.CycleAsync(stop.Token);

        Assert.Equal(0, roster.Reads);
        Assert.Equal("previous", File.ReadAllText(Target));
        Assert.Contains("roster snapshot: refused (OperationCanceledException); no immediate retry", log);
        Assert.DoesNotContain("roster snapshot: attempted", log);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));

        await job.CycleAsync();
        Assert.Equal(1, roster.Reads);
        Assert.Contains("roster snapshot: published", log);
        Assert.NotEqual("previous", File.ReadAllText(Target));
    }

    [Fact]
    public async Task Overlap_cancellation_and_late_reads_never_publish_or_start_another_read()
    {
        roster.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var job = Job();
        using var stop = new CancellationTokenSource();
        var first = job.CycleAsync(stop.Token);
        await roster.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
            await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
    public async Task Concurrent_start_calls_create_only_one_minute_wake_source()
    {
        // Never disposed and never throws: the hook runs inside PeriodicTimer's constructor, and a throw there leaves a
        // half-built timer whose finalizer crashes the whole test host (#7044 CI).
        var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldUntilReleased = true;
        time.OnMinuteTimer = () =>
        {
            if (time.MinuteTimers != 1) { return; }
            entered.TrySetResult();
            heldUntilReleased = release.Wait(TimeSpan.FromSeconds(30));
        };
        await using var job = Job();
        var first = Task.Run(job.Start);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            job.Start();
        }
        finally { release.Set(); }
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        await published.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(heldUntilReleased);
        Assert.Equal(1, time.MinuteTimers);
    }

    [Fact]
    public async Task Shutdown_drains_an_admitted_cycle_before_completing()
    {
        using var release = new ManualResetEventSlim();
        using var hostStop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        roster.OnComplete = () =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        };
        var job = new RosterSnapshotJob(folder, roster, () => enabled, Log, time, hostStop.Token, () => false);
        File.WriteAllText(Target, "previous");
        var cycle = Task.Run(() => job.CycleAsync());
        Task? shutdown = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            hostStop.Cancel();
            shutdown = job.DisposeAsync().AsTask();
            Assert.False(shutdown.IsCompleted);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(cycle, shutdown ?? job.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal("previous", File.ReadAllText(Target));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public async Task Repeated_shutdown_is_safe_and_later_starts_or_cycles_are_refused()
    {
        var job = Job();
        await job.DisposeAsync();
        await job.DisposeAsync();
        job.Start();
        await job.CycleAsync();
        Assert.Equal(0, roster.Reads);
        Assert.Equal(0, time.MinuteTimers);
        Assert.False(File.Exists(Target));
        Assert.Equal(2, log.Count(s => s == "roster snapshot: refused (stopping); no immediate retry"));
    }

    [Fact]
    public async Task Thirty_second_deadline_refuses_a_stuck_reader_without_retrying_it()
    {
        roster.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var job = Job();
        var cycle = job.CycleAsync();
        await roster.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromSeconds(30));
        await cycle;
        await job.CycleAsync();
        Assert.Equal(1, roster.Reads);
        Assert.Contains(log, s => s.Contains("refused") && s.Contains("CanceledException"));
        roster.Pending.SetResult(new("fixture-account", [Roster.Machine]));
        Assert.False(File.Exists(Target));
    }

    [Theory]
    [InlineData(false, 30)]
    [InlineData(true, 30)]
    [InlineData(false, 29)]
    [InlineData(true, 29)]
    public async Task Expiry_during_admission_or_dispatch_never_starts_a_roster_read(
        bool expiresAfterAdmission, int elapsedSeconds)
    {
        bool Enabled()
        {
            if (!expiresAfterAdmission) { time.TimestampOffset = TimeSpan.FromSeconds(elapsedSeconds); }
            return enabled;
        }
        void Observe(string message)
        {
            Log(message);
            if (expiresAfterAdmission && message == "roster snapshot: attempted")
            { time.TimestampOffset = TimeSpan.FromSeconds(elapsedSeconds); }
        }
        await using var job = new RosterSnapshotJob(folder, roster, Enabled, Observe, time, boardOff: () => false);
        File.WriteAllText(Target, "previous");
        await job.CycleAsync();

        var expired = elapsedSeconds >= 30;
        Assert.Equal(expired ? 0 : 1, roster.Reads);
        Assert.Equal(expired, File.ReadAllText(Target) == "previous");
        Assert.Equal(expired, log.Any(s => s.Contains("refused (TimeoutException)")));
        Assert.Equal(expiresAfterAdmission || !expired, log.Contains("roster snapshot: attempted"));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Theory]
    [InlineData(false, 30)]
    [InlineData(true, 30)]
    [InlineData(false, 29)]
    [InlineData(true, 29)]
    public async Task Monotonic_deadline_still_bounds_publication_when_timeout_callbacks_are_delayed(
        bool expiresAtCompletion, int elapsedSeconds)
    {
        var completed = false;
        roster.OnRead = () =>
        {
            if (!expiresAtCompletion) { time.TimestampOffset = TimeSpan.FromSeconds(elapsedSeconds); }
        };
        roster.OnComplete = () =>
        {
            completed = true;
            if (expiresAtCompletion) { time.TimestampOffset = TimeSpan.FromSeconds(elapsedSeconds); }
        };
        await using var job = Job();
        File.WriteAllText(Target, "previous");
        await job.CycleAsync();

        var expired = elapsedSeconds >= 30;
        Assert.Equal(expiresAtCompletion || !expired, completed);
        Assert.Equal(expired, File.ReadAllText(Target) == "previous");
        Assert.Equal(expired, log.Any(s => s.Contains("refused (TimeoutException)")));
        Assert.Equal(!expired, log.Any(s => s.Contains("published")));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Theory]
    [InlineData(300, 60, 4, 0, 0)]
    [InlineData(105, 75, 0, 1, 0)]
    [InlineData(60, 60, 0, 0, 20)]
    public async Task Missed_wakes_are_audited_once_without_replaying_work_or_drifting_the_schedule(
        int firstSeconds, int secondSeconds, int firstMissed, int secondMissed, int earlyMilliseconds)
    {
        TaskCompletionSource[] cycles = [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
        ];
        var messages = new ConcurrentQueue<string>();
        var completed = 0;
        void Observe(string message)
        {
            messages.Enqueue(message);
            if (message.Contains("published"))
            {
                var index = Interlocked.Increment(ref completed) - 1;
                if (index < cycles.Length) { cycles[index].TrySetResult(); }
            }
        }
        List<string> expected = [];
        await using (var job = new RosterSnapshotJob(folder, roster, () => enabled, Observe, time, boardOff: () => false))
        {
            job.Start();
            await cycles[0].Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.TimestampOffset = -TimeSpan.FromMilliseconds(earlyMilliseconds);

            time.Advance(TimeSpan.FromSeconds(firstSeconds));
            await cycles[1].Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (firstMissed > 0) { expected.Add($"roster snapshot: missed wakes ({firstMissed}); no catch-up replay"); }
            Assert.Equal(expected, messages.Where(s => s.Contains("missed wakes")));
            Assert.Equal(2, roster.Reads);

            time.Advance(TimeSpan.FromSeconds(secondSeconds));
            await cycles[2].Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (secondMissed > 0) { expected.Add($"roster snapshot: missed wakes ({secondMissed}); no catch-up replay"); }
        }
        Assert.Equal(expected, messages.Where(s => s.Contains("missed wakes")));
        Assert.Equal(3, roster.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Synchronous_reader_cannot_block_the_deadline_or_host_stop(bool hostStop)
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        roster.OnRead = () => { Assert.True(RegistryReads.FreshRequested); entered.SetResult(); release.Wait(); };
        var job = Job();
        File.WriteAllText(Target, "previous");
        var startup = Task.Run(job.Start);
        Task? disposal = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await startup.WaitAsync(TimeSpan.FromSeconds(5));
            if (!hostStop)
            {
                time.Advance(TimeSpan.FromSeconds(30));
                await refused.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await job.CycleAsync();
                Assert.Equal(1, roster.Reads);
            }
            disposal = job.DisposeAsync().AsTask();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("previous", File.ReadAllText(Target));
            Assert.False(RegistryReads.FreshRequested);
        }
        finally
        {
            release.Set();
            await roster.Returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await startup.WaitAsync(TimeSpan.FromSeconds(5));
            await (disposal ?? job.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"fleet":{"rosterSnapshot":true}}""", true)]
    [InlineData("""{"fleet":{"rosterSnapshot":"true"}}""", false)]
    public void Export_is_opt_in_and_bad_settings_fail_closed(string json, bool expected) =>
        Assert.Equal(expected, HostSettings.Parse(json, "fixture-config").Settings.FleetRosterSnapshot);

    sealed class WakeClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public TimeSpan TimestampOffset;
        public int MinuteTimers;
        public Action? OnMinuteTimer;
        public override long GetTimestamp() => base.GetTimestamp() + TimestampOffset.Ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period == TimeSpan.FromMinutes(1))
            {
                Interlocked.Increment(ref MinuteTimers);
                OnMinuteTimer?.Invoke();
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    sealed class Roster : IScopedFleetRoster
    {
        public static readonly FleetMachine Machine = new("fixture-host", true,
            [new("agent_bridge_0123456789abcdef", "private prompt", "idle", new(2026, 12, 1, 11, 55, 0, TimeSpan.Zero))], Name: "fixture");
        public IReadOnlyList<FleetMachine> Machines = [Machine];
        public int Reads;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnRead;
        public Action? OnComplete;
        public bool RefuseCompletion;
        public TaskCompletionSource<FleetRosterSnapshot>? Pending;
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct)
        {
            Reads++;
            Started.TrySetResult();
            OnRead?.Invoke();
            Returned.TrySetResult();
            return Pending?.Task ?? Task.FromResult(new FleetRosterSnapshot("fixture-account", Machines)
            {
                Completion = build =>
                {
                    OnComplete?.Invoke();
                    Assert.True(RegistryReads.FreshRequested);
                    return RefuseCompletion ? throw new InvalidOperationException("connection changed") : build();
                },
            });
        }
    }
}
