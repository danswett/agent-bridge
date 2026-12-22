using AgentBridge.Local;

namespace AgentBridge.App.Core;

// U3 of #6636 (no-restart-update-architecture.md section 5 step 4, "First switch on a legacy machine"): the legacy launcher
// (HostSupervisor) starts the host again itself on host.restart (75), from its own folder, so the first switch must not
// rely on 75. Instead a stop marker naming the switch is written before the old host is asked to go; while it stands, the
// legacy launcher never starts the host again and ends with it. Only once the recorded legacy launcher and host have both
// ended does the switch clear its own marker and start the root alias, under the marker's lock and marked as a switch
// (HostLauncherContract.StableEntryVariable = "switch", which the root passes to its first slot launcher), so a Stop
// asked for after the clear is never taken for an earlier one and cleared. A marker already standing (a person's Stop,
// a recovery's) is never replaced, and one that replaced ours meanwhile stands: nothing starts. Nor does it for a pair that
// has not ended by the deadline (recovery's) or a cancelled switch; its stop stands. No caller yet.
public sealed class LegacySwitch(string profileFolder, TimeProvider time, Action<string> log)
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);
    string Marker => Path.Combine(profileFolder, HostLauncherContract.StopMarker);
    public static string MarkerText(long generation) => $"update-switch:{generation}";

    // Whether the root alias was started. askToExit asks the old host to go (its departure recorded first); legacyRunning
    // says whether the recorded legacy launcher or host still runs (pid and start time); startRootAlias creates the root
    // alias's process with StableEntryVariable "switch" before it returns.
    public async Task<bool> RunAsync(long generation, Func<CancellationToken, Task> askToExit, Func<bool> legacyRunning,
        Action startRootAlias, DateTimeOffset deadline, CancellationToken ct = default)
    {
        var ours = MarkerText(generation);
        using (var held = HostLauncherContract.LockStopMarker(profileFolder, LockWait))
        {
            if (held is null) { log("legacy switch not started: the stop marker's lock was held"); return false; }
            ct.ThrowIfCancellationRequested();
            // The lock's wait may have used the rest of the deadline: past it the switch is recovery's, so nothing is written.
            if (time.GetUtcNow() >= deadline) { log("legacy switch not started: past its deadline"); return false; }
            if (File.Exists(Marker)) { log("legacy switch not started: the host is already stopped"); return false; }
            File.WriteAllText(Marker, ours);
        }
        var left = deadline - time.GetUtcNow();
        try { await askToExit(ct).WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, time, ct); }
        // The old host may already be going, or gone; whether the pair ended is what counts, up to the deadline.
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { log($"legacy switch: the old host was not asked to exit ({e.GetType().Name}); waiting for it to end"); }
        while (legacyRunning())
        {
            if (time.GetUtcNow() >= deadline) { log("legacy switch: the legacy launcher or host has not ended by the deadline; its stop stands"); return false; }
            await Task.Delay(Poll, time, ct);
        }
        return FinishStart(generation, startRootAlias, deadline, ct);
    }

    // The start once the legacy pair has ended: under the stop marker's lock, this switch's own marker is cleared and the
    // root alias started while the lock is held. Its marker gone (already started, or a person's Start) or replaced (a
    // person's Stop) starts nothing, so it is never started twice. Also what a relaunched observer finishes (U5) when the
    // old pair left but its observer ended before this step.
    // Whether this switch's own stop marker still stands (its start not yet finished).
    public bool Stands(long generation)
    {
        try { return File.ReadAllText(Marker) == MarkerText(generation); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; } // there, not readable yet
    }

    public bool FinishStart(long generation, Action startRootAlias, DateTimeOffset deadline, CancellationToken ct = default)
    {
        using var held = HostLauncherContract.LockStopMarker(profileFolder, LockWait);
        if (held is null) { log("legacy switch: the stop marker's lock was held; its stop stands"); return false; }
        ct.ThrowIfCancellationRequested();
        // A pair that ended only after the deadline (between two looks, or during the lock's wait) is recovery's too.
        if (time.GetUtcNow() > deadline) { log("legacy switch: past its deadline before the root alias started; its stop stands"); return false; }
        if (!File.Exists(Marker) || File.ReadAllText(Marker) != MarkerText(generation)) { log("legacy switch: its own stop marker is not there; not starting the root alias"); return false; }
        File.Delete(Marker);
        startRootAlias(); // created while the lock is held
        return true;
    }
}
