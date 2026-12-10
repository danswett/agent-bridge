using AgentBridge.Host.Supervision;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class StaleSessionDryRunPlannerTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T17:00:00Z");
    static readonly SessionHealthIdentity Target = new("fixture", Guid.NewGuid(),
        "12345678-1234-1234-1234-123456789abc", Guid.NewGuid(), new(42, Now.AddHours(-1)));
    static readonly Guid Source = Guid.NewGuid();
    readonly FakeTimeProvider clock = new(Now);
    StaleSessionDryRunPlanner Planner => new(TimeSpan.FromMinutes(1), clock);
    SessionHealthObservation Fact(long revision = 1) =>
        new(Target, Source, revision, revision, clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1))
        { Complete = true };
    SessionHealthObservation Bad(bool exhausted, long revision = 1) => exhausted
        ? Fact(revision) with { BoundedProbeExhausted = true }
        : Fact(revision) with { Error = new(AgentFailureCause.HostWedge) };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Default_off_does_not_evaluate_or_emit_a_due_plan(bool exhausted)
    {
        var previous = new StaleSessionPolicy(TimeSpan.FromMinutes(1), clock)
            .Evaluate(Target, null, Bad(exhausted)).Health;
        clock.Advance(TimeSpan.FromMinutes(2));
        var result = Planner.Plan(Target, previous, Bad(exhausted, 2));
        Assert.Null(result.Decision);
        Assert.Empty(result.Intents);
        Assert.Equal(Now, previous.EvaluatedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Enabled_planning_waits_for_the_canonical_state_age(bool exhausted)
    {
        var first = Planner.Plan(Target, null, Bad(exhausted), enabled: true);
        Assert.Empty(first.Intents);
        clock.Advance(TimeSpan.FromSeconds(59));
        var young = Planner.Plan(Target, first.Decision!.Health, Bad(exhausted, 2), enabled: true);
        Assert.Empty(young.Intents);
        clock.Advance(TimeSpan.FromSeconds(1));
        var due = Planner.Plan(Target, young.Decision!.Health, Bad(exhausted, 3), enabled: true);
        Assert.NotEmpty(due.Intents);
        Assert.Equal(TimeSpan.FromMinutes(1), due.Decision!.Health.Age);
        Assert.All(due.Intents, intent =>
        {
            Assert.Equal(Target, intent.Identity);
            Assert.Equal(Source, intent.SourceRun);
            Assert.Equal(3, intent.Revision);
            Assert.Equal(Now, intent.EnteredAt);
            Assert.Null(intent.TargetSession);
        });
    }

    [Fact]
    public void A_due_error_only_proposes_a_probe_and_never_infers_a_mark_or_notice()
    {
        var previous = Planner.Plan(Target, null, Bad(false), enabled: true).Decision!.Health;
        clock.Advance(TimeSpan.FromMinutes(1));
        var fact = Bad(false, 2);
        var plan = Planner.Plan(Target, previous, fact, enabled: true);
        var intent = Assert.Single(plan.Intents);
        Assert.Equal("stale-probe", intent.Operation);
        Assert.Equal(SessionHealthKind.AgentError, intent.State);
        Assert.Contains("not attempted", intent.Reason);
        Assert.Null(intent.NoticeText);
        Assert.False(plan.Decision!.Marked);
        Assert.Equal(plan.Decision, new StaleSessionPolicy(TimeSpan.FromMinutes(1), clock)
            .Evaluate(Target, previous, fact));
    }

    [Fact]
    public void Exhausted_probe_plans_are_conditional_and_do_not_dispatch_or_change_input()
    {
        var previous = Planner.Plan(Target, null, Bad(true), enabled: true).Decision!.Health;
        clock.Advance(TimeSpan.FromMinutes(1));
        var fact = Bad(true, 2);
        var plan = Planner.Plan(Target, previous, fact, enabled: true);
        Assert.Equal(new[] { "stale-mark", "notify-session" }, plan.Intents.Select(i => i.Operation));
        Assert.All(plan.Intents, intent => Assert.Equal(SessionHealthKind.Unresponsive, intent.State));
        Assert.Contains("not marked", plan.Intents[0].Reason);
        var notice = plan.Intents[1];
        Assert.Null(notice.TargetSession);
        Assert.Contains("authenticated lead and delivery authority unavailable", notice.Reason);
        Assert.StartsWith("[dry-run; not sent]", notice.NoticeText);
        Assert.Contains(Target.Session, notice.NoticeText);
        Assert.Contains("successor is needed. It has not been ended.", notice.NoticeText);
        var repeated = Planner.Plan(Target, previous, fact, enabled: true);
        Assert.Equal(plan.Decision, repeated.Decision);
        Assert.Equal(plan.Intents, repeated.Intents);
        Assert.Equal(Now, previous.EvaluatedAt);
        Assert.Equal(TimeSpan.Zero, previous.Age);
        Assert.Equal(2, fact.Revision);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("incomplete")]
    [InlineData("held")]
    [InlineData("gap")]
    [InlineData("expired")]
    [InlineData("process")]
    [InlineData("source")]
    [InlineData("question")]
    public void Unverified_or_conflicting_evidence_keeps_due_actions_blocked(string problem)
    {
        var previous = Planner.Plan(Target, null, Bad(true), enabled: true).Decision!.Health;
        clock.Advance(TimeSpan.FromMinutes(2));
        var fact = Bad(true, 2);
        SessionHealthObservation? invalid = problem switch
        {
            "missing" => null,
            "incomplete" => fact with { Complete = false },
            "held" => fact with { Held = true },
            "gap" => fact with { Gap = true },
            "expired" => fact with { At = Now, ValidUntil = Now.AddMinutes(1) },
            "process" => fact with { Identity = Target with { Process = new(42, Now) } },
            "source" => fact with { SourceRun = Guid.NewGuid() },
            _ => fact with { Question = true },
        };
        var plan = Planner.Plan(Target, previous, invalid, enabled: true);
        Assert.Empty(plan.Intents);
        Assert.Equal("blocked", plan.Decision!.NextAction);
        Assert.NotNull(plan.Decision.BlockedReason);
        Assert.False(plan.Decision.Marked);
    }

    [Fact]
    public void Recovered_sessions_do_not_keep_a_previously_due_notice()
    {
        var previous = Planner.Plan(Target, null, Bad(true), enabled: true).Decision!.Health;
        clock.Advance(TimeSpan.FromMinutes(1));
        var due = Planner.Plan(Target, previous, Bad(true, 2), enabled: true);
        Assert.NotEmpty(due.Intents);
        var recovered = Planner.Plan(Target, due.Decision!.Health,
            Fact(3) with { Working = true }, enabled: true);
        Assert.Empty(recovered.Intents);
        Assert.Equal(SessionHealthKind.Working, recovered.Decision!.Health.Kind);
        Assert.Equal("none", recovered.Decision.NextAction);
    }
}
