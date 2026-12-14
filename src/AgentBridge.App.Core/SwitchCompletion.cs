using AgentBridge.Local;

namespace AgentBridge.App.Core;

// U4c of #6367 (no-restart-update-architecture.md section 5 steps 3-7): the observer's part after the committer has
// published the pointer, while the transaction is pending health. The old pair leaves (SwitchExit), the new host's health
// result is judged against the old host's baseline (SwitchHealth), and the switch either commits (the transaction is
// cleared) or is recovered (UpdateReconciler). The health cutoff is the transaction's own update deadline less the rollback
// reserve, so recovery always keeps its share; the exit cutoff is never later. Evidence of failure starts recovery at
// once: a failed verdict, an old pair that did not leave by its cutoff, or a new host that ended before passing. Without
// evidence, recovery starts at the cutoff. A result for another switch or host is ignored. No caller yet.
public sealed class SwitchCompletion(string root, string profileFolder, TimeProvider time, Action<string> log)
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan LockWait { get; init; } = TimeSpan.FromSeconds(2);

    // AskRestart asks the old host for host.restart; Alive(pid, startTicks) says whether that exact process runs;
    // StartRootAlias starts the root alias (a legacy first switch); NewHost names the new slot's host once it runs (its
    // pid and start, as the caller verified from its image), else null.
    public sealed record Hosts(Func<CancellationToken, Task> AskRestart, Func<int, long, bool> Alive, Action StartRootAlias,
        Func<(int Pid, long Started)?> NewHost);

    // committed, recovered, failed-recovery, or why it stopped with the transaction left for the next observer
    // (lock-held, lock-abandoned, or the reconciler's or transaction's own reason).
    public async Task<string> RunAsync(UpdateTransaction.Record record, bool launcherPassesSwitch, DateTimeOffset exitBy,
        TimeSpan rollbackReserve, Hosts hosts, UpdateReconciler.RecoveryActions recovery, CancellationToken ct = default)
    {
        if (record.Phase != UpdateTransaction.Phase.PendingHealth) { throw new InvalidOperationException("switch-completion-needs-pending-health"); }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(rollbackReserve, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rollbackReserve, WriterIntent.UpdateBudget);
        var cutoff = record.UpdateDeadline - rollbackReserve;
        var exited = await new SwitchExit(profileFolder, time, log) { Poll = Poll }
            .RunAsync(record, launcherPassesSwitch, exitBy < cutoff ? exitBy : cutoff, hosts.AskRestart, hosts.Alive, hosts.StartRootAlias, ct);
        var failed = exited ? await HealthAsync(record, cutoff, hosts, ct) : "the old pair did not leave by its cutoff";
        while (failed is null)
        {
            // Inside the lock as well: a pass is only this switch's while the cutoff has not passed.
            var committed = Locked(hosts, held => time.GetUtcNow() >= cutoff ? "past-cutoff" : new UpdateTransaction(root, time).Clear(held, record) ?? "committed");
            if (committed == "lock-held" && time.GetUtcNow() < cutoff) { await Task.Delay(Poll, time, ct); continue; }
            // Recovery began meanwhile (another observer, past the cutoff): it is finished below, never undone.
            if (committed is "lock-held" or "past-cutoff" or "transaction-changed") { failed = Expired; break; }
            return committed;
        }
        log($"switch completion: {failed}; recovering");
        return await RecoverAsync(record, rollbackReserve, failed, hosts, recovery, ct);
    }

    const string Expired = "no passing health result by the cutoff";

    // Null on a pass; otherwise why the switch failed (or "no passing health result by the cutoff").
    async Task<string?> HealthAsync(UpdateTransaction.Record record, DateTimeOffset cutoff, Hosts hosts, CancellationToken ct)
    {
        (int Pid, long Started)? seen = null;
        while (time.GetUtcNow() < cutoff)
        {
            var host = hosts.NewHost();
            if (host is { } now)
            {
                // The root alias starts the new pair once: another host is a replacement, so the first one ended.
                if (seen is { } first && first != now) { return "the new host was replaced before passing"; }
                seen = now;
                SwitchHealthFiles.Result? result;
                SwitchHealthFiles.Baseline? baseline;
                try
                {
                    result = SwitchHealthFiles.Read<SwitchHealthFiles.Result>(root, SwitchHealthFiles.ResultFile);
                    baseline = result is null ? null : SwitchHealthFiles.Read<SwitchHealthFiles.Baseline>(root, SwitchHealthFiles.BaselineFile);
                }
                // Both are written whole (a rename), so a damaged one is never one still being written.
                catch (InvalidDataException) { return "a health file is damaged"; }
                if (result is not null)
                {
                    if (baseline is null) { return "no baseline for the health result"; }
                    var (verdict, why) = SwitchHealth.Judge(record, now.Pid, now.Started, baseline, result, hosts.Alive);
                    if (verdict == SwitchHealth.Verdict.Pass) { return null; }
                    if (verdict == SwitchHealth.Verdict.Failed) { return $"health failed: {why}"; }
                }
            }
            else if (seen is { } gone && !hosts.Alive(gone.Pid, gone.Started)) { return "the new host ended before passing"; }
            await Task.Delay(Poll, time, ct);
        }
        return Expired;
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
                var begun = reconciler.BeginRecovery(held, rollbackReserve, evidence);
                if (begun is not ("recovering" or "already-recovering")) { return begun; }
                var state = reconciler.ContinueRecovery(held, recovery);
                if (state != "recovered") { return state; }
                var transactions = new UpdateTransaction(root, time);
                return transactions.Read() is { } done ? transactions.Clear(held, done) ?? "recovered" : "recovered";
            });
            // A step not yet proven is retried; ContinueRecovery itself ends in failed recovery past the update deadline.
            if (step is not ("step-pending" or "rollback-publication-failed" or "lock-held")) { return step; }
            if (time.GetUtcNow() >= record.UpdateDeadline && step == "lock-held") { return step; }
            await Task.Delay(Poll, time, ct);
        }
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
