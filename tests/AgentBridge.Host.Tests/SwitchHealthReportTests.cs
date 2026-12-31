using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// U4b: a switch's new host reports its own health once the relay accepts it and discovery has a complete pass, or by
// its budget with what holds; only a slot host with a baseline in its root, of the profile marked its successor, reports.
public sealed class SwitchHealthReportTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const string Machine = "0123456789abcdef0123456789abcdef", Txn = "fedcba9876543210fedcba9876543210";
    readonly string root = Directory.CreateTempSubdirectory("switch-health-report-").FullName;
    readonly FakeTimeProvider time = new(Now);
    readonly Armed clock;
    readonly Sessions sessions = new();
    // The relay connection the relay accepted, until it ends; null while none is up.
    static readonly Task Up = new TaskCompletionSource().Task;
    Task? relay = Up;
    bool pipe = true;
    Func<CancellationToken, Task<bool>>? probe;
    string? unsettled;
    // Run each time the report looks at the relay, as the world moves on while it waits.
    Action? whileWaiting;
    // How long the report's work after the budget takes in real time, as under a loaded machine.
    TimeSpan stall;
    string Slot => Path.Combine(root, "slots", "0.2.0-abc");
    string Profile => Path.Combine(root, "profile");

    public SwitchHealthReportTests()
    {
        clock = new(time);
        File.WriteAllText(Path.Combine(root, "Update.exe"), "");
        Directory.CreateDirectory(Slot);
        Directory.CreateDirectory(Profile);
        // The old host (this process here) writes a baseline only for the installation's pending switch, before its deadline: a complete record,
        // since the baseline reads it with the observer's strict reader (#10556).
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        File.WriteAllText(Path.Combine(root, "update-txn.json"), $$"""{"Transaction":"{{Txn}}","Generation":7,"Phase":"pending-health","Release":"0.2.0","Next":{"Slot":{"RelativePath":"slots/0.2.0-abc","Version":"0.2.0","Digest":{"Algorithm":"SHA256","Hex":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"ManifestIdentity":"identity"},"Package":"packages/0.2.0.nupkg"},"Previous":null,"OldPair":{"HostPid":{{self.Id}},"HostStarted":{{self.StartTime.ToUniversalTime().Ticks}},"LauncherPid":77,"LauncherStarted":1},"UpdateDeadline":"2100-01-01T00:00:00+00:00"}""");
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    sealed class Sessions : ISessionSource
    {
        public readonly Dictionary<string, SessionProcess?> Live = [];
        public readonly HashSet<string> PartlyRead = [], Unread = [], Dropped = [];
        public DiscoveryHeld? HeldNow;
        public bool InProgress;
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() => throw new InvalidOperationException("not coherent");
        public SessionStopSafetySnapshot? CaptureStopSafety() => InProgress ? null
            : new(2, HeldNow, [.. Live.Select(e => new SessionStopSafety(S(e.Key), e.Value, !Unread.Contains(e.Key), !PartlyRead.Contains(e.Key) && !Dropped.Contains(e.Key)) { TranscriptDropped = Dropped.Contains(e.Key) || PartlyRead.Contains(e.Key) })]);
        public Session? Get(string id) => null;
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Action? Refreshed;
        // A pass that cannot start (another holds the source's pass) until its token gives up; the token it was given.
        public bool PassBlocked;
        public CancellationToken PassToken;
        // A pass that started and never ends, deaf to its token.
        public bool PassHangs;
        public Task RefreshAsync(CancellationToken cancellationToken = default)
        {
            Refreshed?.Invoke();
            PassToken = cancellationToken;
            if (PassHangs) { return new TaskCompletionSource().Task; }
            return PassBlocked ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken) : Task.CompletedTask;
        }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    static Session S(string id) => new() { Id = id, Agent = AgentKind.Copilot, Status = SessionStatus.Idle, StatusSince = Now, UpdatedAt = Now, Activity = new Activity() };

    // As the old host does: its profile's next host is the successor, then the baseline.
    void Baseline(ISessionSource? source = null) => Assert.Null(SwitchBaseline.ForSwitch(Profile, root, Txn, 7, Machine, source ?? sessions));

    Task<SwitchHealthFiles.Result?> Report(string? payload = null, ISessionSource? source = null) =>
        SwitchHealthReport.RunAsync(payload ?? Slot, Profile, 300, 400, Machine, source ?? sessions, probe ?? (_ => Task.FromResult(pipe)), Relay, () => unsettled, clock, _ => { },
            TimeSpan.FromSeconds(20), CancellationToken.None);

    Task? Relay()
    {
        if (time.GetUtcNow() >= Now.AddSeconds(20)) { Thread.Sleep(stall); }
        whileWaiting?.Invoke();
        return relay;
    }

    SwitchHealthFiles.Result? Written => SwitchHealthFiles.Read<SwitchHealthFiles.Result>(root, SwitchHealthFiles.ResultFile);

    // Drives fake time until the report finishes. It ticks only while the report waits on a timer: work a timer set going
    // (the budget's end) is let finish first, however long it takes, so fake time never runs past the moment it ended.
    // A pass runs under the budget's timers alone, none of them due soon: that work is given 2s of real time to finish, and only a report
    // still waiting on them after a quiet spell is moved on, straight to the next one due (a busy runner once failed a
    // real pass this way).
    async Task<SwitchHealthFiles.Result?> Drive(Task<SwitchHealthFiles.Result?> run)
    {
        for (var i = 0; i < 400 && !run.IsCompleted; i++)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!run.IsCompleted && clock.Pending == 0)
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "the report neither finished nor waited on a timer");
                await Task.Delay(1);
            }
            if (run.IsCompleted) { break; }
            var quiet = System.Diagnostics.Stopwatch.StartNew();
            while (!run.IsCompleted && clock.NextDue - time.GetUtcNow() > TimeSpan.FromMilliseconds(250) && quiet.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(5);
            }
            var next = clock.NextDue - time.GetUtcNow();
            if (!run.IsCompleted) { time.Advance(next > TimeSpan.FromMilliseconds(250) ? next : TimeSpan.FromMilliseconds(250)); }
        }
        return await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // The fake clock, counting its timers still due to fire: none means whatever the last one set going is still running.
    sealed class Armed(FakeTimeProvider fake) : TimeProvider
    {
        int pending;
        public int Pending => Volatile.Read(ref pending);
        readonly System.Collections.Concurrent.ConcurrentDictionary<Timer, DateTimeOffset> due = new();
        public DateTimeOffset NextDue => due.Values.DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
        public override DateTimeOffset GetUtcNow() => fake.GetUtcNow();
        public override long GetTimestamp() => fake.GetTimestamp();
        public override long TimestampFrequency => fake.TimestampFrequency;
        public override TimeZoneInfo LocalTimeZone => fake.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this);
            timer.Inner = fake.CreateTimer(s => { timer.Fired(); callback(s); }, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            timer.Change(dueTime, period);
            return timer;
        }

        sealed class Timer(Armed owner) : ITimer
        {
            public ITimer Inner = null!;
            int due;
            bool periodic;
            void Set(bool on) => Interlocked.Add(ref owner.pending, (on ? 1 : 0) - Interlocked.Exchange(ref due, on ? 1 : 0));
            public void Fired()
            {
                if (periodic) { owner.due[this] = owner.GetUtcNow() + interval; }
                else { Set(false); owner.due.TryRemove(this, out _); }
            }
            TimeSpan interval;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                periodic = period != Timeout.InfiniteTimeSpan && period != TimeSpan.Zero;
                interval = period;
                Set(dueTime != Timeout.InfiniteTimeSpan);
                if (dueTime != Timeout.InfiniteTimeSpan) { owner.due[this] = owner.GetUtcNow() + dueTime; } else { owner.due.TryRemove(this, out _); }
                return Inner.Change(dueTime, period);
            }
            public void Dispose() { Set(false); owner.due.TryRemove(this, out _); Inner.Dispose(); }
            public ValueTask DisposeAsync() { Set(false); owner.due.TryRemove(this, out _); return Inner.DisposeAsync(); }
        }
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

    // A healthy Copilot session writes no transcript until its first turn: there is nothing of it to restore, so it is
    // listed and not unresolved (one whose transcript exists and cannot be read still is).
    [Fact]
    public async Task A_session_that_has_not_written_a_transcript_yet_is_restored()
    {
        using var f = new Fixture();
        var started = DateTimeOffset.Parse("2026-12-09T11:00:00Z");
        f.CopilotSession("s1", lockPid: 4242, lockWrite: started);
        f.Processes.Run(AgentKind.Copilot, 4242, startedAt: started);
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.True(Assert.Single(source.CaptureStopSafety()!.Sessions).TranscriptMissing);
        Baseline(source);

        await Drive(Report(source: source));

        Assert.Equal((true, true), (Written!.Restored, Written.Unresolved.Count == 0));
        Assert.Equal("s1", Assert.Single(Written.Sessions).SessionId);
    }

    // Claude names no transcript until its first message: such a session has nothing to restore either (Q35 on #10559).
    [Fact]
    public async Task A_claude_session_before_its_first_message_is_restored()
    {
        using var f = new Fixture();
        f.ClaudeRegistration("c1", 31, null);
        f.Processes.Run(AgentKind.Claude, 31, "claude", Fixture.T0.AddMinutes(-30));
        await using var source = f.Source();
        await source.RefreshAsync();
        Baseline(source);

        await Drive(Report(source: source));

        Assert.Empty(Written!.Unresolved);
        Assert.Equal("c1", Assert.Single(Written.Sessions).SessionId);
    }

    // What the old host had read must still be there: a transcript gone or shorter since the cut lost what the session was
    // (Q35 on #10559), however cleanly the new host reads what is left.
    [Theory]
    [InlineData(false, "session s1: its transcript is gone since the switch")]
    [InlineData(true, "session s1: its transcript is shorter than at the switch")]
    public async Task A_session_whose_transcript_shrank_or_vanished_since_the_baseline_is_unresolved(bool shorter, string unresolved)
    {
        using var f = new Fixture();
        var started = DateTimeOffset.Parse("2026-12-09T11:00:00Z");
        var events = f.CopilotSession("s1", lockPid: 4242, lockWrite: started);
        Fixture.Append(events, Copilot.User("hello", 1), Copilot.TurnStart(2));
        f.Processes.Run(AgentKind.Copilot, 4242, startedAt: started);
        await using var source = f.Source();
        await source.RefreshAsync();
        Baseline(source);
        File.Delete(events);
        if (shorter) { Fixture.Append(events, Copilot.User("hello", 1)); }
        await source.RefreshAsync();

        await Drive(Report(source: source));

        Assert.Equal([unresolved], Written!.Unresolved);
    }

    // A Claude session whose transcript the old host's search found, and the new host's finds no more, has no path at all now:
    // that is gone too, not "nothing written yet" (Q34 R2, Q37 on #10560).
    [Fact]
    public async Task A_claude_session_whose_transcript_is_no_longer_found_since_the_baseline_is_unresolved()
    {
        using var f = new Fixture();
        f.ClaudeRegistration("c1", 31, null);
        f.Processes.Run(AgentKind.Claude, 31, "claude", Fixture.T0.AddMinutes(-30));
        Directory.CreateDirectory(Path.GetDirectoryName(f.ClaudeTranscript("c1"))!);
        File.WriteAllText(f.ClaudeTranscript("c1"), "");
        await using (var old = f.Source())
        {
            await old.RefreshAsync();
            Baseline(old);
        }
        File.Delete(f.ClaudeTranscript("c1"));
        await using var source = f.Source();
        await source.RefreshAsync();

        await Drive(Report(source: source));

        Assert.Equal(["session c1: its transcript is gone since the switch"], Written!.Unresolved);
    }

    // Only a search that proves there is no transcript means nothing to restore: one that could not look (the projects
    // folder unreadable, something there that is not a file) may have missed it (Q35 R1 on #10559).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_claude_session_whose_transcript_search_could_not_look_is_unresolved(bool projectsUnreadable)
    {
        using var f = new Fixture();
        f.ClaudeRegistration("c1", 31, null);
        f.Processes.Run(AgentKind.Claude, 31, "claude", Fixture.T0.AddMinutes(-30));
        Directory.CreateDirectory(f.ClaudeHome);
        if (projectsUnreadable) { File.WriteAllText(Path.Combine(f.ClaudeHome, "projects"), ""); }
        else { Directory.CreateDirectory(f.ClaudeTranscript("c1")); }
        await using var source = f.Source();
        await source.RefreshAsync();
        Baseline(source);

        await Drive(Report(source: source));

        Assert.Equal(["session c1: its transcript was not read"], Written!.Unresolved);
    }

    // Codex's search, too: a sessions folder it cannot look into proves no absence (Q34 R2 on #10559).
    [Fact]
    public async Task A_codex_session_whose_transcript_search_could_not_look_is_unresolved()
    {
        using var f = new Fixture();
        f.CodexRegistration("x1", 32, null);
        f.Processes.Run(AgentKind.Codex, 32, "codex", Fixture.T0.AddMinutes(-30));
        Directory.CreateDirectory(f.CodexHome);
        File.WriteAllText(Path.Combine(f.CodexHome, "sessions"), "");
        await using var source = f.Source();
        await source.RefreshAsync();
        Baseline(source);

        await Drive(Report(source: source));

        Assert.Equal(["session x1: its transcript was not read"], Written!.Unresolved);
    }

    // A search that found none before the report began proves nothing now: the report searches afresh, so a transcript written
    // since, inside the search cache's time, is read rather than taken as missing (Q35 R1 on #10559).
    [Fact]
    public async Task A_transcript_written_since_a_cached_search_is_read_by_the_report()
    {
        using var f = new Fixture();
        f.ClaudeRegistration("c1", 31, null);
        f.Processes.Run(AgentKind.Claude, 31, "claude", Fixture.T0.AddMinutes(-30));
        Directory.CreateDirectory(Path.Combine(f.ClaudeHome, "projects"));
        await using var source = f.Source();
        await source.RefreshAsync();
        Baseline(source);
        Directory.CreateDirectory(Path.GetDirectoryName(f.ClaudeTranscript("c1"))!);
        File.WriteAllText(f.ClaudeTranscript("c1"), "{ not json\n");

        await Drive(Report(source: source));

        Assert.Equal(["session c1: a transcript record was dropped"], Written!.Unresolved);
    }

    // Nor one made before the relay came up: the pass the verdict reads searches after the wait, so a transcript written while
    // the report waited is read (Q35 R1 DELTA on #10559).
    [Fact]
    public async Task A_transcript_written_while_the_report_waited_for_the_relay_is_read()
    {
        using var f = new Fixture();
        f.ClaudeRegistration("c1", 31, null);
        f.Processes.Run(AgentKind.Claude, 31, "claude", Fixture.T0.AddMinutes(-30));
        Directory.CreateDirectory(Path.Combine(f.ClaudeHome, "projects"));
        await using var source = f.Source();
        await source.RefreshAsync();
        Baseline(source);
        relay = null;
        whileWaiting = () =>
        {
            if (relay is not null || time.GetUtcNow() < Now.AddSeconds(2)) { return; }
            Directory.CreateDirectory(Path.GetDirectoryName(f.ClaudeTranscript("c1"))!);
            File.WriteAllText(f.ClaudeTranscript("c1"), "{ not json\n");
            relay = Up;
        };

        await Drive(Report(source: source));

        Assert.Equal(["session c1: a transcript record was dropped"], Written!.Unresolved);
    }

    // A relay that comes up, drops and comes back is judged once: the report reads a pass searched after the wait, or does
    // not count the relay accepted, never the pass from before the wait (Q35 R1 DELTA on #10560).
    [Fact]
    public async Task A_relay_flapping_after_the_wait_does_not_pass_the_pass_from_before_it()
    {
        using var f = new Fixture();
        f.ClaudeRegistration("c1", 31, null);
        f.Processes.Run(AgentKind.Claude, 31, "claude", Fixture.T0.AddMinutes(-30));
        Directory.CreateDirectory(Path.Combine(f.ClaudeHome, "projects"));
        await using var source = f.Source();
        await source.RefreshAsync();
        Baseline(source);
        relay = null;
        var asked = 0;
        whileWaiting = () =>
        {
            if (time.GetUtcNow() < Now.AddSeconds(2)) { return; }
            if (asked++ == 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(f.ClaudeTranscript("c1"))!);
                File.WriteAllText(f.ClaudeTranscript("c1"), "{ not json\n");
            }
            relay = asked == 2 ? null : Up;
        };

        await Drive(Report(source: source));

        Assert.True(!Written!.RelayAccepted || Written.Unresolved.SequenceEqual(["session c1: a transcript record was dropped"]),
            $"relay accepted with unresolved [{string.Join("; ", Written.Unresolved)}]");
    }

    // Up when the report judged it is not enough: a relay that drops before the report is written is not accepted.
    [Fact]
    public async Task A_relay_lost_while_the_pipe_is_asked_is_not_accepted()
    {
        Baseline();
        probe = _ => { relay = null; return Task.FromResult(true); };

        await Drive(Report());

        Assert.False(Written!.RelayAccepted);
    }

    // A record of the transcript that could not be parsed is lost, as one dropped for its size is (Q35 on #10559).
    [Fact]
    public async Task A_session_whose_transcript_holds_a_malformed_record_is_unresolved()
    {
        using var f = new Fixture();
        var started = DateTimeOffset.Parse("2026-12-09T11:00:00Z");
        Fixture.Append(f.CopilotSession("s1", lockPid: 4242, lockWrite: started), Copilot.User("hello", 1), "{ not json", Copilot.TurnStart(2));
        f.Processes.Run(AgentKind.Copilot, 4242, startedAt: started);
        await using var source = f.Source();
        await source.RefreshAsync();
        Baseline(source);

        await Drive(Report(source: source));

        Assert.Equal(["session s1: a transcript record was dropped"], Written!.Unresolved);
    }

    // A pass that fails to read the session keeps it from the last pass, but not that pass's "no transcript yet": what this
    // pass read is unknown, so it is unresolved (Copilot on #7279).
    [Fact]
    public async Task A_session_whose_read_failed_after_it_had_no_transcript_is_unresolved()
    {
        using var f = new Fixture();
        var started = DateTimeOffset.Parse("2026-12-09T11:00:00Z");
        f.CopilotSession("s1", lockPid: 4242, lockWrite: started);
        f.Processes.Run(AgentKind.Copilot, 4242, startedAt: started);
        var failing = false;
        await using var source = new AgentBridge.Host.Core.SessionSource(f.Options(beforeTrackerUpdate: _ => { if (failing) { throw new IOException("read failed"); } }), f.Processes, f.Time);
        await source.RefreshAsync();
        Assert.True(Assert.Single(source.CaptureStopSafety()!.Sessions).TranscriptMissing);
        failing = true;
        await source.RefreshAsync();
        Assert.False(Assert.Single(source.CaptureStopSafety()!.Sessions).TranscriptMissing);
        Baseline(source);

        await Drive(Report(source: source));

        Assert.Equal(["session s1: its transcript was not read"], Written!.Unresolved);
    }
    [Fact]
    public async Task It_waits_for_the_relay_and_reports_by_its_budget_what_holds()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        relay = null;

        var run = Report();
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        Assert.Null(Written);

        await Drive(run);
        Assert.Equal((false, true), (Written!.RelayAccepted, Written.Restored));
        Assert.True(time.GetUtcNow() >= Now.AddSeconds(20));
    }

    // The host's relay view stays Connected through a normal close and the backoff after it, until the next attempt.
    [Fact]
    public async Task A_relay_connection_that_ended_after_it_was_accepted_is_not_accepted()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        relay = Task.CompletedTask;

        await Drive(Report());

        Assert.Equal((false, true), (Written!.RelayAccepted, Written.Restored));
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

    // The startup pass runs before the host sets up its headless sessions, which a resumed keeper's runtime needs to be told apart.
    [Fact]
    public async Task A_healthy_headless_switch_is_judged_by_a_pass_begun_after_the_host_set_up_its_sessions()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        sessions.HeldNow = new("headless sessions not set up", [AgentKind.Copilot]);
        sessions.Refreshed = () => sessions.HeldNow = null;

        await Drive(Report());

        Assert.Empty(Written!.Unresolved);
    }

    [Fact]
    public async Task Without_a_machine_name_no_session_is_listed_and_it_is_unresolved()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();

        await Drive(SwitchHealthReport.RunAsync(Slot, Profile, 300, 400, "", sessions, _ => Task.FromResult(pipe), () => relay, () => null, clock, _ => { }, TimeSpan.FromSeconds(20), CancellationToken.None));

        Assert.Equal(["no machine name"], Written!.Unresolved);
        Assert.Empty(Written.Sessions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_session_without_an_id_or_a_start_is_unresolved_and_not_listed(bool noId)
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        if (noId) { sessions.Live[""] = new(4343, Now); } else { sessions.Live["s1"] = new(4242, DateTimeOffset.MinValue); }

        await Drive(Report());

        Assert.Equal([noId ? "a session without an id" : "session s1: its process is unknown"], Written!.Unresolved);
        Assert.Equal(noId ? ["s1"] : [], Written.Sessions.Select(l => l.SessionId));
    }

    [Fact]
    public async Task A_session_whose_transcript_was_not_read_is_unresolved_but_listed()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        sessions.Unread.Add("s1");

        await Drive(Report());

        Assert.Equal(["session s1: its transcript was not read"], Written!.Unresolved);
        Assert.Equal(["s1"], Written.Sessions.Select(l => l.SessionId));
    }

    // A long transcript read only in its tail (the source's bounded cold read) skimmed what it did not apply: failed closed
    // (Q35 on #10559) until #10563 tells a skim that changed nothing apart.
    [Fact]
    public async Task A_session_whose_long_transcript_was_read_only_in_its_tail_is_unresolved()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        sessions.PartlyRead.Add("s1");

        await Drive(Report());

        Assert.Equal(["session s1: a transcript record was dropped"], Written!.Unresolved);
        Assert.Equal(["s1"], Written.Sessions.Select(l => l.SessionId));
    }

    // A record dropped while parsing (one past the line cap) is lost, not merely left unread: its session is not as it was.
    [Fact]
    public async Task A_session_whose_transcript_lost_a_record_is_unresolved()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        sessions.Dropped.Add("s1");

        await Drive(Report());

        Assert.Equal(["session s1: a transcript record was dropped"], Written!.Unresolved);
        Assert.Equal(["s1"], Written.Sessions.Select(l => l.SessionId));
    }

    // A restore that failed to start, or whose record could not be read, owes what nobody knows: not restored, and named.
    [Fact]
    public async Task A_restore_that_did_not_settle_is_not_claimed()
    {
        sessions.Live["s1"] = new(4242, Now);
        Baseline();
        unsettled = "restore failed to start";

        await Drive(Report());

        Assert.False(Written!.Restored);
        Assert.Equal(["restore: restore failed to start"], Written.Unresolved);
    }

    [Fact]
    public async Task A_pipe_that_does_not_answer_is_reported_so()
    {
        Baseline();
        pipe = false;

        await Drive(Report());

        Assert.False(Written!.PipeAnswered);
    }

    // An answer that comes once the budget has run out came too late, even one the probe had ready (Q35 on #10559).
    [Fact]
    public async Task A_pipe_answer_after_the_budget_is_not_an_answer()
    {
        Baseline();
        probe = _ => { time.Advance(TimeSpan.FromSeconds(21)); return Task.FromResult(true); };

        await Drive(Report());

        Assert.False(Written!.PipeAnswered);
    }

    // The pass has only the budget: one that cannot start by then (another pass holding the source) is given up, not left
    // waiting to run after the report, and the report keeps its deadline with no complete pass (Q35 R1 DELTA on #10559).
    [Fact]
    public async Task A_pass_that_cannot_start_by_the_budget_is_given_up()
    {
        Baseline();
        sessions.PassBlocked = true;

        await Drive(Report());

        Assert.True(sessions.PassToken.IsCancellationRequested);
        Assert.Equal(["discovery has no complete pass"], Written!.Unresolved);
        Assert.InRange(time.GetUtcNow(), Now.AddSeconds(20), Now.AddSeconds(20.25));
    }

    // Nor does one that started and never ends, whatever it does with its token (Q37 R1 DELTA P3 on #10560).
    [Fact]
    public async Task A_pass_that_never_ends_does_not_hold_the_report_past_its_budget()
    {
        Baseline();
        sessions.PassHangs = true;

        await Drive(Report());

        Assert.Equal(["discovery has no complete pass"], Written!.Unresolved);
        Assert.InRange(time.GetUtcNow(), Now.AddSeconds(20), Now.AddSeconds(20.25));
    }

    // A wait that used the whole budget leaves the probe none: it is not asked, so nothing it has ready can count (Copilot on #10559).
    [Fact]
    public async Task A_budget_spent_waiting_asks_the_pipe_nothing()
    {
        Baseline();
        relay = null;
        var asked = false;
        probe = _ => { asked = true; return Task.FromResult(true); };

        await Drive(Report());

        Assert.False(asked);
        Assert.False(Written!.PipeAnswered);
    }

    // A report cancelled while the probe answered is cancelled: the answer it had ready does not write a result (Copilot on #10559).
    [Fact]
    public async Task A_report_cancelled_as_the_pipe_answers_writes_nothing()
    {
        Baseline();
        using var cancel = new CancellationTokenSource();
        var report = SwitchHealthReport.RunAsync(Slot, Profile, 300, 400, Machine, sessions, _ => { cancel.Cancel(); return Task.FromResult(true); }, Relay,
            () => unsettled, clock, _ => { }, TimeSpan.FromSeconds(20), cancel.Token);

        Assert.Null(await Drive(report));
        Assert.Null(Written);
    }

    // The probe has only what the wait left of the budget: one still unanswered by then did not answer, and the report keeps its deadline,
    // however slowly it finishes after it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_probe_still_waiting_at_the_budget_did_not_answer(bool connected)
    {
        Baseline();
        relay = connected ? Up : null;
        probe = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(_ => true, TaskScheduler.Default);
        stall = TimeSpan.FromMilliseconds(100);

        await Drive(Report());

        Assert.False(Written!.PipeAnswered);
        Assert.InRange(time.GetUtcNow(), Now.AddSeconds(20), Now.AddSeconds(20.25));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task The_pipe_probe_needs_a_reply_from_a_listening_host()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        Assert.False(await SwitchHealthReport.PipeAnswersAsync(folder, TimeSpan.FromSeconds(1), CancellationToken.None));

        await using (LocalServer.Start(LocalEndpoint.For(folder), (_, _, _) => Task.FromResult<object?>(new { }), _ => { }))
        {
            Assert.True(await SwitchHealthReport.PipeAnswersAsync(folder, TimeSpan.FromSeconds(5), CancellationToken.None));
        }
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
    // Each profile has its own host, the result file is the installation's: only the profile whose old host wrote the baseline reports.
    [InlineData("no-successor")]
    [InlineData("earlier-successor")]
    public async Task Only_a_slot_host_with_a_switch_baseline_reports(string start)
    {
        if (start != "no-baseline") { Baseline(); }
        if (start == "no-successor") { File.Delete(Path.Combine(Profile, "switch-successor")); }
        if (start == "earlier-successor") { Assert.Null(SwitchHealthReport.MarkSuccessor(Profile, Txn, 6)); }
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
                    _ = SwitchHealthReport.RunAsync(AppContext.BaseDirectory, identity.Folder, self.Id, self.StartTime.ToUniversalTime().Ticks, Wire.DeviceId(identity.Key.Public), source,
                        ct => SwitchHealthReport.PipeAnswersAsync(identity.Folder, TimeSpan.FromSeconds(5), ct), () => Volatile.Read(ref pinRelay)?.Completion,
                        () => heldProblem is { } held ? $"the restored boundaries were not held: {held}" : restore.Unsettled, TimeProvider.System, Log, TimeSpan.FromSeconds(20), stop.Token);
            """.Replace("\r\n", "\n"), File.ReadAllText(Path.Combine(repo.FullName, "src", "AgentBridge.Host", "Program.cs")).Replace("\r\n", "\n"));
    }
}
