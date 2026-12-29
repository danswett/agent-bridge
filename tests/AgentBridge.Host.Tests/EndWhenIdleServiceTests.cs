using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5650 parity slice: the host ends a session launched with --end-when-idle at its first quiet idle after work, held 30 s.
public sealed class EndWhenIdleServiceTests
{
    const string Id = "6bae8de9-7ff1-4e9a-8d33-f68effa5e7be";

    sealed class Rig
    {
        public readonly Clock Time = new();
        public readonly Source Sessions;
        public readonly SemaphoreSlim Passes = new(0);
        public Session Row = Make(SessionStatus.Working);
        public bool EndsWhenIdle = true, Enabled = true, Reviewer;
        public bool? ReviewersOn;
        public DiscoveryHeld? Held;
        public bool NoSessions;
        public int FailSnapshots;
        // How long a pass takes after it reads the clock (a slow veto, say).
        public TimeSpan SlowPass;
        public string? Veto;
        // What StopService's dispatch callback sees when it differs from the snapshot.
        public Session? AtDispatch;
        public Action? BeforeDispatch;
        public readonly List<(StopRequest Request, bool Dispatched)> Stops = [];
        public StopOutcome Answer = StopOutcome.Ended;
        public readonly List<string> Logs = [];
        public readonly EndWhenIdleService Service;

        public Rig() => Service = new(Sessions = new Source(this), _ => EndsWhenIdle, _ => Veto, () => Enabled, (request, dispatch) =>
        {
            BeforeDispatch?.Invoke();
            Stops.Add((request, dispatch(1, Time.GetUtcNow())));
            return Task.FromResult(new StopResult(Answer, Answer == StopOutcome.Confirm ? "person-required" : null));
        }, null, Time, Logs.Add, _ => Reviewer, () => ReviewersOn ?? Enabled);

        public async Task After(TimeSpan by) { Time.Advance(by); await Service.PassAsync(); }
    }

    static Session Make(SessionStatus status, Question? question = null, Background? background = null) => new()
    {
        Id = Id, Agent = AgentKind.Copilot, Status = status, Question = question,
        StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new() { Background = background },
    };

    // Records each timer's due time, so the loop's waits are read in order rather than timed.
    sealed class Clock() : FakeTimeProvider(DateTimeOffset.Parse("2026-12-12T20:00:00Z"))
    {
        readonly global::System.Threading.Channels.Channel<TimeSpan> armed = global::System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();
        public Task<TimeSpan> NextTimer() => armed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            armed.Writer.TryWrite(dueTime);
            return timer;
        }
    }

    sealed class Source(Rig rig) : ISessionSource
    {
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed;
        public int Listeners => Changed?.GetInvocationList().Length ?? 0;
        public void Change() => Changed?.Invoke(this, null!);
        public IReadOnlyList<Session> Snapshot() { rig.Time.Advance(rig.SlowPass); rig.Passes.Release(); if (rig.FailSnapshots > 0 && rig.FailSnapshots-- > 0) { throw new InvalidOperationException("snapshot"); } return rig.NoSessions ? [] : [rig.Row]; }
        public DiscoveryHeld? Held => rig.Held;
        public SessionProcess? ProcessOf(string id) => null;
        public SessionList List(string? cursor = null) => new(Snapshot(), 0);
        public Session? Get(string id) => rig.Row;
        public Session? GetForStop(string id) => rig.AtDispatch ?? rig.Row;
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_session_that_worked_is_ended_once_it_has_been_quiet_for_the_grace_and_not_before()
    {
        var rig = new Rig();
        await rig.After(TimeSpan.Zero);
        rig.Row = Make(SessionStatus.Idle);
        await rig.After(TimeSpan.FromSeconds(5));
        await rig.After(EndWhenIdleService.Grace - TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Stops);
        await rig.After(TimeSpan.FromSeconds(1));
        var (request, dispatched) = Assert.Single(rig.Stops);
        Assert.Equal(Id, request.Id);
        Assert.True(Guid.TryParseExact(request.Request, "D", out _));
        Assert.True(dispatched);
        await rig.After(EndWhenIdleService.Grace);
        Assert.Single(rig.Stops);
    }

    // A one-off reader (displayRole reviewer, launched without --end-when-idle) ends after ReviewerGrace quiet, not the 30 s grace.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_launched_reviewer_is_ended_once_quiet_for_the_reviewer_grace_while_the_switch_is_on(bool on)
    {
        var rig = new Rig { EndsWhenIdle = false, Reviewer = true, Enabled = on };
        await rig.After(TimeSpan.Zero);
        rig.Row = Make(SessionStatus.Idle);
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.ReviewerGrace - TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Stops);
        await rig.After(TimeSpan.FromSeconds(1));
        Assert.Equal(on ? 1 : 0, rig.Stops.Count(s => s.Dispatched));
    }

    // The service obeys each end's own delegate; the host wires both to AgentPolicy.IdleEndOn (below).
    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public async Task Each_end_follows_its_own_switch(bool reviewer, bool reviewersOn, int ended)
    {
        var rig = new Rig { Enabled = false, EndsWhenIdle = !reviewer, Reviewer = reviewer, ReviewersOn = reviewersOn };
        await rig.After(TimeSpan.Zero);
        rig.Row = Make(SessionStatus.Idle);
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.ReviewerGrace);
        Assert.Equal(ended, rig.Stops.Count(s => s.Dispatched));
    }

    // Chief S53 (Dec 13, reviewers) and S54 (Dec 16, --end-when-idle: headless sessions on hosts that never set the opt-in stayed up):
    // the host's idle end needs no owner press and no agents.enabled; only agents.endWhenIdle.enabled stated false turns it off.
    [Theory]
    [InlineData(null, true)]
    [InlineData("{}", true)]
    [InlineData("{\"enabled\":false}", true)]
    [InlineData("{\"endWhenIdle\":{\"enabled\":true}}", true)]
    [InlineData("{\"enabled\":true,\"endWhenIdle\":{\"enabled\":false}}", false)]
    public void The_idle_end_is_on_unless_the_person_states_it_off(string? agents, bool on)
    {
        using var doc = agents is null ? null : System.Text.Json.JsonDocument.Parse(agents);
        var (policy, problems) = AgentPolicy.Read(doc?.RootElement);
        Assert.Empty(problems);
        Assert.Equal(on, policy.IdleEndOn);
    }

    [Fact]
    public async Task An_end_that_is_off_is_said_once_per_off_spell()
    {
        var rig = new Rig { Enabled = false, ReviewersOn = false };
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.Grace);
        rig.Enabled = true;
        await rig.After(TimeSpan.Zero);
        rig.Enabled = false;
        await rig.After(TimeSpan.Zero);
        Assert.Equal(2, rig.Logs.Count(l => l.StartsWith("end when idle: off (", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_session_that_becomes_a_reviewer_while_the_end_waits_is_ended_only_after_the_reviewer_grace()
    {
        var rig = new Rig();
        await rig.After(TimeSpan.Zero);
        rig.Row = Make(SessionStatus.Idle);
        await rig.After(TimeSpan.Zero);
        rig.BeforeDispatch = () => (rig.EndsWhenIdle, rig.Reviewer) = (false, true);
        await rig.After(EndWhenIdleService.Grace);
        Assert.False(Assert.Single(rig.Stops).Dispatched);
        await rig.After(EndWhenIdleService.ReviewerGrace - EndWhenIdleService.Grace - TimeSpan.FromSeconds(1));
        Assert.Single(rig.Stops);
        await rig.After(TimeSpan.FromSeconds(1));
        Assert.True(rig.Stops[^1].Dispatched);
    }

    [Fact]
    public async Task A_turn_between_two_polls_starts_the_grace_again()
    {
        var rig = new Rig();
        await rig.After(TimeSpan.Zero);
        rig.Row = Make(SessionStatus.Idle) with { Activity = new() { TurnCount = 1 } };
        await rig.After(TimeSpan.FromSeconds(5));
        await rig.After(EndWhenIdleService.Grace - TimeSpan.FromSeconds(5));
        // A whole turn ran and ended between this poll and the last: idle on both, but quiet only from now.
        rig.Row = rig.Row with { Activity = new() { TurnCount = 2 }, StatusSince = DateTimeOffset.UnixEpoch.AddMinutes(1) };
        await rig.After(TimeSpan.FromSeconds(5));
        await rig.After(EndWhenIdleService.Grace - TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Stops);
        await rig.After(TimeSpan.FromSeconds(1));
        Assert.Single(rig.Stops);
    }

    [Theory]
    [InlineData("veto")]
    [InlineData("attention at dispatch")]
    [InlineData("a turn at dispatch")]
    [InlineData("switch off at dispatch")]
    public async Task A_veto_or_a_change_seen_at_dispatch_ends_nothing(string why)
    {
        var rig = new Rig();
        await rig.After(TimeSpan.Zero);
        rig.Row = Make(SessionStatus.Idle);
        if (why == "veto") { rig.Veto = "policy"; }
        else if (why == "attention at dispatch") { rig.AtDispatch = Make(SessionStatus.Idle) with { Attention = new Attention { Kind = AttentionKind.NotResponding, Since = DateTimeOffset.UnixEpoch } }; }
        else if (why == "a turn at dispatch") { rig.AtDispatch = Make(SessionStatus.Idle) with { Activity = new() { TurnCount = 9 }, StatusSince = DateTimeOffset.UnixEpoch.AddHours(1) }; }
        else { rig.BeforeDispatch = () => rig.Enabled = false; }
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.Grace);
        if (why == "veto") { Assert.Empty(rig.Stops); }
        else { Assert.False(Assert.Single(rig.Stops).Dispatched); }
    }

    // #6783 (Chief S54 ruling, Dec 15, option A): a one-off reader whose last turn ended on an agent error (a provider decline, say) never
    // finishes alone, and nobody answers it. Idle with that Error attention, it ends after ReviewerGrace with no new turn, as a quiet reader
    // does. Only a reviewer and only Error: an end-when-idle session that is no reviewer, a sign-in wait and a session not responding are kept.
    static Session Errored(AttentionKind kind = AttentionKind.Error) =>
        Make(SessionStatus.Idle) with { Attention = new Attention { Kind = kind, Since = DateTimeOffset.UnixEpoch } };

    [Theory]
    [InlineData(true, AttentionKind.Error, 1)]
    [InlineData(true, AttentionKind.SignInNeeded, 0)]
    [InlineData(true, AttentionKind.NotResponding, 0)]
    [InlineData(false, AttentionKind.Error, 0)]
    public async Task An_idle_reviewer_stopped_by_an_agent_error_is_ended_after_the_reviewer_grace_and_nothing_else_errored_is(bool reviewer,
        AttentionKind kind, int ended)
    {
        var rig = new Rig { EndsWhenIdle = !reviewer, Reviewer = reviewer };
        await rig.After(TimeSpan.Zero);
        rig.Row = Errored(kind);
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.ReviewerGrace - TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Stops);
        await rig.After(TimeSpan.FromSeconds(1));
        for (var i = 0; i < 3; i++) { await rig.After(EndWhenIdleService.ReviewerGrace); }
        Assert.Equal(ended, rig.Stops.Count(s => s.Dispatched));
    }

    // The same reviewer that is also launched --end-when-idle is held for ReviewerGrace too, never the 30 s grace, while it is errored; a turn
    // in between starts it again, and an error gone by dispatch time is a quiet reader's ordinary end.
    [Fact]
    public async Task An_errored_reviewer_waits_the_reviewer_grace_even_when_launched_to_end_when_idle_and_a_new_turn_restarts_it()
    {
        var rig = new Rig { EndsWhenIdle = true, Reviewer = true };
        await rig.After(TimeSpan.Zero);
        rig.Row = Errored();
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.Grace);
        Assert.Empty(rig.Stops);
        await rig.After(EndWhenIdleService.ReviewerGrace / 2);
        rig.Row = Errored() with { Activity = new() { TurnCount = 2 } };
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.ReviewerGrace - TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Stops);
        await rig.After(TimeSpan.FromSeconds(1));
        Assert.True(Assert.Single(rig.Stops).Dispatched);
    }

    public static TheoryData<string> Holds => ["question", "background agent", "not launched to end", "switch off", "never worked"];

    [Theory, MemberData(nameof(Holds))]
    public async Task Nothing_is_ended_while_a_hold_lasts_however_long_it_is_idle(string hold)
    {
        var rig = new Rig();
        if (hold == "never worked") { rig.Row = Make(SessionStatus.Idle); }
        await rig.After(TimeSpan.Zero);
        rig.Row = hold switch
        {
            "question" => Make(SessionStatus.Idle, new Question { Id = "q", Kind = QuestionKind.Approval, Message = "Run it?", AskedAt = DateTimeOffset.UnixEpoch }),
            "background agent" => Make(SessionStatus.Idle, background: new Background { Agents = 1 }),
            _ => Make(SessionStatus.Idle),
        };
        (rig.EndsWhenIdle, rig.Enabled) = (hold != "not launched to end", hold != "switch off");
        for (var i = 0; i < 10; i++) { await rig.After(EndWhenIdleService.Grace); }
        Assert.Empty(rig.Stops);
    }

    [Fact]
    public async Task A_refusal_waits_for_new_work_and_a_busy_end_is_tried_again_at_the_next_quiet_spell()
    {
        var rig = new Rig { Answer = StopOutcome.Confirm };
        await rig.After(TimeSpan.Zero);
        rig.Row = Make(SessionStatus.Idle);
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.Grace);
        await rig.After(EndWhenIdleService.Grace * 4);
        Assert.Single(rig.Stops);

        rig.Row = Make(SessionStatus.Working);
        await rig.After(TimeSpan.FromSeconds(5));
        rig.Row = Make(SessionStatus.Idle);
        rig.Answer = StopOutcome.Busy;
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.Grace);
        Assert.Equal(2, rig.Stops.Count);
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.Grace);
        Assert.Equal(3, rig.Stops.Count);
    }

    // #7512: a watched session held after work says which hold, once per hold until it works or a turn passes; nothing while it works.
    [Fact]
    public async Task A_held_session_says_its_hold_once_until_it_works_again()
    {
        var rig = new Rig();
        await rig.After(TimeSpan.Zero);
        var background = Make(SessionStatus.Idle, background: new Background { Shells = 1 });
        rig.Row = background;
        for (var i = 0; i < 5; i++) { await rig.After(EndWhenIdleService.Grace); }
        // The real source shows a pending question as Waiting.
        rig.Row = Make(SessionStatus.Waiting, new Question { Id = "q", Kind = QuestionKind.Approval, Message = "Run it?", AskedAt = DateTimeOffset.UnixEpoch });
        await rig.After(EndWhenIdleService.Poll);
        rig.Row = background;
        await rig.After(EndWhenIdleService.Poll);
        await rig.After(EndWhenIdleService.Poll);
        rig.Row = background with { Activity = background.Activity with { TurnCount = 1 } };
        await rig.After(EndWhenIdleService.Poll);
        await rig.After(EndWhenIdleService.Poll);
        rig.Row = Make(SessionStatus.Working);
        await rig.After(EndWhenIdleService.Poll);
        rig.Row = background;
        await rig.After(EndWhenIdleService.Poll);
        Assert.Empty(rig.Stops);
        Assert.Equal(["end when idle: 6bae8de9 watched (grace 30 s)", "end when idle: 6bae8de9 held (background work)",
            "end when idle: 6bae8de9 held (question)", "end when idle: 6bae8de9 held (background work)",
            "end when idle: 6bae8de9 held (background work)", "end when idle: 6bae8de9 held (background work)"], rig.Logs);
    }

    // #7512: the gate takes the record's launch only when it bound this process. A record that does not is said once per session
    // until it binds; a held discovery is refused without a word (the pass says it).
    [Fact]
    public void The_gate_says_once_why_an_end_when_idle_session_is_not_ended()
    {
        var record = AgentPipeLaunch.Key("agent:dev/s", "r1");
        var launch = AgentPipeLaunch.LaunchIdOfRecord(record);
        var (bound, held, logs) = (false, false, new List<string>());
        string? Record(string session) => session == "none" ? null : session == "ha" ? "ha-123" : record;
        var eligible = EndWhenIdleService.Eligible(Record, (request, session) => bound && request == launch && session == Id, () => held, logs.Add);
        const string Unbound = " not ended for --end-when-idle: its launch record does not bind its current process";
        Assert.False(eligible("none"));
        Assert.False(eligible(Id));
        Assert.False(eligible(Id));
        Assert.False(eligible("ha"));
        bound = true;
        Assert.True(eligible(Id));
        bound = false;
        Assert.False(eligible(Id));
        bound = held = true;
        Assert.False(eligible(Id));
        held = false;
        Assert.True(eligible(Id));
        Assert.Equal(["end when idle: 6bae8de9" + Unbound, "end when idle: ha" + Unbound, "end when idle: 6bae8de9" + Unbound], logs);
    }

    // #7512: a provenance refusal (an unfinished launch with no process binding refuses even a bound launch) is said once per reason.
    [Fact]
    public void The_gate_says_a_provenance_refusal_once_per_reason()
    {
        var record = AgentPipeLaunch.Key("agent:dev/s", "r1");
        var refusal = "refused: an unfinished launch has no durable process binding";
        var logs = new List<string>();
        var eligible = EndWhenIdleService.Eligible(session => session == "x" ? throw new InvalidOperationException("refused: launch provenance is unavailable") : record,
            (_, _) => throw new InvalidOperationException(refusal), () => false, logs.Add);
        Assert.False(eligible(Id));
        Assert.False(eligible("other"));
        Assert.False(eligible("x"));
        Assert.False(eligible("x"));
        Assert.Equal(["end when idle: launch provenance refused: an unfinished launch has no durable process binding; no session it refuses is ended for --end-when-idle (said once per reason)",
            "end when idle: launch provenance refused: launch provenance is unavailable; no session it refuses is ended for --end-when-idle (said once per reason)"], logs);
    }
    // #7512: a held discovery is said once per hold on every enabled pass, with sessions listed or none.
    [Fact]
    public async Task A_held_discovery_is_said_once_per_hold_with_or_without_sessions()
    {
        var rig = new Rig { EndsWhenIdle = false, NoSessions = true, Held = new DiscoveryHeld("unreadable", [AgentKind.Copilot]) };
        await rig.After(TimeSpan.Zero);
        await rig.After(EndWhenIdleService.Poll);
        rig.Held = null;
        await rig.After(EndWhenIdleService.Poll);
        rig.Held = new DiscoveryHeld("unreadable", [AgentKind.Copilot]);
        rig.NoSessions = false;
        await rig.After(EndWhenIdleService.Poll);
        await rig.After(EndWhenIdleService.Poll);
        Assert.Empty(rig.Stops);
        Assert.Equal(["end when idle: session discovery is held; no session is ended while it lasts",
            "end when idle: session discovery is held; no session is ended while it lasts"], rig.Logs);
    }

    // #7705 (B9): with nothing due the loop waits for a session change or Bound, not every Poll; a change is still seen within Poll.
    [Fact]
    public async Task With_nothing_due_the_loop_waits_for_a_change_or_the_bound_not_every_poll()
    {
        var rig = new Rig();
        using var stop = new CancellationTokenSource();
        var run = rig.Service.RunAsync(stop.Token);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Bound, await rig.Time.NextTimer());
        Assert.Equal(1, rig.Sessions.Listeners);

        rig.Sessions.Change();
        Assert.Equal(EndWhenIdleService.Poll, await rig.Time.NextTimer());
        rig.Time.Advance(EndWhenIdleService.Poll);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Bound, await rig.Time.NextTimer());
        rig.Time.Advance(EndWhenIdleService.Bound);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Bound, await rig.Time.NextTimer());

        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, rig.Sessions.Listeners);
    }

    // A quiet session's grace wakes the loop at its deadline, with no change and no poll in between; the end then comes as before.
    [Fact]
    public async Task A_quiet_sessions_grace_wakes_the_loop_at_its_deadline()
    {
        var rig = new Rig();
        await rig.After(TimeSpan.Zero);
        Assert.True(rig.Passes.Wait(0));
        rig.Row = Make(SessionStatus.Idle);
        using var stop = new CancellationTokenSource();
        var run = rig.Service.RunAsync(stop.Token);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Grace, await rig.Time.NextTimer());
        rig.Time.Advance(EndWhenIdleService.Grace);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Poll, await rig.Time.NextTimer());
        Assert.Single(rig.Stops);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // PR #10112 review: the grace is counted from the pass's start, so a slow pass never pushes the end past its deadline.
    [Fact]
    public async Task A_slow_pass_still_wakes_at_the_grace_deadline()
    {
        var rig = new Rig();
        await rig.After(TimeSpan.Zero);
        Assert.True(rig.Passes.Wait(0));
        rig.Row = Make(SessionStatus.Idle);
        rig.SlowPass = TimeSpan.FromSeconds(10);
        using var stop = new CancellationTokenSource();
        var run = rig.Service.RunAsync(stop.Token);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Grace - rig.SlowPass, await rig.Time.NextTimer());
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // An errored pass and a Busy end are read again after Poll, never left for Bound; the retried end then comes as before.
    [Fact]
    public async Task An_errored_end_is_tried_again_after_poll_not_the_bound()
    {
        var rig = new Rig();
        await rig.After(TimeSpan.Zero);
        Assert.True(rig.Passes.Wait(0));
        rig.Row = Make(SessionStatus.Idle);
        rig.FailSnapshots = 1;
        using var stop = new CancellationTokenSource();
        var run = rig.Service.RunAsync(stop.Token);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Poll, await rig.Time.NextTimer());
        Assert.Contains("end when idle: pass failed: InvalidOperationException", rig.Logs);

        rig.Answer = StopOutcome.Busy;
        rig.Time.Advance(EndWhenIdleService.Poll);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Grace, await rig.Time.NextTimer());
        rig.Time.Advance(EndWhenIdleService.Grace);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Poll, await rig.Time.NextTimer());
        Assert.Single(rig.Stops);

        rig.Answer = StopOutcome.Ended;
        rig.Time.Advance(EndWhenIdleService.Poll);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Grace, await rig.Time.NextTimer());
        rig.Time.Advance(EndWhenIdleService.Grace);
        await rig.Passes.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(EndWhenIdleService.Poll, await rig.Time.NextTimer());
        Assert.Equal(2, rig.Stops.Count);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }
}