namespace AgentBridge.App.Core;

// U4a of #6367 (no-restart-update-architecture.md section 5 steps 3-4, "Exit" and "Re-resolve"): after the committer has
// published the pointer, the recorded old pair leaves so the new slot's starts. A slot layout asks the old host for
// host.restart (75): its departure recorded and RestoreRecorder checkpointed, it exits, its stable-entry hostw passes 75 up
// as Switch (76) and the root alias starts the active slot's pair once. The first switch from the legacy layout (no previous
// slot) must not use 75, which the legacy launcher would answer by starting the old host again: LegacySwitch's stop marker
// instead. Either way the switch waits for both of the recorded pair to end, by the transaction's own deadline, never
// renewing it; past it the reconciler's recovery takes over. No caller yet.
public sealed class SwitchExit(string profileFolder, TimeProvider time, Action<string> log)
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(250);

    // Whether the old pair has ended by the deadline (and, for a legacy first switch, the root alias was started).
    // alive(pid, startTicks) says whether that exact process still runs; askRestart sends the old host host.restart.
    public async Task<bool> RunAsync(UpdateTransaction.Record record, Func<CancellationToken, Task> askRestart, Func<int, long, bool> alive,
        Action startRootAlias, CancellationToken ct = default)
    {
        if (record.Phase != UpdateTransaction.Phase.PendingHealth) { throw new InvalidOperationException("switch-exit-needs-pending-health"); }
        var pair = record.OldPair;
        bool Running() => alive(pair.HostPid, pair.HostStarted) || alive(pair.LauncherPid, pair.LauncherStarted);
        if (record.Previous is null)
        {
            return await new LegacySwitch(profileFolder, time, log) { Poll = Poll }
                .RunAsync(record.Generation, askRestart, Running, startRootAlias, record.UpdateDeadline, ct);
        }
        var left = record.UpdateDeadline - time.GetUtcNow();
        try { await askRestart(ct).WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, time, ct); }
        // A host already going, or gone, still has to end; whether the pair ended is what counts.
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { log($"switch exit: the old host was not asked to restart ({e.GetType().Name}); waiting for it to end"); }
        while (Running())
        {
            if (time.GetUtcNow() >= record.UpdateDeadline) { log("switch exit: the old host or launcher has not ended by the deadline; recovery takes over"); return false; }
            await Task.Delay(Poll, time, ct);
        }
        return true;
    }
}
