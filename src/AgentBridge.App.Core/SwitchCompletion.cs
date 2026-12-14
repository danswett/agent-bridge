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
// on this switch's own transaction: a newer one (another generation) wins, untouched. No caller yet. Not yet here (U5 and
// the registry-writer handoff): recovery clears its transaction once its steps are done, before any rollback health
// gate; it ends the switch's custody as a commit does (handoff, record, intent). A commit clears the switch's custody (U5): its baseline handoff while its record still stands, then the record, then
// the writer intent once its helper has provably ended (otherwise the observer's next look clears it); U4 queues no
// registrations, so none waits on the handoff.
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
        // An old pair already gone left for this switch before (an observer relaunched after the exit): nothing is asked
        // again. A legacy switch's start is finished if its observer ended between the pair leaving and that start (its own
        // stop marker still stands); otherwise the root alias is never started a second time.
        var gone = !hosts.Alive(record.OldPair.HostPid, record.OldPair.HostStarted) && !hosts.Alive(record.OldPair.LauncherPid, record.OldPair.LauncherStarted);
        if (gone && !launcherPassesSwitch)
        {
            new LegacySwitch(profileFolder, time, log).FinishStart(record.Generation, hosts.StartRootAlias, exitBy < cutoff ? exitBy : cutoff, ct);
        }
        var exited = gone || await new SwitchExit(profileFolder, time, log) { Poll = Poll }
            .RunAsync(record, launcherPassesSwitch, exitBy < cutoff ? exitBy : cutoff, hosts.AskRestart, hosts.Alive, hosts.StartRootAlias, ct);
        var (failed, passed) = exited ? await HealthAsync(record, cutoff, hosts, ct) : ("the old pair did not leave by its cutoff", null);
        while (failed is null)
        {
            // Inside the lock as well: a pass is only this switch's while the cutoff has not passed and the pair that
            // passed still runs, both of it.
            // The cutoff again after the pair's probes, which take time too: the clear is the decision.
            var committed = Locked(hosts, held => time.GetUtcNow() >= cutoff ? "past-cutoff"
                : !Serving(hosts, passed!) ? "candidate-gone"
                : time.GetUtcNow() >= cutoff ? "past-cutoff"
                : Commit(held, record, hosts.Alive) ?? "committed");
            if (committed == "lock-held" && time.GetUtcNow() < cutoff) { await Task.Delay(Poll, time, ct); continue; }
            if (committed == "candidate-gone") { failed = "the new pair ended or was replaced before its pass was committed"; break; }
            // Recovery began meanwhile (another observer, past the cutoff): it is finished below, never undone.
            if (committed is "lock-held" or "past-cutoff" or "transaction-changed") { failed = Expired; break; }
            return committed;
        }
        log($"switch completion: {failed}; recovering");
        return await RecoverAsync(record, rollbackReserve, failed, hosts, recovery, ct);
    }

    const string Expired = "no passing health result by the cutoff";

    // Under the lock: the record cleared is the commit; the handoff before it (it goes only while its record stands) and
    // the intent after it are its custody, kept (and said) when they cannot be cleared, never in the commit's way.
    string? Commit(WriterIntent.PackageLock held, UpdateTransaction.Record record, Func<int, long, bool> alive)
    {
        try
        {
            var handoffs = new BaselineHandoff(root, time);
            if (handoffs.Read() is { } handoff && handoff.Transaction == record.Transaction && handoff.Generation == record.Generation
                && handoffs.Clear(held, handoff) is { } kept) { log($"switch completion: its baseline handoff is kept: {kept}"); }
        }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        { log($"switch completion: its baseline handoff is kept: {e.Message}"); }
        if (new UpdateTransaction(root, time).Clear(held, record) is { } refused) { return refused; }
        ClearIntent(held, record, alive);
        return null;
    }

    // After its record: the intent goes once its helper has provably ended; otherwise the observer's next (idle) look.
    void ClearIntent(WriterIntent.PackageLock held, UpdateTransaction.Record record, Func<int, long, bool> alive)
    {
        try
        {
            var intents = new WriterIntent(root, time);
            if (intents.Read() is { } intent && intent.Transaction == record.Transaction && intent.Generation == record.Generation
                && intents.Clear(held, intent, alive) is { } kept) { log($"switch completion: its writer intent is kept: {kept}"); }
        }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        { log($"switch completion: its writer intent is kept: {e.Message}"); }
    }

    // Under the lock, once recovery is done: its handoff goes while its record stands (only the record can prove it is
    // this switch's), then the record, then the intent. A handoff that cannot go yet keeps the record (handoff-kept): the
    // next look resumes the recovery, its steps already journaled, and tries again; never a handoff no look can end.
    string Recovered(WriterIntent.PackageLock held, UpdateTransaction.Record record, Func<int, long, bool> alive)
    {
        try
        {
            var handoffs = new BaselineHandoff(root, time);
            if (handoffs.Read() is { } handoff && handoff.Transaction == record.Transaction && handoff.Generation == record.Generation
                && handoffs.Clear(held, handoff) is { } kept)
            { log($"switch recovery: its baseline handoff is kept: {kept}"); return "handoff-kept"; }
        }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        { log($"switch recovery: its baseline handoff is kept: {e.Message}"); return "handoff-kept"; }
        if (new UpdateTransaction(root, time).Clear(held, record) is { } refused) { return refused; }
        ClearIntent(held, record, alive);
        return "recovered";
    }

    // A relaunched observer carries on a recovery already begun for this record (section 5 step 7): the same steps, from
    // the journal, under the lock. recovered, failed-recovery, or why it stopped.
    public Task<string> ResumeRecoveryAsync(UpdateTransaction.Record record, TimeSpan rollbackReserve, Hosts hosts,
        UpdateReconciler.RecoveryActions recovery, CancellationToken ct = default)
    {
        if (record.Phase != UpdateTransaction.Phase.Recovering) { throw new InvalidOperationException("resume-needs-recovering"); }
        return RecoverAsync(record, rollbackReserve, "recovery resumed", hosts, recovery, ct);
    }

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
        while (true)
        {
            var step = Locked(hosts, held =>
            {
                // Only this switch's own transaction: a newer one (or none) is never begun, continued or cleared from here.
                var transactions = new UpdateTransaction(root, time);
                if (Ours(transactions, record) is { } other) { return other; }
                var begun = reconciler.BeginRecovery(held, rollbackReserve, evidence);
                if (begun is not ("recovering" or "already-recovering")) { return begun; }
                var state = reconciler.ContinueRecovery(held, recovery);
                if (state != "recovered") { return state; }
                // Still this switch's: the lock has been held since it was checked.
                return transactions.Read() is { } done ? Recovered(held, done, hosts.Alive) : "recovered";
            });
            // A step not yet proven is retried; ContinueRecovery itself ends in failed recovery past the update deadline.
            if (step is not ("step-pending" or "rollback-publication-failed" or "lock-held")) { return step; }
            if (time.GetUtcNow() >= record.UpdateDeadline && step == "lock-held") { return step; }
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
