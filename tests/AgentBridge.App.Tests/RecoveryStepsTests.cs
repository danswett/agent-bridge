using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Recovery's steps (no-restart-update-architecture.md section 5 step 7), on real prepared slots.
public sealed partial class SlotPreparationTests
{
    const string RecoveryTxn = "00112233445566778899aabbccddeeff";
    readonly FakeTimeProvider recoveryTime = new(DateTimeOffset.UtcNow);

    // The old slot was live at generation 1; the candidate was published at 2 and failed, so recovery rolls back at 3.
    (SlotPointer.Target Old, SlotPointer.Target Next, UpdateTransaction.Record Record) FailedSwitch(bool legacy = false,
        Func<UpdateTransaction.Record, UpdateTransaction.Record>? recoveringAs = null)
    {
        var old = PointerTarget("old");
        if (!legacy) { new SlotPointer(Root).Publish(old); }
        var next = PointerTarget("new");
        var now = recoveryTime.GetUtcNow();
        var intent = new WriterIntent.Record(10, 20, RecoveryTxn, 2, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget);
        var pending = new UpdateTransaction.Record(RecoveryTxn, 2, UpdateTransaction.Phase.PendingHealth, Version, next,
            legacy ? null : old, new(100, 200, 101, 201), intent.UpdateDeadline);
        var recovering = pending with { Phase = UpdateTransaction.Phase.Recovering, RecoveryGeneration = 3 };
        recovering = recoveringAs?.Invoke(recovering) ?? recovering;
        using (var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!)
        {
            var transactions = new UpdateTransaction(Root, recoveryTime);
            transactions.Publish(held, intent, pending);
            new SlotPointer(Root).Publish(next, generation: 2);
            transactions.Advance(held, pending, recovering);
        }
        return (old, next, recovering);
    }

    sealed class Hosts
    {
        public bool Stopped = true, Started = true;
        public int Stops, Starts, Accounts;
        public UpdateReconciler.RecoveryActions Actions => new(_ => { Stops++; return Stopped; }, _ => { Starts++; return Started; }, _ => Accounts++);
    }

    string Continue(Hosts hosts)
    {
        using var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!;
        return new UpdateReconciler(Root, recoveryTime).ContinueRecovery(held, hosts.Actions);
    }

    UpdateTransaction.Record RecoveryRecord => new UpdateTransaction(Root, recoveryTime).Read()!;

    (SlotPointer.Target Target, long? Generation) Active()
    {
        using var active = new SlotPointer(Root).Read()!;
        return (active.Target, active.Generation);
    }

    [Fact]
    public void Recovery_stops_publishes_the_previous_slot_at_a_newer_generation_starts_and_accounts_once()
    {
        var (old, _, _) = FailedSwitch();
        var hosts = new Hosts();

        Assert.Equal("recovered", Continue(hosts));

        Assert.Equal((old, (long?)3), Active());
        Assert.Equal(4, RecoveryRecord.RecoverySteps);
        Assert.Equal((1, 1, 1), (hosts.Stops, hosts.Starts, hosts.Accounts));
        // Resuming a finished recovery repeats nothing.
        Assert.Equal("recovered", Continue(hosts));
        Assert.Equal((1, 1, 1), (hosts.Stops, hosts.Starts, hosts.Accounts));
    }

    [Fact]
    public void An_unproven_stop_publishes_nothing_and_is_retried()
    {
        var (old, next, _) = FailedSwitch();
        var hosts = new Hosts { Stopped = false };

        Assert.Equal("step-pending", Continue(hosts));

        Assert.Equal(0, RecoveryRecord.RecoverySteps);
        Assert.Equal((next, (long?)2), Active());
        hosts.Stopped = true;
        Assert.Equal("recovered", Continue(hosts));
        Assert.Equal((old, (long?)3), Active());
    }

    [Fact]
    public void An_unproven_start_keeps_the_rollback_published_and_resumes_at_the_start()
    {
        var (old, _, _) = FailedSwitch();
        var hosts = new Hosts { Started = false };

        Assert.Equal("step-pending", Continue(hosts));

        Assert.Equal(2, RecoveryRecord.RecoverySteps);
        Assert.Equal((old, (long?)3), Active());
        hosts.Started = true;
        Assert.Equal("recovered", Continue(hosts));
        Assert.Equal((1, 2, 1), (hosts.Stops, hosts.Starts, hosts.Accounts));
    }

    [Fact]
    public void A_rollback_published_before_a_crash_is_not_published_again()
    {
        var (old, _, recovering) = FailedSwitch();
        using (var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!)
        {
            new UpdateTransaction(Root, recoveryTime).Advance(held, recovering, recovering with { RecoverySteps = 1 });
            // The crash came after publication and before its step was journaled.
            new SlotPointer(Root).Publish(old, generation: 3);
        }

        Assert.Equal("recovered", Continue(new Hosts()));

        Assert.Equal((old, (long?)3), Active());
    }

    // #9651 IHO-c: a failures journal another process holds open leaves the charge pending, never thrown: before the
    // deadline the step is retried; past it the transaction still becomes failed recovery, and the retried recovery charges.
    [Fact]
    public void A_journal_held_open_neither_loses_the_charge_nor_blocks_terminal_failure()
    {
        FailedSwitch();
        var hosts = new Hosts();
        var actions = hosts.Actions with { Account = new ObserverRecovery(Root, Root, "work", new InstallProcesses(Root, () => [], _ => [])).Actions.Account };
        string Run()
        {
            using var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!;
            return new UpdateReconciler(Root, recoveryTime).ContinueRecovery(held, actions);
        }
        var journal = Path.Combine(Root, ObserverRecovery.FailuresFile);
        using (new FileStream(journal, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal("accounting-failed", Run());
            Assert.Equal(3, RecoveryRecord.RecoverySteps);
            recoveryTime.Advance(WriterIntent.UpdateBudget);
            Assert.Equal("failed-recovery", Run());
        }
        File.Delete(journal);
        Assert.Equal((UpdateTransaction.Phase.FailedRecovery, 3), (RecoveryRecord.Phase, RecoveryRecord.RecoverySteps));

        using (var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!)
        { Assert.Equal("recovering", new UpdateReconciler(Root, recoveryTime).RetryRecovery(held, TimeSpan.FromSeconds(20))); }
        Assert.Equal("recovered", Run());
        var charged = Assert.Single(System.Text.Json.JsonSerializer.Deserialize<ObserverRecovery.Journal>(File.ReadAllBytes(journal))!.Failures);
        Assert.Equal(2, charged.Generation);
    }

    [Fact]
    public void Past_the_inherited_deadline_recovery_becomes_terminal_failure_keeping_its_steps()
    {
        FailedSwitch();
        var hosts = new Hosts { Started = false };
        Assert.Equal("step-pending", Continue(hosts));
        recoveryTime.Advance(WriterIntent.UpdateBudget);

        Assert.Equal("failed-recovery", Continue(hosts));

        var failed = RecoveryRecord;
        Assert.Equal((UpdateTransaction.Phase.FailedRecovery, 2, "recovery-deadline-passed"), (failed.Phase, failed.RecoverySteps, failed.Reason));
        Assert.Equal(1, hosts.Accounts);
        Assert.Equal("failed-recovery", Continue(hosts));
        Assert.Equal(1, hosts.Accounts);
    }

    [Fact]
    public void Expiry_before_any_step_still_accounts_the_failure_once()
    {
        FailedSwitch();
        recoveryTime.Advance(WriterIntent.UpdateBudget);
        var hosts = new Hosts();

        Assert.Equal("failed-recovery", Continue(hosts));

        Assert.Equal((0, 0, 1), (hosts.Stops, hosts.Starts, hosts.Accounts));
        Assert.Equal(0, RecoveryRecord.RecoverySteps);
    }

    [Fact]
    public void A_recovery_begun_after_an_interruption_runs_every_step_by_its_own_deadline_uncharged()
    {
        // As BeginRecovery records a switch cut off by sleep, power loss or a reboot past its whole deadline (#7824).
        var (old, _, _) = FailedSwitch(recoveringAs: r => r with
        {
            RecoveryDeadline = r.UpdateDeadline + TimeSpan.FromHours(1) + TimeSpan.FromSeconds(20), Interrupted = true,
        });
        recoveryTime.Advance(WriterIntent.UpdateBudget + TimeSpan.FromHours(1));
        var hosts = new Hosts();

        Assert.Equal("recovered", Continue(hosts));

        Assert.Equal((old, (long?)3), Active());
        // Every step ran; the cut-off candidate was never judged, so nothing counts against its release.
        Assert.Equal((1, 1, 0), (hosts.Stops, hosts.Starts, hosts.Accounts));
        Assert.Null(RecoveryLocked(held => new UpdateTransaction(Root, recoveryTime).Clear(held, RecoveryRecord)));
    }

    string Retry() => RecoveryLocked(held => new UpdateReconciler(Root, recoveryTime).RetryRecovery(held, TimeSpan.FromSeconds(20)));

    T RecoveryLocked<T>(Func<WriterIntent.PackageLock, T> action)
    {
        using var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!;
        return action(held);
    }

    [Fact]
    public void A_failed_recovery_is_retried_from_its_step_and_then_cleared()
    {
        var (old, _, _) = FailedSwitch();
        var hosts = new Hosts { Started = false };
        Assert.Equal("step-pending", Continue(hosts));
        recoveryTime.Advance(WriterIntent.UpdateBudget);
        Assert.Equal("failed-recovery", Continue(hosts));
        Assert.Equal("transaction-failed-recovery", RecoveryLocked(held => new UpdateTransaction(Root, recoveryTime).Clear(held, RecoveryRecord)));

        // Startup re-probe or owner retry (#7824): back to recovering at the step reached, with a fresh reserve.
        Assert.Equal("recovering", Retry());
        var retried = RecoveryRecord;
        Assert.Equal((UpdateTransaction.Phase.Recovering, 2, null, recoveryTime.GetUtcNow() + TimeSpan.FromSeconds(20)),
            (retried.Phase, retried.RecoverySteps, retried.Reason, retried.RecoveryDeadline));
        Assert.Equal("not-failed-recovery", Retry());
        hosts.Started = true;

        Assert.Equal("recovered", Continue(hosts));

        Assert.Equal((old, (long?)3), Active());
        Assert.Equal((1, 2), (hosts.Stops, hosts.Starts));
        Assert.Null(RecoveryLocked(held => new UpdateTransaction(Root, recoveryTime).Clear(held, RecoveryRecord)));
        Assert.Equal("idle", Retry());
    }

    [Fact]
    public void A_retry_that_also_runs_out_fails_again_and_can_be_retried_again()
    {
        FailedSwitch();
        recoveryTime.Advance(WriterIntent.UpdateBudget);
        var hosts = new Hosts { Stopped = false };
        Assert.Equal("failed-recovery", Continue(hosts));
        Assert.Equal("recovering", Retry());
        Assert.Equal("step-pending", Continue(hosts));
        recoveryTime.Advance(TimeSpan.FromSeconds(20));

        Assert.Equal("failed-recovery", Continue(hosts));
        var failed = RecoveryRecord;

        Assert.Equal("recovering", Retry());
        Assert.True(RecoveryRecord.RecoveryDeadline > failed.RecoveryDeadline);
    }

    [Fact]
    public void A_step_that_throws_after_spending_the_budget_still_ends_terminal()
    {
        FailedSwitch();
        var accounts = 0;
        var actions = new UpdateReconciler.RecoveryActions(_ =>
        {
            recoveryTime.Advance(WriterIntent.UpdateBudget);
            throw new TimeoutException();
        }, _ => true, _ => accounts++);

        Assert.Throws<TimeoutException>(() =>
        {
            using var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!;
            new UpdateReconciler(Root, recoveryTime).ContinueRecovery(held, actions);
        });

        Assert.Equal(UpdateTransaction.Phase.FailedRecovery, RecoveryRecord.Phase);
        Assert.Equal(1, accounts);
    }

    [Theory]
    [InlineData(5L, "superseded")]
    [InlineData(1L, "pointer-changed")]
    public void A_pointer_other_than_this_transactions_failed_one_is_never_overwritten(long generation, string outcome)
    {
        var (old, next, _) = FailedSwitch();
        new SlotPointer(Root).Publish(generation == 5 ? next : old, generation: generation == 5 ? 5 : null);
        if (generation == 1)
        {
            // Rewind the pointer to an older generation than the failed one, as a foreign writer might.
            File.WriteAllText(PointerFile, File.ReadAllText(PointerFile).Replace("\"Generation\":3", "\"Generation\":1"));
        }

        var hosts = new Hosts();

        Assert.Equal(outcome, Continue(hosts));

        Assert.Equal(0, RecoveryRecord.RecoverySteps);
        Assert.Equal((0, 0, 0), (hosts.Stops, hosts.Starts, hosts.Accounts));
    }

    [Fact]
    public void A_recovery_resumed_after_a_newer_publication_does_nothing_more()
    {
        var (_, next, _) = FailedSwitch();
        var hosts = new Hosts { Started = false };
        Assert.Equal("step-pending", Continue(hosts));
        Assert.Equal(2, RecoveryRecord.RecoverySteps);
        new SlotPointer(Root).Publish(next, generation: 5);
        hosts.Started = true;

        Assert.Equal("superseded", Continue(hosts));

        Assert.Equal(2, RecoveryRecord.RecoverySteps);
        Assert.Equal((1, 1, 0), (hosts.Stops, hosts.Starts, hosts.Accounts));
    }

    string HighWaterFile => Path.Combine(Root, "slot-generation.json");

    [Fact]
    public void A_legacy_first_switch_rolls_back_to_legacy_current_at_a_durable_generation_mark()
    {
        var legacy = LegacyFile();
        FailedSwitch(legacy: true);
        var hosts = new Hosts();

        Assert.Equal("recovered", Continue(hosts));

        Assert.False(File.Exists(PointerFile));
        Assert.Equal(3, new SlotPointer(Root).HighWater());
        using (var launch = SlotEntry.Resolve(Root, "AgentBridge.exe")) { Assert.Equal((legacy, (SlotPointer.Target?)null), (launch.Executable, launch.Target)); }
        Assert.Equal((1, 1, 1), (hosts.Stops, hosts.Starts, hosts.Accounts));
        // The rolled-back generation is never reused: the next publication goes above the mark.
        new SlotPointer(Root).Publish(PointerTarget("later"));
        Assert.Equal(4, new SlotPointer(Root).Generation());
        Assert.True(File.Exists(legacy));
    }

    [Fact]
    public void A_legacy_restoration_done_before_a_crash_is_not_repeated()
    {
        LegacyFile();
        var (_, _, recovering) = FailedSwitch(legacy: true);
        using (var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!)
        {
            new UpdateTransaction(Root, recoveryTime).Advance(held, recovering, recovering with { RecoverySteps = 1 });
            new SlotPointer(Root).RestoreLegacy(2, 3);
        }

        Assert.Equal("recovered", Continue(new Hosts()));

        Assert.Equal(3, new SlotPointer(Root).HighWater());
        Assert.False(File.Exists(PointerFile));
    }

    [Fact]
    public void A_legacy_restoration_interrupted_after_its_mark_finishes_on_retry()
    {
        LegacyFile();
        FailedSwitch(legacy: true);
        // The crash came after the mark was durable and before the failed pointer was removed.
        File.WriteAllText(HighWaterFile, """{"Generation":3}""");

        Assert.Equal("recovered", Continue(new Hosts()));

        Assert.False(File.Exists(PointerFile));
        Assert.Equal(3, new SlotPointer(Root).HighWater());
    }

    [Fact]
    public void A_committer_meeting_a_damaged_generation_mark_aborts_its_record()
    {
        new SlotPointer(Root).Publish(PointerTarget("old"));
        var request = Admitted(PointerTarget("new"), 7, 1);
        File.WriteAllText(HighWaterFile, "not json");

        Assert.Equal("pointer-publication-failed", new UpdateCommitter(Root, commitTime).Commit(request, _ => Acknowledger, Running));

        Assert.Equal(UpdateTransaction.Phase.Aborting, Transaction!.Phase);
        Assert.Equal(1, new SlotPointer(Root).Generation());
    }

    [Fact]
    public void Legacy_restoration_refuses_a_moved_pointer_or_missing_legacy_and_changes_nothing()
    {
        var pointer = new SlotPointer(Root);
        pointer.Publish(PointerTarget("new"));
        pointer.Publish(PointerTarget("next"));

        Assert.Equal("pointer-changed", Assert.Throws<InvalidOperationException>(() => pointer.RestoreLegacy(1, 3)).Message);
        Assert.Throws<InvalidDataException>(() => pointer.RestoreLegacy(2, 3));
        Assert.Equal("pointer-generation-not-newer", Assert.Throws<InvalidOperationException>(() => pointer.RestoreLegacy(2, 2)).Message);

        Assert.Equal(2, pointer.Generation());
        Assert.Null(pointer.HighWater());
        Assert.False(File.Exists(HighWaterFile));
    }

    [Fact]
    public void After_a_legacy_restoration_only_the_same_generation_is_a_no_op()
    {
        LegacyFile();
        var pointer = new SlotPointer(Root);
        pointer.Publish(PointerTarget("new"));
        pointer.RestoreLegacy(1, 2);

        pointer.RestoreLegacy(1, 2);
        Assert.Equal("pointer-changed", Assert.Throws<InvalidOperationException>(() => pointer.RestoreLegacy(1, 3)).Message);
        Assert.Equal("pointer-generation-not-newer",
            Assert.Throws<InvalidOperationException>(() => pointer.Publish(PointerTarget("again"), generation: 2)).Message);
        Assert.Equal(2, pointer.HighWater());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Generation":0}""")]
    [InlineData("""{"Generation":3,"Extra":1}""")]
    [InlineData("")]
    public void A_damaged_generation_mark_refuses_publication_rather_than_reading_as_none(string content)
    {
        var target = PointerTarget("new");
        File.WriteAllText(HighWaterFile, content);

        Assert.True(Xunit.Record.Exception(() => new SlotPointer(Root).HighWater()) is InvalidDataException or System.Text.Json.JsonException);
        Assert.True(Xunit.Record.Exception(() => new SlotPointer(Root).Publish(target)) is InvalidDataException or System.Text.Json.JsonException);
        Assert.False(File.Exists(PointerFile));
    }

    [Fact]
    public void After_the_rollback_is_published_the_failed_generation_is_no_longer_this_recoverys()
    {
        FailedSwitch();
        var hosts = new Hosts { Started = false };
        Assert.Equal("step-pending", Continue(hosts));
        // The pointer turns back to the failed generation after the rollback was published.
        File.WriteAllText(PointerFile, File.ReadAllText(PointerFile).Replace("\"Generation\":3", "\"Generation\":2"));
        hosts.Started = true;

        Assert.Equal("pointer-changed", Continue(hosts));

        Assert.Equal(2, RecoveryRecord.RecoverySteps);
        Assert.Equal(1, hosts.Starts);
    }

    [Fact]
    public void A_step_left_unproven_past_the_budget_ends_terminal_at_once()
    {
        FailedSwitch();
        var accounts = 0;
        var actions = new UpdateReconciler.RecoveryActions(_ => { recoveryTime.Advance(WriterIntent.UpdateBudget); return false; }, _ => true, _ => accounts++);

        string outcome;
        using (var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!)
        { outcome = new UpdateReconciler(Root, recoveryTime).ContinueRecovery(held, actions); }

        Assert.Equal("failed-recovery", outcome);
        Assert.Equal((UpdateTransaction.Phase.FailedRecovery, 1), (RecoveryRecord.Phase, accounts));
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("account")]
    public void A_step_that_succeeds_only_past_the_budget_is_not_recovery(string step)
    {
        FailedSwitch();
        var accounts = 0;
        var actions = new UpdateReconciler.RecoveryActions(
            _ => { if (step == "stop") { recoveryTime.Advance(WriterIntent.UpdateBudget); } return true; },
            _ => true,
            _ => { accounts++; if (step == "account") { recoveryTime.Advance(WriterIntent.UpdateBudget); } });

        string outcome;
        using (var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!)
        { outcome = new UpdateReconciler(Root, recoveryTime).ContinueRecovery(held, actions); }

        Assert.Equal("failed-recovery", outcome);
        var record = RecoveryRecord;
        Assert.Equal((UpdateTransaction.Phase.FailedRecovery, step == "stop" ? 0 : 3, 1), (record.Phase, record.RecoverySteps, accounts));
    }

    [Fact]
    public void A_previous_slot_that_no_longer_verifies_is_not_published_and_is_retried()
    {
        var (old, next, _) = FailedSwitch();
        File.WriteAllText(Path.Combine(Root, old.Slot.RelativePath, "AgentBridge.exe"), "tampered");

        Assert.Equal("rollback-publication-failed", Continue(new Hosts()));

        Assert.Equal(1, RecoveryRecord.RecoverySteps);
        Assert.Equal((next, (long?)2), Active());
    }

    // A lock capability that is not held now, by this thread, for this root: disposed, another root's, or another thread's.
    T WithBadLock<T>(string kind, Func<WriterIntent.PackageLock, T> act)
    {
        switch (kind)
        {
            case "disposed":
            {
                var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!;
                held.Dispose();
                return act(held);
            }
            case "other-root":
            {
                using var held = new WriterIntent(Directory.CreateDirectory(Path.Combine(temp, "other-root")).FullName, recoveryTime).Lock(TimeSpan.FromSeconds(5))!;
                return act(held);
            }
            default:
            {
                WriterIntent.PackageLock? held = null;
                using var taken = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var owner = new Thread(() => { held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5)); taken.Set(); release.Wait(); held!.Dispose(); });
                owner.Start();
                Assert.True(taken.Wait(TimeSpan.FromSeconds(5)));
                try { return act(held!); }
                finally { release.Set(); owner.Join(); }
            }
        }
    }

    [Theory]
    [InlineData("disposed", 0)]
    [InlineData("other-root", 0)]
    [InlineData("other-thread", 0)]
    [InlineData("disposed", 1)]
    [InlineData("other-root", 1)]
    [InlineData("other-thread", 1)]
    public void A_lock_not_held_here_and_now_runs_no_recovery_step(string kind, int stepsDone)
    {
        var (_, next, recovering) = FailedSwitch();
        if (stepsDone == 1)
        {
            using var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!;
            new UpdateTransaction(Root, recoveryTime).Advance(held, recovering, recovering with { RecoverySteps = 1 });
        }
        var before = RecoveryRecord;
        var hosts = new Hosts();

        var refused = WithBadLock(kind, held => Assert.Throws<InvalidOperationException>(() =>
            new UpdateReconciler(Root, recoveryTime).ContinueRecovery(held, hosts.Actions)));

        Assert.Equal("package-lock-not-held", refused.Message);
        Assert.Equal((0, 0, 0), (hosts.Stops, hosts.Starts, hosts.Accounts));
        Assert.Equal(before, RecoveryRecord);
        Assert.Equal((next, (long?)2), Active());
    }

    [Fact]
    public void Every_reconciler_entry_refuses_a_lock_that_is_not_held()
    {
        var (_, _, recovering) = FailedSwitch();
        var reconciler = new UpdateReconciler(Root, recoveryTime);
        var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!;
        held.Dispose();

        Assert.Throws<InvalidOperationException>(() => reconciler.Reconcile(held));
        Assert.Throws<InvalidOperationException>(() => reconciler.CompleteAbort(held, new(RecoveryTxn, 2)));
        Assert.Throws<InvalidOperationException>(() => reconciler.BeginRecovery(held, TimeSpan.FromSeconds(20)));

        Assert.Equal(recovering, RecoveryRecord);
    }

    // Reads the fake clock until armed; the first read after arming still sees the budget, every later one is past it.
    sealed class CrossingClock(FakeTimeProvider inner) : TimeProvider
    {
        public int Armed;
        public override DateTimeOffset GetUtcNow()
        {
            if (Armed == 0) { return inner.GetUtcNow(); }
            if (Armed == 1) { Armed = 2; return inner.GetUtcNow(); }
            return inner.GetUtcNow() + WriterIntent.UpdateBudget;
        }
    }

    [Fact]
    public void A_final_journal_write_that_crosses_the_deadline_ends_terminal_not_recovered()
    {
        FailedSwitch();
        var clock = new CrossingClock(recoveryTime);
        var accounts = 0;
        // Accounting finishes in budget (the post-step check still sees it); the clock then crosses during the final
        // journal write, so only the check after the loop can catch it.
        var actions = new UpdateReconciler.RecoveryActions(_ => true, _ => true, _ => { accounts++; clock.Armed = 1; });

        string outcome;
        using (var held = new WriterIntent(Root, recoveryTime).Lock(TimeSpan.FromSeconds(5))!)
        { outcome = new UpdateReconciler(Root, clock).ContinueRecovery(held, actions); }

        Assert.Equal("failed-recovery", outcome);
        var record = RecoveryRecord;
        Assert.Equal((UpdateTransaction.Phase.FailedRecovery, 4, 1), (record.Phase, record.RecoverySteps, accounts));
    }
}
