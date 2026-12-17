using AgentBridge.Host;
using AgentBridge.Host.Core;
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
        var fact = producer.Capture()(new(session ?? Idle, process ?? Process, true, complete), 1, at ?? clock.GetUtcNow());
        return SessionHealthState.Reduce(fact.Identity, null, fact.Observation, clock);
    }

    [Fact]
    public void Native_health_is_bound_to_the_recorded_launch_and_exact_process_without_granting_actions()
    {
        var first = Read();
        clock.Advance(TimeSpan.FromSeconds(30));
        var fact = producer.Capture()(new(Idle, Process, true, true), 1, clock.GetUtcNow());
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
        var fact = producer.Capture()(row, source.Revision, clock.GetUtcNow());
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
        fact = producer.Capture()(row, source.Revision, clock.GetUtcNow());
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
            .Capture()(new(Idle, Process, true, true), 1, clock.GetUtcNow());
        Assert.Equal(Guid.Empty, fact.Identity.Launch);
        Assert.Null(fact.Observation);
    }

    [Fact]
    public void Revocation_after_the_process_probe_invalidates_the_captured_launch()
    {
        var read = producer.Capture();
        credentials.Revoke(Idle.Id, "fixture");
        var fact = read(new(Idle, Process, true, true), 1, clock.GetUtcNow());
        Assert.Null(fact.Observation);
        Assert.Equal(Guid.Empty, fact.Identity.Launch);
    }

    public void Dispose() => fixture.Dispose();
}
