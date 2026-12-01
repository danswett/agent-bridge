using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using System.Text.RegularExpressions;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class DeliveryDispatchPumpTests
{
    sealed class Source : ISessionSource
    {
        public long Revision { get; private set; }
        public event EventHandler<SessionChange>? Changed;
        public void Change(string id = "t", bool removed = false, bool observationOnly = false) =>
            Changed?.Invoke(this, new(removed ? SessionChangeKind.Removed : SessionChangeKind.Upserted, id, null, ++Revision) { ObservationOnly = observationOnly });
        public readonly List<Session> Rows = [];
        public readonly Dictionary<string, DeliveryBacklog> Backlogs = new();
        public bool FailObservation;
        public Action? Observing;
        public IReadOnlyList<Session> Snapshot() => Rows.ToArray();
        public Task SetDeliveryBacklogAsync(string id, DeliveryBacklog? backlog, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Observing?.Invoke();
            if (FailObservation && id == "t" && backlog is not null) { throw new IOException("fake observation failure"); }
            if (backlog is null) { Backlogs.Remove(id); } else { Backlogs[id] = backlog; }
            return Task.CompletedTask;
        }
        public Session? Get(string id) => null;
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class Fake : IAsyncDisposable, ISessionReplier
    {
        public readonly FakeTimeProvider Clock = new();
        public readonly Source Sessions = new();
        public readonly List<string> Sent = [], Logs = [];
        public readonly List<string> SentText = [];
        public readonly DeliveryGate Gate;
        public DeliveryJournal? Journal;
        public readonly LaneComposition Lane;
        public DeliveryDispatchPump Pump;
        public bool Idle = true, Flag = true, FailWrite;
        public int Reads, Opens, SettingsReads;
        public Func<Task> Reading = () => Task.CompletedTask;
        public Func<Task<ReplyResult>> Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        public Fake(bool recovery = false, bool flag = true)
        {
            Flag = flag;
            Gate = new(Clock);
            Lane = new(() => { SettingsReads++; return new AgentMessagingSettings { LaneDelivery = Flag }; }, () => true, Gate, this,
                new LaneScreens(async (_, _) => { Interlocked.Increment(ref Reads); await Reading(); return (Idle, true); }, Clock),
                "unused", Logs.Add, Clock, () => { Opens++; return Journal = new(new byte[32],
                    _ => { if (FailWrite) { throw new IOException("fake disk"); } }, _ => { }); },
                recovery: recovery ? _ => (() => true, () => false) : null);
            Pump = new(Lane, Sessions, Logs.Add);
        }
        public bool Available => true;
        public async Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null,
            CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
        {
            var attempt = Guid.Parse(request.Request);
            Assert.True(Gate.TryClaim(request.Id, attempt));
            await Gate.WaitToTypeAsync(cancellationToken);
            try
            {
                if (request.StillCurrent?.Invoke() != true) { return new(AnswerOutcome.Refused); }
                var text = request.HandoffText!();
                Sent.Add(request.Id);
                SentText.Add(text);
                Assert.False(cancellationToken.IsCancellationRequested);
                return await Sending();
            }
            finally { Gate.DoneTyping(); Gate.Release(request.Id, attempt); }
        }
        public Guid Offer(string target = "t")
        {
            var id = Guid.NewGuid();
            Assert.Equal(DeliveryOfferState.Pending, Lane.Offer(id, target, new("agent"), "body " + id, () => true).State);
            return id;
        }
        public async ValueTask DisposeAsync() { await Pump.DisposeAsync(); Lane.Dispose(); }
    }

    [Fact]
    public async Task Backlog_monitor_observes_busy_age_and_clear_without_typing_or_initializing_empty_lanes()
    {
        await using var f = new Fake { Idle = false };
        f.Sessions.Rows.Add(new Session { Id = "t", Agent = AgentKind.Copilot, Status = SessionStatus.Working,
            StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Activity = new() });
        await using var monitor = new LaneBacklogMonitor(f.Lane, f.Sessions, f.Logs.Add);
        await monitor.PollAsync();
        Assert.Equal(DeliveryBacklog.Empty, f.Sessions.Backlogs["t"]);
        Assert.Equal(0, f.Opens); Assert.Equal(0, f.SettingsReads);
        f.Offer(); await f.Pump.WhenIdleAsync();
        f.Clock.Advance(TimeSpan.FromMinutes(11)); await f.Pump.WhenIdleAsync();
        await monitor.PollAsync();
        Assert.Equal(new DeliveryBacklog(1, 660, 1, "backingUp"), f.Sessions.Backlogs["t"]);
        Assert.Empty(f.Sent);
        f.Idle = true; f.Sessions.Change(); await f.Pump.WhenIdleAsync();
        await monitor.PollAsync();
        Assert.Equal(DeliveryBacklog.Empty, f.Sessions.Backlogs["t"]);
        Assert.Single(f.Sent);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor.PollAsync(stop.Token));
    }

    [Fact]
    public async Task Unopened_recovery_is_unknown_not_a_false_zero_and_observation_does_not_open_it()
    {
        await using var f = new Fake(recovery: true, flag: false);
        f.Sessions.Rows.Add(new Session { Id = "t", Agent = AgentKind.Copilot, Status = SessionStatus.Working,
            StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Activity = new() });
        var reads = f.SettingsReads;
        await using var monitor = new LaneBacklogMonitor(f.Lane, f.Sessions, f.Logs.Add);
        await monitor.PollAsync();
        Assert.Null(f.Lane.ObserveBacklog("t")); Assert.Empty(f.Sessions.Backlogs);
        Assert.Equal(0, f.Opens); Assert.Equal(reads, f.SettingsReads);
    }

    [Fact]
    public async Task Backlog_monitor_retries_only_observations_and_logs_one_failure_episode_without_stopping_delivery()
    {
        await using var f = new Fake();
        f.Sessions.Rows.Add(new Session { Id = "t", Agent = AgentKind.Copilot, Status = SessionStatus.Working,
            StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Activity = new() });
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Sessions.FailObservation = true;
        await using var monitor = new LaneBacklogMonitor(f.Lane, f.Sessions, text =>
        {
            f.Logs.Add(text);
            if (text.Contains("failed")) { failed.TrySetResult(); }
            if (text.Contains("recovered")) { recovered.TrySetResult(); }
        });
        monitor.Start(); await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Sessions.Observing = () => again.TrySetResult();
        f.Clock.Advance(TimeSpan.FromSeconds(2)); await again.Task.WaitAsync(TimeSpan.FromSeconds(5));
        f.Offer(); await f.Pump.WhenIdleAsync(); Assert.Single(f.Sent);
        f.Sessions.FailObservation = false;
        f.Clock.Advance(TimeSpan.FromSeconds(2)); await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(f.Logs, s => s.Contains("lane backlog observation failed"));
        Assert.Equal(DeliveryBacklog.Empty, f.Sessions.Backlogs["t"]);
    }

    [Fact]
    public async Task Backlog_only_changes_do_not_wake_dispatch_or_reset_its_backoff()
    {
        await using var f = new Fake { Idle = false };
        f.Offer(); await f.Pump.WhenIdleAsync();
        var reads = f.Reads; var settings = f.SettingsReads;
        f.Sessions.Change(observationOnly: true); await f.Pump.WhenIdleAsync();
        Assert.Equal(reads, f.Reads); Assert.Equal(settings, f.SettingsReads);
        f.Idle = true; f.Sessions.Change(); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
    }

    [Fact]
    public async Task One_failed_observation_becomes_unknown_and_does_not_block_the_next_session()
    {
        await using var f = new Fake();
        foreach (var id in new[] { "t", "u" })
        { f.Sessions.Rows.Add(new Session { Id = id, Agent = AgentKind.Copilot, Status = SessionStatus.Working,
            StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Activity = new() }); }
        f.Sessions.Backlogs["t"] = new(1, 0, 1, "normal"); f.Sessions.FailObservation = true;
        await using var monitor = new LaneBacklogMonitor(f.Lane, f.Sessions, f.Logs.Add);
        await monitor.PollAsync();
        Assert.False(f.Sessions.Backlogs.ContainsKey("t"));
        Assert.Equal(DeliveryBacklog.Empty, f.Sessions.Backlogs["u"]);
    }

    [Fact]
    public async Task Disabled_recovery_probes_do_not_read_settings_on_every_session_change()
    {
        await using var f = new Fake(recovery: true, flag: false);
        f.Sessions.Change(); f.Sessions.Change("other");
        Assert.Equal(1, f.SettingsReads);
        f.Clock.Advance(TimeSpan.FromSeconds(30)); f.Sessions.Change();
        Assert.Equal(2, f.SettingsReads); Assert.Equal(0, f.Opens);
    }

    [Fact]
    public async Task A_session_change_with_nothing_pending_never_reads_the_settings()
    {
        // The flag-off cost: Enabled() re-reads config.json, so the pump asks what is pending first and reads it only when there is work.
        await using var f = new Fake();
        Assert.Equal(DeliveryBacklog.Empty, f.Lane.Backlog("t")); Assert.Equal(0, f.Opens);
        f.Sessions.Change("t"); f.Sessions.Change("other");
        await f.Pump.WhenIdleAsync();
        Assert.Equal(0, f.SettingsReads);
        f.Offer();
        await f.Pump.WhenIdleAsync();
        Assert.True(f.SettingsReads > 0);
    }

    [Fact]
    public async Task Offers_wait_for_idle_then_drain_once_without_timers_for_empty_sessions()
    {
        await using var f = new Fake { Idle = false };
        var first = f.Offer(); var second = f.Offer();
        await f.Pump.WhenIdleAsync();
        Assert.Empty(f.Sent); Assert.True(f.Reads > 0);
        f.Idle = true; f.Sessions.Change();
        await f.Pump.WhenIdleAsync();
        Assert.Equal(["t"], f.Sent);
        Assert.Equal([first.ToString(), second.ToString()], DeliveryEnvelope.Parse("t", Assert.Single(f.SentText), f.Journal!.VerifyHandoff)
            .Where(e => e.Header is { From: not "system" }).Select(e => e.Header!.Id));
        var reads = f.Reads;
        f.Clock.Advance(TimeSpan.FromSeconds(20));
        await f.Pump.WhenIdleAsync();
        Assert.Equal(reads, f.Reads);
    }

    [Fact]
    public async Task A_wake_burst_during_a_read_has_one_flight_and_loses_no_pending_work()
    {
        await using var f = new Fake();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Reading = () => { entered.TrySetResult(); return release.Task; };
        var first = f.Offer();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 10; i++) { f.Pump.Wake("t"); }
        var second = f.Offer();
        Assert.Equal(1, f.Reads); Assert.Empty(f.Sent);
        release.SetResult();
        await f.Pump.WhenIdleAsync();
        Assert.Equal(["t"], f.Sent);
        Assert.Equal([first.ToString(), second.ToString()], DeliveryEnvelope.Parse("t", Assert.Single(f.SentText), f.Journal!.VerifyHandoff)
            .Where(e => e.Header is { From: not "system" }).Select(e => e.Header!.Id));
    }

    [Fact]
    public async Task Pending_retries_back_off_from_250ms_to_two_seconds_and_stop_after_drain()
    {
        await using var f = new Fake { Idle = false };
        f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Equal(1, f.Reads);
        f.Clock.Advance(TimeSpan.FromMilliseconds(249)); await f.Pump.WhenIdleAsync();
        Assert.Equal(1, f.Reads);
        foreach (var delay in new[] { 1, 500, 1000, 2000, 2000 })
        { var before = f.Reads; f.Clock.Advance(TimeSpan.FromMilliseconds(delay)); await f.Pump.WhenIdleAsync(); Assert.Equal(before + 1, f.Reads); }
        f.Idle = true; f.Clock.Advance(TimeSpan.FromSeconds(2)); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        var reads = f.Reads; f.Clock.Advance(TimeSpan.FromSeconds(20)); await f.Pump.WhenIdleAsync();
        Assert.Equal(reads, f.Reads);
    }

    [Fact]
    public async Task Unconfirmed_latches_survive_reoffers_removal_toggles_and_pump_recreation()
    {
        await using var f = new Fake { Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Unconfirmed)) };
        var first = f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Lane.Offer(first, "t", new("agent"), "body " + first, () => true).State);
        f.Offer(); f.Sessions.Change(removed: true); f.Sessions.Change();
        f.Flag = false; f.Pump.Wake("t"); f.Flag = true; f.Pump.Wake("t");
        f.Clock.Advance(TimeSpan.FromSeconds(20)); await f.Pump.WhenIdleAsync();
        await f.Pump.DisposeAsync(); f.Pump = new(f.Lane, f.Sessions, f.Logs.Add);
        f.Pump.Wake("t"); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        f.Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        f.Offer("other"); await f.Pump.WhenIdleAsync();
        Assert.Equal(["t", "other"], f.Sent);
    }

    [Fact]
    public async Task BeginStop_blocks_wakes_but_never_aborts_an_admitted_handoff()
    {
        await using var f = new Fake();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ReplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Sending = () => { entered.TrySetResult(); return release.Task; };
        f.Offer(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        f.Pump.BeginStop(); f.Offer(); f.Sessions.Change();
        f.Clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Single(f.Sent);
        release.SetResult(new(AnswerOutcome.Delivered)); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent); Assert.True(f.Lane.HasPending("t"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabling_or_stopping_during_refresh_sends_no_keys(bool stop)
    {
        await using var f = new Fake();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Reading = () => { entered.TrySetResult(); return release.Task; };
        f.Offer(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (stop) { f.Pump.BeginStop(); } else { f.Flag = false; }
        release.SetResult(); await f.Pump.WhenIdleAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(20)); await f.Pump.WhenIdleAsync();
        Assert.Empty(f.Sent); Assert.Equal(1, f.Reads);
        f.Flag = true; f.Pump.Wake("t"); await f.Pump.WhenIdleAsync();
        Assert.Equal(stop ? 0 : 1, f.Sent.Count);
    }

    [Fact]
    public async Task Journal_uncertainty_stops_all_sessions_and_survives_pump_recreation()
    {
        await using var f = new Fake { Idle = false };
        f.Offer(); f.Offer("other"); await f.Pump.WhenIdleAsync();
        f.FailWrite = true; f.Idle = true; f.Pump.Wake("t"); await f.Pump.WhenIdleAsync();
        Assert.Empty(f.Sent); Assert.True(f.Lane.JournalUncertain);
        Assert.Contains(f.Logs, s => s.Contains("IOException"));
        f.FailWrite = false; f.Pump.Wake("other"); f.Clock.Advance(TimeSpan.FromSeconds(20));
        await f.Pump.WhenIdleAsync();
        await f.Pump.DisposeAsync(); f.Pump = new(f.Lane, f.Sessions, f.Logs.Add);
        f.Pump.Wake("other"); await f.Pump.WhenIdleAsync();
        Assert.Empty(f.Sent);
    }

    [Fact]
    public async Task Disabled_and_removed_sessions_have_no_retry_timer_or_new_journal()
    {
        await using var f = new Fake { Flag = false };
        f.Pump.Wake("t"); await f.Pump.WhenIdleAsync(); Assert.Equal(0, f.Opens);
        f.Flag = true; f.Idle = false; f.Offer(); await f.Pump.WhenIdleAsync();
        var reads = f.Reads; f.Sessions.Change(removed: true);
        f.Clock.Advance(TimeSpan.FromSeconds(20)); await f.Pump.WhenIdleAsync();
        Assert.Equal(reads, f.Reads);
        f.Idle = true; f.Sessions.Change(); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
    }

    [Fact]
    public async Task A_refused_stop_leaves_the_pump_draining()
    {
        await using var f = new Fake();
        var delivery = f.Gate.TryEnterDelivery()!;
        var stops = new PlannedStops(f.Gate, TimeSpan.FromMilliseconds(50), _ => { }) { StopHeld = f.Pump.BeginStop };
        Assert.Null(await stops.PrepareStopAsync());
        delivery.Dispose();
        f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
    }

    [Fact]
    public async Task A_held_stop_lets_what_is_drained_stay_delivered_then_stops_the_pump()
    {
        await using var f = new Fake();
        f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        var stops = new PlannedStops(f.Gate, TimeSpan.FromSeconds(30), _ => { }) { StopHeld = f.Pump.BeginStop };
        var lease = await stops.PrepareStopAsync();
        Assert.NotNull(lease);
        // Released without the host exiting, as a stop the host then abandoned would be (the update apply or the restart handover throws):
        // BeginStop cannot be undone, so the pump stays stopped until the host restarts. That limit is in docs/message-delivery.md (#4519).
        lease.Dispose();
        var id = f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        Assert.True(f.Lane.HasPending("t"));
        Assert.Equal(DeliveryOfferState.Pending, f.Lane.Offer(id, "t", new("agent"), "body " + id, () => true).State);
        await f.Pump.DisposeAsync();
    }

    [Fact]
    public async Task The_stop_hook_waits_for_the_fence_and_never_runs_for_a_refused_restart()
    {
        await using var f = new Fake();
        var held = 0;
        var delivery = f.Gate.TryEnterDelivery()!;
        var stops = new PlannedStops(f.Gate, TimeSpan.FromSeconds(30), _ => { }) { StopHeld = () => held++ };
        var token = stops.RestartToken();
        var stopping = stops.PrepareStopAsync();
        Assert.False(stops.TryCommitRestart(token, () => { }));
        Assert.False(stopping.IsCompleted);
        Assert.Equal(0, held);
        delivery.Dispose();
        using var lease = await stopping;
        Assert.NotNull(lease);
        Assert.Equal(1, held);
    }

    [Fact]
    public async Task A_stop_hook_that_throws_never_refuses_the_stop()
    {
        await using var f = new Fake();
        var logs = new List<string>();
        var stops = new PlannedStops(f.Gate, TimeSpan.FromSeconds(30), logs.Add) { StopHeld = () => throw new InvalidOperationException("boom") };
        using var lease = await stops.PrepareStopAsync();
        Assert.NotNull(lease);
        Assert.Contains(logs, line => line.Contains("lane pump"));
    }

    [Fact]
    public async Task A_committed_restart_stops_the_pump_before_the_handover()
    {
        await using var f = new Fake();
        var order = new List<string>();
        var stops = new PlannedStops(f.Gate, TimeSpan.FromSeconds(30), _ => { }) { StopHeld = () => order.Add("pump") };
        Assert.True(stops.TryCommitRestart(stops.RestartToken(), () => order.Add("handover")));
        Assert.Equal(["pump", "handover"], order);
    }

    // Program's top-level code cannot be called from a test, so this pins the S6 wiring itself (#4519): the hook is set after the composition
    // exists, and the pump is declared after the composition so it is disposed first when the host run ends.
    [Fact]
    public void The_host_sets_the_stop_hook_after_building_the_lane_and_disposes_the_pump_before_the_composition()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var source = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs")).ReplaceLineEndings("\n");
        // Commented-out code is not wiring.
        var program = Regex.Replace(source, @"(?s:/\*.*?\*/)|(?m:^[ \t]*//.*$)", "");
        int At(string pattern) => Assert.Single(Regex.Matches(program, pattern, RegexOptions.Multiline)).Index;
        int Line(string statement) => At(@"^[ \t]*" + Regex.Escape(statement));
        var created = At(@"LiteComposition\.Create\(");
        var hook = Line("plannedStops.StopHeld = () => liteDeliver.Pump?.BeginStop();");
        var composition = Line("using var laneComposition = liteDeliver.Composition;");
        var pump = Line("await using var lanePump = liteDeliver.Pump;");
        Assert.True(created < hook && hook < composition && composition < pump);
        // The one assignment: a later one (null, or another hook) would replace it.
        At(@"\bStopHeld\s*(\?\?|\+|-)?=(?!=)");
    }
}
