namespace AgentBridge.App.Core;

// U2 of #6636 (no-restart-update-architecture.md section 5 step 2, "Commit"): the core of the isolated one-transaction
// committer the root launcher image runs, so neither the UI nor a slot host ever holds the package lock while a
// transaction is pending. Only the helper the durable intent admitted locks, within its writer deadline. Under the
// lock it rechecks that intent, its own live baseline handoff (same identity and deadlines, not aborting) and the old
// pointer that handoff recorded, publishes the pending-health transaction record with the handoff's old pair, needs the
// observer's acknowledgment of that exact record (naming the observer instance), and only then publishes the pointer at
// the transaction's generation: the single commit point. Immediately before that replacement, after the new slot is
// verified, both inherited deadlines and the acknowledging observer's exact identity are checked again. Without
// acknowledgment, past a deadline, with that observer gone or if the pointer cannot be published, the record moves to
// aborting and the old pointer stays authoritative; a publication whose outcome cannot be read is left pending for
// the observer to reconcile. The release's gates (U5: its halt, its lockout) are checked again under the lock before the
// record is published (refused, nothing is) and at the commit point (refused, the record moves to aborting: a halt
// published after registration takes the safe abort path). Effect fencing comes with its own slice.
public sealed class UpdateCommitter(string root, TimeProvider? time = null)
{
    public sealed record Request(int Pid, long Started, string Transaction, long Generation, long? OldGeneration,
        SlotPointer.Target Next);

    readonly string root = Path.GetFullPath(root);
    readonly TimeProvider time = time ?? TimeProvider.System;

    sealed class Refused(string why) : Exception(why);

    // Null when committed; otherwise why not. Nothing is published before the record, and a published record that was
    // not committed is left aborting for the observer's abort handoff. The acknowledgment returns the acknowledging
    // observer's identity, or null for none.
    public string? Commit(Request request, Func<UpdateTransaction.Record, UpdateObserver.Identity?> acknowledge,
        Func<int, long, bool>? running = null, Func<string?>? gates = null)
    {
        running ??= UpdateObserver.Running;
        gates ??= () => null;
        var intents = new WriterIntent(root, time);
        if (intents.AdmitLock(request.Pid, request.Started, request.Transaction, request.Generation) is { } refused) { return refused; }
        WriterIntent.Record? intent;
        try { intent = intents.Read(); }
        catch (Exception e) when (Unreadable(e)) { return "writer-intent-unreadable"; }
        if (intent is null) { return "no-writer-intent"; }
        var wait = intent.WriterDeadline - time.GetUtcNow();
        if (wait <= TimeSpan.Zero) { return "writer-deadline-passed"; }
        using var held = intents.Lock(wait);
        if (held is null) { return "package-lock-timeout"; }
        try { if (intents.Read() != intent) { return "writer-intent-changed"; } }
        catch (Exception e) when (Unreadable(e)) { return "writer-intent-unreadable"; }
        if (time.GetUtcNow() >= intent.UpdateDeadline) { return "update-deadline-passed"; }

        var pointer = new SlotPointer(root);
        SlotPointer.Target? previous;
        try
        {
            // The old slot is the rollback target: it must still verify.
            using var current = pointer.Read();
            if (current?.Generation != request.OldGeneration) { return "pointer-changed"; }
            previous = current?.Target;
        }
        catch (Exception e) when (Unreadable(e)) { return "old-slot-unreadable"; }
        if (request.Generation <= (request.OldGeneration ?? 0)) { return "generation-not-newer"; }

        // Only the matching live owner advances its unexpired handoff, never an aborting one.
        BaselineHandoff.Record? handoff;
        try { handoff = new BaselineHandoff(root, time).Read(); }
        catch (Exception e) when (Unreadable(e)) { return "handoff-unreadable"; }
        if (handoff is null) { return "no-handoff"; }
        if (handoff.Phase != BaselineHandoff.Phase.Handoff) { return "handoff-aborting"; }
        if (handoff.Transaction != request.Transaction || handoff.Generation != request.Generation
            || handoff.HelperPid != request.Pid || handoff.HelperStarted != request.Started
            || handoff.UpdateDeadline != intent.UpdateDeadline || handoff.WriterDeadline != intent.WriterDeadline)
        { return "handoff-mismatch"; }
        if (handoff.OldPointerGeneration != request.OldGeneration) { return "pointer-changed"; }

        var transactions = new UpdateTransaction(root, time);
        var record = new UpdateTransaction.Record(request.Transaction, request.Generation, UpdateTransaction.Phase.PendingHealth,
            request.Next.Slot.Version, request.Next, previous, handoff.OldPair, intent.UpdateDeadline);
        if (transactions.Read() is not null) { return "transaction-pending"; }
        if (Gate(gates) is { } closed) { return closed; }
        // Waiting for the lock, verifying the old slot and asking the gates spend the helper's budget too: an expired
        // handoff publishes nothing.
        if (time.GetUtcNow() >= intent.UpdateDeadline) { return "update-deadline-passed"; }
        if (time.GetUtcNow() >= intent.WriterDeadline) { return "writer-deadline-passed"; }
        transactions.Publish(held, intent, record);

        string? Abort(string why)
        {
            transactions.Advance(held, record, record with { Phase = UpdateTransaction.Phase.Aborting });
            return why;
        }
        UpdateObserver.Identity? observer;
        try { observer = acknowledge(record); }
        catch (Exception failed)
        {
            // The acknowledgment's failure stays the reported one; a failed abort travels with it.
            try { Abort("observer-acknowledgment-failed"); }
            catch (Exception aborting) { throw new AggregateException(failed, aborting); }
            throw;
        }
        if (observer is null) { return Abort("observer-not-acknowledged"); }
        void AtCommitPoint()
        {
            // The gates first: their reads take time, which the deadlines below are then checked after.
            if (Gate(gates) is { } closed) { throw new Refused(closed); }
            var now = time.GetUtcNow();
            if (now >= intent.UpdateDeadline) { throw new Refused("update-deadline-passed"); }
            if (now >= intent.WriterDeadline) { throw new Refused("writer-deadline-passed"); }
            bool alive;
            try { alive = running(observer.Pid, observer.Started); }
            catch (Exception e) when (e is not Refused) { throw new Refused("observer-unverifiable"); }
            if (!alive) { throw new Refused("observer-gone"); }
        }
        try { pointer.Publish(request.Next, AtCommitPoint, request.Generation); }
        catch (Refused why) { return Abort(why.Message); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The pointer moved only if it carries this generation; otherwise the old pointer still stands.
            long? published;
            try { published = pointer.Generation(); }
            catch (Exception unread) when (Unreadable(unread)) { return "commit-indeterminate"; }
            return published == request.Generation ? null : Abort("pointer-publication-failed");
        }
        return null;
    }

    // A gate that cannot be asked refuses.
    static string? Gate(Func<string?> gates)
    {
        try { return gates(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return $"gates-unavailable: {e.GetType().Name}"; }
    }

    static bool Unreadable(Exception e) =>
        e is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException;
}
