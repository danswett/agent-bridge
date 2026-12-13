namespace AgentBridge.App.Core;

// U2 of #6636 (no-restart-update-architecture.md section 5 step 2, "Commit"): the core of the isolated one-transaction
// committer the root launcher image runs, so neither the UI nor a slot host ever holds the package lock while a
// transaction is pending. Only the helper the durable intent admitted locks, within its writer deadline. Under the
// lock it rechecks that intent and the old pointer, publishes the pending-health transaction record, needs the
// observer's acknowledgment of that exact record, and only then publishes the pointer at the transaction's generation:
// the single commit point. Without acknowledgment, past the update deadline or if the pointer cannot be published,
// the record moves to aborting and the old pointer stays authoritative. Baseline handoff and effect fencing come with
// their own slices. No caller yet.
public sealed class UpdateCommitter(string root, TimeProvider? time = null)
{
    public sealed record Request(int Pid, long Started, string Transaction, long Generation, long? OldGeneration,
        SlotPointer.Target Next, UpdateTransaction.Pair OldPair);

    readonly string root = Path.GetFullPath(root);
    readonly TimeProvider time = time ?? TimeProvider.System;

    // Null when committed; otherwise why not. Nothing is published before the record, and a published record that was
    // not committed is left aborting for the observer's abort handoff.
    public string? Commit(Request request, Func<UpdateTransaction.Record, bool> acknowledged)
    {
        var intents = new WriterIntent(root, time);
        if (intents.AdmitLock(request.Pid, request.Started, request.Transaction, request.Generation) is { } refused) { return refused; }
        var intent = intents.Read() ?? throw new InvalidOperationException("no-writer-intent");
        var wait = intent.WriterDeadline - time.GetUtcNow();
        if (wait <= TimeSpan.Zero) { return "writer-deadline-passed"; }
        using var held = intents.Lock(wait);
        if (held is null) { return "package-lock-timeout"; }
        if (intents.Read() != intent) { return "writer-intent-changed"; }
        if (time.GetUtcNow() >= intent.UpdateDeadline) { return "update-deadline-passed"; }

        var pointer = new SlotPointer(root);
        SlotPointer.Target? previous;
        using (var current = pointer.Read())
        {
            if (current?.Generation != request.OldGeneration) { return "pointer-changed"; }
            previous = current?.Target;
        }
        if (request.Generation <= (request.OldGeneration ?? 0)) { return "generation-not-newer"; }

        var transactions = new UpdateTransaction(root, time);
        var record = new UpdateTransaction.Record(request.Transaction, request.Generation, UpdateTransaction.Phase.PendingHealth,
            request.Next.Slot.Version, request.Next, previous, request.OldPair, intent.UpdateDeadline);
        if (transactions.Read() is not null) { return "transaction-pending"; }
        transactions.Publish(held, intent, record);

        string? Abort(string why)
        {
            transactions.Advance(held, record, record with { Phase = UpdateTransaction.Phase.Aborting });
            return why;
        }
        if (!acknowledged(record)) { return Abort("observer-not-acknowledged"); }
        if (time.GetUtcNow() >= intent.UpdateDeadline) { return Abort("update-deadline-passed"); }
        try { pointer.Publish(request.Next, generation: request.Generation); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The pointer moved only if it carries this generation; otherwise the old pointer still stands.
            return pointer.Generation() == request.Generation ? null : Abort("pointer-publication-failed");
        }
        return null;
    }
}
