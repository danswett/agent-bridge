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
}
