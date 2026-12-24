using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class LifecycleCoordinatorTests
{
    // Real time is only ever a failure bound, never the expected path: Windows CI starved the
    // pool past 3 s and turned correct interleavings into failures.
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    static DepartureConditions Conditions(params IDepartureCondition[] registered)
    {
        var conditions = new DepartureConditions();
        foreach (var purpose in Enum.GetValues<DeparturePurpose>()) { conditions.Register(purpose, registered); }
        return conditions;
    }

    [Fact]
    public async Task The_lease_blocks_while_a_delivery_is_in_flight_and_grants_when_quiet()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var coordinator = new LifecycleCoordinator(gate, Conditions(), time: time);
        using var delivery = gate.TryEnterDelivery();
        Assert.Equal(QuietBlockedReason.DeliveryInFlight,
            (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Reason);
        delivery!.Dispose();
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value;
        Assert.NotNull(lease);
        Assert.Null(gate.TryEnterDelivery());
        lease.Dispose();
        using var next = gate.TryEnterDelivery();
        Assert.NotNull(next);
    }

    [Fact]
    public async Task An_always_Working_session_does_not_block_a_quiet_grant()
    {
        using var f = new Fixture();
        const string id = "77777777-7777-4777-8777-777777777777";
        var events = f.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("continue", 1), Copilot.TurnStart(2));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(f.Options(), f.Processes);
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Working, Assert.Single(source.Snapshot()).Status);
        var time = new FakeTimeProvider();
        var coordinator = new LifecycleCoordinator(new DeliveryGate(time), Conditions(), time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value;
        Assert.NotNull(lease);
        Assert.Equal(SessionStatus.Working, source.Get(id)!.Status);
    }

    [Fact]
    public async Task Waiting_is_bounded_and_returns_the_actual_closed_blocker()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var coordinator = new LifecycleCoordinator(gate, Conditions(), time: time);
        using var delivery = gate.TryEnterDelivery();
        var attempt = coordinator.TryAcquireQuiet(TimeSpan.FromSeconds(10), DeparturePurpose.RemoteRestart);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(QuietBlockedReason.DeliveryInFlight, (await attempt.WaitAsync(Bound)).Reason);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => coordinator.TryAcquireQuiet(TimeSpan.FromSeconds(11), DeparturePurpose.RemoteRestart));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => coordinator.TryAcquireQuiet(TimeSpan.Zero, (DeparturePurpose)int.MaxValue));
        Assert.Equal(["DeliveryInFlight", "Typing", "AnnounceUnacked", "JournalUncertain", "AppRunning",
            "OtherHostRunning", "ChannelChanged", "TransferInFlight", "ConditionFault", "LeaseExpired", "Ineligible"], Enum.GetNames<DepartureBlocker>());
    }

    [Fact]
    public async Task An_unacknowledged_announcement_cancels_and_releases_the_lease()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport { Send = m => m.Phase == "planned" ? new TaskCompletionSource<bool>().Task : Task.FromResult(true) };
        var coordinator = new LifecycleCoordinator(gate, Conditions(), transport, time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        var announcing = coordinator.AnnouncePlanned(lease);
        await transport.PlannedCalled.Task.WaitAsync(Bound);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(QuietBlockedReason.AnnounceUnacked, (await announcing.WaitAsync(Bound)).Reason);
        Assert.Equal(CancellationOutcome.Sent, await lease.Cancellation.WaitAsync(Bound));
        Assert.Equal(["planned", "cancelled"], transport.Messages.Select(m => m.Phase));
        Assert.Equal(lease.Transition, transport.Messages[1].Transition);
        Assert.True(transport.Messages[1].Sequence > transport.Messages[0].Sequence);
        Assert.Equal(("update", 90), (transport.Messages[0].Reason, transport.Messages[0].ExpectedReturnSeconds));
        Assert.Null(transport.Messages[1].Reason);
        using var delivery = gate.TryEnterDelivery();
        Assert.NotNull(delivery);
        Assert.Equal(DepartureBlocker.ConditionFault, coordinator.CommitDeparture(lease).Kind);
    }

    [Fact]
    public async Task A_refused_announcement_reports_AnnounceUnavailable_and_releases_the_lease()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport { Send = m => Task.FromResult(m.Phase == "cancelled") };
        var coordinator = new LifecycleCoordinator(gate, Conditions(), transport, time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        var result = await coordinator.AnnouncePlanned(lease);
        Assert.Equal(QuietBlockedReason.AnnounceUnavailable, result.Reason);
        Assert.Null(result.Value);
        Assert.False(lease.IsCurrent);
        Assert.Equal(CancellationOutcome.Sent, await lease.Cancellation.WaitAsync(Bound));
        Assert.Equal(["planned", "cancelled"], transport.Messages.Select(m => m.Phase));
        Assert.Equal(lease.Transition, transport.Messages[1].Transition);
        Assert.True(transport.Messages[1].Sequence > transport.Messages[0].Sequence);
        Assert.Equal(DepartureBlocker.ConditionFault, coordinator.CommitDeparture(lease).Kind);
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
    }

    [Fact]
    public async Task A_transport_failure_after_sending_remains_ConditionFault_and_releases_the_lease()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport
        {
            Send = m => m.Phase == "planned" ? throw new IOException("transport fault") : Task.FromResult(true),
        };
        var coordinator = new LifecycleCoordinator(gate, Conditions(), transport, time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        Assert.Equal(QuietBlockedReason.ConditionFault, (await coordinator.AnnouncePlanned(lease)).Reason);
        Assert.False(lease.IsCurrent);
        Assert.Equal(CancellationOutcome.Sent, await lease.Cancellation.WaitAsync(Bound));
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
    }

    [Fact]
    public async Task Only_a_persons_restart_or_stop_can_use_the_unnegotiated_Legacy_path()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var coordinator = new LifecycleCoordinator(gate, Conditions(), time: time);
        using var update = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        Assert.Equal(QuietBlockedReason.AnnounceUnavailable, (await coordinator.AnnouncePlanned(update)).Reason);
        using var restart = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value!;
        Assert.True((await coordinator.AnnouncePlanned(restart)).Value!.Legacy);
        var guard = coordinator.CommitDeparture(restart).Guard;
        Assert.NotNull(guard);
        restart.Dispose();
        guard.Dispose();
        Assert.Null(gate.TryEnterDelivery());
    }

    // SRE's settled decision 2 on #1161: until #815's planned announcement is negotiated, an Update
    // now a person signed leaves the old way, as a remote restart does; an automatic update never.
    [Fact]
    public async Task A_person_signed_Update_departure_uses_the_Legacy_path_as_a_remote_restart_does_and_an_automatic_one_never_does()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var coordinator = new LifecycleCoordinator(gate, Conditions(), time: time);
        using var automatic = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update, signedBy: null)).Value!;
        Assert.Equal(QuietBlockedReason.AnnounceUnavailable, (await coordinator.AnnouncePlanned(automatic)).Reason);

        using var pressed = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update, PersonsPress())).Value!;
        Assert.True((await coordinator.AnnouncePlanned(pressed)).Value!.Legacy);
        Assert.NotNull(coordinator.CommitDeparture(pressed).Guard);
        Assert.Null(gate.TryEnterDelivery());
    }

    [Fact]
    public async Task Only_an_Update_departure_carries_a_persons_press()
    {
        var coordinator = new LifecycleCoordinator(new DeliveryGate(), Conditions());
        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart, PersonsPress()));
    }

    // A press only SignedPress makes, from a command that verifies for this machine.
    static SignedPress PersonsPress()
    {
        var machine = P256KeyPair.Generate();
        var phone = P256KeyPair.Generate();
        var at = DateTimeOffset.UtcNow;
        var body = new CommandBody
        {
            V = 1, Action = UpdateProtocol.NowAction, Request = Guid.NewGuid().ToString(),
            Principal = new CommandPrincipal { Kind = "user", Device = Wire.DeviceId(phone.Public) },
            Target = new CommandTarget { Machine = Wire.DeviceId(machine.Public) }, To = Wire.DeviceId(machine.Public),
            IssuedAt = at.ToUnixTimeSeconds(), ExpiresAt = at.AddSeconds(60).ToUnixTimeSeconds(),
        };
        return SignedPress.Reverify(machine, SignedCommands.Sign(phone, machine.Public, body), UpdateProtocol.NowAction, "pwa 00000000")!;
    }

    [Fact]
    public async Task A_forced_recovery_is_refused_with_JournalUncertain_until_the_journal_exists()
    {
        var time = new FakeTimeProvider();
        var coordinator = new LifecycleCoordinator(new DeliveryGate(time), Conditions(), time: time);
        Assert.Equal(QuietBlockedReason.JournalUncertain,
            (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.WatchdogRecovery)).Reason);
        foreach (var mode in new[] { DepartureMode.ForcedRecovery, DepartureMode.ExternalRestart, DepartureMode.QueuedInputHandover })
        {
            Assert.Equal(QuietBlockedReason.JournalUncertain,
                (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart, mode: mode)).Reason);
        }
    }

    [Fact]
    public async Task After_commit_a_new_delivery_is_refused_until_the_process_exits_even_if_the_guard_is_disposed()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var condition = new Condition(DepartureBlocker.AppRunning, () =>
        {
            Assert.Null(gate.TryEnterDelivery());
            return false;
        });
        var registration = Conditions(condition);
        var coordinator = new LifecycleCoordinator(gate, registration, new Transport(), time);
        Assert.Throws<InvalidOperationException>(() => registration.Register(DeparturePurpose.Update, condition));
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        Assert.True((await coordinator.AnnouncePlanned(lease)).Succeeded);
        var result = coordinator.CommitDeparture(lease);
        Assert.True(result.Committed);
        Assert.Equal(1, condition.Calls);
        result.Guard!.Dispose();
        time.Advance(TimeSpan.FromSeconds(31));
        lease.Dispose();
        Assert.Null(gate.TryEnterDelivery());
        Assert.False(coordinator.CommitDeparture(lease).Committed);
        Assert.Equal(1, condition.Calls);
        Assert.Null(gate.TryEnterDelivery());
    }

    [Fact]
    public async Task A_blocking_condition_aborts_releases_and_cancels_but_still_checks_every_condition_once()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport();
        var first = new Condition(DepartureBlocker.AppRunning, () => true);
        var second = new Condition(DepartureBlocker.OtherHostRunning, () => false);
        var coordinator = new LifecycleCoordinator(gate, Conditions(first, second), transport, time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        await coordinator.AnnouncePlanned(lease);
        Assert.Equal(DepartureBlocker.AppRunning, coordinator.CommitDeparture(lease).Kind);
        Assert.Equal((1, 1), (first.Calls, second.Calls));
        Assert.Equal(CancellationOutcome.Sent, await lease.Cancellation.WaitAsync(Bound));
        Assert.Equal("cancelled", transport.Messages[^1].Phase);
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
    }

    [Fact]
    public async Task A_throwing_condition_aborts_as_ConditionFault_and_releases()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var condition = new Condition(DepartureBlocker.ChannelChanged, () => throw new IOException("not exported"));
        var coordinator = new LifecycleCoordinator(gate, Conditions(condition), time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value!;
        await coordinator.AnnouncePlanned(lease);
        Assert.Equal(DepartureBlocker.ConditionFault, coordinator.CommitDeparture(lease).Kind);
        Assert.Equal(1, condition.Calls);
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
    }

    [Fact]
    public async Task A_reentrant_condition_is_refused_as_ConditionFault_without_deadlocking()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        LifecycleCoordinator coordinator = null!;
        QuietLease lease = null!;
        var condition = new Condition(DepartureBlocker.TransferInFlight, () =>
        {
            Assert.Equal(DepartureBlocker.ConditionFault, coordinator.CommitDeparture(lease).Kind);
            Assert.Equal(QuietBlockedReason.ConditionFault,
                coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart).GetAwaiter().GetResult().Reason);
            return false;
        });
        coordinator = new LifecycleCoordinator(gate, Conditions(condition), time: time);
        using var held = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value!;
        lease = held;
        await coordinator.AnnouncePlanned(lease);
        Assert.Equal(DepartureBlocker.ConditionFault, coordinator.CommitDeparture(lease).Kind);
        Assert.Equal(1, condition.Calls);
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
    }

    [Fact]
    public void An_unknown_condition_kind_or_LeaseExpired_is_refused_at_composition()
    {
        var conditions = new DepartureConditions();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            conditions.Register(DeparturePurpose.Update, new Condition((DepartureBlocker)999, () => false)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            conditions.Register(DeparturePurpose.Update, new Condition(DepartureBlocker.LeaseExpired, () => false)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_after_the_lease_expires_aborts_as_LeaseExpired_not_ConditionFault(bool notified)
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var coordinator = new LifecycleCoordinator(gate, Conditions(), time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value!;
        Assert.True((await coordinator.AnnouncePlanned(lease)).Succeeded);
        time.Advance(LifecycleCoordinator.LeaseLifetime);
        // Either before or after the gate's asynchronous expiry notification has released it.
        if (notified) { await lease.Cancellation.WaitAsync(Bound); }
        Assert.Equal(DepartureBlocker.LeaseExpired, coordinator.CommitDeparture(lease).Kind);
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
    }

    [Fact]
    public async Task A_commit_just_before_expiry_still_commits_and_a_released_lease_stays_ConditionFault()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var coordinator = new LifecycleCoordinator(gate, Conditions(), time: time);
        using var released = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value!;
        released.Dispose();
        time.Advance(LifecycleCoordinator.LeaseLifetime);
        Assert.Equal(DepartureBlocker.ConditionFault, coordinator.CommitDeparture(released).Kind);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value!;
        Assert.True((await coordinator.AnnouncePlanned(lease)).Succeeded);
        time.Advance(LifecycleCoordinator.LeaseLifetime - TimeSpan.FromTicks(1));
        Assert.True(coordinator.CommitDeparture(lease).Committed);
    }

    [Fact]
    public async Task A_changed_announcement_generation_or_missing_registration_aborts()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport();
        var coordinator = new LifecycleCoordinator(gate, Conditions(), transport, time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        await coordinator.AnnouncePlanned(lease);
        transport.Generation++;
        Assert.Equal(DepartureBlocker.AnnounceUnacked, coordinator.CommitDeparture(lease).Kind);
        using (var admitted = gate.TryEnterDelivery()) { Assert.NotNull(admitted); }
        var unregistered = new LifecycleCoordinator(gate, new DepartureConditions(), time: time);
        using var second = (await unregistered.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value!;
        await unregistered.AnnouncePlanned(second);
        Assert.Equal(DepartureBlocker.ConditionFault, unregistered.CommitDeparture(second).Kind);
    }

    [Fact]
    public async Task A_hung_relay_on_cancel_does_not_hold_the_fence_or_block_the_next_TryAcquireQuiet()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport { Send = m => m.Phase == "cancelled" ? new TaskCompletionSource<bool>().Task : Task.FromResult(true) };
        var coordinator = new LifecycleCoordinator(gate, Conditions(new Condition(DepartureBlocker.AppRunning, () => true)), transport, time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        await coordinator.AnnouncePlanned(lease);
        Assert.Equal(DepartureBlocker.AppRunning, coordinator.CommitDeparture(lease).Kind);
        await transport.CancelCalled.Task.WaitAsync(Bound);
        using var next = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value;
        Assert.NotNull(next);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(CancellationOutcome.CancelUnsent, await lease.Cancellation.WaitAsync(Bound));
        Assert.Equal(CancellationOutcome.CancelUnsent, lease.CancellationStatus);
    }

    [Fact]
    public async Task An_unsent_cancel_is_reported_and_an_expired_announced_lease_cancels_outside_the_fence()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        LifecycleCoordinator coordinator = null!;
        var transport = new Transport
        {
            Send = m =>
            {
                if (m.Phase == "cancelled")
                {
                    // This would block or be refused if Commit/expiry called transport while
                    // retaining either the delivery fence or its coordinator's condition lock.
                    using var next = coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update).GetAwaiter().GetResult().Value;
                    Assert.NotNull(next);
                    return Task.FromResult(false);
                }
                return Task.FromResult(true);
            },
        };
        coordinator = new LifecycleCoordinator(gate, Conditions(), transport, time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        await coordinator.AnnouncePlanned(lease);
        time.Advance(TimeSpan.FromSeconds(30));
        await transport.CancelCalled.Task.WaitAsync(Bound);
        Assert.Equal(CancellationOutcome.CancelUnsent, await lease.Cancellation.WaitAsync(Bound));
        Assert.Equal("cancelled", transport.Messages[^1].Phase);
    }

    [Fact]
    public async Task A_synchronously_blocking_announce_and_hung_cancel_cannot_extend_the_five_second_announcement_bound()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        // No real-time bound inside the send: a timed release once let a starved continuation
        // see `true` before the fake clock advanced. The finally below always releases it.
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new Transport
        {
            Send = m =>
            {
                if (m.Phase == "planned")
                {
                    try { return Task.FromResult(release.Task.GetAwaiter().GetResult()); }
                    finally { sendEnded.TrySetResult(); }
                }
                return new TaskCompletionSource<bool>().Task;
            },
        };
        var coordinator = new LifecycleCoordinator(gate, Conditions(), transport, time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        try
        {
            var announcing = coordinator.AnnouncePlanned(lease);
            await transport.PlannedCalled.Task.WaitAsync(Bound);
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(QuietBlockedReason.AnnounceUnacked, (await announcing.WaitAsync(Bound)).Reason);
            using var next = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value;
            Assert.NotNull(next);
            await transport.CancelCalled.Task.WaitAsync(Bound);
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(CancellationOutcome.CancelUnsent, await lease.Cancellation.WaitAsync(Bound));
            Assert.Equal(DepartureBlocker.ConditionFault, coordinator.CommitDeparture(lease).Kind);
        }
        finally
        {
            release.TrySetResult(true);
            await sendEnded.Task.WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task An_acceptance_returned_after_its_deadline_never_produces_a_usable_receipt()
    {
        var time = new FakeTimeProvider();
        var transport = new Transport
        {
            Send = m =>
            {
                if (m.Phase == "planned") { time.Advance(TimeSpan.FromSeconds(6)); }
                return Task.FromResult(true);
            },
        };
        var coordinator = new LifecycleCoordinator(new DeliveryGate(time), Conditions(), transport, time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        Assert.Equal(QuietBlockedReason.AnnounceUnacked, (await coordinator.AnnouncePlanned(lease)).Reason);
        Assert.False(coordinator.CommitDeparture(lease).Committed);
        Assert.Equal(CancellationOutcome.Sent, await lease.Cancellation.WaitAsync(Bound));
    }

    [Fact]
    public async Task An_owner_lock_condition_cannot_deadlock_an_owner_thread_waiting_for_the_gate()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var ownerLock = new object();
        using var ownerHeld = new ManualResetEventSlim();
        using var conditionEntered = new ManualResetEventSlim();
        var condition = new Condition(DepartureBlocker.TransferInFlight, () =>
        {
            conditionEntered.Set();
            lock (ownerLock) { return false; }
        });
        var coordinator = new LifecycleCoordinator(gate, Conditions(condition), time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value!;
        await coordinator.AnnouncePlanned(lease);
        // Dedicated threads: a starved pool once kept the commit from starting within the
        // owner's wait, so the owner gave up its lock and the race never happened.
        var owner = Task.Factory.StartNew(() =>
        {
            lock (ownerLock)
            {
                ownerHeld.Set();
                if (!conditionEntered.Wait(Bound)) { throw new TimeoutException("the commit never reached its condition"); }
                // Holding ownerLock while the condition waits for it: a gate lock held across
                // condition evaluation would deadlock here, and the test's bound reports it.
                return gate.TryEnterDelivery();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var committing = Task.Factory.StartNew(() =>
        {
            if (!ownerHeld.Wait(Bound)) { throw new TimeoutException("the owner never took its lock"); }
            return coordinator.CommitDeparture(lease);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        using var admitted = await owner.WaitAsync(Bound);
        Assert.Null(admitted);
        Assert.True((await committing.WaitAsync(Bound)).Committed);
        Assert.Equal(1, condition.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_throwing_transport_getter_during_commit_aborts_and_releases(bool generation)
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport();
        var coordinator = new LifecycleCoordinator(gate, Conditions(), transport, time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        await coordinator.AnnouncePlanned(lease);
        transport.ThrowGeneration = generation;
        transport.ThrowNegotiated = !generation;
        Assert.Equal(DepartureBlocker.ConditionFault, coordinator.CommitDeparture(lease).Kind);
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
        Assert.Equal(generation ? CancellationOutcome.CancelUnsent : CancellationOutcome.Sent,
            await lease.Cancellation.WaitAsync(Bound));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_throwing_transport_getter_during_announce_aborts_and_releases(bool generation)
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport { ThrowGeneration = generation, ThrowNegotiated = !generation };
        var coordinator = new LifecycleCoordinator(gate, Conditions(), transport, time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        Assert.Equal(QuietBlockedReason.ConditionFault, (await coordinator.AnnouncePlanned(lease)).Reason);
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
        Assert.Equal(CancellationOutcome.NotRequired, await lease.Cancellation.WaitAsync(Bound));
    }

    [Fact]
    public async Task A_commit_forced_into_aborts_check_point_cannot_strand_the_abort()
    {
        var time = new FakeTimeProvider();
        var coordinator = new LifecycleCoordinator(new DeliveryGate(time), Conditions(), time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value!;
        await coordinator.AnnouncePlanned(lease);
        var commit = new TaskCompletionSource<DepartureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.AbortChecked = () => commit.SetResult(coordinator.CommitDeparture(lease));
        var abort = coordinator.Abort(lease);
        Assert.True(commit.Task.IsCompleted);
        Assert.False((await commit.Task).Committed);
        Assert.Equal(CancellationOutcome.NotRequired, await abort.WaitAsync(Bound));
    }

    [Fact]
    public async Task A_late_retry_returns_the_last_blocker_even_if_the_delivery_has_finished()
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var coordinator = new LifecycleCoordinator(gate, Conditions(), time: time);
        using var delivery = gate.TryEnterDelivery();
        var waiting = coordinator.TryAcquireQuiet(TimeSpan.FromSeconds(1), DeparturePurpose.RemoteRestart);
        delivery!.Dispose();
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(QuietBlockedReason.DeliveryInFlight, (await waiting.WaitAsync(Bound)).Reason);
        using var firstProbe = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.RemoteRestart)).Value;
        Assert.NotNull(firstProbe);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connection_change_during_condition_evaluation_invalidates_the_final_commit(bool generation)
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport();
        var condition = new Condition(DepartureBlocker.ChannelChanged, () =>
        {
            transport.Connection.Publish(generation ? transport.Generation + 1 : transport.Generation, generation);
            return false;
        });
        var coordinator = new LifecycleCoordinator(gate, Conditions(condition), transport, time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;
        await coordinator.AnnouncePlanned(lease);
        Assert.Equal(DepartureBlocker.AnnounceUnacked, coordinator.CommitDeparture(lease).Kind);
        Assert.Equal(1, condition.Calls);
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_cached_receipt_is_not_reused_after_generation_or_capability_changes(bool generation, bool legacy)
    {
        var time = new FakeTimeProvider();
        var gate = new DeliveryGate(time);
        var transport = new Transport();
        if (legacy) { transport.Connection.Publish(1, false); }
        var coordinator = new LifecycleCoordinator(gate, Conditions(), transport, time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, legacy ? DeparturePurpose.RemoteRestart : DeparturePurpose.Update)).Value!;
        Assert.True((await coordinator.AnnouncePlanned(lease)).Succeeded);
        transport.Connection.Publish(generation ? 2 : 1, generation || legacy);
        Assert.Equal(QuietBlockedReason.AnnounceUnacked, (await coordinator.AnnouncePlanned(lease)).Reason);
        Assert.False(lease.IsCurrent);
        using var admitted = gate.TryEnterDelivery();
        Assert.NotNull(admitted);
    }

    // D3c's slot install (CheckQuiet) looks at the lease again after the conditions, as the commit's TryCommit does: one
    // that runs out while they are read refuses, and the lease is left to its holder.
    [Fact]
    public async Task A_slot_install_check_refuses_a_lease_that_runs_out_while_its_conditions_are_read()
    {
        var time = new FakeTimeProvider();
        var expire = false;
        var condition = new Condition(DepartureBlocker.Ineligible, () => { if (expire) { time.Advance(LifecycleCoordinator.LeaseLifetime + TimeSpan.FromSeconds(1)); } return false; });
        var coordinator = new LifecycleCoordinator(new DeliveryGate(time), Conditions(condition), time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;

        Assert.Null(coordinator.CheckQuiet(lease));
        Assert.True(lease.IsCurrent);
        expire = true;
        Assert.NotNull(coordinator.CheckQuiet(lease));
        Assert.Equal(2, condition.Calls);
    }

    // Only the condition named is skipped; every other still refuses.
    [Fact]
    public async Task A_slot_install_check_skips_only_the_condition_it_names()
    {
        var time = new FakeTimeProvider();
        var ineligible = false;
        var coordinator = new LifecycleCoordinator(new DeliveryGate(time),
            Conditions(new Condition(DepartureBlocker.OtherHostRunning, () => true), new Condition(DepartureBlocker.Ineligible, () => ineligible)), time: time);
        using var lease = (await coordinator.TryAcquireQuiet(TimeSpan.Zero, DeparturePurpose.Update)).Value!;

        Assert.Equal(DepartureBlocker.OtherHostRunning, coordinator.CheckQuiet(lease));
        Assert.Null(coordinator.CheckQuiet(lease, skip: DepartureBlocker.OtherHostRunning));
        ineligible = true;
        Assert.Equal(DepartureBlocker.Ineligible, coordinator.CheckQuiet(lease, skip: DepartureBlocker.OtherHostRunning));
    }

    // #970 1a-i: the app's Stop (host.stop, its marker written by the app as before) tells the relay `stop` before the host
    // leaves, and so before its relay socket closes; a stop with no plan reads as a crash.
    [Fact]
    public async Task The_apps_Stop_announces_stop_before_the_host_leaves()
    {
        var time = new FakeTimeProvider();
        var order = new List<string>();
        var transport = new Transport { Send = m => { lock (order) { order.Add($"{m.Phase} {m.Reason}"); } return Task.FromResult(true); } };
        var control = StopControl(new LifecycleCoordinator(new DeliveryGate(time), Conditions(), transport, time), () => { lock (order) { order.Add("left"); } });

        var reply = Assert.IsType<ChannelReply>(await control.HandleAsync(null!, HostOps.Stop, default));
        await reply.Then(null!).WaitAsync(Bound);

        Assert.Equal(["planned stop", "left"], order);
        Assert.Null(Assert.Single(transport.Messages).ExpectedReturnSeconds);
    }

    // An announce that is never acknowledged, refused or fails still stops the host, within AnnounceTimeout and with no retry.
    [Theory]
    [InlineData("unacked")]
    [InlineData("refused")]
    [InlineData("faulted")]
    public async Task The_apps_Stop_still_stops_when_its_announce_is_not_accepted(string how)
    {
        var time = new FakeTimeProvider();
        var left = 0;
        var transport = new Transport
        {
            Send = _ => how switch
            {
                "unacked" => new TaskCompletionSource<bool>().Task,
                "refused" => Task.FromResult(false),
                _ => Task.FromException<bool>(new IOException("relay socket gone")),
            },
        };
        var control = StopControl(new LifecycleCoordinator(new DeliveryGate(time), Conditions(), transport, time), () => Interlocked.Increment(ref left));

        var reply = Assert.IsType<ChannelReply>(await control.HandleAsync(null!, HostOps.Stop, default));
        var leaving = reply.Then(null!);
        await transport.PlannedCalled.Task.WaitAsync(Bound);
        if (how == "unacked")
        {
            Assert.Equal(0, Volatile.Read(ref left));
            time.Advance(LifecycleCoordinator.AnnounceTimeout);
        }
        await leaving.WaitAsync(Bound);

        Assert.Equal(1, Volatile.Read(ref left));
        Assert.Equal("stop", Assert.Single(transport.Messages).Reason);
    }

    // A fault reading whether the relay is negotiated is an announce not sent: the host still stops, so the stop's fence is not left held.
    [Fact]
    public async Task The_apps_Stop_still_stops_when_reading_negotiation_faults()
    {
        var time = new FakeTimeProvider();
        var left = 0;
        var transport = new Transport { ThrowNegotiated = true };
        var lifecycle = new LifecycleCoordinator(new DeliveryGate(time), Conditions(), transport, time);
        var control = StopControl(lifecycle, () => Interlocked.Increment(ref left));

        Assert.False(await lifecycle.AnnounceStopAsync().WaitAsync(Bound));
        var reply = Assert.IsType<ChannelReply>(await control.HandleAsync(null!, HostOps.Stop, default));
        await reply.Then(null!).WaitAsync(Bound);

        Assert.Equal(1, Volatile.Read(ref left));
        Assert.Empty(transport.Messages);
    }

    // #970 1a-i path 2: Ctrl+C and Ctrl+Break at the host's console announce `stop` before the host stops.
    [Theory]
    [InlineData(ConsoleSignal.ControlC)]
    [InlineData(ConsoleSignal.ControlBreak)]
    public async Task Ctrl_C_or_Break_announces_stop_before_the_host_stops(ConsoleSignal signal)
    {
        var time = new FakeTimeProvider();
        var order = new List<string>();
        var transport = new Transport { Send = m => { lock (order) { order.Add($"{m.Phase} {m.Reason}"); } return Task.FromResult(true); } };
        var lifecycle = new LifecycleCoordinator(new DeliveryGate(time), Conditions(), transport, time);

        await ConsoleStop.StopAsync(signal, lifecycle, () => Task.FromResult<IDisposable?>(new Lease()), () => { lock (order) { order.Add("stopped"); } }, _ => { })
            .WaitAsync(Bound);

        Assert.Equal(["planned stop", "stopped"], order);
    }

    // Closing the console, logging off and shutting down are not a person's Stop: they keep their own purposes or none.
    [Theory]
    [InlineData(ConsoleSignal.Close)]
    [InlineData(ConsoleSignal.Logoff)]
    [InlineData(ConsoleSignal.Shutdown)]
    public async Task Console_close_logoff_or_shutdown_does_not_announce_stop(ConsoleSignal signal)
    {
        var time = new FakeTimeProvider();
        var transport = new Transport();
        var stopped = 0;
        var lifecycle = new LifecycleCoordinator(new DeliveryGate(time), Conditions(), transport, time);

        await ConsoleStop.StopAsync(signal, lifecycle, () => Task.FromResult<IDisposable?>(new Lease()), () => stopped++, _ => { }).WaitAsync(Bound);

        Assert.Equal(1, stopped);
        Assert.Empty(transport.Messages);
    }

    sealed class Lease : IDisposable { public void Dispose() { } }

    static HostControl StopControl(LifecycleCoordinator lifecycle, Action stop) => new(new HostControlOptions
    {
        Profile = "test",
        Folder = Path.GetTempPath(),
        Version = "0.1.0",
        Machine = new MachineInfo("host-id", "Test host", "windows", "0.1.0"),
        Running = new HostSettingsView(RemoteApproval: false),
        SignIn = (_, _, _) => throw new NotSupportedException(),
        SignedIn = (_, _) => { },
        Stop = stop,
        Restart = () => { },
        Lifecycle = lifecycle,
    });

    sealed class Condition(DepartureBlocker kind, Func<bool> blocking) : IDepartureCondition
    {
        public DepartureBlocker Kind => kind;
        public int Calls { get; private set; }
        public bool IsBlocking() { Calls++; return blocking(); }
    }

    sealed class Transport : IPlannedStateTransport
    {
        public DepartureConnection Connection { get; } = new(1, true);
        public bool ThrowGeneration { get; set; }
        public bool ThrowNegotiated { get; set; }
        public bool Negotiated => ThrowNegotiated ? throw new NotSupportedException("snapshot fault") : Connection.Snapshot.Negotiated;
        public long Generation
        {
            get => ThrowGeneration ? throw new NotSupportedException("snapshot fault") : Connection.Snapshot.Generation;
            set => Connection.Publish(value, Connection.Snapshot.Negotiated);
        }
        public List<PlannedStateMessage> Messages { get; } = [];
        public TaskCompletionSource CancelCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PlannedCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<PlannedStateMessage, Task<bool>> Send { get; init; } = _ => Task.FromResult(true);
        public Task<bool> SendAsync(PlannedStateMessage message, CancellationToken cancellationToken)
        {
            Messages.Add(message);
            if (message.Phase == "cancelled") { CancelCalled.TrySetResult(); }
            else { PlannedCalled.TrySetResult(); }
            return Send(message);
        }
    }
}
