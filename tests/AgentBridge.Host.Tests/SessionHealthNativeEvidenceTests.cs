using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Reaping;
using AgentBridge.Host.Supervision;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionHealthNativeEvidenceTests : IDisposable
{
    readonly Fixture fixture = new();
    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-12-09T12:00:00Z"));
    readonly AgentCredentials credentials;
    readonly SessionHealthNativeEvidence producer;
    readonly Guid launch = Guid.NewGuid();
    bool alive = true;
    static readonly SessionProcess Process = new(42, DateTimeOffset.Parse("2026-12-09T11:00:00Z"));
    static Session Idle => new()
    {
        Id = "12345678-1234-1234-1234-123456789abc", Agent = AgentKind.Copilot,
        Status = SessionStatus.Idle, StatusSince = Process.StartedAt!.Value,
        UpdatedAt = Process.StartedAt.Value, Activity = new(),
    };

    public SessionHealthNativeEvidenceTests()
    {
        credentials = new(fixture.Root, "fixture", clock, rootAlive: (_, _) => alive);
        _ = credentials.Mint(Idle.Id, launch.ToString(), Process.Id, Process.StartedAt!.Value, AgentProtocol.ScopeRead);
        producer = new("fixture", credentials);
    }

    SessionHealthState Read(Session? session = null, SessionProcess? process = null, bool complete = true,
        DateTimeOffset? at = null)
    {
        var pass = producer.Capture();
        var fact = pass.Read(new(session ?? Idle, process ?? Process, true, complete), at ?? clock.GetUtcNow());
        pass.Commit();
        return SessionHealthState.Reduce(fact.Identity, null, fact.Observation, clock);
    }

    [Fact]
    public void Native_health_is_bound_to_the_recorded_launch_and_exact_process_without_granting_actions()
    {
        var first = Read();
        clock.Advance(TimeSpan.FromSeconds(30));
        var fact = producer.Capture().Read(new(Idle, Process, true, true), clock.GetUtcNow());
        var second = SessionHealthState.Reduce(fact.Identity, first, fact.Observation, clock);
        Assert.Equal(first.Identity, second.Identity);
        Assert.Equal(launch, first.Identity.Launch);
        Assert.NotEqual(Guid.Empty, first.Identity.HostRun);
        Assert.Equal(SessionHealthKind.Idle, first.Kind);
        Assert.Equal(SessionHealthEvidence.Current, first.Evidence);
        Assert.Equal(TimeSpan.FromSeconds(30), second.Age);
        Assert.Equal(1, credentials.Count);
    }

    [Theory]
    [InlineData(null, "Idle", AgentFailureCause.Unknown)]
    [InlineData("No response was returned. Send your message again to retry.", "AgentError", AgentFailureCause.EmptyResponse)]
    [InlineData("session event delivery failed: session host did not acknowledge the event", "AgentError", AgentFailureCause.HostWedge)]
    public async Task Transcript_episodes_classify_errors_and_restart_age_when_native_boundaries_change_during_reduction_delay(
        string? message, string expected, AgentFailureCause cause)
    {
        fixture.Time.SetUtcNow(clock.GetUtcNow());
        fixture.Processes.Run(AgentKind.Copilot, Process.Id, startedAt: Process.StartedAt);
        var path = fixture.CopilotSession(Idle.Id, Process.Id, lockWrite: Process.StartedAt);
        var t = (int)(clock.GetUtcNow() - Fixture.T0).TotalSeconds;
        string End(int at) => message is null ? Copilot.TurnEnd(at)
            : Copilot.Event("session.error", new { errorType = "query", message }, at);
        Fixture.Append(path, Copilot.User("fixture", t - 3), Copilot.TurnStart(t - 2), End(t - 1));
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var row = Assert.Single(source.CaptureStopSafety()!.Sessions);
        Assert.Equal(Fixture.T0.AddSeconds(t - 1), row.LastEventAt);
        var fact = producer.Capture().Read(row, clock.GetUtcNow());
        clock.Advance(TimeSpan.FromSeconds(30));
        var first = SessionHealthState.Reduce(fact.Identity, null, fact.Observation, clock);
        Assert.Equal(expected, first.Kind?.ToString());
        if (message is not null) Assert.Equal(cause, fact.Observation!.Error!.Cause);
        Fixture.Append(path, message is null
            ? [Copilot.User("next", t + 10), Copilot.TurnStart(t + 11), End(t + 20)]
            : [End(t + 20)]);
        clock.Advance(TimeSpan.FromMinutes(1));
        fixture.Time.SetUtcNow(clock.GetUtcNow());
        await source.RefreshAsync();
        row = Assert.Single(source.CaptureStopSafety()!.Sessions);
        fact = producer.Capture().Read(row, clock.GetUtcNow());
        var second = SessionHealthState.Reduce(fact.Identity, first, fact.Observation, clock);
        Assert.Equal(expected, second.Kind?.ToString());
        Assert.Equal(TimeSpan.Zero, second.Age);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("adopted")]
    [InlineData("dead")]
    [InlineData("pid")]
    [InlineData("start")]
    [InlineData("transcript")]
    [InlineData("historical-idle")]
    [InlineData("agent")]
    [InlineData("missing")]
    [InlineData("unbound")]
    [InlineData("zero-launch")]
    [InlineData("future-issue")]
    public void Missing_launch_or_native_evidence_is_unknown_never_fabricated_idle(string missing)
    {
        if (missing == "expired") clock.Advance(TimeSpan.FromDays(8));
        if (missing == "revoked") credentials.Revoke(Idle.Id, "fixture");
        if (missing == "adopted")
            _ = credentials.Mint(Idle.Id, AgentCredentials.AdoptedLaunch, Process.Id, Process.StartedAt!.Value, AgentProtocol.ScopeRead);
        if (missing == "dead") alive = false;
        if (missing == "unbound")
            _ = credentials.Prepare(Idle.Id, launch.ToString());
        if (missing == "zero-launch")
            _ = credentials.Mint(Idle.Id, Guid.Empty.ToString(), Process.Id, Process.StartedAt!.Value, AgentProtocol.ScopeRead);
        var process = missing switch
        {
            "pid" => Process with { Id = 43 },
            "start" => Process with { StartedAt = Process.StartedAt!.Value.AddMilliseconds(1) },
            _ => Process,
        };
        var session = missing switch
        {
            "historical-idle" => Idle with { StatusSince = Process.StartedAt!.Value.AddTicks(-1) },
            "agent" => Idle with { Agent = AgentKind.Unknown },
            "missing" => Idle with { Id = Guid.NewGuid().ToString() },
            _ => Idle,
        };
        var health = Read(session,
            process, complete: missing != "transcript",
            at: missing == "future-issue" ? clock.GetUtcNow().AddMinutes(-1) : null);
        Assert.Equal(SessionHealthEvidence.Unknown, health.Evidence);
        Assert.Null(health.Kind);
        Assert.Null(health.Age);
    }

    [Theory]
    [InlineData("question", "WaitingOnQuestion")]
    [InlineData("working", "Working")]
    [InlineData("error", "AgentError")]
    [InlineData("idle-error", "AgentError")]
    [InlineData("background", "Working")]
    public void Structured_current_work_questions_and_errors_override_the_idle_display(string kind, string expected)
    {
        var session = kind switch
        {
            "question" => Idle with { Question = new() { Id = "ask", Kind = QuestionKind.Form, Message = "fixture", AskedAt = clock.GetUtcNow() } },
            "working" => Idle with { Status = SessionStatus.Working },
            "error" or "idle-error" => Idle with { Status = kind == "error" ? SessionStatus.Errored : SessionStatus.Idle,
                Attention = new() { Kind = AttentionKind.Error,
                Since = clock.GetUtcNow(), Failure = new(AgentFailureCause.EmptyResponse) } },
            _ => Idle with { BackgroundUnaged = new() { Shells = 1 } },
        };
        Assert.Equal(expected, Read(session).Kind?.ToString());
    }

    [Fact]
    public void A_display_watchdog_or_ending_label_is_not_probe_exhaustion_or_verified_exit()
    {
        Assert.Null(Read(Idle with { Attention = new() { Kind = AttentionKind.NotResponding, Since = clock.GetUtcNow() } }).Kind);
        Assert.Null(Read(Idle with { Status = SessionStatus.Ending }).Kind);
        Assert.Null(Read(Idle with { Status = SessionStatus.Errored }).Kind);
    }

    [Fact]
    public void An_unreadable_launch_store_cannot_attest_native_idle()
    {
        File.WriteAllText(Path.Combine(fixture.Root, AgentCredentials.FileName), "{bad-json");
        var unreadable = new AgentCredentials(fixture.Root, "fixture", clock, rootAlive: (_, _) => true);
        Assert.NotNull(unreadable.Problem);
        var fact = new SessionHealthNativeEvidence("fixture", unreadable)
            .Capture().Read(new(Idle, Process, true, true), clock.GetUtcNow());
        Assert.Equal(Guid.Empty, fact.Identity.Launch);
        Assert.Null(fact.Observation);
    }

    [Fact]
    public void Revocation_after_the_process_probe_invalidates_the_captured_launch()
    {
        var read = producer.Capture();
        credentials.Revoke(Idle.Id, "fixture");
        var fact = read.Read(new(Idle, Process, true, true), clock.GetUtcNow());
        Assert.Null(fact.Observation);
        Assert.Equal(Guid.Empty, fact.Identity.Launch);
    }

    static readonly SessionReaperSettings Watching = new() { StalePolicy = true, UnresponsiveEvidence = true };
    Session Stalled(TimeSpan quiet) => Idle with
    {
        Status = SessionStatus.Working, StatusSince = clock.GetUtcNow() - quiet,
        AnsweredAt = clock.GetUtcNow() - quiet, LastActivityAt = clock.GetUtcNow() - quiet,
    };
    SessionReaperHealthFact Probe(Session session, SessionProcess? process = null, SessionReaperSettings? config = null,
        SessionHealthNativeEvidence? from = null, DateTimeOffset? evented = null)
    {
        var pass = (from ?? producer).Capture(config ?? Watching);
        var fact = pass.Read(new(session, process ?? Process, true, true, evented), clock.GetUtcNow());
        pass.Commit();
        return fact;
    }

    [Fact]
    public void A_working_session_with_no_transcript_progress_reconfirmed_on_the_next_cycle_is_unresponsive()
    {
        var session = Stalled(TimeSpan.FromMinutes(11));
        var first = Probe(session).Observation!;
        Assert.False(first.BoundedProbeExhausted);
        Assert.True(first.Working);
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = Probe(session);
        Assert.True(second.Observation!.BoundedProbeExhausted);
        Assert.False(second.Observation.Working);
        // The stall is named by the transcript's own time, so a restart or a later cycle names the same episode.
        Assert.Equal(session.AnsweredAt, second.Observation.Since);
        Assert.Equal(SessionHealthKind.Unresponsive, SessionHealthState.Reduce(second.Identity, null, second.Observation, clock).Kind);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(Probe(session).Observation!.BoundedProbeExhausted);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("stale-off")]
    [InlineData("fresh")]
    [InlineData("longer-quiet")]
    [InlineData("tool")]
    [InlineData("question")]
    [InlineData("error")]
    [InlineData("no-answer")]
    [InlineData("no-activity")]
    [InlineData("answered")]
    [InlineData("activity")]
    [InlineData("late-reconfirm")]
    [InlineData("single-read")]
    [InlineData("idle")]
    public void Unresponsive_needs_the_switch_a_quiet_working_turn_and_an_unchanged_reconfirmation(string missing)
    {
        var config = missing switch
        {
            "off" => Watching with { UnresponsiveEvidence = false },
            "stale-off" => Watching with { StalePolicy = false },
            "longer-quiet" => Watching with { UnresponsiveQuietMinutes = 30 },
            _ => Watching,
        };
        var session = Stalled(missing == "fresh" ? TimeSpan.FromMinutes(9) : TimeSpan.FromMinutes(11)) switch
        {
            var s when missing == "tool" => s with { Activity = new() { CurrentTool = new() { Id = "t1", Name = "powershell", Status = ToolStatus.Running, StartedAt = clock.GetUtcNow() } } },
            var s when missing == "question" => s with { Question = new() { Id = "ask", Kind = QuestionKind.Form, Message = "fixture", AskedAt = clock.GetUtcNow() } },
            var s when missing == "error" => s with { Attention = new() { Kind = AttentionKind.Error, Since = clock.GetUtcNow(), Failure = new(AgentFailureCause.EmptyResponse) } },
            var s when missing == "no-answer" => s with { AnsweredAt = null },
            var s when missing == "no-activity" => s with { LastActivityAt = null },
            var s when missing == "idle" => s with { Status = SessionStatus.Idle },
            var s => s,
        };
        if (missing != "single-read") Probe(session, config: config);
        clock.Advance(missing == "late-reconfirm" ? TimeSpan.FromMinutes(21) : TimeSpan.FromMinutes(1));
        session = missing switch
        {
            "answered" => session with { AnsweredAt = session.AnsweredAt!.Value.AddSeconds(1) },
            "activity" => session with { LastActivityAt = session.LastActivityAt!.Value.AddSeconds(1) },
            _ => session,
        };
        Assert.False(Probe(session, config: config).Observation?.BoundedProbeExhausted ?? false);
    }

    [Fact]
    public void Model_and_hook_records_after_the_last_activity_keep_a_working_turn_from_reading_as_unresponsive()
    {
        var session = Stalled(TimeSpan.FromMinutes(11));
        var evented = clock.GetUtcNow() - TimeSpan.FromMinutes(2);
        Assert.False(Probe(session, evented: evented).Observation!.BoundedProbeExhausted);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(Probe(session, evented: evented).Observation!.BoundedProbeExhausted);
    }

    [Theory]
    [InlineData("reused-pid")]
    [InlineData("new-pid")]
    public void A_different_process_needs_its_own_reconfirmation(string change)
    {
        var session = Stalled(TimeSpan.FromMinutes(11));
        Probe(session);
        var reused = change == "new-pid" ? Process with { Id = 43 } : Process with { StartedAt = Process.StartedAt!.Value.AddMinutes(5) };
        _ = credentials.Mint(Idle.Id, Guid.NewGuid().ToString(), reused.Id, reused.StartedAt!.Value, AgentProtocol.ScopeRead);
        clock.Advance(TimeSpan.FromMinutes(1));
        var first = Probe(session, reused);
        Assert.NotNull(first.Observation);
        Assert.False(first.Observation.BoundedProbeExhausted);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(Probe(session, reused).Observation!.BoundedProbeExhausted);
    }

    [Fact]
    public void A_restarted_host_reconfirms_before_marking_and_names_the_same_stall()
    {
        var session = Stalled(TimeSpan.FromMinutes(11));
        Probe(session);
        clock.Advance(TimeSpan.FromMinutes(1));
        var before = Probe(session).Observation!;
        var restarted = new SessionHealthNativeEvidence("fixture", credentials);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(Probe(session, from: restarted).Observation!.BoundedProbeExhausted);
        clock.Advance(TimeSpan.FromMinutes(1));
        var after = Probe(session, from: restarted).Observation!;
        Assert.True(after.BoundedProbeExhausted);
        Assert.Equal(before.Since, after.Since);
    }

    public void Dispose() => fixture.Dispose();
}
