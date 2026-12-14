namespace AgentBridge.App.Core;

// U4a of #6367 (no-restart-update-architecture.md section 5 steps 3-4, "Exit" and "Re-resolve"): after the committer has
// published the pointer, the recorded old pair leaves so the new slot's starts. A slot layout asks the old host for
// host.restart (75): its departure recorded and RestoreRecorder checkpointed, it exits, its stable-entry hostw passes 75 up
// as Switch (76) and the root alias starts the active slot's pair once. The first switch from the legacy layout (no previous
// slot) must not use 75, which the legacy launcher would answer by starting the old host again: LegacySwitch's stop marker
// instead, and so must any switch whose recorded launcher was not started by the root alias (a logon task not yet routed
// through it): only a launcher that passes 75 up may be asked for it. Either way the switch waits for both of the recorded
// pair to end by exitBy, an absolute cutoff the caller takes from its exit budget and never later than the transaction's own
// deadline, so recovery keeps its share; past it the reconciler's recovery takes over. No caller yet.
public sealed class SwitchExit(string profileFolder, TimeProvider time, Action<string> log)
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(250);

    // Whether the old pair has ended by the deadline (and, for a legacy first switch, the root alias was started).
    // alive(pid, startTicks) says whether that exact process still runs; askRestart sends the old host host.restart.
    // launcherPassesSwitch: the recorded launcher is a slot hostw the root alias started (it passes 75 up as Switch), as the
    // caller verified from its image and start; anything else leaves by the stop marker.
    public async Task<bool> RunAsync(UpdateTransaction.Record record, bool launcherPassesSwitch, DateTimeOffset exitBy, Func<CancellationToken, Task> askRestart,
        Func<int, long, bool> alive, Action startRootAlias, CancellationToken ct = default)
    {
        if (record.Phase != UpdateTransaction.Phase.PendingHealth) { throw new InvalidOperationException("switch-exit-needs-pending-health"); }
        var deadline = exitBy < record.UpdateDeadline ? exitBy : record.UpdateDeadline;
        var pair = record.OldPair;
        bool Running() => alive(pair.HostPid, pair.HostStarted) || alive(pair.LauncherPid, pair.LauncherStarted);
        // Past the cutoff the switch is recovery's, on either path: nothing is asked of the old host, no stop marker is
        // written, and nothing counts as its exit.
        if (time.GetUtcNow() >= deadline) { log("switch exit: past its cutoff before it began; recovery takes over"); return false; }
        if (record.Previous is null || !launcherPassesSwitch)
        {
            return await new LegacySwitch(profileFolder, time, log) { Poll = Poll }
                .RunAsync(record.Generation, askRestart, Running, startRootAlias, deadline, ct);
        }
        var left = deadline - time.GetUtcNow();
        try { await askRestart(ct).WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, time, ct); }
        // A host already going, or gone, still has to end; whether the pair ended is what counts.
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { log($"switch exit: the old host was not asked to restart ({e.GetType().Name}); waiting for it to end"); }
        while (Running())
        {
            if (time.GetUtcNow() >= deadline) { log("switch exit: the old host or launcher has not ended by the deadline; recovery takes over"); return false; }
            await Task.Delay(Poll, time, ct);
        }
        if (time.GetUtcNow() > deadline) { log("switch exit: the old pair ended only after the cutoff; recovery takes over"); return false; }
        return true;
    }
}
