using AgentBridge.Local;

namespace AgentBridge.App.Core;

// U4c of #6367 (no-restart-update-architecture.md section 5 steps 3-7): the observer's part after the committer has
// published the pointer, while the transaction is pending health. The old pair leaves (SwitchExit), the new host's health
// result is judged against the old host's baseline (SwitchHealth), and the switch either commits (the transaction is
// cleared) or is recovered (UpdateReconciler). The health cutoff is the transaction's own update deadline less the rollback
// reserve, so recovery always keeps its share; the exit cutoff is never later. Evidence of failure starts recovery at
// once: a failed verdict, an old pair that did not leave by its cutoff, or a new pair that ended or was replaced before
// passing or before its pass was committed (both of it are re-proven alive under the lock that clears the transaction).
// Without evidence, recovery starts at the cutoff. A result for another switch or host is ignored. Everything acts only
// on this switch's own transaction: a newer one (another generation) wins, untouched. A commit or a finished recovery
// closes the switch: the baseline handoff, the transaction record and, once its helper exited, the writer intent (#7824).
// No caller yet. Not yet here (U5): recovery clears its transaction once its steps are done, before any rollback health
// gate.
public sealed class SwitchCompletion(string root, string profileFolder, TimeProvider time, Action<string> log)
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan LockWait { get; init; } = TimeSpan.FromSeconds(2);

    // AskRestart asks the old host for host.restart; Alive(pid, startTicks) says whether that exact process runs;
    // StartRootAlias starts the root alias (a legacy first switch); NewPair names the new slot's host and launcher once
    // both run (pids and starts, as the caller verified from their images), else null.
    public sealed record Hosts(Func<CancellationToken, Task> AskRestart, Func<int, long, bool> Alive, Action StartRootAlias,
        Func<UpdateTransaction.Pair?> NewPair);

    // committed, recovered, failed-recovery, or why it stopped with the transaction left for the next observer
    // (lock-held, lock-abandoned, or the reconciler's or transaction's own reason).
    public async Task<string> RunAsync(UpdateTransaction.Record record, bool launcherPassesSwitch, DateTimeOffset exitBy,
        TimeSpan rollbackReserve, Hosts hosts, UpdateReconciler.RecoveryActions recovery, CancellationToken ct = default)
    {
        if (record.Phase != UpdateTransaction.Phase.PendingHealth) { throw new InvalidOperationException("switch-completion-needs-pending-health"); }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(rollbackReserve, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rollbackReserve, WriterIntent.UpdateBudget);
        var cutoff = record.UpdateDeadline - rollbackReserve;
        // Fenced before any effect (a stop marker, an ask, a root alias start): the durable transaction must still be this
        // record, pending health. Once it is, nothing else can replace it while this observer holds the singleton: a new
        // commit is refused while it is pending, and only an observer clears it.
        string fence;
        while ((fence = Locked(hosts, held => Ours(new UpdateTransaction(root, time), record, pendingHealth: true) ?? "ours")) == "lock-held"
            && time.GetUtcNow() < cutoff)
        {
            await Task.Delay(Poll, time, ct);
        }
        // Held past the cutoff: no exit any more, but recovery keeps its reserve (and takes the lock until the deadline).
        if (fence == "lock-held") { return await RecoverAsync(record, rollbackReserve, Expired, hosts, recovery, ct); }
        if (fence != "ours") { return fence; }
        var exitCutoff = exitBy < cutoff ? exitBy : cutoff;
        // Started (or woken) past its health cutoff: nothing was observed, so nothing is evidence (#7824).
        if (time.GetUtcNow() >= cutoff) { return await RecoverAsync(record, rollbackReserve, Expired, hosts, recovery, ct); }
        // An old pair already gone left for this switch before (an observer relaunched after the exit): nothing is asked
        // again. A legacy switch's start is finished if its observer ended between the pair leaving and that start (its own
        // stop marker still stands); otherwise the root alias is never started a second time.
        var gone = !hosts.Alive(record.OldPair.HostPid, record.OldPair.HostStarted) && !hosts.Alive(record.OldPair.LauncherPid, record.OldPair.LauncherStarted);
        if (gone && !launcherPassesSwitch)
        {
            // Not finished while its own marker stands (its lock held, say): tried again until the exit cutoff, then
            // recovered; never taken to the health gate with the root alias unstarted.
            var legacy = new LegacySwitch(profileFolder, time, log);
            while (!legacy.FinishStart(record.Generation, hosts.StartRootAlias, exitCutoff, ct) && legacy.Stands(record.Generation))
            {
                if (time.GetUtcNow() >= exitCutoff) { return await RecoverAsync(record, rollbackReserve, "the legacy start was not finished by its cutoff", hosts, recovery, ct); }
                await Task.Delay(Poll, time, ct);
            }
        }
        var exited = gone || await new SwitchExit(profileFolder, time, log) { Poll = Poll }
            .RunAsync(record, launcherPassesSwitch, exitCutoff, hosts.AskRestart, hosts.Alive, hosts.StartRootAlias, ct);
        var (failed, passed) = exited ? await HealthAsync(record, cutoff, hosts, ct) : ("the old pair did not leave by its cutoff", null);
        while (failed is null)
        {
            // Inside the lock as well: a pass is only this switch's while the cutoff has not passed and the pair that
            // passed still runs, both of it.
            // The cutoff again after the pair's probes, which take time too: the clear is the decision.
            var committed = Locked(hosts, held => time.GetUtcNow() >= cutoff ? "past-cutoff"
                : !Serving(hosts, passed!) ? "candidate-gone"
                : time.GetUtcNow() >= cutoff ? "past-cutoff"
                : Closed(new UpdateReconciler(root, time).Close(held, record, hosts.Alive), "committed"));
            if (committed is "lock-held" or "handoff-held" && time.GetUtcNow() < cutoff) { await Task.Delay(Poll, time, ct); continue; }
            if (committed == "candidate-gone") { failed = "the new pair ended or was replaced before its pass was committed"; break; }
            // Recovery began meanwhile (another observer, past the cutoff): it is finished below, never undone.
            if (committed is "lock-held" or "handoff-held" or "past-cutoff" or "transaction-changed") { failed = Expired; break; }
            return committed;
        }
        log($"switch completion: {failed}; recovering");
        return await RecoverAsync(record, rollbackReserve, failed, hosts, recovery, ct);
    }

    const string Expired = "no passing health result by the cutoff";

    // A relaunched observer carries on a recovery already begun for this record (section 5 step 7): the same steps, from
    // the journal, under the lock. recovered, failed-recovery, or why it stopped.
    public Task<string> ResumeRecoveryAsync(UpdateTransaction.Record record, TimeSpan rollbackReserve, Hosts hosts,
        UpdateReconciler.RecoveryActions recovery, CancellationToken ct = default)
    {
        if (record.Phase != UpdateTransaction.Phase.Recovering) { throw new InvalidOperationException("resume-needs-recovering"); }
        return RecoverAsync(record, rollbackReserve, "recovery resumed", hosts, recovery, ct);
    }

    // A switch closed (its handoff, record and, once its helper exited, writer intent cleared) is the success named.
    static string Closed(string outcome, string success) => outcome is "cleared" or "cleared-intent-held" ? success : outcome;

    static bool Serving(Hosts hosts, UpdateTransaction.Pair pair) => hosts.NewPair() == pair
        && hosts.Alive(pair.HostPid, pair.HostStarted) && hosts.Alive(pair.LauncherPid, pair.LauncherStarted);

    // The pair that passed; otherwise why the switch failed (or "no passing health result by the cutoff").
    async Task<(string? Failed, UpdateTransaction.Pair? Passed)> HealthAsync(UpdateTransaction.Record record, DateTimeOffset cutoff, Hosts hosts, CancellationToken ct)
    {
        UpdateTransaction.Pair? seen = null;
        while (time.GetUtcNow() < cutoff)
        {
            var pair = hosts.NewPair();
            if (pair is { } now)
            {
                // The root alias starts the new pair once: another pair is a replacement, so the first one ended.
                if (seen is { } first && first != now) { return ("the new pair was replaced before passing", null); }
                if (!hosts.Alive(now.HostPid, now.HostStarted) || !hosts.Alive(now.LauncherPid, now.LauncherStarted))
                { return ("the new pair ended before passing", null); }
                seen = now;
                SwitchHealthFiles.Result? result;
                SwitchHealthFiles.Baseline? baseline;
                try
                {
                    result = SwitchHealthFiles.Read<SwitchHealthFiles.Result>(root, SwitchHealthFiles.ResultFile);
                    baseline = result is null ? null : SwitchHealthFiles.Read<SwitchHealthFiles.Baseline>(root, SwitchHealthFiles.BaselineFile);
                }
                // Both are written whole (a rename), so a damaged one is never one still being written; one that cannot be
                // opened just now (a sharing violation) is looked at again.
                catch (InvalidDataException) { return ("a health file is damaged", null); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { result = null; baseline = null; }
                if (result is not null)
                {
                    if (baseline is null) { return ("no baseline for the health result", null); }
                    var (verdict, why) = SwitchHealth.Judge(record, now.HostPid, now.HostStarted, baseline, result, hosts.Alive);
                    if (verdict == SwitchHealth.Verdict.Pass) { return (null, now); }
                    if (verdict == SwitchHealth.Verdict.Failed) { return ($"health failed: {why}", null); }
                }
            }
            else if (seen is not null) { return ("the new pair ended before passing", null); }
            await Task.Delay(Poll, time, ct);
        }
        return (Expired, null);
    }

    async Task<string> RecoverAsync(UpdateTransaction.Record record, TimeSpan rollbackReserve, string failed, Hosts hosts,
        UpdateReconciler.RecoveryActions recovery, CancellationToken ct)
    {
        var reconciler = new UpdateReconciler(root, time);
        var evidence = failed == Expired ? null : new UpdateReconciler.CandidateFailure(record.Transaction, record.Generation);
        // Recovery's own deadline once begun: later than the update deadline when it began late (#7824).
        var deadline = record.UpdateDeadline;
        while (true)
        {
            var step = Locked(hosts, held =>
            {
                // Only this switch's own transaction: a newer one (or none) is never begun, continued or cleared from here.
                var transactions = new UpdateTransaction(root, time);
                if (Ours(transactions, record) is { } other) { return other; }
                var begun = reconciler.BeginRecovery(held, rollbackReserve, evidence);
                if (begun is not ("recovering" or "already-recovering")) { return begun; }
                if (Ours(transactions, record) is null && transactions.Read() is { } recovering)
                { deadline = UpdateTransaction.Deadline(recovering); }
                var state = reconciler.ContinueRecovery(held, recovery);
                if (state != "recovered") { return state; }
                // Still this switch's: the lock has been held since it was checked.
                return transactions.Read() is { } done ? Closed(reconciler.Close(held, done, hosts.Alive), "recovered") : "recovered";
            });
            // A step not yet proven is retried; ContinueRecovery itself ends in failed recovery past its deadline.
            if (step is not ("step-pending" or "rollback-publication-failed" or "lock-held")) { return step; }
            if (time.GetUtcNow() >= deadline && step == "lock-held") { return step; }
            await Task.Delay(Poll, time, ct);
        }
    }

    // Null when the durable transaction is this switch's (same id, generation and deadline, and still pending health when
    // asked); otherwise why not. One read.
    static string? Ours(UpdateTransaction transactions, UpdateTransaction.Record current, bool pendingHealth = false)
    {
        UpdateTransaction.Record? now;
        try { now = transactions.Read(); }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { return "unreadable"; }
        return now is null ? "idle"
            : now.Transaction != current.Transaction || now.Generation != current.Generation || now.UpdateDeadline != current.UpdateDeadline ? "superseded"
            : pendingHealth && now.Phase != UpdateTransaction.Phase.PendingHealth ? "not-pending-health"
            : null;
    }

    // Recovery's lock (section 5 step 7), for the commit too: an abandoned mutex is taken once its registered helper has
    // provably exited; one that cannot be proven stays quarantined for this process (lock-abandoned).
    string Locked(Hosts hosts, Func<WriterIntent.PackageLock, string> action)
    {
        WriterIntent.PackageLock? held;
        try { held = new WriterIntent(root, time).Recover(LockWait, hosts.Alive); }
        catch (InvalidOperationException e) when (e.Message == "package-lock-abandoned") { return "lock-abandoned"; }
        using (held) { return held is null ? "lock-held" : action(held); }
    }
}
