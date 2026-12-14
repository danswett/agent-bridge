using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// U4 N3c of #6367 (no-restart-update-architecture.md section 5 step 7): recovery's actions on this machine's processes,
// each true only once its effect is proven, so UpdateReconciler.ContinueRecovery journals it and moves on (and retries
// it otherwise). The failed pair is every launcher and host still running from the failed slot, and the root alias that
// started each launcher, each ended by pid and exact start (root alias, then launchers, then hosts, so none restarts
// another); proven when none is left and none is in doubt. The previous pair is started through the root alias, which
// resolves the rolled-back pointer (or legacy current), never while a root alias may already run (a retry starts no
// second one). Under the stop marker's lock: only this switch's own marker is cleared and the root alias is started while
// the lock is held; a person's Stop is honoured (nothing is started, and the step is done); without the lock nothing is
// started. A failure is accounted once per generation in switch-failures.json, written durably; a damaged journal is kept
// aside and the new one says its history was lost, so activation can be held rather than forget. No caller yet.
public sealed class ObserverRecovery(string root, string profileFolder, string profile, InstallProcesses install,
    Func<int, long, bool>? end = null, Action<ProcessStartInfo>? start = null, Func<int, long, bool>? alive = null)
{
    public const string FailuresFile = "switch-failures.json";
    public sealed record Failure(string Release, long Generation, DateTimeOffset At);
    // HistoryLost: an earlier journal was damaged, so failures before these are unknown.
    public sealed record Journal(bool HistoryLost, List<Failure> Failures);
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public Action<string> Log { get; init; } = _ => { };

    public UpdateReconciler.RecoveryActions Actions => new(StopFailedPair, StartPreviousPair, Account);

    bool StopFailedPair(UpdateTransaction.Record record)
    {
        if (install.In(record.Next.Slot.RelativePath) is not { } running) { return false; }
        var launchers = running.Where(IsLauncher).ToList();
        var aliases = launchers.Select(l => install.RootAliasAbove(l.Id)).OfType<PeerProcess>().DistinctBy(a => a.Id).ToList();
        foreach (var p in aliases.Concat(launchers).Concat(running.Where(p => !IsLauncher(p))))
        {
            (end ?? End)(p.Id, p.StartedAt!.Value.UtcTicks);
        }
        return install.In(record.Next.Slot.RelativePath) is [] && !aliases.Any(a => (alive ?? WriterIntent.Alive)(a.Id, a.StartedAt!.Value.UtcTicks));
    }

    static bool IsLauncher(PeerProcess p) => Path.GetFileNameWithoutExtension(p.Image) == "agent-bridge-hostw";

    bool StartPreviousPair(UpdateTransaction.Record record)
    {
        var previous = record.Previous?.Slot.RelativePath ?? "current";
        if (install.PairIn(previous) is not null) { return true; }
        if (install.RootAliasMayRun()) { return false; }
        using var held = HostLauncherContract.LockStopMarker(profileFolder, TimeSpan.FromSeconds(2));
        if (held is null) { return false; }
        var marker = Path.Combine(profileFolder, HostLauncherContract.StopMarker);
        if (File.Exists(marker))
        {
            if (File.ReadAllText(marker) != LegacySwitch.MarkerText(record.Generation))
            {
                Log("switch recovery: the host was stopped by a person; the previous pair is not started");
                return true;
            }
            File.Delete(marker);
        }
        (start ?? ObserverHosts.Start)(ObserverHosts.RootAliasStart(root, profile, forSwitch: false)); // started while the lock is held
        return false;
    }

    void Account(UpdateTransaction.Record record)
    {
        var path = Path.Combine(root, FailuresFile);
        Journal journal;
        try { journal = File.Exists(path) ? JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(path)) ?? throw new JsonException("empty") : new(false, []); }
        catch (JsonException)
        {
            // Kept aside, never lost; the new journal says history before it is unknown.
            File.Move(path, Path.Combine(root, $"switch-failures.damaged-{Time.GetUtcNow().UtcTicks}.json"));
            journal = new(true, []);
        }
        if (journal.Failures is null) { journal = journal with { Failures = [] }; }
        if (journal.Failures.Any(f => f.Generation == record.Generation)) { return; }
        journal.Failures.Add(new(record.Release, record.Generation, Time.GetUtcNow()));
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(JsonSerializer.SerializeToUtf8Bytes(journal));
                file.Flush(flushToDisk: true);
            }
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