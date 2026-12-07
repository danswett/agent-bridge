using AgentBridge.Host.Supervision;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class StaleSessionPolicyTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T08:00:00Z");
    static readonly SessionHealthIdentity Target = new("fixture", Guid.NewGuid(),
        "12345678-1234-1234-1234-123456789abc", Guid.NewGuid(), new(42, Now.AddHours(-1)));
    static readonly Guid Source = Guid.NewGuid();
    readonly FakeTimeProvider clock = new(Now);
    StaleSessionPolicy Policy => new(TimeSpan.FromMinutes(2), clock);
    SessionHealthObservation Fact(long revision = 1) =>
        new(Target, Source, revision, revision, clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1))
        { Complete = true };
    SessionHealthObservation Bad(bool exhausted = false, long revision = 1) => exhausted
        ? Fact(revision) with { BoundedProbeExhausted = true }
        : Fact(revision) with { Error = new(AgentFailureCause.HostWedge) };

    [Theory]
    [InlineData(false, "probe")]
    [InlineData(true, "lead-notice")]
    public void Fresh_bad_state_must_reach_its_own_age_before_planning(bool exhausted, string action)
    {
        var first = Policy.Evaluate(Target, null, Bad(exhausted));
        Assert.False(first.Marked);
        Assert.Equal("none", first.NextAction);
        clock.Advance(TimeSpan.FromSeconds(119));
        var young = Policy.Evaluate(Target, first.Health, Bad(exhausted, 2));
        Assert.Equal("none", young.NextAction);
        clock.Advance(TimeSpan.FromSeconds(1));
        var due = Policy.Evaluate(Target, young.Health, Bad(exhausted, 3));
        Assert.Equal(action, due.NextAction);
        Assert.Equal(exhausted, due.Marked);
        Assert.Equal(TimeSpan.FromMinutes(2), due.Health.Age);
        Assert.Equal(Now, due.Health.EnteredAt);
        Assert.Null(due.BlockedReason);
        Assert.Equal(due, Policy.Evaluate(Target, young.Health, Bad(exhausted, 3)));
        Assert.Equal(TimeSpan.Zero, first.Health.Age);
    }

    [Theory]
    [InlineData("working")]
    [InlineData("background")]
    [InlineData("idle")]
    [InlineData("question")]
    [InlineData("ended")]
    public void Other_canonical_states_never_plan_stale_actions(string kind)
    {
        SessionHealthObservation Positive(long revision)
        {
            var fact = Fact(revision);
            return kind switch
            {
                "working" => fact with { Working = true },
                "background" => fact with { BackgroundWork = true },
                "idle" => fact with { VerifiedIdle = true },
                "question" => fact with { Question = true },
                _ => fact with { ExitedAndQuiescent = true },
            };
        }
        var first = Policy.Evaluate(Target, null, Positive(1));
        clock.Advance(TimeSpan.FromHours(1));
        var result = Policy.Evaluate(Target, first.Health, Positive(2));
        Assert.Equal(SessionHealthEvidence.Current, result.Health.Evidence);
        Assert.Equal("none", result.NextAction);
        Assert.False(result.Marked);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("incomplete")]
    [InlineData("held")]
    [InlineData("gap")]
    [InlineData("revision")]
    [InlineData("older")]
    [InlineData("future")]
    [InlineData("expired")]
    [InlineData("working")]
    [InlineData("background")]
    [InlineData("question")]
    [InlineData("process")]
    public void Unknown_or_conflicting_mid_turn_evidence_never_marks_a_live_session(string problem)
    {
        var prior = Policy.Evaluate(Target, null, Bad(true)).Health;
        clock.Advance(TimeSpan.FromMinutes(3));
        var fact = Bad(true, 2);
        SessionHealthObservation? invalid = problem switch
        {
            "missing" => null,
            "incomplete" => fact with { Complete = false },
            "held" => fact with { Held = true },
            "gap" => fact with { Gap = true },
            "revision" => fact with { CompletedRevision = 3 },
            "older" => fact with { Revision = 0, CompletedRevision = 0 },
            "future" => fact with { At = clock.GetUtcNow().AddTicks(1) },
            "expired" => fact with { At = Now, ValidUntil = Now.AddMinutes(1) },
            "working" => fact with { Working = true },
            "background" => fact with { BackgroundWork = true },
            "question" => fact with { Question = true },
            _ => fact with { Identity = Target with { Process = new(42, Now) } },
        };
        var result = Policy.Evaluate(Target, prior, invalid);
        Assert.NotEqual(SessionHealthEvidence.Current, result.Health.Evidence);
        Assert.Equal(SessionHealthKind.Unresponsive, result.Health.Kind);
        Assert.Null(result.Health.Age);
        Assert.Equal("blocked", result.NextAction);
        Assert.NotNull(result.BlockedReason);
        Assert.False(result.Marked);
    }

    [Fact]
    public void Recovery_restarts_state_age_and_an_exhausted_probe_is_not_inferred_from_an_error()
    {
        var error = Policy.Evaluate(Target, null, Bad()).Health;
        clock.Advance(TimeSpan.FromMinutes(3));
        var due = Policy.Evaluate(Target, error, Bad(revision: 2));
        Assert.Equal("probe", due.NextAction);
        Assert.False(due.Marked);
        var working = Policy.Evaluate(Target, due.Health, Fact(3) with { Working = true });
        Assert.Equal("none", working.NextAction);
        var exhausted = Policy.Evaluate(Target, working.Health, Bad(true, 4));
        Assert.Equal(SessionHealthKind.Unresponsive, exhausted.Health.Kind);
        Assert.Equal(TimeSpan.Zero, exhausted.Health.Age);
        Assert.Equal("none", exhausted.NextAction);
    }

    [Theory]
    [InlineData("incarnation")]
    [InlineData("source")]
    [InlineData("rollback")]
    public void Changed_identity_source_or_clock_cannot_import_a_due_episode(string change)
    {
        var prior = Policy.Evaluate(Target, null, Bad(true)).Health;
        clock.Advance(TimeSpan.FromMinutes(3));
        var target = change == "incarnation" ? Target with { Launch = Guid.NewGuid() } : Target;
        var fact = Bad(true, 2) with { Identity = target };
        if (change == "source") fact = fact with { SourceRun = Guid.NewGuid() };
        var policy = change == "rollback"
            ? new StaleSessionPolicy(TimeSpan.FromMinutes(2), new FakeTimeProvider(Now.AddSeconds(-1))) : Policy;
        var result = policy.Evaluate(target, prior, fact);
        Assert.Equal("blocked", result.NextAction);
        Assert.False(result.Marked);
        Assert.Null(result.Health.Age);
        if (change == "source")
        {
            var repeated = policy.Evaluate(target, result.Health,
                fact with { Revision = 3, CompletedRevision = 3 });
            Assert.Equal(SessionHealthEvidence.Current, repeated.Health.Evidence);
            Assert.Null(repeated.Health.Age);
            Assert.Equal("blocked", repeated.NextAction);
            Assert.False(repeated.Marked);
        }
    }
}
