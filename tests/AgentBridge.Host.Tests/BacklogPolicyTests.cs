using AgentBridge.Host.Supervision;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class BacklogPolicyTests
{
    static readonly BacklogPolicyTarget Target = new("fixture", Guid.Parse("10000000-0000-4000-8000-000000000001"),
        Guid.Parse("20000000-0000-4000-8000-000000000002"), Guid.Parse("30000000-0000-4000-8000-000000000003"),
        Guid.Parse("40000000-0000-4000-8000-000000000004"));
    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-12-03T08:00:00Z"));
    BacklogPolicy Policy => new(BacklogPolicySettings.Default, clock);
    BacklogPolicyFacts Facts(int depth = 15, TimeSpan? age = null) =>
        new(Target, depth, age ?? TimeSpan.Zero, clock.GetUtcNow(), true, true);
    BacklogPolicyState Initial => BacklogPolicyState.Initial(Target);

    [Theory]
    [InlineData(0, 0, 0, "Healthy")]
    [InlineData(4, 10, 0, "Healthy")]
    [InlineData(5, 0, 0, "BackingUp")]
    [InlineData(14, 30, 0, "BackingUp")]
    [InlineData(15, 0, 0, "Overloaded")]
    [InlineData(1, 10, 1, "BackingUp")]
    [InlineData(1, 30, 1, "Overloaded")]
    public void Count_is_inclusive_but_age_is_strict(int depth, int minutes, int ticks, string expected)
    {
        var severity = Enum.Parse<BacklogPolicySeverity>(expected);
        var result = Policy.Evaluate(Initial, Facts(depth, TimeSpan.FromMinutes(minutes).Add(TimeSpan.FromTicks(ticks))));
        Assert.Equal(severity, result.Severity);
        Assert.Equal(severity == BacklogPolicySeverity.Overloaded, result.NewIntent is not null);
    }

    [Fact]
    public void Episode_starts_at_overload_and_does_not_rearm_on_warning_or_unknown()
    {
        var warning = Policy.Evaluate(Initial, Facts(5));
        Assert.Null(warning.State.OverloadedSince);
        clock.Advance(TimeSpan.FromMinutes(2));
        var first = Policy.Evaluate(warning.State, Facts());
        Assert.Equal(clock.GetUtcNow(), first.State.OverloadedSince);
        Assert.Equal(new(Target, 1), first.NewIntent);
        clock.Advance(TimeSpan.FromMinutes(1));
        var repeat = Policy.Evaluate(first.State, Facts(25));
        var fall = Policy.Evaluate(repeat.State, Facts(5));
        var unknown = Policy.Evaluate(fall.State, null);
        var rise = Policy.Evaluate(unknown.State, Facts());
        foreach (var result in new[] { repeat, fall, unknown, rise })
        {
            Assert.Null(result.NewIntent);
            Assert.Equal(first.State, result.State);
            Assert.Equal(first.NewIntent, Assert.Single(result.State.Pending));
        }
    }

    [Fact]
    public void Healthy_closes_severity_not_delivery_and_later_episode_has_a_new_stable_key()
    {
        var first = Policy.Evaluate(Initial, Facts());
        var healthy = Policy.Evaluate(first.State, Facts(4, TimeSpan.FromMinutes(10)));
        Assert.Equal(BacklogPolicySeverity.Healthy, healthy.Severity);
        Assert.Null(healthy.State.OverloadedSince);
        Assert.Null(healthy.NewIntent);
        Assert.Equal(first.NewIntent, Assert.Single(healthy.State.Pending));
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = Policy.Evaluate(healthy.State, Facts(1, TimeSpan.FromMinutes(31)));
        Assert.Equal(new(Target, 2), second.NewIntent);
        Assert.Equal(new[] { first.NewIntent, second.NewIntent }, second.State.Pending);
        var differentClock = new BacklogPolicy(BacklogPolicySettings.Default,
            new FakeTimeProvider(clock.GetUtcNow().AddDays(1)));
        var laterFacts = Facts() with { At = clock.GetUtcNow().AddDays(1) };
        Assert.Equal(first.NewIntent, differentClock.Evaluate(Initial, laterFacts).NewIntent);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("depth")]
    [InlineData("age")]
    [InlineData("negative depth")]
    [InlineData("negative age")]
    [InlineData("empty old")]
    [InlineData("timestamp")]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("current")]
    [InlineData("complete")]
    [InlineData("profile")]
    [InlineData("host")]
    [InlineData("run")]
    [InlineData("session")]
    [InlineData("launch")]
    public void Unavailable_facts_never_certify_healthy_or_reset_pending(string field)
    {
        var first = Policy.Evaluate(Initial, Facts());
        var facts = Facts(0);
        BacklogPolicyFacts? bad = field switch
        {
            "missing" => null,
            "depth" => facts with { Depth = null },
            "age" => facts with { Oldest = null },
            "negative depth" => facts with { Depth = -1 },
            "negative age" => facts with { Oldest = TimeSpan.FromTicks(-1) },
            "empty old" => facts with { Oldest = TimeSpan.FromTicks(1) },
            "timestamp" => facts with { At = null },
            "stale" => facts with { At = clock.GetUtcNow().AddSeconds(-91) },
            "future" => facts with { At = clock.GetUtcNow().AddTicks(1) },
            "current" => facts with { Current = false },
            "complete" => facts with { Complete = false },
            "profile" => facts with { Target = Target with { Profile = "other" } },
            "host" => facts with { Target = Target with { Host = Guid.NewGuid() } },
            "run" => facts with { Target = Target with { HostRun = Guid.NewGuid() } },
            "session" => facts with { Target = Target with { Session = Guid.NewGuid() } },
            _ => facts with { Target = Target with { Launch = Guid.NewGuid() } },
        };
        var result = Policy.Evaluate(first.State, bad);
        Assert.Equal(BacklogPolicySeverity.Unknown, result.Severity);
        Assert.NotNull(result.Unavailable);
        Assert.Null(result.NewIntent);
        Assert.Same(first.State, result.State);
        Assert.Equal(Target, Assert.Single(result.State.Pending).Target);
        Assert.Null(Policy.Evaluate(first.State, Facts()).NewIntent);
        Assert.Equal(BacklogPolicySeverity.Unknown, Policy.Evaluate(Initial, bad).Severity);
    }

    [Fact]
    public void Evidence_expiry_and_typed_settings_are_explicit()
    {
        var policy = new BacklogPolicy(new(2, 4, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2),
            TimeSpan.FromSeconds(5)), clock);
        var facts = Facts(4);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.NotNull(policy.Evaluate(Initial, facts).NewIntent);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(BacklogPolicySeverity.Unknown, policy.Evaluate(Initial, facts).Severity);
        Assert.Equal(BacklogPolicySeverity.BackingUp, policy.Evaluate(Initial, Facts(2)).Severity);
        Assert.Equal(BacklogPolicySeverity.Overloaded,
            policy.Evaluate(Initial, Facts(1, TimeSpan.FromMinutes(3))).Severity);
    }

    [Fact]
    public void Clock_regression_is_unknown_without_erasing_or_reissuing_pending()
    {
        var first = Policy.Evaluate(Initial, Facts());
        var regressed = new BacklogPolicy(BacklogPolicySettings.Default,
            new FakeTimeProvider(clock.GetUtcNow().AddSeconds(-1)));
        var result = regressed.Evaluate(first.State, Facts(0));
        Assert.Equal(BacklogPolicySeverity.Unknown, result.Severity);
        Assert.Equal("clock regressed", result.Unavailable);
        Assert.Same(first.State, result.State);
        Assert.Null(result.NewIntent);
        Assert.Null(Policy.Evaluate(result.State, Facts()).NewIntent);
    }

    [Fact]
    public void Invalid_settings_and_corrupt_state_are_explicit_errors_not_success_defaults()
    {
        var settings = BacklogPolicySettings.Default;
        foreach (var bad in new[] { settings with { WarningDepth = 0 }, settings with { OverloadDepth = 4 },
            settings with { WarningAge = TimeSpan.FromTicks(-1) }, settings with { OverloadAge = TimeSpan.Zero },
            settings with { MaxEvidenceAge = TimeSpan.Zero } })
            Assert.Throws<ArgumentOutOfRangeException>(() => new BacklogPolicy(bad, clock));
        var active = Policy.Evaluate(Initial, Facts()).State;
        foreach (var bad in new[] { Initial with { Sequence = -1 }, Initial with { Pending = default },
            Initial with { Target = Target with { Launch = Guid.Empty } },
            Initial with { Pending = [new(Target, 1)] }, active with { Pending = [] },
            active with { Pending = [new(Target with { HostRun = Guid.NewGuid() }, 1)] },
            active with { Pending = [active.Pending[0], active.Pending[0]] } })
            Assert.Throws<ArgumentException>(() => Policy.Evaluate(bad, Facts()));
        Assert.Throws<OverflowException>(() => Policy.Evaluate(Initial with { Sequence = long.MaxValue }, Facts()));
    }
}
