using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

public sealed class SetupReadinessTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 1, 6, 0, 0, TimeSpan.Zero);
    static readonly ReadinessCheck Good = new(ReadinessState.Working, "Current test proof.");
    static AgentReadinessRow Row(string id, ReadinessState hooks = ReadinessState.Working, HookSetup setup = HookSetup.Completed) =>
        new(new(id, id, "home", "cli", "1.0", Good, Good, new(hooks, "Hook status."),
            new(ReadinessState.Unknown, "Sign-in unprobed."), new(ReadinessState.Unknown, "Trust unprobed.")), setup: setup);
    static AgentVerificationReport Passed(string id) =>
        new($"request-{id}", id, "approved", null, VerificationState.Verified, "Correlated test passed.",
            Now.AddMinutes(-1), Now, Good, Good, Good, Good, "session",
            Now, Now, Now);
    static SetupReadiness Reduce(SetupSelection selection, AgentVerificationReport[] reports,
        AgentReadinessRow[]? rows = null, bool online = true, DateTimeOffset? now = null, string? unavailable = null) =>
        SetupReadinessReducer.Reduce(selection, online, rows ?? [Row("copilot"), Row("agency"), Row("claude")],
            reports, now ?? Now, unavailable);

    [Fact]
    public void Every_selected_agent_needs_its_own_test_even_when_hooks_are_shared()
    {
        var choices = new SetupSelection(["copilot", "agency"]);
        Assert.False(Reduce(choices, [Passed("copilot")]).CanFinish);
        Assert.False(Reduce(choices, []).CanFinish);
        Assert.True(Reduce(choices, [Passed("copilot"), Passed("agency")]).CanFinish);
        Assert.Equal(SetupCheckState.NotSelected, Reduce(choices, []).Checks.Single(c => c.Id == "agent:claude").State);
        Assert.False(Reduce(new([]), [Passed("copilot")]).CanFinish);
        Assert.False(Reduce(new(["removed-agent"]), [Passed("removed-agent")]).CanFinish);
    }

    [Theory]
    [InlineData(VerificationState.Running, SetupCheckState.Running)]
    [InlineData(VerificationState.Cancelled, SetupCheckState.Cancelled)]
    [InlineData(VerificationState.Blocked, SetupCheckState.Blocked)]
    [InlineData(VerificationState.Failed, SetupCheckState.Failed)]
    [InlineData(VerificationState.NeedsAction, SetupCheckState.NeedsAction)]
    [InlineData(VerificationState.Unknown, SetupCheckState.NeedsAction)]
    public void A_later_attempt_never_falls_back_to_an_old_success(VerificationState state, SetupCheckState expected)
    {
        var old = Passed("copilot") with { StartedAt = Now.AddMinutes(-2) };
        var latest = Passed("copilot") with { State = state, Detail = "Current attempt." };
        var result = Reduce(new(["copilot"]), [old, latest]);
        Assert.False(result.CanFinish);
        var check = result.Checks.Single(c => c.Id == "agent:copilot");
        Assert.Equal(expected, check.State);
        Assert.Contains("Current attempt.", check.Detail);
    }

    [Theory]
    [InlineData(599, true)]
    [InlineData(600, false)]
    [InlineData(-1, false)]
    public void Freshness_is_recomputed_without_persisting_a_success(int seconds, bool ready)
    {
        var result = Reduce(new(["copilot"]), [Passed("copilot")], now: Now.AddSeconds(seconds));
        Assert.Equal(ready, result.CanFinish);
        Assert.Equal(ready ? SetupCheckState.Working : SetupCheckState.Stale,
            result.Checks.Single(c => c.Id == "agent:copilot").State);
    }

    [Fact]
    public void Expiry_reported_by_the_host_is_still_shown_as_stale()
    {
        var result = Reduce(new(["copilot"]), [Passed("copilot") with { State = VerificationState.NeedsAction }], now: Now.AddMinutes(10));
        Assert.Equal(SetupCheckState.Stale, result.Checks.Single(c => c.Id == "agent:copilot").State);
        Assert.False(result.CanFinish);
    }

    [Fact]
    public void Offline_restart_and_changed_hook_state_invalidate_passed_tests()
    {
        var choices = new SetupSelection(["copilot"]);
        var offline = Reduce(choices, [Passed("copilot")], online: false);
        Assert.False(offline.CanFinish);
        Assert.Equal(SetupCheckState.Offline, offline.Checks.Single(c => c.Id == "agent:copilot").State);
        Assert.False(Reduce(choices, [Passed("copilot")], unavailable: "Restart required.").CanFinish);
        Assert.False(Reduce(choices, [Passed("copilot")], rows: [Row("copilot", ReadinessState.Failed)]).CanFinish);
        Assert.False(Reduce(choices, [Passed("copilot")], rows: [Row("copilot", setup: HookSetup.Incomplete)]).CanFinish);
        Assert.False(Reduce(choices, []).CanFinish);
    }

    [Fact]
    public void A_verified_label_without_all_correlated_evidence_is_incomplete()
    {
        var report = Passed("copilot");
        foreach (var incomplete in new[] { report with { Session = null }, report with { Provider = new(ReadinessState.Unknown, "Unknown") },
            report with { HookReceivedAt = null }, report with { DiscoveredAt = Now.AddMinutes(-2) },
            report with { ProviderObservedAt = Now.AddSeconds(1) } })
        {
            Assert.False(Reduce(new(["copilot"]), [incomplete]).CanFinish);
        }
    }

    [Theory]
    [InlineData(HookSetup.NotSetUp, ReadinessState.Unknown)]
    [InlineData(HookSetup.NotSetUp, ReadinessState.Working)]
    [InlineData(HookSetup.Unknown, ReadinessState.Unknown)]
    [InlineData(HookSetup.Unknown, ReadinessState.Working)]
    public void Removed_or_uncheckable_hook_setup_cannot_reuse_a_passed_test(HookSetup setup, ReadinessState hooks)
    {
        var result = Reduce(new(["copilot"]), [Passed("copilot")], rows: [Row("copilot", hooks, setup)]);
        Assert.False(result.CanFinish);
        Assert.Equal(SetupCheckState.NeedsAction, result.Checks.Single(c => c.Id == "agent:copilot").State);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void Explicit_local_only_is_not_remote_success(bool relay, bool phone, bool ready)
    {
        var result = Reduce(new(["copilot"], relay, phone), [Passed("copilot")]);
        Assert.Equal(ready, result.CanFinish);
        Assert.Equal(!relay && !phone, result.LocalOnly);
        Assert.All(result.Checks.Where(c => c.Id is "relay" or "phone"),
            c => Assert.Equal(c.Selected ? SetupCheckState.NeedsAction : SetupCheckState.NotSelected, c.State));
    }
}
