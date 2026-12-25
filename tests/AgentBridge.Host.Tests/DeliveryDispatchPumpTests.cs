using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class DeliveryDispatchPumpTests
{
    [Fact]
    public async Task Parked_handoff_retries_with_reason_on_timer_and_session_change_then_drains_fresh_work()
    {
        await using var f = new Fake();
        var tries = 0; var empty = false;
        f.Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Unconfirmed)
        { ResumeHandoff = () => { tries++; return Task.FromResult<string?>(empty ? null : "composer-unverified"); } });
        var original = f.Offer();
        await f.Pump.WhenIdleAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(1)); await f.Pump.WhenIdleAsync();
        Assert.True(tries > 0);
        Assert.Contains(f.Logs, line => line.Contains("lane parked t reason=composer-unverified"));
        var prior = tries;
        f.Sessions.Change(); await f.Pump.WhenIdleAsync();
        Assert.True(tries > prior);
        Assert.Single(f.Logs, line => line.Contains("lane parked", StringComparison.Ordinal));
        f.Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        var fresh = f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        empty = true; f.Sessions.Change(); await f.Pump.WhenIdleAsync();
        Assert.Equal(2, f.Sent.Count);
        Assert.Equal((DeliveryOfferState.Unconfirmed, DeliveryOfferState.Delivered),
            (f.Lane.Status(original, "t", new("agent"))!.State, f.Lane.Status(fresh, "t", new("agent"))!.State));
    }

    [Fact]
    public async Task A_typed_send_submitted_after_the_watch_window_is_delivered_on_its_next_session_change_without_a_screen_read()
    {
        // #6858: past WatchFor nothing is pending, but the session's own change still reads the lingering watch, keyless.
        await using var f = new Fake();
        bool? recorded = null;
        f.Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Unconfirmed) { Recorded = () => recorded });
        var sent = f.Offer(); await f.Pump.WhenIdleAsync();
        for (var i = 0; i < 3; i++) { f.Clock.Advance(TimeSpan.FromSeconds(2)); await f.Pump.WhenIdleAsync(); }
        f.Clock.Advance(TimeSpan.FromMinutes(6)); await f.Pump.WhenIdleAsync();
        Assert.False(f.Lane.HasPending("t"));
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Lane.Status(sent, "t", new("agent"))!.State);
        var reads = f.Reads;
        f.Sessions.Change(); await f.Pump.WhenIdleAsync();
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Lane.Status(sent, "t", new("agent"))!.State);
        recorded = true; f.Sessions.Change(); await f.Pump.WhenIdleAsync();
        Assert.Equal(DeliveryOfferState.Delivered, f.Lane.Status(sent, "t", new("agent"))!.State);
        Assert.Equal(reads, f.Reads);
        Assert.Single(f.Sent);
    }
    sealed class Source : ISessionSource
    {
        public long Revision { get; private set; }
        public readonly HashSet<string> Removed = [];
        public event EventHandler<SessionChange>? Changed;
        public void Change(string id = "t", bool removed = false)
        {
            if (removed) { Removed.Add(id); } else { Removed.Remove(id); }
            Changed?.Invoke(this, new(removed ? SessionChangeKind.Removed : SessionChangeKind.Upserted, id, null, ++Revision));
        }
        public IReadOnlyList<Session> Snapshot() => [];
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
        public readonly Source Sessions;
        public readonly List<string> Sent = [];
        public readonly ConcurrentQueue<string> Logs = [];
        public readonly List<string> SentText = [];
        public readonly DeliveryGate Gate;
        public DeliveryJournal? Journal;
        public readonly LaneComposition Lane;
        public DeliveryDispatchPump Pump;
        public bool? Idle = true, Empty = true;
        public bool Flag = true, FailWrite;
        public int Reads, Opens, SettingsReads, Writes;
        public Func<Task> Reading = () => Task.CompletedTask;
        public Func<Task> BeforeHandoff = () => Task.CompletedTask;
        public Func<Task<ReplyResult>> Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        public Fake(Source? sessions = null, bool recovery = false, bool flag = true, bool startHeld = false)
        {
            Sessions = sessions ?? new();
            Flag = flag;
            Gate = new(Clock);
            Lane = new(() => { SettingsReads++; return new AgentMessagingSettings { LaneDelivery = Flag }; }, () => true, Gate, this,
                new LaneScreens(async (_, _) => { Interlocked.Increment(ref Reads); await Reading(); return (Idle, Empty); }, Clock)
                { TargetFailure = id => Sessions.Removed.Contains(id) ? "targetEnded" : null },
                "unused", Logs.Enqueue, Clock, () => { Opens++; return Journal = new(new byte[32],
                    _ => { if (FailWrite) { throw new IOException("fake disk"); } Interlocked.Increment(ref Writes); }, _ => { }); },
                () => new(new byte[32], _ => { }, _ => { }),
                recovery: recovery ? _ => (() => true, () => false) : null);
            Pump = new(Lane, Sessions, Logs.Enqueue, startHeld);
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
                await BeforeHandoff();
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
        Assert.DoesNotContain(f.Logs, line => line.Contains("lane parked", StringComparison.Ordinal));
        f.Idle = true; f.Sessions.Change();
        await f.Pump.WhenIdleAsync();
        Assert.Equal(["t"], f.Sent);
        Assert.Equal([first.ToString(), second.ToString()], DeliveryEnvelope.Parse("t", Assert.Single(f.SentText), f.Journal!.VerifyHandoff)
            .Where(e => e.Header is not null).Select(e => e.Header!.Id));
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
            .Where(e => e.Header is not null).Select(e => e.Header!.Id));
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
    public async Task Only_the_unconfirmed_UUID_stays_latched_across_reoffers_removal_toggles_and_pump_recreation()
    {
        await using var f = new Fake { Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Unconfirmed)) };
        var first = f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Lane.Offer(first, "t", new("agent"), "body " + first, () => true).State);
        f.Idle = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Reading = () => { entered.TrySetResult(); return release.Task; };
        var second = f.Offer(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        f.Sessions.Change(removed: true); f.Sessions.Change();
        release.SetResult();
        f.Flag = false; f.Pump.Wake("t"); f.Flag = true; f.Pump.Wake("t");
        f.Clock.Advance(TimeSpan.FromSeconds(20)); await f.Pump.WhenIdleAsync();
        await f.Pump.DisposeAsync(); f.Pump = new(f.Lane, f.Sessions, f.Logs.Enqueue);
        f.Pump.Wake("t"); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        f.Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        f.Idle = true; f.Sessions.Change(); await f.Pump.WhenIdleAsync();
        Assert.Equal(["t", "t"], f.Sent);
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Lane.Offer(first, "t", new("agent"), "body " + first, () => true).State);
        Assert.Equal(DeliveryOfferState.Delivered, f.Lane.Status(second, "t", new("agent"))!.State);
        Assert.DoesNotContain(first.ToString(), f.SentText[1]);
        Assert.Contains(second.ToString(), f.SentText[1]);
        f.Offer("other"); await f.Pump.WhenIdleAsync();
        Assert.Equal(["t", "t", "other"], f.Sent);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(null, true)]
    [InlineData(true, null)]
    public async Task An_offer_during_an_unconfirmed_handoff_waits_for_the_next_safe_screen(bool? idle, bool? empty)
    {
        await using var f = new Fake();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ReplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Sending = () => { entered.TrySetResult(); return release.Task; };
        var first = f.Offer(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = f.Offer();
        f.Idle = idle; f.Empty = empty;
        release.SetResult(new(AnswerOutcome.Unconfirmed));
        await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Lane.Status(first, "t", new("agent"))!.State);
        Assert.Equal(DeliveryOfferState.Pending, f.Lane.Status(second, "t", new("agent"))!.State);
        f.Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        f.Idle = true; f.Empty = true; f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Pump.WhenIdleAsync();
        // Audit item 3: keys went, so the lane stays parked until an empty composer read that began after the park.
        Assert.Single(f.Sent);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Pump.WhenIdleAsync();
        Assert.Equal(["t", "t"], f.Sent);
        Assert.Equal(DeliveryOfferState.Delivered, f.Lane.Status(second, "t", new("agent"))!.State);
        Assert.DoesNotContain(first.ToString(), f.SentText[1]);
        Assert.Contains(second.ToString(), f.SentText[1]);
    }

    [Theory]
    [InlineData("unknown", false)]
    [InlineData("running", false)]
    [InlineData("faulted", false)]
    [InlineData("exited", true)]
    public async Task A_returned_unconfirmed_result_still_requires_proof_that_the_failed_worker_exited(string worker, bool exited)
    {
        await using var f = new Fake();
        Task? proof = worker switch
        {
            "unknown" => null,
            "running" => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task,
            "faulted" => Task.FromException(new IOException("fake worker proof")),
            _ => Task.CompletedTask,
        };
        f.Sending = () =>
        {
            f.Gate.MarkWorkerUncertain(proof);
            return Task.FromResult(new ReplyResult(AnswerOutcome.Unconfirmed));
        };
        var first = f.Offer(); await f.Pump.WhenIdleAsync();
        f.Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        // Past the typed-unconfirmed park (audit item 3): only the worker proof decides what follows.
        f.Clock.Advance(TimeSpan.FromSeconds(4));
        var offered = f.Lane.Offer(Guid.NewGuid(), "t", new("agent"), "later", () => true);
        await f.Pump.WhenIdleAsync();
        Assert.Equal(exited ? 2 : 1, f.Sent.Count);
        Assert.Equal(exited ? DeliveryOfferState.Pending : DeliveryOfferState.Refused, offered.State);
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Lane.Status(first, "t", new("agent"))!.State);
        if (exited) { Assert.Null(f.Lane.DeliveryStopped); }
        if (!exited)
        {
            Assert.Equal(DeliveryOfferState.Refused, f.Lane.Offer(Guid.NewGuid(), "other", new("agent"), "later", () => true).State);
            Assert.Equal("worker", f.Lane.DeliveryStopped?.Reason);
            await f.Pump.DisposeAsync(); f.Pump = new(f.Lane, f.Sessions, f.Logs.Enqueue);
            Assert.Equal(DeliveryOfferState.Refused, f.Lane.Offer(Guid.NewGuid(), "other", new("agent"), "later", () => true).State);
            Assert.Single(f.Sent);
        }
    }

    [Theory]
    [InlineData("unknown", false)]
    [InlineData("running", false)]
    [InlineData("faulted", false)]
    [InlineData("exited", true)]
    public async Task A_resumed_target_waiting_to_type_rechecks_another_targets_failed_worker(string worker, bool exited)
    {
        await using var f = new Fake { Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Unconfirmed)) };
        var old = f.Offer(); await f.Pump.WhenIdleAsync();
        // Past the typed-unconfirmed park (audit item 3), so "t" may type again once the worker proof allows.
        f.Clock.Advance(TimeSpan.FromSeconds(4)); await f.Pump.WhenIdleAsync();
        Task? proof = worker switch
        {
            "unknown" => null,
            "running" => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task,
            "faulted" => Task.FromException(new IOException("fake worker proof")),
            _ => Task.CompletedTask,
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Gate.TypingQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Sending = async () =>
        {
            entered.TrySetResult();
            await release.Task;
            f.Gate.MarkWorkerUncertain(proof);
            f.Sending = () => Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
            return new(AnswerOutcome.Unconfirmed);
        };
        Guid fresh;
        var other = f.Offer("other");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fresh = f.Offer();
            await f.Gate.TypingQueued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.TrySetResult(); }
        await f.Pump.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(exited ? new[] { "t", "other", "t" } : new[] { "t", "other" }, f.Sent);
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Lane.Status(old, "t", new("agent"))!.State);
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Lane.Status(other, "other", new("agent"))!.State);
        Assert.Equal(exited ? DeliveryOfferState.Delivered : DeliveryOfferState.Pending, f.Lane.Status(fresh, "t", new("agent"))!.State);
        Assert.DoesNotContain(fresh.ToString(), f.SentText[1]);
        if (exited) { Assert.Contains(fresh.ToString(), f.SentText[2]); }
        else { Assert.Equal(DeliveryState.Enqueued, f.Journal!.State("t", fresh.ToString())); }
    }

    [Fact]
    public async Task BeginStop_blocks_wakes_but_never_aborts_an_admitted_handoff()
    {
        await using var f = new Fake();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ReplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Sending = () => { entered.TrySetResult(); return release.Task; };
        f.Offer(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        f.Offer();
        f.Pump.BeginStop();
        var writes = f.Writes;
        try
        {
            Assert.Equal(DeliveryOfferState.Refused, f.Lane.Offer(Guid.NewGuid(), "t", new("agent"), "later", () => true).State);
            Assert.Equal(writes + 1, f.Writes);
            f.Sessions.Change();
            f.Clock.Advance(TimeSpan.FromSeconds(20));
            Assert.Single(f.Sent);
        }
        finally { release.TrySetResult(new(AnswerOutcome.Delivered)); }
        await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent); Assert.True(f.Lane.HasPending("t"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pump_stopped_before_its_first_offer_refuses_without_opening_a_journal(bool urgent)
    {
        await using var f = new Fake();
        f.Pump.BeginStop();
        var status = f.Lane.Offer(Guid.NewGuid(), "t", new("agent"), "body", () => true,
            priority: urgent ? new("urgent", "stop stale work") : null);
        Assert.Equal(DeliveryOfferState.Refused, status.State);
        Assert.Contains("stopped", status.Reason);
        Assert.Equal(0, f.Opens);
        Assert.Equal(0, f.Writes);
        Assert.False(f.Lane.HasPending("t"));
        Assert.Empty(f.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_during_the_admission_fence_refuses_before_enqueue(bool urgent)
    {
        await using var f = new Fake();
        Assert.Equal(LaneStatus.Ready, f.Lane.Resolve().Status);
        var writes = f.Writes; var offered = 0;
        f.Lane.Offered += _ => offered++;
        var id = Guid.NewGuid();
        var status = f.Lane.Offer(id, "t", new("agent"), "body",
            () => { f.Pump.BeginStop(); return true; },
            priority: urgent ? new("urgent", "stop stale work") : null);
        Assert.Equal(DeliveryOfferState.Refused, status.State);
        Assert.Contains("stopped", status.Reason);
        Assert.Equal(writes + 1, f.Writes);
        Assert.Equal(status.Code, f.Journal!.Terminal(id, "t", new("agent"))!.Code);
        Assert.Equal(0, offered);
        Assert.False(f.Lane.HasPending("t"));
        Assert.Empty(f.Sent);
    }

    [Fact]
    public async Task Stopping_after_admission_does_not_revoke_the_handoff_fence()
    {
        await using var f = new Fake();
        f.BeforeHandoff = () => { f.Pump.BeginStop(); return Task.CompletedTask; };
        var id = f.Offer();
        await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        Assert.Equal(DeliveryOfferState.Delivered, f.Lane.Status(id, "t", new("agent"))!.State);
    }

    [Fact]
    public async Task A_pump_fault_closes_admission_even_for_a_new_composition_on_the_same_host_run()
    {
        await using var f = new Fake { BeforeHandoff = () => throw new IOException("replier failed") };
        var original = f.Offer();
        await f.Pump.WhenIdleAsync();
        Assert.Contains(f.Logs, line => line.Contains("lane pump failed (IOException)"));
        var since = f.Clock.GetUtcNow();
        Assert.Equal(("pump-exception", since), f.Lane.DeliveryStopped);
        Assert.Equal(DeliveryOfferState.Pending, f.Lane.Status(original, "t", new("agent"))!.State);
        var writes = f.Writes;
        f.Flag = false; f.Flag = true;
        Assert.Equal(DeliveryOfferState.Refused, f.Lane.Offer(Guid.NewGuid(), "other", new("agent"), "body", () => true).State);
        Assert.Equal(writes + 1, f.Writes);
        await f.Pump.DisposeAsync();
        await using var replacement = new Fake(f.Sessions);
        Assert.Equal(DeliveryOfferState.Refused, replacement.Lane.Offer(Guid.NewGuid(), "other", new("agent"), "body", () => true).State);
        Assert.Equal(0, replacement.Opens);
        Assert.Equal(("pump-exception", since), replacement.Lane.DeliveryStopped);
        Assert.Empty(f.Sent);
        Assert.Empty(replacement.Sent);
    }

    // A lane doubt that already cleared must not back-date a later pump crash.
    [Fact]
    public async Task A_pump_crash_after_a_cleared_worker_doubt_is_stamped_when_it_crashed()
    {
        await using var f = new Fake { Idle = false, BeforeHandoff = () => throw new IOException("replier failed") };
        f.Offer(); await f.Pump.WhenIdleAsync();
        var worker = new TaskCompletionSource();
        f.Gate.MarkWorkerUncertain(worker.Task);
        Assert.Equal("worker", f.Lane.DeliveryStopped?.Reason);
        worker.SetResult();
        f.Clock.Advance(TimeSpan.FromMinutes(5)); await f.Pump.WhenIdleAsync();
        f.Idle = true; f.Pump.Wake("t"); await f.Pump.WhenIdleAsync();
        Assert.Contains(f.Logs, line => line.Contains("lane pump failed (IOException)"));
        Assert.Equal(("pump-exception", f.Clock.GetUtcNow()), f.Lane.DeliveryStopped);
    }

    [Fact]
    public async Task A_journal_failure_after_a_worker_stop_is_reported_as_journal_since_the_first_stop()
    {
        await using var f = new Fake();
        f.Sending = () => { f.Gate.MarkWorkerUncertain(null); return Task.FromResult(new ReplyResult(AnswerOutcome.Unconfirmed)); };
        f.Offer(); await f.Pump.WhenIdleAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(4));
        f.Lane.Offer(Guid.NewGuid(), "t", new("agent"), "later", () => true); await f.Pump.WhenIdleAsync();
        var stop = f.Lane.DeliveryStopped;
        Assert.Equal("worker", stop?.Reason);
        f.Clock.Advance(TimeSpan.FromMinutes(1)); f.FailWrite = true;
        try { f.Lane.Offer(Guid.NewGuid(), "other", new("agent"), "later", () => true); } catch (IOException) { }
        Assert.True(f.Lane.JournalUncertain);
        Assert.Equal(("journal", stop!.Value.Since), f.Lane.DeliveryStopped);
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Delivered")]
    [InlineData("Unconfirmed")]
    public async Task Stopping_preserves_bound_prior_outcomes_but_not_permission_for_a_new_offer(string outcomeName)
    {
        var outcome = Enum.Parse<DeliveryOfferState>(outcomeName);
        await using var f = new Fake { Idle = outcome != DeliveryOfferState.Pending,
            Sending = () => Task.FromResult(new ReplyResult(outcome == DeliveryOfferState.Unconfirmed ? AnswerOutcome.Unconfirmed : AnswerOutcome.Delivered)) };
        var id = f.Offer();
        await f.Pump.WhenIdleAsync();
        f.Pump.BeginStop();
        var writes = f.Writes;
        Assert.Equal(outcome, f.Lane.Offer(id, "t", new("agent"), "body " + id, () => false).State);
        Assert.Equal(DeliveryOfferState.Refused, f.Lane.Offer(id, "t", new("other"), "body " + id, () => true).State);
        Assert.Equal(DeliveryOfferState.Refused, f.Lane.Offer(id, "t", new("agent"), "different", () => true).State);
        Assert.Equal(DeliveryOfferState.Refused, f.Lane.Offer(id, "other", new("agent"), "body " + id, () => true).State);
        Assert.Equal(writes, f.Writes);
        Assert.Equal(DeliveryOfferState.Refused, f.Lane.Offer(Guid.NewGuid(), "other", new("agent"), "body", () => true).State);
        Assert.Equal(writes + 1, f.Writes);
        Assert.False(f.Lane.HasPending("other"));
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

    [Theory, InlineData(false), InlineData(true)]
    public async Task Journal_uncertainty_stops_all_sessions_and_survives_pump_recreation(bool ended)
    {
        await using var f = new Fake { Idle = false };
        var first = f.Offer(); f.Offer("other"); await f.Pump.WhenIdleAsync();
        Assert.Null(f.Lane.DeliveryStopped);
        f.FailWrite = true; f.Idle = true; var since = f.Clock.GetUtcNow();
        if (ended) { f.Sessions.Change(removed: true); } else { f.Pump.Wake("t"); }
        await f.Pump.WhenIdleAsync();
        if (ended) { Assert.True(f.Lane.HasPending("t")); Assert.Null(f.Lane.Status(first, "t", new("agent"))!.Code); }
        Assert.Empty(f.Sent); Assert.True(f.Lane.JournalUncertain);
        Assert.Contains(f.Logs, s => s.Contains("IOException"));
        f.FailWrite = false; f.Pump.Wake("other"); f.Clock.Advance(TimeSpan.FromSeconds(20));
        await f.Pump.WhenIdleAsync();
        await f.Pump.DisposeAsync(); f.Pump = new(f.Lane, f.Sessions, f.Logs.Enqueue);
        f.Pump.Wake("other"); await f.Pump.WhenIdleAsync();
        Assert.Empty(f.Sent);
        Assert.Equal(("journal", since), f.Lane.DeliveryStopped);
    }

    [Fact]
    public async Task Disabled_targets_open_no_journal_and_removed_targets_settle_once_without_retrying()
    {
        await using var f = new Fake { Flag = false };
        f.Pump.Wake("t"); await f.Pump.WhenIdleAsync(); Assert.Equal(0, f.Opens);
        f.Flag = true; f.Idle = false; var id = f.Offer(); var second = f.Offer(); await f.Pump.WhenIdleAsync();
        var reads = f.Reads; f.Sessions.Change(removed: true);
        await f.Pump.WhenIdleAsync();
        Assert.Equal(reads + 1, f.Reads);
        Assert.Equal("targetEnded", f.Lane.Status(id, "t", new("agent"))!.Code);
        Assert.Equal("targetEnded", f.Lane.Status(second, "t", new("agent"))!.Code);
        var writes = f.Writes;
        f.Clock.Advance(TimeSpan.FromMinutes(10)); await f.Pump.WhenIdleAsync();
        Assert.Equal(reads + 1, f.Reads); Assert.Equal(writes, f.Writes);
        f.Idle = true; f.Sessions.Change(); await f.Pump.WhenIdleAsync();
        Assert.Empty(f.Sent); Assert.False(f.Lane.HasPending("t"));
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
    public async Task Releasing_a_failed_update_stop_rearms_pending_work_and_admission()
    {
        await using var f = new Fake();
        f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        var stops = new PlannedStops(f.Gate, TimeSpan.FromSeconds(30), _ => { })
        { StopHeld = f.Pump.BeginStop, StopAborted = f.Pump.AbortStop };
        f.Idle = false;
        var pending = f.Offer();
        await f.Pump.WhenIdleAsync();
        var lease = await stops.PrepareStopAsync();
        Assert.NotNull(lease);
        f.Idle = true;
        f.Sessions.Change();
        await f.Pump.WhenIdleAsync();
        Assert.Single(f.Sent);
        lease.Dispose();
        await f.Pump.WhenIdleAsync();
        Assert.Equal(2, f.Sent.Count);
        Assert.Equal(DeliveryOfferState.Delivered, f.Lane.Status(pending, "t", new("agent"))!.State);
        f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Equal(3, f.Sent.Count);
    }

    [Fact]
    public async Task A_throwing_restart_handover_releases_the_fence_and_rearms_pending_work()
    {
        await using var f = new Fake { Idle = false };
        var pending = f.Offer(); await f.Pump.WhenIdleAsync();
        var stops = new PlannedStops(f.Gate, TimeSpan.FromSeconds(5), f.Logs.Enqueue)
        { StopHeld = f.Pump.BeginStop, StopAborted = f.Pump.AbortStop };
        using var ending = new CancellationTokenSource();
        var restart = new SettledRestart(null, () => { f.Idle = true; throw new IOException("fake handover"); },
            ending.Cancel, ending.Token, ct => f.Gate.PrepareStopAsync(TimeSpan.FromSeconds(5), ct), stops.TryCommitRestart);
        await Assert.ThrowsAsync<IOException>(() => restart.RunAsync(stops.RestartToken()));
        Assert.False(ending.IsCancellationRequested);
        await f.Pump.WhenIdleAsync();
        f.Clock.Advance(TimeSpan.FromSeconds(2)); await f.Pump.WhenIdleAsync();
        Assert.Equal(DeliveryOfferState.Delivered, f.Lane.Status(pending, "t", new("agent"))!.State);
        f.Offer(); await f.Pump.WhenIdleAsync();
        Assert.Equal(2, f.Sent.Count);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_start_requested_during_or_after_quiescence_drains_without_another_event(bool during)
    {
        await using var f = new Fake(startHeld: true);
        var pending = f.Offer();
        f.Pump.BeginStop();
        if (during) { f.Pump.Start(); }
        await f.Pump.WhenIdleAsync();
        Assert.Empty(f.Sent);
        f.Pump.AbortStop();
        if (!during)
        {
            await f.Pump.WhenIdleAsync();
            Assert.Empty(f.Sent);
            f.Pump.Start();
        }
        await f.Pump.WhenIdleAsync();
        Assert.Equal(DeliveryOfferState.Delivered, f.Lane.Status(pending, "t", new("agent"))!.State);
        Assert.Single(f.Sent);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_throwing_abort_hook_is_logged_without_blocking_a_later_stop_or_hiding_the_handover_error(bool restart)
    {
        await using var f = new Fake();
        var stops = new PlannedStops(f.Gate, TimeSpan.FromSeconds(5), f.Logs.Enqueue)
        { StopAborted = () => throw new InvalidOperationException("fake abort") };
        if (restart)
        {
            var failure = new IOException("fake handover");
            Assert.Same(failure, Assert.Throws<IOException>(() =>
                stops.TryCommitRestart(stops.RestartToken(), () => throw failure)));
        }
        else
        {
            var lease = await stops.PrepareStopAsync();
            Assert.NotNull(lease);
            lease.Dispose();
        }
        using var next = await stops.PrepareStopAsync();
        Assert.NotNull(next);
        Assert.Contains(f.Logs, line => line.Contains("did not abort its stop: InvalidOperationException", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Aborting_a_planned_stop_never_clears_journal_or_worker_uncertainty(bool journal)
    {
        await using var f = new Fake { Idle = false };
        f.Offer(); await f.Pump.WhenIdleAsync();
        var stops = new PlannedStops(f.Gate, TimeSpan.FromSeconds(5), f.Logs.Enqueue)
        { StopHeld = f.Pump.BeginStop, StopAborted = f.Pump.AbortStop };
        var lease = await stops.PrepareStopAsync();
        Assert.NotNull(lease);
        if (journal)
        {
            f.FailWrite = true;
            Assert.Throws<IOException>(() => f.Lane.Offer(Guid.NewGuid(), "t", new("agent"), "later", () => true));
            f.FailWrite = false;
        }
        else { f.Gate.MarkWorkerUncertain(null); }
        var reason = f.Lane.DeliveryStopped;
        f.Idle = true; lease.Dispose(); lease.Dispose();
        f.Pump.AbortStop(); f.Sessions.Change(); f.Clock.Advance(TimeSpan.FromSeconds(20));
        await f.Pump.WhenIdleAsync();
        Assert.NotNull(reason);
        Assert.Equal(reason, f.Lane.DeliveryStopped);
        Assert.Empty(f.Sent);
        if (journal)
        {
            Assert.Throws<InvalidOperationException>(() => f.Lane.Offer(Guid.NewGuid(), "other", new("agent"), "later", () => true));
        }
        else { Assert.Equal(DeliveryOfferState.Refused, f.Lane.Offer(Guid.NewGuid(), "other", new("agent"), "later", () => true).State); }
    }

    [Fact]
    public async Task Aborting_cannot_restart_a_faulted_or_disposed_pump()
    {
        await using var f = new Fake { BeforeHandoff = () => throw new IOException("fake worker") };
        f.Offer(); await f.Pump.WhenIdleAsync();
        var reason = f.Lane.DeliveryStopped;
        f.Pump.BeginStop(); f.Pump.AbortStop();
        Assert.Equal(reason, f.Lane.DeliveryStopped);
        Assert.Empty(f.Sent);
        await using var healthy = new Fake { Idle = false };
        healthy.Offer(); await healthy.Pump.WhenIdleAsync();
        healthy.Pump.BeginStop(); await healthy.Pump.DisposeAsync();
        healthy.Idle = true; healthy.Pump.AbortStop(); healthy.Sessions.Change();
        await healthy.Pump.WhenIdleAsync();
        Assert.Empty(healthy.Sent);
        Assert.Equal(DeliveryOfferState.Refused, healthy.Lane.Offer(Guid.NewGuid(), "t", new("agent"), "later", () => true).State);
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
        var abort = Line("plannedStops.StopAborted = () => liteDeliver.Pump?.AbortStop();");
        var composition = Line("using var laneComposition = liteDeliver.Composition;");
        var pump = Line("await using var lanePump = liteDeliver.Pump;");
        Assert.True(created < hook && hook < composition && composition < pump);
        Assert.True(hook < abort && abort < composition);
        Assert.True(Line("startGate.Serving();") < Line("tail.Run(\"lane pump\", () => lanePump?.Start(background: true));"));
        // The one assignment: a later one (null, or another hook) would replace it.
        At(@"\bStopHeld\s*(\?\?|\+|-)?=(?!=)");
        At(@"\bStopAborted\s*(\?\?|\+|-)?=(?!=)");
    }
}
