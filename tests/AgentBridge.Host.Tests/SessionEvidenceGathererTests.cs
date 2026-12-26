using System.Collections.Concurrent;
using AgentBridge.Host.Supervision;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionEvidenceGathererTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-06T02:00:00Z");
    static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    static readonly Guid HostRun = Guid.NewGuid(), Launch = Guid.NewGuid(), Source = Guid.NewGuid();
    readonly SkewedClock clock = new(Now);
    readonly List<SessionHealthIdentity> listed = [Target(1), Target(2), Target(3)];
    readonly ConcurrentDictionary<SessionHealthIdentity, int> reads = new();
    Func<SessionHealthIdentity, CancellationToken, Task<SessionHealthObservation?>?> special = (_, _) => null;

    static SessionHealthIdentity Target(int n) => new("fixture", HostRun,
        $"12345678-1234-1234-1234-{n:D12}", Launch, new(40 + n, Now.AddHours(-1)));

    SessionHealthObservation Idle(SessionHealthIdentity id, long revision) =>
        new(id, Source, revision, revision, clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1))
        { Complete = true, VerifiedIdle = true };

    SessionEvidenceGatherer Gatherer() => new(() => listed.ToArray(), (id, cancel) =>
    {
        var count = reads.AddOrUpdate(id, 1, (_, n) => n + 1);
        return special(id, cancel) ?? Task.FromResult<SessionHealthObservation?>(Idle(id, count));
    }, Budget, clock);

    static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task One_tick_reads_every_listed_session_once_and_publishes_current_health()
    {
        var gatherer = Gatherer();
        var snapshot = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(1, snapshot.Tick);
        Assert.Equal(0, snapshot.PendingReads);
        Assert.Same(snapshot, gatherer.Current);
        Assert.Equal(listed.Count, snapshot.Sessions.Count);
        Assert.All(listed, id =>
        {
            Assert.Equal(1, reads[id]);
            Assert.Equal(SessionHealthEvidence.Current, snapshot.Sessions[id].Evidence);
            Assert.Equal(SessionHealthKind.Idle, snapshot.Sessions[id].Kind);
        });
    }

    [Fact]
    public async Task A_hung_read_cannot_stall_the_other_sessions_past_the_shared_deadline()
    {
        var hung = listed[1];
        var told = new TaskCompletionSource();
        special = (id, cancel) =>
        {
            if (id != hung) return null;
            cancel.Register(() => told.TrySetResult());
            return new TaskCompletionSource<SessionHealthObservation?>().Task;
        };
        var gatherer = Gatherer();
        var tick = gatherer.TickAsync(CancellationToken.None);
        await WaitUntil(() => gatherer.PendingReads == 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gatherer.TickAsync(CancellationToken.None));
        clock.Advance(Budget);
        var snapshot = await tick.WaitAsync(Wait);
        Assert.Equal(SessionHealthEvidence.Unknown, snapshot.Sessions[hung].Evidence);
        Assert.Null(snapshot.Sessions[hung].Kind);
        Assert.All(listed.Where(id => id != hung),
            id => Assert.Equal(SessionHealthEvidence.Current, snapshot.Sessions[id].Evidence));
        Assert.Equal(1, snapshot.PendingReads);
        await told.Task.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_read_still_running_from_an_earlier_tick_is_never_stacked_with_another()
    {
        var hung = listed[0];
        var release = new TaskCompletionSource<SessionHealthObservation?>();
        special = (id, _) => id == hung && reads[id] == 1 ? release.Task : null;
        var gatherer = Gatherer();
        var first = gatherer.TickAsync(CancellationToken.None);
        await WaitUntil(() => gatherer.PendingReads == 1);
        clock.Advance(Budget);
        await first.WaitAsync(Wait);

        var second = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(1, reads[hung]);
        Assert.Equal(2, reads[listed[1]]);
        Assert.Equal(SessionHealthEvidence.Unknown, second.Sessions[hung].Evidence);
        Assert.Equal(1, second.PendingReads);

        release.SetResult(null);
        await WaitUntil(() => gatherer.PendingReads == 0);
        var third = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(2, reads[hung]);
        Assert.Equal(SessionHealthEvidence.Current, third.Sessions[hung].Evidence);
    }

    [Fact]
    public async Task A_read_whose_cancel_callback_throws_or_blocks_cannot_hold_the_tick()
    {
        var gate = new ManualResetEventSlim();
        special = (id, cancel) =>
        {
            if (id == listed[0]) cancel.Register(() => throw new IOException("callback failed"));
            if (id == listed[1]) cancel.Register(() => gate.Wait());
            return id == listed[2] ? null : new TaskCompletionSource<SessionHealthObservation?>().Task;
        };
        var gatherer = Gatherer();
        try
        {
            var tick = gatherer.TickAsync(CancellationToken.None);
            await WaitUntil(() => gatherer.PendingReads == 2);
            clock.Advance(Budget);
            await tick.WaitAsync(Wait);
            special = (_, _) => null;
            var next = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
            Assert.Equal(2, next.Tick);
            Assert.Equal(2, reads[listed[2]]);
        }
        finally { gate.Set(); }
    }

    // Registers cooperative, blocking (and throwing), then cooperative cancel callbacks in that order,
    // so one cooperative read sits behind the blocking callback whichever order a shared source runs them.
    Task BlockOneReadBetweenTwoCooperativeReads(ManualResetEventSlim gate)
    {
        var steps = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource()).ToArray();
        async Task<SessionHealthObservation?> First(int i, CancellationToken cancel)
        {
            if (i > 0) await steps[i - 1].Task;
            var done = new TaskCompletionSource<SessionHealthObservation?>();
            if (i == 1)
            {
                cancel.Register(() => gate.Wait());
                cancel.Register(() => throw new IOException("callback failed"));
            }
            else cancel.Register(() => done.TrySetCanceled(cancel));
            steps[i].SetResult();
            return await done.Task;
        }
        special = (id, cancel) => reads[id] == 1 ? First(listed.IndexOf(id), cancel) : null;
        return steps[2].Task;
    }

    [Fact]
    public async Task Caller_cancellation_reaches_every_read_without_running_a_blocking_callback_inline()
    {
        var gate = new ManualResetEventSlim();
        var registered = BlockOneReadBetweenTwoCooperativeReads(gate);
        var gatherer = Gatherer();
        using var caller = new CancellationTokenSource();
        try
        {
            var tick = gatherer.TickAsync(caller.Token);
            await registered.WaitAsync(Wait);
            await Task.Run(caller.Cancel).WaitAsync(Wait);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tick.WaitAsync(Wait));
            await WaitUntil(() => gatherer.PendingReads == 1);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public async Task An_overrun_cancels_every_read_even_when_another_reads_callback_blocks()
    {
        var gate = new ManualResetEventSlim();
        var registered = BlockOneReadBetweenTwoCooperativeReads(gate);
        var gatherer = Gatherer();
        try
        {
            var tick = gatherer.TickAsync(CancellationToken.None);
            await registered.WaitAsync(Wait);
            clock.Advance(Budget);
            await tick.WaitAsync(Wait);
            await WaitUntil(() => gatherer.PendingReads == 1);
            var next = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
            Assert.Equal([2, 1, 2], listed.Select(id => reads[id]));
            Assert.Equal(SessionHealthEvidence.Current, next.Sessions[listed[0]].Evidence);
            Assert.Equal(SessionHealthEvidence.Unknown, next.Sessions[listed[1]].Evidence);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public async Task A_failed_or_empty_read_leaves_only_that_session_unknown()
    {
        var gatherer = Gatherer();
        await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        special = (id, _) => id == listed[0] ? throw new IOException("read failed")
            : id == listed[1] ? Task.FromResult<SessionHealthObservation?>(null) : null;
        var snapshot = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(SessionHealthEvidence.Unknown, snapshot.Sessions[listed[0]].Evidence);
        Assert.Equal(SessionHealthEvidence.Unknown, snapshot.Sessions[listed[1]].Evidence);
        Assert.Null(snapshot.Sessions[listed[0]].Age);
        Assert.Equal(SessionHealthEvidence.Current, snapshot.Sessions[listed[2]].Evidence);
        Assert.Equal(0, snapshot.PendingReads);
    }

    [Fact]
    public async Task Each_tick_publishes_a_new_snapshot_of_only_the_listed_sessions_and_keeps_state_age()
    {
        var gatherer = Gatherer();
        var first = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        var removed = listed[0];
        listed.RemoveAt(0);
        clock.Advance(TimeSpan.FromSeconds(5));
        var second = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(2, second.Tick);
        Assert.Equal(3, first.Sessions.Count);
        Assert.Equal(2, second.Sessions.Count);
        Assert.DoesNotContain(removed, second.Sessions.Keys);
        Assert.All(listed, id => Assert.Equal(TimeSpan.FromSeconds(5), second.Sessions[id].Age));
        Assert.All(listed, id => Assert.Equal(TimeSpan.Zero, first.Sessions[id].Age));
    }

    [Fact]
    public async Task A_gap_in_evidence_restarts_the_state_age_instead_of_carrying_it_across()
    {
        var gatherer = Gatherer();
        await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        clock.Advance(TimeSpan.FromSeconds(5));
        special = (id, _) => id == listed[0] ? Task.FromResult<SessionHealthObservation?>(null) : null;
        await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        special = (_, _) => null;
        clock.Advance(TimeSpan.FromSeconds(5));

        var resumed = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(TimeSpan.Zero, resumed.Sessions[listed[0]].Age);
        Assert.Equal(TimeSpan.FromSeconds(10), resumed.Sessions[listed[1]].Age);
        clock.Advance(TimeSpan.FromSeconds(5));
        gatherer.Invalidate();
        var invalidated = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        Assert.All(listed, id => Assert.Equal(TimeSpan.Zero, invalidated.Sessions[id].Age));
    }

    [Fact]
    public async Task An_empty_discovery_is_a_successful_roster_with_no_sessions()
    {
        var gatherer = Gatherer();
        await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        listed.Clear();

        var snapshot = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(2, snapshot.Tick);
        Assert.Empty(snapshot.Sessions);
        Assert.All(reads.Values, count => Assert.Equal(1, count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_discovery_or_a_null_entry_invalidates_health_without_erasing_sessions(bool nullEntry)
    {
        var fail = false;
        var gatherer = new SessionEvidenceGatherer(
            () => fail ? nullEntry ? [listed[0], null!] : null! : listed.ToArray(),
            (id, _) =>
            {
                reads.AddOrUpdate(id, 1, (_, n) => n + 1);
                return Task.FromResult<SessionHealthObservation?>(Idle(id, 1));
            }, Budget, clock);
        var first = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        fail = true;
        clock.Advance(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<InvalidDataException>(() => gatherer.TickAsync(CancellationToken.None));

        Assert.Equal(first.Tick, gatherer.Current.Tick);
        Assert.Equal(first.At, gatherer.Current.At);
        Assert.Equal(first.Sessions.Count, gatherer.Current.Sessions.Count);
        Assert.All(listed, id =>
        {
            var state = gatherer.Current.Sessions[id];
            Assert.Equal(1, reads[id]);
            Assert.Equal(SessionHealthKind.Idle, state.Kind);
            Assert.Equal(SessionHealthEvidence.Unknown, state.Evidence);
            Assert.Null(state.Age);
            Assert.Equal(first.Sessions[id].LastVerifiedAt, state.LastVerifiedAt);
            Assert.Equal(SessionHealthEvidence.Current, first.Sessions[id].Evidence);
        });
        fail = false;
        var recovered = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(first.Tick + 1, recovered.Tick);
        Assert.All(listed, id => Assert.Equal(SessionHealthEvidence.Current, recovered.Sessions[id].Evidence));
    }

    [Fact]
    public async Task Failed_discovery_invalidates_current_health_without_claiming_sessions_ended()
    {
        var fail = false;
        var error = new IOException("fixture discovery unavailable");
        var gatherer = new SessionEvidenceGatherer(() => fail ? throw error : listed.ToArray(),
            (id, _) => Task.FromResult<SessionHealthObservation?>(Idle(id, 1)), Budget, clock);
        var first = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        fail = true;

        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => gatherer.TickAsync(CancellationToken.None)));
        Assert.Equal(first.Tick, gatherer.Current.Tick);
        Assert.Equal(first.At, gatherer.Current.At);
        Assert.All(listed, id =>
        {
            var state = gatherer.Current.Sessions[id];
            Assert.Equal(SessionHealthKind.Idle, state.Kind);
            Assert.Equal(SessionHealthEvidence.Unknown, state.Evidence);
            Assert.Null(state.Age);
            Assert.Equal(first.Sessions[id].LastVerifiedAt, state.LastVerifiedAt);
            Assert.Equal(SessionHealthEvidence.Current, first.Sessions[id].Evidence);
        });
        fail = false;
        var recovered = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        Assert.All(listed, id => Assert.Equal(SessionHealthEvidence.Current, recovered.Sessions[id].Evidence));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_ticks_invalidate_the_last_snapshot_and_do_not_publish_late_health(bool beforeTick)
    {
        var gatherer = Gatherer();
        var first = await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SessionHealthObservation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        special = (id, _) =>
        {
            if (id != listed[0]) return null;
            entered.TrySetResult();
            return release.Task;
        };
        using var caller = new CancellationTokenSource();
        if (beforeTick) caller.Cancel();
        var tick = gatherer.TickAsync(caller.Token);
        try
        {
            if (!beforeTick)
            {
                await entered.Task.WaitAsync(Wait);
                caller.Cancel();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tick.WaitAsync(Wait));
            Assert.Equal(first.Tick, gatherer.Current.Tick);
            if (beforeTick) Assert.False(entered.Task.IsCompleted);
            Assert.All(listed, id =>
            {
                Assert.Equal(SessionHealthEvidence.Unknown, gatherer.Current.Sessions[id].Evidence);
                Assert.Equal(SessionHealthKind.Idle, gatherer.Current.Sessions[id].Kind);
                Assert.Null(gatherer.Current.Sessions[id].Age);
            });
        }
        finally
        {
            release.TrySetResult(Idle(listed[0], 2));
            await WaitUntil(() => gatherer.PendingReads == 0);
        }
        Assert.All(listed, id => Assert.Equal(SessionHealthEvidence.Unknown, gatherer.Current.Sessions[id].Evidence));
    }

    [Fact]
    public async Task Contradictory_and_missing_reads_keep_the_reducers_guards_and_only_the_age_restarts()
    {
        var id = listed[0];
        listed.RemoveRange(1, 2);
        SessionHealthObservation? next = null;
        special = (_, _) => Task.FromResult(next);
        var gatherer = Gatherer();
        SessionHealthObservation Fact(long revision, bool ended) =>
            new(id, Source, revision, revision, clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1))
            { Complete = true, ExitedAndQuiescent = ended, Working = !ended };
        async Task<SessionHealthState> Tick(SessionHealthObservation? fact)
        {
            next = fact;
            clock.Advance(TimeSpan.FromSeconds(30));
            return (await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait)).Sessions[id];
        }

        var ended = await Tick(Fact(1, ended: true));
        Assert.Equal(SessionHealthKind.Ended, ended.Kind);
        // Ended is terminal: consecutive contradictory reads never revive the session.
        foreach (var revision in new long[] { 2, 3 })
        {
            var contradicted = await Tick(Fact(revision, ended: false));
            Assert.Equal((SessionHealthKind.Ended, SessionHealthEvidence.Unknown, 1L, ended.LastVerifiedAt),
                (contradicted.Kind, contradicted.Evidence, contradicted.Revision, contradicted.LastVerifiedAt));
        }

        var missing = await Tick(null);
        missing = await Tick(null);
        Assert.Equal((SessionHealthKind.Ended, ended.LastVerifiedAt), (missing.Kind, missing.LastVerifiedAt));
        Assert.Null(missing.Age);

        // A stale revision is still refused after a gap.
        Assert.Equal(1L, (await Tick(Fact(0, ended: true))).Revision);
        var recovered = await Tick(Fact(4, ended: true));
        Assert.Equal((SessionHealthEvidence.Current, TimeSpan.Zero), (recovered.Evidence, recovered.Age));
        Assert.Equal(clock.GetUtcNow(), recovered.EnteredAt);
    }

    [Fact]
    public async Task Reads_recover_after_the_clock_steps_back_without_waiting_for_it_to_catch_up()
    {
        var id = listed[0];
        listed.RemoveRange(1, 2);
        SessionHealthObservation? next = null;
        special = (_, _) => Task.FromResult(next);
        var gatherer = Gatherer();
        SessionHealthObservation Fact(long revision) =>
            new(id, Source, revision, revision, clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1)) { Complete = true, Working = true };
        async Task<SessionHealthState> Tick(long revision)
        {
            next = Fact(revision);
            clock.Advance(TimeSpan.FromSeconds(30));
            next = next with { At = clock.GetUtcNow(), ValidUntil = clock.GetUtcNow().AddMinutes(1) };
            return (await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait)).Sessions[id];
        }

        Assert.Equal(SessionHealthEvidence.Current, (await Tick(1)).Evidence);
        clock.Skew = TimeSpan.FromMinutes(-10);
        // The step back itself is a gap; after it, an older revision is still refused and a newer one recovers.
        Assert.Equal(SessionHealthEvidence.Unknown, (await Tick(2)).Evidence);
        Assert.Equal(1L, (await Tick(0)).Revision);
        var recovered = await Tick(3);
        Assert.Equal((SessionHealthEvidence.Current, 3L, TimeSpan.Zero), (recovered.Evidence, recovered.Revision, recovered.Age));
        Assert.Equal(clock.GetUtcNow(), recovered.EnteredAt);
    }

    [Fact]
    public async Task A_step_back_after_a_gap_still_refuses_observations_older_than_the_last_verified_one()
    {
        var id = listed[0];
        listed.RemoveRange(1, 2);
        SessionHealthObservation? next = null;
        special = (_, _) => Task.FromResult(next);
        var gatherer = Gatherer();
        async Task<SessionHealthState> Tick(SessionHealthObservation? fact)
        {
            next = fact;
            return (await gatherer.TickAsync(CancellationToken.None).WaitAsync(Wait)).Sessions[id];
        }

        clock.Advance(TimeSpan.FromSeconds(30));
        var verifiedAt = clock.GetUtcNow();
        var first = await Tick(new(id, Source, 1, 1, verifiedAt, verifiedAt.AddMinutes(1)) { Complete = true, Working = true });
        Assert.Equal((SessionHealthEvidence.Current, verifiedAt), (first.Evidence, first.LastVerifiedAt));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(SessionHealthEvidence.Unknown, (await Tick(null)).Evidence);

        // The clock steps back, but not past the last verified observation, so an older one is still stale.
        clock.Skew = TimeSpan.FromMinutes(-5);
        var older = verifiedAt.AddSeconds(-10);
        var stale = await Tick(new(id, Source, 2, 2, older, clock.GetUtcNow().AddMinutes(1)) { Complete = true, Working = true });
        Assert.Equal((SessionHealthEvidence.Unknown, 1L, verifiedAt), (stale.Evidence, stale.Revision, stale.LastVerifiedAt));
    }

    sealed class SkewedClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public TimeSpan Skew { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Skew;
    }}
