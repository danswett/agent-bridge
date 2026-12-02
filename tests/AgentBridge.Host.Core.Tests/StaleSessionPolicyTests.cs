using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Watch;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class StaleSessionPolicyTests
{
    static readonly DateTimeOffset T = new(2026, 12, 1, 16, 0, 0, TimeSpan.Zero);
    static readonly SessionProcess Process = new(42, T.AddHours(-1));
    readonly FakeTimeProvider clock = new(T);

    static Session Session(AttentionKind? kind = AttentionKind.NotResponding) => new()
    {
        Id = "session",
        Agent = AgentKind.Copilot,
        Status = SessionStatus.Working,
        StatusSince = T.AddHours(-1),
        UpdatedAt = T,
        Activity = new(),
        Attention = kind is { } k ? new() { Kind = k, Since = k == AttentionKind.NotResponding ? T.AddMinutes(-20) : T } : null,
    };

    [Theory]
    [InlineData(AttentionKind.NotResponding)]
    [InlineData(AttentionKind.Error)]
    public void Dry_run_plans_are_conditional_and_never_claim_a_probe_mark_or_delivery(AttentionKind kind)
    {
        var policy = new StaleSessionPolicy(TimeSpan.FromMinutes(1), clock);
        var session = Session(kind);
        Assert.Empty(policy.PlanDryRun([new(session, Process)]));
        clock.Advance(TimeSpan.FromMinutes(1));
        var intents = policy.PlanDryRun([new(session, Process)]);
        Assert.Equal(new[] { "stale-probe", "stale-mark", "notify-session" }, intents.Select(i => i.Operation));
        Assert.All(intents, i => { Assert.Equal(Process, i.Process); Assert.Equal(session.Id, i.Session); });
        Assert.Single(intents.Select(i => i.Episode).Distinct());
        var notice = intents.Single(i => i.Operation == "notify-session");
        Assert.Null(notice.TargetSession);
        Assert.Contains("authenticated lead", notice.Reason);
        Assert.Contains("successor is needed", notice.NoticeText);
        Assert.StartsWith("[dry-run; not sent; only after failed probe]", notice.NoticeText);
        Assert.Equal(intents, policy.PlanDryRun([new(session, Process)]));
        var state = Assert.Single(policy.Roster());
        Assert.False(state.Marked);
        Assert.Null(state.ProbeOutcome);
        Assert.Null(state.NoticeOutcome);
        if (kind == AttentionKind.NotResponding)
            Assert.Empty(policy.PlanDryRun([new(session, Process with { StartedAt = T })]));
    }

    [Fact]
    public void Dry_run_rotates_its_four_session_budget_without_marking_omitted_sessions()
    {
        var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
        var snapshot = Enumerable.Range(0, 5).Select(i =>
            new StaleSessionObservation(Session(AttentionKind.Error) with { Id = $"session-{i}" }, Process)).ToArray();
        policy.PlanDryRun(snapshot);
        clock.Advance(TimeSpan.FromSeconds(1));
        var first = policy.PlanDryRun(snapshot);
        var second = policy.PlanDryRun(snapshot);
        Assert.Equal(12, first.Count);
        Assert.Equal(12, second.Count);
        Assert.Equal(5, first.Concat(second).Select(i => i.Session).Distinct().Count());
        Assert.All(policy.Roster(), state => Assert.False(state.Marked));
    }

    [Fact]
    public void Dry_run_needs_a_bound_process_and_does_not_infer_staleness_from_idle_or_questions()
    {
        var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
        foreach (var observation in new StaleSessionObservation[] { new(Session(), null),
            new(Session() with { WaitingOn = "child" }, Process),
            new(Session(AttentionKind.SignInNeeded), Process),
            new(Session() with { Status = SessionStatus.Ending }, Process),
            new(Session(null) with { Status = SessionStatus.Idle }, Process) })
        {
            policy.PlanDryRun([observation]);
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Empty(policy.PlanDryRun([observation]));
        }
    }

    [Theory]
    [InlineData(AttentionKind.NotResponding)]
    [InlineData(AttentionKind.Error)]
    public async Task Each_bad_state_is_probed_once_then_marked_and_its_recorded_lead_notified(AttentionKind kind)
    {
        var probes = 0;
        var notices = new List<StaleSessionNotice>();
        var session = Session(kind);
        var policy = new StaleSessionPolicy(TimeSpan.FromMinutes(2), clock);
        async Task Pass() => await policy.CycleAsync([new(session, Process)], false, () => false,
            _ => new(session, Process), _ => "recorded-lead",
            (_, _) => { probes++; return Task.CompletedTask; },
            (n, _) => { notices.Add(n); return Task.FromResult("queued"); });
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(119));
        await Pass();
        Assert.Equal(0, probes);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Pass();
        Assert.Equal("queued", Assert.Single(policy.Roster()).NoticeOutcome);
        Assert.True(Assert.Single(policy.Roster()).Marked);
        Assert.Equal("recorded-lead", Assert.Single(notices).Lead);
        Assert.Equal(120, Assert.Single(policy.Roster()).SecondsInState);
        clock.Advance(TimeSpan.FromHours(1));
        await Pass();
        Assert.Equal(1, probes);
        Assert.Single(notices);
    }

    [Fact]
    public async Task A_probe_that_observes_recovery_never_marks_or_notifies()
    {
        var current = Session();
        var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
        async Task Pass() => await policy.CycleAsync([new(current, Process)], false, () => false,
            _ => new(current, Process), _ => "lead",
            (_, _) => { current = Session(null); return Task.CompletedTask; },
            (_, _) => throw new InvalidOperationException("must not notify"));
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(1));
        await Pass();
        Assert.False(Assert.Single(policy.Roster()).Marked);
    }

    [Fact]
    public async Task A_replaced_process_or_discovery_hold_during_the_probe_blocks_the_notice()
    {
        foreach (var replace in new[] { false, true })
        {
            var held = false;
            var process = Process;
            var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
            async Task Pass() => await policy.CycleAsync([new(Session(), process)], false, () => held,
                _ => new(Session(), process), _ => "lead",
                (_, _) => { if (replace) process = Process with { StartedAt = T }; else held = true; return Task.CompletedTask; },
                (_, _) => throw new InvalidOperationException("must not notify"));
            await Pass();
            clock.Advance(TimeSpan.FromSeconds(1));
            await Pass();
            Assert.False(Assert.Single(policy.Roster()).Marked);
        }
    }

    [Fact]
    public async Task Held_snapshots_are_not_actions_or_absence_and_unknown_ownership_stays_visible()
    {
        var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
        async Task Pass(bool held = false) => await policy.CycleAsync(held ? [] : [new(Session(), Process)], held, () => false,
            _ => new(Session(), Process), _ => null, (_, _) => Task.CompletedTask,
            (_, _) => throw new InvalidOperationException("must not notify"));
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(1));
        await Pass(true);
        Assert.Single(policy.Roster());
        await Pass();
        Assert.Equal("owner-unknown", Assert.Single(policy.Roster()).NoticeOutcome);
        Assert.True(Assert.Single(policy.Roster()).Marked);
    }

    [Fact]
    public async Task A_new_episode_or_incarnation_gets_its_own_probe_but_a_refused_notice_is_not_replayed()
    {
        var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
        var session = Session();
        var process = Process;
        var probes = 0;
        var notices = 0;
        async Task Pass() => await policy.CycleAsync([new(session, process)], false, () => false,
            _ => new(session, process), _ => "lead", (_, _) => { probes++; return Task.CompletedTask; },
            (_, _) => { notices++; return Task.FromResult("refused"); });
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(1));
        await Pass();
        await Pass();
        Assert.Equal((1, 1), (probes, notices));
        session = Session(AttentionKind.Error);
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(1));
        await Pass();
        process = Process with { StartedAt = T };
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(1));
        await Pass();
        Assert.Equal((3, 3), (probes, notices));
    }

    [Fact]
    public async Task A_probe_ignoring_cancellation_times_out_once_and_concurrent_passes_never_repeat_it()
    {
        var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = 0;
        var notices = 0;
        async Task Pass() => await policy.CycleAsync([new(Session(), Process)], false, () => false,
            _ => new(Session(), Process), _ => "lead",
            (_, _) => { probes++; entered.SetResult(); return stuck.Task; },
            (_, _) => { notices++; return Task.FromResult("queued"); });
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(1));
        var pass = Pass();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(10));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        await Pass();
        Assert.Equal((1, 1), (probes, notices));
        Assert.Equal("timeout", Assert.Single(policy.Roster()).ProbeOutcome);
        stuck.SetException(new IOException("late read failure"));
    }

    [Fact]
    public async Task A_notice_with_an_unknown_outcome_is_not_resent()
    {
        var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
        var sends = 0;
        async Task Pass() => await policy.CycleAsync([new(Session(), Process)], false, () => false,
            _ => new(Session(), Process), _ => "lead", (_, _) => Task.CompletedTask,
            (_, _) => { sends++; throw new IOException("lost acknowledgement"); });
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(1));
        await Pass();
        await Pass();
        Assert.Equal(1, sends);
        Assert.Equal("unconfirmed", Assert.Single(policy.Roster()).NoticeOutcome);
    }

    [Fact]
    public async Task Questions_sign_in_and_ending_never_trigger_the_stale_policy()
    {
        var cases = new[] { Session(AttentionKind.SignInNeeded), Session() with { WaitingOn = "delegate" },
            Session() with { Status = SessionStatus.Ending }, Session(null) with { Status = SessionStatus.Idle } };
        foreach (var session in cases)
        {
            var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
            async Task Pass() => await policy.CycleAsync([new(session, Process)], false, () => false,
                _ => new(session, Process), _ => "lead",
                (_, _) => throw new InvalidOperationException("must not probe"),
                (_, _) => throw new InvalidOperationException("must not notify"));
            await Pass();
            clock.Advance(TimeSpan.FromMinutes(1));
            await Pass();
            Assert.Null(Assert.Single(policy.Roster()).ProbeOutcome);
            Assert.Equal("none", Assert.Single(policy.Roster()).NextAction);
        }
    }

    [Fact]
    public async Task An_errors_known_age_uses_the_error_time_not_the_status_or_transcript_time()
    {
        var session = Session(AttentionKind.Error) with { Attention = new() { Kind = AttentionKind.Error, Since = T.AddMinutes(-3) } };
        var policy = new StaleSessionPolicy(TimeSpan.FromMinutes(2), clock);
        var probes = 0;
        await policy.CycleAsync([new(session, Process)], false, () => false, _ => new(session, Process),
            _ => null, (_, _) => { probes++; return Task.CompletedTask; }, (_, _) => throw new InvalidOperationException());
        Assert.Equal(1, probes);
        Assert.Equal(180, Assert.Single(policy.Roster()).SecondsInState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_notices_and_unexpected_send_failures_never_advertise_a_fresh_send(bool fail)
    {
        var policy = new StaleSessionPolicy(TimeSpan.FromSeconds(1), clock);
        async Task Pass() => await policy.CycleAsync([new(Session(), Process)], false, () => false,
            _ => new(Session(), Process), _ => "lead", (_, _) => Task.CompletedTask,
            (_, _) => fail ? throw new NotSupportedException() : Task.FromResult("pending"));
        await Pass();
        clock.Advance(TimeSpan.FromSeconds(1));
        if (fail) { await Assert.ThrowsAsync<NotSupportedException>(Pass); }
        else { await Pass(); }
        Assert.Equal("blocked", Assert.Single(policy.Roster()).NextAction);
        await Pass();
    }
}
