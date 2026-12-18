using System.Text.Json;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class UpdateReconcilerTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("update-reconciler-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
    const string Txn = "0123456789abcdef0123456789abcdef";
    static readonly UpdateTransaction.Pair OldPair = new(100, 200, 101, 201);
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    bool helperRunning = true;

    public void Dispose() => Directory.Delete(root, recursive: true);

    T Locked<T>(Func<WriterIntent.PackageLock, T> action)
    {
        using var held = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5)) ?? throw new TimeoutException();
        return action(held);
    }

    string Reconcile() => Locked(held => new UpdateReconciler(root, time, (pid, started) => pid == 10 && started == 20 && helperRunning).Reconcile(held));

    WriterIntent.Record Intent()
    {
        var now = time.GetUtcNow();
        var intent = new WriterIntent.Record(10, 20, Txn, 3, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget);
        File.WriteAllText(Path.Combine(root, "writer-intent.json"), JsonSerializer.Serialize(intent));
        return intent;
    }

    BaselineHandoff.Record Handoff(WriterIntent.Record intent) => Locked(held => new BaselineHandoff(root, time).Persist(held, intent, 10, 20, OldPair));

    UpdateTransaction.Record Pending(WriterIntent.Record intent)
    {
        var record = new UpdateTransaction.Record(Txn, 3, UpdateTransaction.Phase.PendingHealth, "0.2.0", Next, null, OldPair, intent.UpdateDeadline);
        Locked(held => { new UpdateTransaction(root, time).Publish(held, intent, record); return 0; });
        return record;
    }

    void PointerAt(long generation) => File.WriteAllText(Path.Combine(root, "active-slot.json"),
        $$"""{"Current":{{JsonSerializer.Serialize(Next)}},"Previous":null,"Generation":{{generation}}}""");

    BaselineHandoff.Record? HandoffNow => new BaselineHandoff(root, time).Read();
    UpdateTransaction.Record? TransactionNow => new UpdateTransaction(root, time).Read();

    [Fact]
    public void Nothing_pending_is_idle() => Assert.Equal("idle", Reconcile());

    [Fact]
    public void A_live_unexpired_handoff_stays_with_its_owner_even_with_its_record_unpublished()
    {
        var intent = Intent();
        var handoff = Handoff(intent);
        var pending = Pending(intent);

        Assert.Equal("owner-live", Reconcile());

        Assert.Equal((handoff, pending), (HandoffNow, TransactionNow));
    }

    [Theory]
    [InlineData("owner-died")]
    [InlineData("writer-deadline")]
    [InlineData("update-deadline")]
    public void An_unpublished_switch_whose_owner_died_or_expired_becomes_abort_intent(string why)
    {
        var intent = Intent();
        var handoff = Handoff(intent);
        var pending = Pending(intent);
        switch (why)
        {
            case "owner-died": helperRunning = false; break;
            case "writer-deadline": time.Advance(WriterIntent.WriterBudget); break;
            case "update-deadline": time.Advance(WriterIntent.UpdateBudget); break;
        }

        Assert.Equal("aborted", Reconcile());

        Assert.Equal(pending with { Phase = UpdateTransaction.Phase.Aborting }, TransactionNow);
        Assert.Equal(handoff with { Phase = BaselineHandoff.Phase.Aborting }, HandoffNow);
        Assert.Equal("aborted", Reconcile());
    }

    [Fact]
    public void A_handoff_whose_owner_died_before_any_record_becomes_abort_intent()
    {
        var handoff = Handoff(Intent());
        helperRunning = false;

        Assert.Equal("aborted", Reconcile());

        Assert.Equal(handoff with { Phase = BaselineHandoff.Phase.Aborting }, HandoffNow);
        Assert.Null(TransactionNow);
    }

    [Fact]
    public void A_published_switch_is_recoverys_never_an_abort()
    {
        var intent = Intent();
        var handoff = Handoff(intent);
        var pending = Pending(intent);
        PointerAt(3);
        helperRunning = false;

        Assert.Equal("published", Reconcile());

        Assert.Equal((handoff, pending), (HandoffNow, TransactionNow));
    }

    [Fact]
    public void A_pointer_moved_under_a_handoff_is_left_for_recovery()
    {
        var handoff = Handoff(Intent());
        PointerAt(2);
        helperRunning = false;

        Assert.Equal("pointer-changed", Reconcile());

        Assert.Equal(handoff, HandoffNow);
    }

    [Fact]
    public void Unreadable_custody_changes_nothing()
    {
        var handoff = Handoff(Intent());
        File.WriteAllText(Path.Combine(root, "update-txn.json"), "{}");
        helperRunning = false;

        Assert.Equal("unreadable", Reconcile());

        Assert.Equal(handoff, HandoffNow);
    }

    [Fact]
    public void A_newer_pointer_under_a_pending_record_changes_nothing()
    {
        var intent = Intent();
        var handoff = Handoff(intent);
        var pending = Pending(intent);
        PointerAt(4);
        helperRunning = false;

        Assert.Equal("pointer-changed", Reconcile());

        Assert.Equal((handoff, pending), (HandoffNow, TransactionNow));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Another_transactions_handoff_neither_aborts_nor_protects_a_record(bool ownerRunning)
    {
        var intent = Intent();
        var handoff = Handoff(intent);
        var pending = Pending(intent);
        // The record now names a different old pair than the handoff that admitted its writer.
        var other = pending with { OldPair = OldPair with { HostStarted = 999 } };
        File.WriteAllText(Path.Combine(root, "update-txn.json"), File.ReadAllText(Path.Combine(root, "update-txn.json"))
            .Replace("\"HostStarted\":200", "\"HostStarted\":999"));
        Assert.Equal(other, TransactionNow);
        helperRunning = ownerRunning;

        Assert.Equal("mismatch", Reconcile());

        Assert.Equal((handoff, other), (HandoffNow, TransactionNow));
    }

    [Fact]
    public void A_record_without_its_handoff_is_held_not_aborted()
    {
        var intent = Intent();
        Handoff(intent);
        var pending = Pending(intent);
        File.Delete(Path.Combine(root, "baseline-handoff.json"));
        helperRunning = false;

        Assert.Equal("no-handoff", Reconcile());

        Assert.Equal(pending, TransactionNow);
    }

    [Fact]
    public void An_abort_interrupted_between_its_two_records_completes_and_then_holds()
    {
        var intent = Intent();
        var handoff = Handoff(intent);
        var pending = Pending(intent);
        var aborting = pending with { Phase = UpdateTransaction.Phase.Aborting };
        Locked(held => { new UpdateTransaction(root, time).Advance(held, pending, aborting); return 0; });
        helperRunning = false;

        Assert.Equal("aborted", Reconcile());
        Assert.Equal((handoff with { Phase = BaselineHandoff.Phase.Aborting }, aborting), (HandoffNow, TransactionNow));
        Assert.Equal("aborted", Reconcile());
        Assert.Equal((handoff with { Phase = BaselineHandoff.Phase.Aborting }, aborting), (HandoffNow, TransactionNow));
    }

    string IntentFile => Path.Combine(root, "writer-intent.json");

    string CompleteAbort(string transaction = Txn, long generation = 3, bool helperGone = true) => Locked(held =>
        new UpdateReconciler(root, time, (_, _) => false).CompleteAbort(held, new(transaction, generation), (_, _) => !helperGone));

    (BaselineHandoff.Record Handoff, UpdateTransaction.Record Transaction) Aborted()
    {
        var intent = Intent();
        Handoff(intent);
        Pending(intent);
        helperRunning = false;
        Assert.Equal("aborted", Reconcile());
        return (HandoffNow!, TransactionNow!);
    }

    [Fact]
    public void An_acknowledged_abort_clears_the_record_the_handoff_and_the_exited_helpers_intent()
    {
        Aborted();

        Assert.Equal("cleared", CompleteAbort());

        Assert.Equal((null, null), (HandoffNow, TransactionNow));
        Assert.False(File.Exists(IntentFile));
        Assert.Equal("idle", Reconcile());
    }

    [Fact]
    public void A_helper_not_proven_gone_keeps_its_intent()
    {
        Aborted();

        Assert.Equal("cleared-intent-held", CompleteAbort(helperGone: false));

        Assert.Equal((null, null), (HandoffNow, TransactionNow));
        Assert.True(File.Exists(IntentFile));
        // Once the helper is gone, no-handoff reconciliation clears what was held.
        var intents = new WriterIntent(root, time);
        Assert.Null(Locked(held => intents.Clear(held, intents.Read()!, (_, _) => false)));
        Assert.False(File.Exists(IntentFile));
    }

    [Theory]
    [InlineData("fedcba9876543210fedcba9876543210", 3)]
    [InlineData(Txn, 4)]
    public void An_acknowledgment_for_another_transaction_or_generation_clears_nothing(string transaction, long generation)
    {
        var (handoff, record) = Aborted();

        Assert.Equal("mismatch", CompleteAbort(transaction, generation));

        Assert.Equal((handoff, record), (HandoffNow, TransactionNow));
        Assert.True(File.Exists(IntentFile));
    }

    [Fact]
    public void A_switch_that_is_not_aborting_is_not_cleared_by_an_acknowledgment()
    {
        var intent = Intent();
        var handoff = Handoff(intent);
        var pending = Pending(intent);

        Assert.Equal("not-aborting", CompleteAbort());

        Assert.Equal((handoff, pending), (HandoffNow, TransactionNow));
    }

    [Fact]
    public void A_pointer_moved_after_the_abort_keeps_everything_for_recovery()
    {
        var (handoff, record) = Aborted();
        PointerAt(4);

        Assert.Equal("pointer-changed", CompleteAbort());

        Assert.Equal((handoff, record), (HandoffNow, TransactionNow));
    }

    [Fact]
    public void A_completion_interrupted_after_the_record_finishes_on_retry()
    {
        var (handoff, record) = Aborted();
        Assert.Null(Locked(held => new UpdateTransaction(root, time).Clear(held, record)));

        Assert.Equal("cleared", CompleteAbort());

        Assert.Null(HandoffNow);
        Assert.False(File.Exists(IntentFile));
        Assert.Equal("no-handoff", CompleteAbort());
    }

    [Fact]
    public void A_record_aborting_with_its_handoff_not_yet_aborting_is_not_cleared()
    {
        var intent = Intent();
        var handoff = Handoff(intent);
        var pending = Pending(intent);
        var aborting = pending with { Phase = UpdateTransaction.Phase.Aborting };
        Locked(held => { new UpdateTransaction(root, time).Advance(held, pending, aborting); return 0; });

        Assert.Equal("not-aborting", CompleteAbort());

        Assert.Equal((handoff, aborting), (HandoffNow, TransactionNow));
    }

    [Fact]
    public void A_pending_record_under_an_aborting_handoff_is_not_cleared()
    {
        var intent = Intent();
        var handoff = Handoff(intent);
        var pending = Pending(intent);
        var aborting = Locked(held => new BaselineHandoff(root, time).Abort(held, handoff));

        Assert.Equal("not-aborting", CompleteAbort());

        Assert.Equal((aborting, pending), (HandoffNow, TransactionNow));
    }

    static readonly TimeSpan Reserve = TimeSpan.FromSeconds(20);
    string BeginRecovery(bool candidateFailed, string transaction = Txn, long generation = 3) => Locked(held =>
        new UpdateReconciler(root, time).BeginRecovery(held, Reserve, candidateFailed ? new(transaction, generation) : null));

    UpdateTransaction.Record Published()
    {
        var intent = Intent();
        Handoff(intent);
        var pending = Pending(intent);
        PointerAt(3);
        return pending;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_published_switch_that_failed_or_expired_records_recovery_intent_first(bool candidateFailed, bool expired)
    {
        var pending = Published();
        // The health cutoff keeps the rollback reserve inside the update deadline.
        if (expired) { time.Advance(WriterIntent.UpdateBudget - Reserve); }

        Assert.Equal("recovering", BeginRecovery(candidateFailed));

        var recovering = pending with { Phase = UpdateTransaction.Phase.Recovering, RecoveryGeneration = 4 };
        Assert.Equal(recovering, TransactionNow);
        // A late candidate success cannot clear it, and recovery is not begun twice.
        Assert.Equal("transaction-changed", Locked(held => new UpdateTransaction(root, time).Clear(held, pending)));
        Assert.Equal("already-recovering", BeginRecovery(true));
        Assert.Equal(recovering, TransactionNow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_switch_cut_off_past_its_whole_deadline_recovers_with_its_reserve_and_uncharged(bool candidateFailed)
    {
        var pending = Published();
        // Slept, lost power or rebooted through the whole update deadline (#7824).
        time.Advance(WriterIntent.UpdateBudget + TimeSpan.FromHours(1));

        Assert.Equal("recovering", BeginRecovery(candidateFailed));

        Assert.Equal(pending with
        {
            Phase = UpdateTransaction.Phase.Recovering, RecoveryGeneration = 4, RecoveryDeadline = time.GetUtcNow() + Reserve,
            Interrupted = !candidateFailed,
        }, TransactionNow);
    }

    string Close(bool helperGone = true) => Locked(held =>
        new UpdateReconciler(root, time).Close(held, TransactionNow!, (_, _) => !helperGone));

    [Fact]
    public void Closing_a_committed_switch_clears_its_handoff_record_and_exited_helpers_intent()
    {
        Published();

        Assert.Equal("cleared", Close());

        Assert.Equal((null, null), (HandoffNow, TransactionNow));
        Assert.False(File.Exists(IntentFile));
    }

    [Fact]
    public void A_helper_still_running_at_close_keeps_its_intent_until_reconciliation_proves_it_gone()
    {
        Published();

        Assert.Equal("cleared-intent-held", Close(helperGone: false));

        Assert.Equal((null, null), (HandoffNow, TransactionNow));
        Assert.True(File.Exists(IntentFile));
        Assert.Equal("idle", Reconcile());
        helperRunning = false;
        Assert.Equal("intent-cleared", Reconcile());
        Assert.False(File.Exists(IntentFile));
    }

    [Fact]
    public void An_unfinished_recovery_is_not_closed_and_keeps_its_handoff()
    {
        Published();
        Assert.Equal("recovering", BeginRecovery(true));
        var handoff = HandoffNow;

        Assert.Equal("recovery-incomplete", Close());

        Assert.Equal(handoff, HandoffNow);
        Assert.Equal(UpdateTransaction.Phase.Recovering, TransactionNow!.Phase);
        Assert.True(File.Exists(IntentFile));
    }

    [Fact]
    public void A_healthy_candidate_inside_its_deadline_keeps_pending_health()
    {
        var pending = Published();
        time.Advance(WriterIntent.UpdateBudget - Reserve - TimeSpan.FromTicks(1));

        Assert.Equal("health-pending", BeginRecovery(false));

        Assert.Equal(pending, TransactionNow);
    }

    [Theory]
    [InlineData(null, "unpublished")]
    [InlineData(2L, "unpublished")]
    [InlineData(5L, "superseded")]
    public void Only_this_generations_published_switch_is_recovered(long? pointer, string outcome)
    {
        var intent = Intent();
        Handoff(intent);
        var pending = Pending(intent);
        if (pointer is { } generation) { PointerAt(generation); }

        Assert.Equal(outcome, BeginRecovery(true));

        Assert.Equal(pending, TransactionNow);
    }

    [Fact]
    public void An_aborting_record_is_not_recovered()
    {
        Aborted();
        var aborting = TransactionNow;

        Assert.Equal("not-pending-health", BeginRecovery(true));

        Assert.Equal(aborting, TransactionNow);
    }

    [Fact]
    public void Nothing_or_unreadable_changes_nothing()
    {
        Assert.Equal("idle", BeginRecovery(true));
        File.WriteAllText(Path.Combine(root, "update-txn.json"), "{}");
        Assert.Equal("unreadable", BeginRecovery(true));
    }

    [Theory]
    [InlineData("fedcba9876543210fedcba9876543210", 3)]
    [InlineData(Txn, 2)]
    public void Failure_evidence_about_another_transaction_or_generation_changes_nothing(string transaction, long generation)
    {
        var pending = Published();

        Assert.Equal("stale-failure", BeginRecovery(true, transaction, generation));

        Assert.Equal(pending, TransactionNow);
    }
}
