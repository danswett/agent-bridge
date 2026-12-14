using System.Text.Json;

namespace AgentBridge.App.Core;

// U4 N2a of #6367 (no-restart-update-architecture.md section 5 steps 1 and 3-7): the root observer's loop. Each look
// reads the durable records and takes the one act they call for: a recovery already begun is carried on (a relaunched
// observer resumes it from the journal), terminal failed recovery is left as it is, and anything else is reconciled
// under the package lock (an unpublished switch whose owner died or expired is aborted), where a published switch still
// pending health is completed (SwitchCompletion: exit, health gate, then commit or recovery). The observer process holds
// the singleton (UpdateObserver.Take) around it; the adapters say how this machine's processes are asked, found and
// stopped. No caller yet.
public sealed class UpdateObserverLoop(string root, string profileFolder, TimeProvider time, Action<string> log)
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan LockWait { get; init; } = TimeSpan.FromSeconds(2);
    // How often a switch in progress looks at its pairs and health files.
    public TimeSpan SwitchPoll { get; init; } = TimeSpan.FromMilliseconds(250);
    // Recovery's share of the update deadline (rollback, shutdown, reap and the watchdog's relaunch); U5 measures it.
    public TimeSpan RollbackReserve { get; init; } = TimeSpan.FromSeconds(20);
    // Called after each look's first read of the transaction, before the lock (diagnostics and tests).
    public Action? Looked { get; init; }
    // This observer, by pid and exact start: it acknowledges each record a committer publishes, before that committer may
    // move the pointer (UpdateAcknowledgment). None acknowledges nothing.
    public UpdateObserver.Identity? Self { get; init; }
    // Whether a requested helper provably runs (positive proof: same pid and exact start), before it is admitted.
    public Func<int, long, bool> HelperProvenRunning { get; init; } = UpdateObserver.Running;
    // Whether the old host restored normal writes and safe effects for this aborted switch (the abort handoff's
    // acknowledgment, section 5): then the abort is completed (UpdateReconciler.CompleteAbort) and the next update may
    // come. Unset, none is, and the abort stands.
    public Func<BaselineHandoff.Record, bool> AbortAcknowledged { get; init; } = _ => false;
    // The halt gate for a requested release (AdmissionGates.Halt): null admits; otherwise why not. Unset refuses everything.
    public Func<string, string?> Halt { get; init; } = _ => "halt-policy-unavailable";
    // The trigger's eligibility (AdmissionGates.Window): null admits. Unset, only an explicit trigger is.
    public Func<string, string?> Trigger { get; init; } = trigger => trigger == UpdateRequest.Explicit ? null : "install-window-unknown";

    // HostsFor: how one switch's processes are asked, found and started (ObserverHosts); Alive: whether that exact
    // process may still run (unreadable is running); LauncherPassesSwitch: the recorded old launcher is a slot hostw the
    // root alias started, so it passes 75 up as Switch; HelperRunning: whether the registered committer helper still runs.
    public sealed record Adapters(Func<UpdateTransaction.Record, SwitchCompletion.Hosts> HostsFor, Func<int, long, bool> Alive,
        UpdateReconciler.RecoveryActions Recovery, Func<UpdateTransaction.Pair, bool> LauncherPassesSwitch, Func<int, long, bool> HelperRunning);

    // Whether this record's own committer still holds custody: its handoff, alive (exact start) and inside its writer deadline.
    bool OwnerWaiting(UpdateTransaction.Record record, Func<int, long, bool> running)
    {
        try
        {
            return new BaselineHandoff(root, time).Read() is { Phase: BaselineHandoff.Phase.Handoff } handoff
                && handoff.Transaction == record.Transaction && handoff.Generation == record.Generation
                && time.GetUtcNow() < handoff.WriterDeadline && running(handoff.HelperPid, handoff.HelperStarted);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { return false; }
    }

    public async Task RunAsync(Adapters adapters, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var did = await StepAsync(adapters, ct);
            if (did is not ("idle" or "owner-live")) { log($"update observer: {did}"); }
            await Task.Delay(Poll, time, ct);
        }
    }

    // One look: what it found or did.
    public async Task<string> StepAsync(Adapters adapters, CancellationToken ct)
    {
        UpdateTransaction.Record? transaction;
        try { transaction = new UpdateTransaction(root, time).Read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { return "unreadable"; }
        Looked?.Invoke();
        var completion = new SwitchCompletion(root, profileFolder, time, log) { Poll = SwitchPoll, LockWait = LockWait };
        switch (transaction?.Phase)
        {
            case UpdateTransaction.Phase.Recovering:
                return await completion.ResumeRecoveryAsync(transaction, RollbackReserve, adapters.HostsFor(transaction), adapters.Recovery, ct);
            case UpdateTransaction.Phase.FailedRecovery:
                return "failed-recovery";
        }
        // A record published but its pointer not yet moved: its committer holds the lock and waits for this observer to say
        // it observes it, which it does without the lock.
        if (transaction is { Phase: UpdateTransaction.Phase.PendingHealth } pending && Self is { } self)
        {
            long? pointer;
            try { pointer = new SlotPointer(root).Generation(); }
            catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { pointer = pending.Generation; }
            var acks = new UpdateAcknowledgment(root, time);
            if (pointer != pending.Generation && !acks.Acknowledged(pending, self))
            {
                // One that cannot be written just now (the committer reading it) is tried again shortly; still failing, this
                // look ends without waiting on the lock the committer holds, so the next one comes inside its writer budget.
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        acks.Acknowledge(pending, self);
                        log($"update observer: acknowledged generation {pending.Generation}");
                        break;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        if (attempt >= 3)
                        {
                            log($"update observer: not acknowledged yet: {e.Message}");
                            // Only a live owner inside its writer deadline is waiting on it; a dead or expired one is
                            // reconciliation's (an abort), which this look goes on to.
                            if (OwnerWaiting(pending, adapters.HelperRunning)) { return "ack-pending"; }
                            break;
                        }
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(50), time, ct);
                }
            }
        }
        string found;
        UpdateTransaction.Record? published = null;
        try
        {
            using var held = new WriterIntent(root, time).Recover(LockWait, adapters.Alive);
            if (held is null) { return "lock-held"; }
            found = new UpdateReconciler(root, time, adapters.HelperRunning).Reconcile(held);
            if (found == "aborted")
            {
                BaselineHandoff.Record? aborting;
                try { aborting = new BaselineHandoff(root, time).Read(); }
                catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { return "unreadable"; }
                if (aborting is { Phase: BaselineHandoff.Phase.Aborting } && AbortAcknowledged(aborting))
                {
                    var done = new UpdateReconciler(root, time, adapters.HelperRunning)
                        .CompleteAbort(held, new(aborting.Transaction, aborting.Generation), adapters.Alive);
                    return $"abort-{done}";
                }
            }
            // A committed switch whose handoff could not be cleared at its commit: cleared now, so it never blocks the next
            // update (its intent follows on the next look, once nothing of the handoff stands).
            if (found == "pointer-changed" && new BaselineHandoff(root, time).ClearCommitted(held) is null)
            {
                log("update observer: a committed switch's leftover baseline handoff was cleared");
                return "handoff-cleared";
            }
            if (found == "idle")
            {
                // An admitted helper that has not handed off yet: while it runs it has its turn (a request waits); once it
                // has provably ended, its intent goes (no-handoff reconciliation), so the next helper can be admitted.
                var intents = new WriterIntent(root, time);
                WriterIntent.Record? admitted;
                try { admitted = intents.Read(); }
                catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { return "unreadable"; }
                if (admitted is not null) { return intents.Clear(held, admitted, adapters.Alive) is null ? "intent-cleared" : "helper-admitted"; }
                // Nothing in flight: a requester's helper may be admitted, its intent registered under this same hold
                // (UpdateRequest). The request is consumed either way.
                if (new UpdateRequest(root).Take() is { } request)
                {
                    found = UpdateRequest.Admit(root, held, request, HelperProvenRunning, Halt, Trigger, time) is { } refused ? $"request-refused: {refused}" : "admitted";
                }
            }
            // The switch completed is the one reconciliation judged, read under the same hold, never the earlier look.
            if (found == "published")
            {
                try { published = new UpdateTransaction(root, time).Read(); }
                catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException) { return "unreadable"; }
            }
        }
        // Quarantined for this process (its helper may still run): only a relaunched observer may prove otherwise.
        catch (InvalidOperationException e) when (e.Message == "package-lock-abandoned") { return "lock-abandoned"; }
        if (published is not { Phase: UpdateTransaction.Phase.PendingHealth }) { return found; }
        return await completion.RunAsync(published, adapters.LauncherPassesSwitch(published.OldPair), published.UpdateDeadline - RollbackReserve,
            RollbackReserve, adapters.HostsFor(published), adapters.Recovery, ct);
    }
}
