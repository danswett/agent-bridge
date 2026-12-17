using AgentBridge.Host.Core;
using AgentBridge.Host.Supervision;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionHealthStateTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T08:00:00Z");
    static readonly SessionHealthIdentity Target = new("fixture", Guid.NewGuid(),
        "12345678-1234-1234-1234-123456789abc", Guid.NewGuid(), new(42, Now.AddHours(-1)));
    static readonly Guid Source = Guid.NewGuid();
    static SessionHealthObservation Fact(int revision = 1, DateTimeOffset? at = null) =>
        new(Target, Source, revision, revision, at ?? Now, (at ?? Now).AddMinutes(1)) { Complete = true };
    static SessionHealthState Reduce(SessionHealthObservation? fact, SessionHealthState? prior = null,
        DateTimeOffset? now = null, SessionHealthIdentity? target = null) =>
        SessionHealthState.Reduce(target ?? Target, prior, fact, new FakeTimeProvider(now ?? Now));
    static SessionHealthState Idle => Reduce(Fact() with { VerifiedIdle = true });

    [Fact]
    public void Repeated_state_retains_age_and_only_a_real_transition_restarts_it()
    {
        var first = Idle;
        var later = Now.AddSeconds(20);
        var repeated = Reduce(Fact(2, later) with { VerifiedIdle = true }, first, later);
        Assert.Equal(Now, repeated.EnteredAt);
        Assert.Equal(TimeSpan.FromSeconds(20), repeated.Age);
        var working = Reduce(Fact(3, later) with { Working = true }, repeated, later);
        Assert.Equal(later, working.EnteredAt);
        Assert.Equal(TimeSpan.Zero, working.Age);
        Assert.Equal(SessionHealthKind.Working, working.Kind);
    }

    [Theory]
    [InlineData("working", "Working")]
    [InlineData("background", "Working")]
    [InlineData("question", "WaitingOnQuestion")]
    [InlineData("error", "AgentError")]
    [InlineData("probe", "Unresponsive")]
    [InlineData("exit", "Ended")]
    public void Positive_native_facts_not_an_idle_display_determine_state(string positive, string kind)
    {
        var fact = Positive(positive, Fact(2));
        var state = Reduce(fact, Idle);
        Assert.Equal(kind, state.Kind.ToString());
        Assert.Equal(SessionHealthEvidence.Current, state.Evidence);
        if (positive == "error") Assert.Equal(AgentFailureCause.HostWedge, fact.Error!.Cause);
    }

    static SessionHealthObservation Positive(string name, SessionHealthObservation fact) => name switch
    {
        "working" => fact with { Working = true },
        "background" => fact with { BackgroundWork = true },
        "question" => fact with { Question = true },
        "error" => fact with { Error = new(AgentFailureCause.HostWedge) },
        "probe" => fact with { BoundedProbeExhausted = true },
        _ => fact with { ExitedAndQuiescent = true },
    };

    [Theory]
    [InlineData("missing")]
    [InlineData("incomplete")]
    [InlineData("held")]
    [InlineData("gap")]
    [InlineData("revision")]
    [InlineData("older")]
    [InlineData("future")]
    [InlineData("future-episode")]
    [InlineData("interval")]
    [InlineData("absent")]
    public void Unknown_evidence_preserves_a_question_and_never_resolves_it(string condition)
    {
        var prior = Reduce(Fact() with { Question = true });
        var fact = Fact(2) with { VerifiedIdle = true };
        SessionHealthObservation? invalid = condition switch
        {
            "missing" => null,
            "incomplete" => fact with { Complete = false },
            "held" => fact with { Held = true },
            "gap" => fact with { Gap = true },
            "revision" => fact with { CompletedRevision = 3 },
            "older" => fact with { Revision = 0, CompletedRevision = 0 },
            "future" => fact with { At = Now.AddSeconds(1) },
            "future-episode" => fact with { Since = Now.AddSeconds(1) },
            "interval" => fact with { ValidUntil = Now.AddSeconds(-1) },
            _ => fact with { VerifiedIdle = false },
        };
        var state = Reduce(invalid, prior);
        Assert.Equal(prior.Kind, state.Kind);
        Assert.Equal(prior.EnteredAt, state.EnteredAt);
        Assert.Equal(prior.LastVerifiedAt, state.LastVerifiedAt);
        Assert.Equal(SessionHealthEvidence.Unknown, state.Evidence);
        Assert.Null(state.Age);
    }

    [Fact]
    public void Initial_missing_or_incomplete_facts_have_no_effective_state()
    {
        foreach (var fact in new SessionHealthObservation?[] { null, Fact(), Fact() with { Complete = false } })
        {
            var state = Reduce(fact);
            Assert.Null(state.Kind);
            Assert.Null(state.EnteredAt);
            Assert.Equal(SessionHealthEvidence.Unknown, state.Evidence);
        }
        var stale = Reduce(Fact() with { VerifiedIdle = true }, now: Now.AddMinutes(2));
        Assert.Null(stale.Kind);
        Assert.Equal(SessionHealthEvidence.Stale, stale.Evidence);
        Assert.Null(stale.LastVerifiedAt);
    }

    [Theory]
    [InlineData("working")]
    [InlineData("background")]
    [InlineData("question")]
    [InlineData("error")]
    [InlineData("probe")]
    [InlineData("exit")]
    public void Simultaneous_positive_states_are_unknown_not_a_precedence_rule(string positive)
    {
        var state = Reduce(Positive(positive, Fact(2) with { VerifiedIdle = true }), Idle);
        Assert.Equal(SessionHealthKind.Idle, state.Kind);
        Assert.Equal(SessionHealthEvidence.Unknown, state.Evidence);
        Assert.Null(Reduce(Positive(positive, Fact() with { VerifiedIdle = true })).Kind);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("host")]
    [InlineData("session")]
    [InlineData("launch")]
    [InlineData("pid")]
    [InlineData("start")]
    public void Old_identity_or_reused_pid_exit_cannot_end_the_target_or_import_its_age(string part)
    {
        var other = part switch
        {
            "profile" => Target with { Profile = "other" },
            "host" => Target with { HostRun = Guid.NewGuid() },
            "session" => Target with { Session = Guid.NewGuid().ToString() },
            "launch" => Target with { Launch = Guid.NewGuid() },
            "pid" => Target with { Process = Target.Process with { Id = 43 } },
            _ => Target with { Process = Target.Process with { StartedAt = Now } },
        };
        var state = Reduce(Fact(2) with { Identity = other, ExitedAndQuiescent = true }, Idle);
        Assert.Equal(SessionHealthKind.Idle, state.Kind);
        Assert.Equal(SessionHealthEvidence.Unknown, state.Evidence);
        var changed = Reduce(Fact(), Idle, target: other);
        Assert.Null(changed.Kind);
        Assert.Null(changed.EnteredAt);
        Assert.Null(changed.LastVerifiedAt);
        var rebound = Reduce(Fact() with { Identity = other, VerifiedIdle = true }, Idle, target: other);
        Assert.Null(rebound.Kind);
        Assert.Equal(SessionHealthEvidence.Unknown, rebound.Evidence);
    }

    [Fact]
    public void Source_restart_and_clock_rollback_invalidate_age_without_certifying_freshness()
    {
        var changed = Fact(2) with { SourceRun = Guid.NewGuid(), VerifiedIdle = true };
        var restart = Reduce(changed, Idle);
        Assert.Equal(SessionHealthKind.Idle, restart.Kind);
        Assert.Null(restart.EnteredAt);
        Assert.Null(restart.LastVerifiedAt);
        Assert.Equal(SessionHealthEvidence.Unknown, restart.Evidence);
        Assert.Null(Reduce(changed with { Revision = 3, CompletedRevision = 3 }, restart).Age);
        var rollback = Reduce(Fact(2) with { VerifiedIdle = true }, Idle, Now.AddSeconds(-1));
        Assert.Equal(SessionHealthEvidence.Unknown, rollback.Evidence);
        Assert.Null(rollback.EnteredAt);
        Assert.Null(Reduce(Fact(3) with { VerifiedIdle = true }, rollback).Age);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unusable_other_source_does_not_replace_the_verified_source_or_erase_its_age(bool expired)
    {
        var other = Fact(3) with { SourceRun = Guid.NewGuid(), VerifiedIdle = expired,
            ValidUntil = expired ? Now : Now.AddMinutes(1) };
        var state = Reduce(other, Idle, Now.AddSeconds(20));
        Assert.Equal(Source, state.SourceRun);
        Assert.Equal(Idle.EnteredAt, state.EnteredAt);
        Assert.Equal(Idle.LastVerifiedAt, state.LastVerifiedAt);
        Assert.NotEqual(SessionHealthEvidence.Current, state.Evidence);
        var recovered = Reduce(Fact(2, Now.AddSeconds(30)) with { VerifiedIdle = true },
            state, Now.AddSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), recovered.Age);
    }

    [Fact]
    public void Only_explicit_probe_exhaustion_marks_unresponsive_and_fresh_work_can_recover()
    {
        var unresponsive = Reduce(Fact() with { BoundedProbeExhausted = true });
        Assert.Equal(SessionHealthKind.Unresponsive, unresponsive.Kind);
        Assert.Equal(SessionHealthEvidence.Current, unresponsive.Evidence);
        var working = Reduce(Fact(2, Now.AddSeconds(10)) with { Working = true },
            unresponsive, Now.AddSeconds(10));
        Assert.Equal(SessionHealthKind.Working, working.Kind);
        Assert.Equal(Now.AddSeconds(10), working.EnteredAt);
    }

    [Fact]
    public void Verified_end_is_terminal_and_active_evidence_cannot_resurrect_it()
    {
        var ended = Reduce(Fact() with { ExitedAndQuiescent = true });
        var repeated = Reduce(Fact(2, Now.AddSeconds(10)) with { ExitedAndQuiescent = true },
            ended, Now.AddSeconds(10));
        Assert.Equal(ended.EnteredAt, repeated.EnteredAt);
        foreach (var positive in new[] { "working", "background", "question", "error", "probe" })
        {
            var contradiction = Reduce(Positive(positive, Fact(2)), ended);
            Assert.Equal(SessionHealthKind.Ended, contradiction.Kind);
            Assert.Equal(ended.EnteredAt, contradiction.EnteredAt);
            Assert.Equal(SessionHealthEvidence.Unknown, contradiction.Evidence);
        }
    }

    [Fact]
    public void Stale_and_ending_display_without_verified_exit_or_probe_preserve_last_state()
    {
        var state = Reduce(Fact(2) with { ExitedAndQuiescent = true }, Idle, Now.AddMinutes(2));
        Assert.Equal(SessionHealthKind.Idle, state.Kind);
        Assert.Equal(SessionHealthEvidence.Stale, state.Evidence);
        Assert.Equal(Idle.LastVerifiedAt, state.LastVerifiedAt);
        Assert.Null(state.Age);
        var unproved = Reduce(Fact(2), Idle);
        Assert.Equal(SessionHealthKind.Idle, unproved.Kind);
        Assert.Equal(SessionHealthEvidence.Unknown, unproved.Evidence);
    }

    [Theory]
    [InlineData("working", "question")]
    [InlineData("question", "error")]
    [InlineData("error", "exit")]
    public void Conflicting_active_facts_never_claim_a_current_state(string first, string second)
    {
        var state = Reduce(Positive(second, Positive(first, Fact())));
        Assert.Null(state.Kind);
        Assert.Equal(SessionHealthEvidence.Unknown, state.Evidence);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("host")]
    [InlineData("session")]
    [InlineData("launch")]
    [InlineData("pid")]
    [InlineData("start")]
    public void Incomplete_identity_cannot_certify_any_state(string part)
    {
        var target = part switch
        {
            "profile" => Target with { Profile = "" },
            "host" => Target with { HostRun = Guid.Empty },
            "session" => Target with { Session = "12345678" },
            "launch" => Target with { Launch = Guid.Empty },
            "pid" => Target with { Process = Target.Process with { Id = 0 } },
            _ => Target with { Process = Target.Process with { StartedAt = null } },
        };
        var state = Reduce(Fact() with { Identity = target, VerifiedIdle = true }, target: target);
        Assert.Null(state.Kind);
        Assert.Equal(SessionHealthEvidence.Unknown, state.Evidence);
    }
}
