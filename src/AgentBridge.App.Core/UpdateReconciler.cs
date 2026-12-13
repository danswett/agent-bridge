using System.Text.Json;

namespace AgentBridge.App.Core;

// U2 of #6636 (no-restart-update-architecture.md section 5 step 1, "The observer monitors owner liveness/deadlines;
// death or expiry triggers Abort handoff. A live, unexpired handoff stays with its owner", and step 2's "Failed
// acknowledgment or no publication persists abort intent"): the observer's check, under the package lock, of an
// unpublished switch. A published switch (the pointer carries the transaction's generation) is recovery's, never an
// abort. Restoring the old host and clearing the records after its acknowledgment come with their own slices. No
// caller yet.
public sealed class UpdateReconciler(string root, TimeProvider? time = null, Func<int, long, bool>? running = null)
{
    readonly string root = Path.GetFullPath(root);
    readonly TimeProvider time = time ?? TimeProvider.System;
    readonly Func<int, long, bool> running = running ?? UpdateObserver.Running;

    // What it found or did: idle, owner-live, published, pointer-changed, no-handoff, mismatch, aborted (abort intent now
    // durable) or unreadable. Everything but aborted changes nothing; the caller holds and re-probes.
    public string Reconcile(WriterIntent.PackageLock held)
    {
        Held(held);
        var handoffs = new BaselineHandoff(root, time);
        var transactions = new UpdateTransaction(root, time);
        BaselineHandoff.Record? handoff;
        UpdateTransaction.Record? transaction;
        long? pointer;
        try
        {
            handoff = handoffs.Read();
            transaction = transactions.Read();
            pointer = new SlotPointer(root).Generation();
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "unreadable"; }
        if (handoff is null && transaction is null) { return "idle"; }
        if (transaction is not null && pointer == transaction.Generation) { return "published"; }
        // Only a handoff that is this transaction's own speaks for it; without one nonpublication is not provable.
        if (handoff is null) { return "no-handoff"; }
        if (transaction is not null && (transaction.Transaction != handoff.Transaction || transaction.Generation != handoff.Generation
            || transaction.OldPair != handoff.OldPair || transaction.UpdateDeadline != handoff.UpdateDeadline))
        { return "mismatch"; }
        // A pointer other than the one the handoff recorded (newer, or moved) is recovery's, never an abort.
        if (pointer != handoff.OldPointerGeneration) { return "pointer-changed"; }

        // The helper's final unlock inherits its writer deadline (never after the update deadline).
        var ownerLive = running(handoff.HelperPid, handoff.HelperStarted) && time.GetUtcNow() < handoff.WriterDeadline;
        if (ownerLive) { return "owner-live"; }

        if (transaction is { Phase: UpdateTransaction.Phase.PendingHealth })
        { transactions.Advance(held, transaction, transaction with { Phase = UpdateTransaction.Phase.Aborting }); }
        if (handoff.Phase == BaselineHandoff.Phase.Handoff) { handoffs.Abort(held, handoff); }
        return "aborted";
    }

    // The old host's acknowledgment that it restored normal registry writes and safe effect admission for exactly this
    // transaction and generation (section 5, "Abort handoff").
    public sealed record AbortAcknowledgment(string Transaction, long Generation);

    // After that acknowledgment, under the lock: revalidate the aborting records, their identity and the unchanged old
    // pointer, then clear the transaction record, the handoff and, once its helper has provably exited, the writer
    // intent. cleared, cleared-intent-held (helper not yet proven gone; no-handoff reconciliation clears it later) or
    // why nothing was cleared.
    public string CompleteAbort(WriterIntent.PackageLock held, AbortAcknowledgment acknowledgment, Func<int, long, bool>? alive = null)
    {
        Held(held);
        var handoffs = new BaselineHandoff(root, time);
        var transactions = new UpdateTransaction(root, time);
        BaselineHandoff.Record? handoff;
        UpdateTransaction.Record? transaction;
        long? pointer;
        try
        {
            handoff = handoffs.Read();
            transaction = transactions.Read();
            pointer = new SlotPointer(root).Generation();
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "unreadable"; }
        if (handoff is null) { return "no-handoff"; }
        if (handoff.Transaction != acknowledgment.Transaction || handoff.Generation != acknowledgment.Generation) { return "mismatch"; }
        if (handoff.Phase != BaselineHandoff.Phase.Aborting) { return "not-aborting"; }
        if (transaction is not null)
        {
            if (transaction.Transaction != handoff.Transaction || transaction.Generation != handoff.Generation
                || transaction.OldPair != handoff.OldPair || transaction.UpdateDeadline != handoff.UpdateDeadline)
            { return "mismatch"; }
            if (transaction.Phase != UpdateTransaction.Phase.Aborting) { return "not-aborting"; }
        }
        if (pointer != handoff.OldPointerGeneration) { return "pointer-changed"; }

        if (transaction is not null && transactions.Clear(held, transaction) is { } kept) { return kept; }
        if (handoffs.Clear(held, handoff, abortAcknowledged: true) is { } stays) { return stays; }
        var intents = new WriterIntent(root, time);
        WriterIntent.Record? intent;
        try { intent = intents.Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "cleared-intent-held"; }
        if (intent is null || intent.Transaction != acknowledgment.Transaction || intent.Generation != acknowledgment.Generation)
        { return "cleared"; }
        return intents.Clear(held, intent, alive) is null ? "cleared" : "cleared-intent-held";
    }

    // Evidence that this transaction's candidate failed (its health gate, or its pair crashed before passing).
    public sealed record CandidateFailure(string Transaction, long Generation);

    // Recovery intent first (section 5 step 7): a published switch still pending health whose candidate failed, or whose
    // health cutoff passed, moves to recovering with a rollback generation strictly newer than the pointer's, before any
    // rollback is published. The cutoff is the inherited update deadline less the rollback reserve (rollback, shutdown,
    // reap and the watchdog's relaunch; U5 measures it), so recovery still finishes inside that deadline. Persisting it
    // leaves pending health irreversibly, so a late candidate success cannot clear the record. recovering (intent now
    // durable), already-recovering, health-pending (neither failed nor past the cutoff), stale-failure (evidence about
    // another transaction or generation) or why nothing changed.
    public string BeginRecovery(WriterIntent.PackageLock held, TimeSpan rollbackReserve, CandidateFailure? failed = null)
    {
        Held(held);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(rollbackReserve, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rollbackReserve, WriterIntent.UpdateBudget);
        var transactions = new UpdateTransaction(root, time);
        UpdateTransaction.Record? transaction;
        long? pointer;
        try
        {
            transaction = transactions.Read();
            pointer = new SlotPointer(root).Generation();
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "unreadable"; }
        if (transaction is null) { return "idle"; }
        if (transaction.Phase is UpdateTransaction.Phase.Recovering or UpdateTransaction.Phase.FailedRecovery) { return "already-recovering"; }
        if (transaction.Phase != UpdateTransaction.Phase.PendingHealth) { return "not-pending-health"; }
        // Unpublished is the abort path; a newer pointer belongs to a newer generation, never this one's to roll back.
        if (pointer != transaction.Generation) { return pointer < transaction.Generation || pointer is null ? "unpublished" : "superseded"; }
        if (failed is not null && (failed.Transaction != transaction.Transaction || failed.Generation != transaction.Generation))
        { return "stale-failure"; }
        if (failed is null && time.GetUtcNow() < transaction.UpdateDeadline - rollbackReserve) { return "health-pending"; }
        if (transaction.Generation == long.MaxValue) { return "generation-exhausted"; }
        transactions.Advance(held, transaction,
            transaction with { Phase = UpdateTransaction.Phase.Recovering, RecoveryGeneration = transaction.Generation + 1 });
        return "recovering";
    }

    // What recovery's steps need from the hosts: each is idempotent and true only once its effect is proven (both
    // failed processes ended; the previous pair serves). Account records this failed generation once (keyed by it).
    public sealed record RecoveryActions(Func<UpdateTransaction.Record, bool> StopFailedPair,
        Func<UpdateTransaction.Record, bool> StartPreviousPair, Action<UpdateTransaction.Record> Account);

    // Recovery's steps, resumed from the journal under the lock (section 5 step 7): stop the failed pair, publish the
    // previous slot at the rollback generation, start the previous pair, account the failure once. Each completed step is
    // journaled before the next; a step not yet proven stops here and is retried. Past the inherited update deadline the
    // record becomes terminal failed recovery. A first switch from legacy rolls back by restoring the legacy layout (no
    // pointer, a durable generation high-water mark). recovered (every step done), step-pending, failed-recovery, or why
    // nothing changed.
    public string ContinueRecovery(WriterIntent.PackageLock held, RecoveryActions actions)
    {
        // Before reading or acting on anything: a step's effect (a stop, a publication) cannot be undone by a lock
        // error found afterwards.
        Held(held);
        var transactions = new UpdateTransaction(root, time);
        var pointers = new SlotPointer(root);
        UpdateTransaction.Record? record;
        try { record = transactions.Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "unreadable"; }
        if (record is null) { return "idle"; }
        if (record.Phase == UpdateTransaction.Phase.FailedRecovery) { return "failed-recovery"; }
        if (record.Phase != UpdateTransaction.Phase.Recovering) { return "not-recovering"; }
        var accounted = false;
        string Fail()
        {
            // Account once (keyed by generation, so a replay is a no-op), then persist terminal failure.
            if (!accounted) { actions.Account(record); }
            transactions.Advance(held, record, record with { Phase = UpdateTransaction.Phase.FailedRecovery, Reason = "recovery-deadline-passed" });
            return "failed-recovery";
        }
        while (record.RecoverySteps < (int)UpdateTransaction.RecoveryStep.FailureAccounted)
        {
            // A newer generation wins: before any step, the pointer must still be this transaction's (its failed
            // generation until the rollback is published, the rollback generation after).
            long? generation;
            try
            {
                generation = pointers.Generation();
                // A legacy rollback leaves no pointer; its generation lives on as the high-water mark.
                if (generation is null && record.Previous is null && pointers.HighWater() == record.RecoveryGeneration)
                { generation = record.RecoveryGeneration; }
            }
            catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
            { return "unreadable"; }
            var published = UpdateTransaction.Done(record, UpdateTransaction.RecoveryStep.RollbackPublished);
            if (generation != record.RecoveryGeneration && (published || generation != record.Generation))
            { return generation > record.RecoveryGeneration ? "superseded" : "pointer-changed"; }
            if (time.GetUtcNow() >= record.UpdateDeadline) { return Fail(); }
            var step = (UpdateTransaction.RecoveryStep)(record.RecoverySteps + 1);
            bool done;
            var pending = "step-pending";
            try
            {
                switch (step)
                {
                    case UpdateTransaction.RecoveryStep.FailedPairStopped: done = actions.StopFailedPair(record); break;
                    case UpdateTransaction.RecoveryStep.RollbackPublished:
                        // Already at the rollback generation: it was published before a crash.
                        if (generation != record.RecoveryGeneration)
                        {
                            try
                            {
                                // A first switch from legacy rolls back to legacy current (no pointer) at a durable mark.
                                if (record.Previous is null) { pointers.RestoreLegacy(record.Generation, record.RecoveryGeneration!.Value); }
                                else { pointers.Publish(record.Previous, generation: record.RecoveryGeneration); }
                                done = true;
                            }
                            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
                            { done = false; pending = "rollback-publication-failed"; }
                        }
                        else { done = true; }
                        break;
                    case UpdateTransaction.RecoveryStep.PreviousPairStarted: done = actions.StartPreviousPair(record); break;
                    default: actions.Account(record); accounted = done = true; break;
                }
            }
            catch when (time.GetUtcNow() >= record.UpdateDeadline)
            {
                // A step that failed after spending the budget still ends in the durable terminal state.
                Fail();
                throw;
            }
            // A step that spent the budget, done or not, ends in the terminal state rather than being journaled.
            if (time.GetUtcNow() >= record.UpdateDeadline) { return Fail(); }
            if (!done) { return pending; }
            var next = record with { RecoverySteps = (int)step };
            transactions.Advance(held, record, next);
            record = next;
        }
        // The last journal write can itself cross the deadline: this pass then ends terminal, not recovered.
        if (accounted && time.GetUtcNow() >= record.UpdateDeadline) { return Fail(); }
        return "recovered";
    }

    // The package lock, held now by this thread for this root: the same invariant as the other package-locked records.
    void Held(WriterIntent.PackageLock held)
    {
        if (held.Owner != Thread.CurrentThread || !string.Equals(held.Root, root, StringComparison.OrdinalIgnoreCase))
        { throw new InvalidOperationException("package-lock-not-held"); }
    }
}
