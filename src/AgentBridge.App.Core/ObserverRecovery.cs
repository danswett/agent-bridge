using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// U4 N3c of #6367 (no-restart-update-architecture.md section 5 step 7): recovery's actions on this machine's processes,
// each true only once its effect is proven, so UpdateReconciler.ContinueRecovery journals it and moves on (and retries
// it otherwise). The failed pair is every launcher and host still running from the failed slot, each ended by pid and
// exact start (launchers first, so none restarts its host); proven when none is left and none is in doubt. The previous
// pair is started through the root alias, which resolves the rolled-back pointer (or legacy current), never while a root
// alias may already run (a retry starts no second one), after clearing this switch's own stop marker (a person's Stop
// stays); proven when that pair runs. A failure is accounted once per generation in switch-failures.json. No caller yet.
public sealed class ObserverRecovery(string root, string profileFolder, string profile, InstallProcesses install,
    Func<int, long, bool>? end = null, Action<ProcessStartInfo>? start = null)
{
    public const string FailuresFile = "switch-failures.json";
    public sealed record Failure(string Release, long Generation, DateTimeOffset At);
    public TimeProvider Time { get; init; } = TimeProvider.System;

    public UpdateReconciler.RecoveryActions Actions => new(StopFailedPair, StartPreviousPair, Account);

    bool StopFailedPair(UpdateTransaction.Record record)
    {
        if (install.In(record.Next.Slot.RelativePath) is not { } running) { return false; }
        foreach (var p in running.OrderBy(p => Path.GetFileNameWithoutExtension(p.Image) == "agent-bridge-hostw" ? 0 : 1))
        {
            (end ?? End)(p.Id, p.StartedAt!.Value.UtcTicks);
        }
        return install.In(record.Next.Slot.RelativePath) is [];
    }

    bool StartPreviousPair(UpdateTransaction.Record record)
    {
        var previous = record.Previous?.Slot.RelativePath ?? "current";
        if (install.PairIn(previous) is not null) { return true; }
        if (install.RootAliasMayRun()) { return false; }
        ClearOwnMarker(record.Generation);
        (start ?? ObserverHosts.Start)(ObserverHosts.RootAliasStart(root, profile, forSwitch: false));
        return false;
    }

    void ClearOwnMarker(long generation)
    {
        using var held = HostLauncherContract.LockStopMarker(profileFolder, TimeSpan.FromSeconds(2));
        if (held is null) { return; }
        var marker = Path.Combine(profileFolder, HostLauncherContract.StopMarker);
        if (File.Exists(marker) && File.ReadAllText(marker) == LegacySwitch.MarkerText(generation)) { File.Delete(marker); }
    }

    void Account(UpdateTransaction.Record record)
    {
        var path = Path.Combine(root, FailuresFile);
        List<Failure> failures;
        try { failures = File.Exists(path) ? JsonSerializer.Deserialize<List<Failure>>(File.ReadAllBytes(path)) ?? [] : []; }
        catch (JsonException)
        {
            // Kept aside, never lost: accounting goes on in a fresh journal.
            File.Move(path, Path.Combine(root, $"switch-failures.damaged-{Time.GetUtcNow().UtcTicks}.json"));
            failures = [];
        }
        if (failures.Any(f => f.Generation == record.Generation)) { return; }
        failures.Add(new(record.Release, record.Generation, Time.GetUtcNow()));
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(staging, JsonSerializer.SerializeToUtf8Bytes(failures));
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    // Ends that exact process; true once it has (or another process now has its id).
    static bool End(int pid, long started)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.StartTime.ToUniversalTime().Ticks != started) { return true; }
            process.Kill(entireProcessTree: false);
            return process.WaitForExit(TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException) { return true; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
    }
}
