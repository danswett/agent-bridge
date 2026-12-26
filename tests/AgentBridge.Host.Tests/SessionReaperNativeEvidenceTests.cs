using AgentBridge.Host.Core;
using AgentBridge.Host;
using AgentBridge.Host.Reaping;
using AgentBridge.Host.Supervision;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionReaperNativeEvidenceTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T19:00:00Z");
    static readonly SessionProcess Process = new(123, Now.AddHours(-3));
    static Session Idle => new()
    {
        Id = "12345678-1234-1234-1234-123456789abc", Title = "SG Builder", Agent = AgentKind.Copilot,
        Status = SessionStatus.Idle, StatusSince = Now.AddHours(-2), UpdatedAt = Now.AddHours(-2), Activity = new(),
    };
    static Task<SessionReaperEvidence> Read(Source source, FakeTimeProvider? clock = null) =>
        SessionReaperNativeEvidence.ReadAsync("fixture", source, clock ?? new(Now), CancellationToken.None);

    [Fact]
    public async Task Native_acquisition_supplies_health_for_every_row_without_inventing_launch_provenance()
    {
        await using var source = new Source();
        var clock = new FakeTimeProvider(Now);
        var health = new SessionHealthNativeEvidence("fixture", null);
        var result = await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health);
        var fact = Assert.Single(result.Health!);
        Assert.Equal(Idle.Id, fact.Identity.Session);
        Assert.Equal(Guid.Empty, fact.Identity.Launch);
        Assert.Null(fact.Observation);
        Assert.Null(result.StopIntents);
    }

    [Fact]
    public async Task Native_acquisition_publishes_health_from_the_same_guarded_snapshot()
    {
        using var fixture = new Fixture();
        await using var source = new Source();
        var clock = new FakeTimeProvider(Now);
        var credentials = new AgentBridge.Host.AgentCredentials(fixture.Root, "fixture", clock, rootAlive: (_, _) => true);
        var launch = Guid.NewGuid();
        _ = credentials.Mint(Idle.Id, launch.ToString(), Process.Id, Process.StartedAt!.Value, AgentProtocol.ScopeRead);
        var health = new SessionHealthNativeEvidence("fixture", credentials);
        var result = await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health);
        var fact = Assert.Single(result.Health!);
        Assert.Equal(launch, fact.Identity.Launch);
        Assert.Equal(Process, fact.Identity.Process);
        Assert.Equal(result.Snapshot.At, fact.Observation!.At);
        Assert.Equal(SessionHealthKind.Idle, SessionHealthState.Reduce(fact.Identity, null, fact.Observation, clock).Kind);
    }

    [Fact]
    public async Task Process_probes_precede_the_guarded_snapshot_so_concurrent_activity_does_not_discard_all_health()
    {
        using var fixture = new Fixture();
        await using var source = new Source();
        var clock = new FakeTimeProvider(Now);
        var credentials = new AgentCredentials(fixture.Root, "fixture", clock,
            rootAlive: (_, _) => { source.Revision++; return true; });
        _ = credentials.Mint(Idle.Id, Guid.NewGuid().ToString(), Process.Id, Process.StartedAt!.Value, AgentProtocol.ScopeRead);
        var result = await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None,
            new("fixture", credentials));
        Assert.Equal(source.Revision, Assert.Single(result.Health!).Observation!.Revision);
    }

    [Fact]
    public async Task Unaged_background_clearing_without_a_client_revision_still_lets_working_settle_to_idle()
    {
        using var fixture = new Fixture();
        await using var source = new Source { Current = Idle with { BackgroundUnaged = new Background { Shells = 1 } } };
        var clock = new FakeTimeProvider(Now);
        var credentials = new AgentCredentials(fixture.Root, "fixture", clock, rootAlive: (_, _) => true);
        _ = credentials.Mint(Idle.Id, Guid.NewGuid().ToString(), Process.Id, Process.StartedAt!.Value, AgentProtocol.ScopeRead);
        var health = new SessionHealthNativeEvidence("fixture", credentials);
        var busy = Assert.Single((await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health)).Health!);
        var working = SessionHealthState.Reduce(busy.Identity, null, busy.Observation, clock);
        Assert.Equal(SessionHealthKind.Working, working.Kind);

        clock.Advance(TimeSpan.FromSeconds(5));
        source.Current = Idle;
        var quiet = Assert.Single((await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health)).Health!);
        Assert.Equal(0, source.Revision);
        Assert.Equal(SessionHealthKind.Idle, SessionHealthState.Reduce(quiet.Identity, working, quiet.Observation, clock).Kind);
    }

    [Fact]
    public async Task Default_off_host_composition_does_not_probe_credential_processes()
    {
        using var fixture = new Fixture();
        await using var source = new Source();
        var probes = 0;
        var credentials = new AgentCredentials(fixture.Root, "fixture", new FakeTimeProvider(Now),
            rootAlive: (_, _) => { probes++; return true; });
        _ = credentials.Mint(Idle.Id, Guid.NewGuid().ToString(), Process.Id, Process.StartedAt!.Value, AgentProtocol.ScopeRead);
        await using var service = SessionReaperHost.Create(fixture.Root, "fixture", source, _ => { }, credentials: credentials);
        var receipt = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Null(receipt.Problem);
        Assert.Null(receipt.Health);
        Assert.Equal(0, probes);
    }

    [Fact]
    public async Task Native_quiescence_does_not_infer_completion_custody_or_a_role()
    {
        await using var source = new Source();
        var result = await Read(source);
        var row = Assert.Single(result.Snapshot.Sessions);
        Assert.Null(row.Role);
        Assert.Equal(Now, row.At);
        Assert.Equal(Idle.StatusSince, row.IdleSince);
        Assert.Equal(0, row.RunningTools);
        Assert.False(row.AskingQuestion);
        Assert.Null(row.WorkComplete);
        Assert.Null(row.OpenOwnedPr);
        Assert.Null(row.Held);
        Assert.Null(row.Private);
        Assert.Null(row.Keep);
        Assert.Null(row.Git);
        Assert.Null(row.Verdict);
        Assert.Null(result.StopIntents);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("start")]
    [InlineData("pid")]
    [InlineData("future")]
    [InlineData("agent")]
    public async Task Unproved_native_process_identity_cannot_claim_quiescence(string missing)
    {
        await using var source = new Source
        {
            Bound = missing switch
            {
                "missing" => null,
                "start" => Process with { StartedAt = null },
                "pid" => Process with { Id = 0 },
                "future" => Process with { StartedAt = Now.AddMinutes(1) },
                _ => Process,
            },
            Current = missing == "agent" ? Idle with { Agent = AgentKind.Unknown } : Idle,
        };
        var result = await Read(source);
        var row = Assert.Single(result.Snapshot.Sessions);
        Assert.Null(row.Role);
        Assert.Null(row.IdleSince);
        Assert.Null(row.RunningTools);
        Assert.Null(row.AskingQuestion);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Idle_age_cannot_begin_before_the_bound_process_started(int ticks)
    {
        var idleSince = Process.StartedAt!.Value.AddTicks(ticks);
        await using var source = new Source { Current = Idle with { StatusSince = idleSince } };
        var row = Assert.Single((await Read(source)).Snapshot.Sessions);
        Assert.Equal(ticks < 0 ? (DateTimeOffset?)null : idleSince, row.IdleSince);
        Assert.Equal(0, row.RunningTools);
        Assert.False(row.AskingQuestion);
    }

    [Theory]
    [InlineData("unaged")]
    [InlineData("tool")]
    [InlineData("delegate")]
    [InlineData("omitted")]
    public async Task Untrimmed_native_background_work_blocks_quiescence(string kind)
    {
        await using var source = new Source
        {
            Current = kind switch
            {
                "unaged" => Idle with { BackgroundUnaged = new() { Shells = 1 } },
                "tool" => Idle with { Activity = new() { CurrentTool = new()
                    { Id = "tool", Name = "fixture", Status = ToolStatus.Running, StartedAt = Now } } },
                "omitted" => Idle with { SubagentsMore = 1 },
                _ => Idle with { Subagents = [new()
                    { Id = "child", Kind = SubagentKind.Task, Status = SubagentStatus.Working }] },
            },
        };
        var row = Assert.Single((await Read(source)).Snapshot.Sessions);
        Assert.NotEqual(0, row.RunningTools);
        Assert.Equal("idle", row.State);
    }

    [Theory]
    [InlineData("question")]
    [InlineData("delegate")]
    [InlineData("attention")]
    public async Task Native_questions_and_errors_never_become_a_confirmed_absence(string kind)
    {
        await using var source = new Source
        {
            Current = kind switch
            {
                "question" => Idle with { Question = new()
                    { Id = "ask", Kind = QuestionKind.Form, Message = "fixture", AskedAt = Now } },
                "delegate" => Idle with { WaitingOn = "child" },
                _ => Idle with { Attention = new() { Kind = AttentionKind.Error, Since = Now } },
            },
        };
        var row = Assert.Single((await Read(source)).Snapshot.Sessions);
        Assert.NotEqual(false, row.AskingQuestion);
        Assert.Equal(kind == "attention" ? "error" : null, row.Attention);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("process")]
    [InlineData("missing")]
    [InlineData("identity")]
    [InlineData("held")]
    public async Task Changing_or_missing_native_records_invalidate_the_whole_read(string change)
    {
        await using var source = new Source();
        source.OnRead = () =>
        {
            if (change == "revision") { source.Revision++; }
            if (change == "process") { source.Bound = Process with { StartedAt = Now }; }
            if (change == "missing") { source.Current = null; }
            if (change == "identity") { source.Current = Idle with { Id = Guid.Empty.ToString() }; }
            if (change == "held") { source.Held = new("fixture", [AgentKind.Copilot]); }
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(source));
    }

    [Fact]
    public async Task A_slow_refresh_does_not_restamp_old_evidence_as_fresh()
    {
        var clock = new FakeTimeProvider(Now);
        await using var source = new Source { Refresh = () => clock.Advance(TimeSpan.FromMinutes(2)) };
        var result = await Read(source, clock: clock);
        Assert.False(SessionReaperPolicy.Fresh(result.Snapshot.At, clock.GetUtcNow()));
        Assert.False(SessionReaperPolicy.Fresh(Assert.Single(result.Snapshot.Sessions).At, clock.GetUtcNow()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_idle_session_losing_its_transcript_does_not_receive_fresh_quiescence(bool unreadable)
    {
        using var fixture = new Fixture();
        var path = fixture.CopilotSession(Idle.Id, 123);
        fixture.Processes.Run(AgentKind.Copilot, 123);
        Fixture.Append(path, Copilot.User("done", 1), Copilot.TurnEnd(2));
        await using var native = fixture.Source();
        await native.RefreshAsync();
        var source = new Source { Native = native };
        var before = Assert.Single((await Read(source)).Snapshot.Sessions);
        Assert.Equal(0, before.RunningTools);
        Assert.False(before.AskingQuestion);

        File.Delete(path);
        if (unreadable) { Directory.CreateDirectory(path); }
        await native.RefreshAsync();
        Assert.Null(native.Held);
        var after = Assert.Single((await Read(source)).Snapshot.Sessions);
        Assert.Null(after.RunningTools);
        Assert.Null(after.AskingQuestion);
        if (unreadable) { Directory.Delete(path); }
        Fixture.Append(path, Copilot.User("done", 1), Copilot.TurnEnd(2));
        await native.RefreshAsync();
        var recovered = Assert.Single((await Read(source)).Snapshot.Sessions);
        Assert.Equal(0, recovered.RunningTools);
        Assert.False(recovered.AskingQuestion);
    }

    [Fact]
    public async Task A_windowed_cold_read_stays_unknown_until_a_complete_restart()
    {
        using var fixture = new Fixture();
        var path = fixture.CopilotSession(Idle.Id, 123);
        fixture.Processes.Run(AgentKind.Copilot, 123);
        Fixture.Append(path, Copilot.User("go", 1),
            Copilot.ToolStart("ask", "ask_user", new { message = "Which?",
                requestedSchema = new { properties = new { choice = new { type = "string" } } } }, 2));
        Fixture.Append(path, [.. Enumerable.Range(0, 20).Select(i =>
            Copilot.Event("fixture.padding", new { text = new string('x', 256) }, 3 + i))]);
        Fixture.Append(path, Copilot.TurnEnd(30));
        await using var native = fixture.Source(tailBytes: 1024);
        var source = new Source { Native = native };

        await native.RefreshAsync();
        Assert.Null(native.GetForStop(Idle.Id)!.Question);
        await Unknown();
        await native.RefreshAsync();
        await Unknown();
        Fixture.Append(path, Copilot.TurnEnd(31));
        await native.RefreshAsync();
        await Unknown();

        File.WriteAllText(path, Copilot.User("done", 40) + "\n" + Copilot.TurnEnd(41) + "\n");
        await native.RefreshAsync();
        var recovered = Assert.Single((await Read(source)).Snapshot.Sessions);
        Assert.Equal(0, recovered.RunningTools);
        Assert.False(recovered.AskingQuestion);

        async Task Unknown()
        {
            Assert.True(Assert.Single(native.CaptureStopSafety()!.Sessions).TranscriptRead);
            var row = Assert.Single((await Read(source)).Snapshot.Sessions);
            Assert.Null(row.RunningTools);
            Assert.Null(row.AskingQuestion);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_over_budget_cold_read_cannot_prove_absent_work_even_when_unchanged(bool question)
    {
        using var fixture = new Fixture();
        var path = fixture.CopilotSession(Idle.Id, 123);
        fixture.Processes.Run(AgentKind.Copilot, 123);
        Fixture.Append(path, Copilot.User("go", 1),
            question
                ? Copilot.ToolStart("ask", "ask_user", new { message = "Which?",
                    requestedSchema = new { properties = new { choice = new { type = "string" } } } }, 2)
                : Copilot.ToolResult("shell", "<command started in background with shellId: unfinished>", 2));
        Fixture.Append(path, [.. Enumerable.Range(0, 20).Select(i =>
            Copilot.Event("fixture.padding", new { text = new string('x', 256) }, 3 + i))]);
        Fixture.Append(path, Copilot.TurnEnd(30));
        await using var native = fixture.Source(tailBytes: 1024, maxSkim: 0);
        var source = new Source { Native = native };

        await native.RefreshAsync();
        var cold = Assert.Single((await Read(source)).Snapshot.Sessions);
        await native.RefreshAsync();
        var unchanged = Assert.Single((await Read(source)).Snapshot.Sessions);
        Fixture.Append(path, Copilot.TurnEnd(31));
        await native.RefreshAsync();
        var appended = Assert.Single((await Read(source)).Snapshot.Sessions);

        Assert.All(new[] { cold, unchanged, appended }, row =>
        {
            Assert.Null(row.RunningTools);
            Assert.Null(row.AskingQuestion);
        });
    }

    [Fact]
    public async Task An_in_progress_native_update_invalidates_the_whole_acquisition()
    {
        using var fixture = new Fixture();
        var path = fixture.CopilotSession(Idle.Id, 123);
        fixture.Processes.Run(AgentKind.Copilot, 123);
        Fixture.Append(path, Copilot.User("done", 1), Copilot.TurnEnd(2));
        await using var native = fixture.Source();
        await native.RefreshAsync();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        fixture.Processes.Queried = agent =>
        {
            if (agent != AgentKind.Copilot) { return; }
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) { throw new TimeoutException(); }
        };
        var update = Task.Run(() => native.RefreshAsync());
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            await Assert.ThrowsAsync<InvalidDataException>(() => Read(new Source { Native = native }));
        }
        finally
        {
            release.Set();
            await update.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task A_process_only_change_to_an_earlier_row_invalidates_the_whole_acquisition()
    {
        await using var source = new Source { Second = Idle with { Id = Guid.Empty.ToString() } };
        source.OnSecondRead = () => source.Bound = Process with { StartedAt = Now.AddHours(-1) };
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(source));
        Assert.Equal(0, source.Revision);
    }

    [Fact]
    public async Task Native_process_only_changes_advance_safety_generation_without_a_presentation_revision()
    {
        using var fixture = new Fixture();
        var path = fixture.CopilotSession(Idle.Id, 123);
        fixture.Processes.Run(AgentKind.Copilot, 123);
        Fixture.Append(path, Copilot.User("done", 1), Copilot.TurnEnd(2));
        await using var native = fixture.Source();
        await native.RefreshAsync();
        var before = Assert.IsType<SessionStopSafetySnapshot>(native.CaptureStopSafety());
        var revision = native.Revision;
        fixture.Processes.Run(AgentKind.Copilot, 123, startedAt: Fixture.T0.AddMinutes(-30));
        await native.RefreshAsync();
        var after = Assert.IsType<SessionStopSafetySnapshot>(native.CaptureStopSafety());
        Assert.Equal(revision, native.Revision);
        Assert.NotEqual(before.Generation, after.Generation);
        Assert.NotEqual(Assert.Single(before.Sessions).Process, Assert.Single(after.Sessions).Process);
    }

    [Fact]
    public async Task Reaper_settings_reach_the_unresponsive_producer_through_native_acquisition()
    {
        using var fixture = new Fixture();
        var clock = new FakeTimeProvider(Now);
        var stalled = Now.AddMinutes(-11);
        await using var source = new Source { Current = Idle with
        {
            Status = SessionStatus.Working, StatusSince = stalled, AnsweredAt = stalled, LastActivityAt = stalled,
        } };
        var credentials = new AgentCredentials(fixture.Root, "fixture", clock, rootAlive: (_, _) => true);
        _ = credentials.Mint(Idle.Id, Guid.NewGuid().ToString(), Process.Id, Process.StartedAt!.Value, AgentProtocol.ScopeRead);
        var health = new SessionHealthNativeEvidence("fixture", credentials);
        var config = new SessionReaperSettings { StalePolicy = true, UnresponsiveEvidence = true };
        _ = await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health, config);
        clock.Advance(TimeSpan.FromMinutes(1));
        var result = await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health, config);
        Assert.True(Assert.Single(result.Health!).Observation!.BoundedProbeExhausted);
    }

    static (SessionHealthNativeEvidence Health, Source Source, FakeTimeProvider Clock) Stalled(Fixture fixture)
    {
        var clock = new FakeTimeProvider(Now);
        var stalled = Now.AddMinutes(-11);
        var source = new Source { Current = Idle with
        {
            Status = SessionStatus.Working, StatusSince = stalled, AnsweredAt = stalled, LastActivityAt = stalled,
        } };
        var credentials = new AgentCredentials(fixture.Root, "fixture", clock, rootAlive: (_, _) => true);
        _ = credentials.Mint(Idle.Id, Guid.NewGuid().ToString(), Process.Id, Process.StartedAt!.Value, AgentProtocol.ScopeRead);
        return (new SessionHealthNativeEvidence("fixture", credentials), source, clock);
    }

    static readonly SessionReaperSettings Watching = new() { StalePolicy = true, UnresponsiveEvidence = true };

    [Fact]
    public async Task A_rejected_acquisition_is_not_the_first_observation_of_a_stall()
    {
        using var fixture = new Fixture();
        var (health, source, clock) = Stalled(fixture);
        await using var _ = source;
        var reads = 0;
        // The final discovery check sees a new revision, after every row was read.
        source.OnRevision = r => ++reads >= 3 ? r + 1 : r;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health, Watching));
        source.OnRevision = null;
        clock.Advance(TimeSpan.FromMinutes(1));
        var first = await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health, Watching);
        Assert.False(Assert.Single(first.Health!).Observation!.BoundedProbeExhausted);
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health, Watching);
        Assert.True(Assert.Single(second.Health!).Observation!.BoundedProbeExhausted);
    }

    [Fact]
    public async Task Unresponsive_is_accepted_on_the_reconfirming_pass_when_the_source_revision_is_unchanged()
    {
        using var fixture = new Fixture();
        var (health, source, clock) = Stalled(fixture);
        await using var _ = source;
        var fact = Assert.Single((await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health, Watching)).Health!);
        var state = SessionHealthState.Reduce(fact.Identity, null, fact.Observation, clock);
        Assert.Equal(SessionHealthKind.Working, state.Kind);
        clock.Advance(TimeSpan.FromMinutes(1));
        fact = Assert.Single((await SessionReaperNativeEvidence.ReadAsync("fixture", source, clock, CancellationToken.None, health, Watching)).Health!);
        Assert.Equal(SessionHealthKind.Unresponsive, SessionHealthState.Reduce(fact.Identity, state, fact.Observation, clock).Kind);
    }

    sealed class Source : ISessionSource
    {
        public SessionSource? Native { get; init; }
        long revision;
        public Func<long, long>? OnRevision { get; set; }
        public long Revision { get => OnRevision?.Invoke(revision) ?? revision; set => revision = value; }
        long generation;
        Session? current = Idle;
        SessionProcess? bound = Process;
        public Session? Current { get => current; set { current = value; generation++; } }
        public SessionProcess? Bound { get => bound; set { bound = value; generation++; } }
        public DiscoveryHeld? Held { get; set; }
        public Action? Refresh { get; init; }
        public Action? OnRead { get; set; }
        public Session? Second { get; init; }
        public Action? OnSecondRead { get; set; }
        public long? StopSafetyGeneration => Native is not null ? Native.StopSafetyGeneration : generation;
        public SessionStopSafetySnapshot? CaptureStopSafety()
        {
            if (Native is not null) { return Native.CaptureStopSafety(); }
            var before = generation;
            var rows = new List<SessionStopSafety>();
            foreach (var listed in Snapshot())
            {
                var session = GetForStop(listed.Id);
                if (session is null || session.Id != listed.Id) { throw new InvalidDataException(); }
                rows.Add(new(session, ProcessOf(listed.Id), true, true));
            }
            return new(before, Held, rows);
        }
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() => Native?.Snapshot() ?? (Second is { } second ? [Idle, second] : [Idle]);
        public Session? GetForStop(string id)
        {
            if (Native is not null) { return Native.GetForStop(id); }
            if (id == Second?.Id)
            {
                var secondRead = OnSecondRead; OnSecondRead = null; secondRead?.Invoke();
                return Second;
            }
            var current = Current;
            var change = OnRead; OnRead = null; change?.Invoke();
            return current;
        }
        public SessionProcess? ProcessOf(string id) => Native is not null ? Native.ProcessOf(id) : id == Second?.Id ? Process : Bound;
        public Task RefreshAsync(CancellationToken cancellationToken = default)
        { Refresh?.Invoke(); return Task.CompletedTask; }
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public Session? Get(string id) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task StartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
