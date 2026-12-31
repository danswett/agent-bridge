using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// U4 N3c of #6367 (no-restart-update-architecture.md section 5 step 7): recovery's actions on this machine's processes,
// each true only once its effect is proven, so UpdateReconciler.ContinueRecovery journals it and moves on (and retries
// it otherwise). The failed pair is every launcher and host still running from the failed slot, and the root alias that
// started each launcher, each ended by pid and exact start: the root aliases first, and the launchers and hosts only once
// those are proven gone (so none restarts another, and an alias still running is tried again, not orphaned); the ones
// identified are kept (switch-failed-pair.json), so one whose launcher has gone is still ended; proven when none of them
// is left and nothing else runs from the slot. Helpers running the failed slot's image (an agent's MCP server) are left
// running: the slot stays theirs until they end (its lease and reclaim are a later slice). The previous pair is started through the root alias, which resolves the rolled-back
// pointer (or legacy current), never while a root alias may already run (a retry starts no second one). Under the stop
// marker's lock: only this switch's own marker is cleared, and the root alias is started while the lock is held, as a
// switch's (its first launcher leaves a Stop standing, even one written after it started); a person's Stop is honoured:
// nothing is started and the step stays undone, so recovery ends in terminal failed recovery with its transaction kept;
// without the lock nothing is started. A failure is accounted once per generation in switch-failures.json, written
// durably; a damaged, incomplete or missing journal beside damaged evidence says its history was lost (the damaged bytes
// are kept), so activation can be held rather than forget. No caller yet.
public sealed class ObserverRecovery(string root, string profileFolder, string profile, InstallProcesses install,
    Func<int, long, bool>? end = null, Action<ProcessStartInfo>? start = null, Func<int, long, bool>? alive = null)
{
    public const string FailuresFile = "switch-failures.json";
    public sealed record Failure(string Release, long Generation, DateTimeOffset At);
    // HistoryLost: an earlier journal was damaged, so failures before these are unknown.
    public sealed record Journal(bool HistoryLost, List<Failure> Failures);
    // Every member present, and once: one missing (HistoryLost too) or repeated is damage, never a healthy empty history.
    static readonly JsonSerializerOptions JournalJson = new() { AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true };
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public Action<string> Log { get; init; } = _ => { };
    // How a kept record is inspected (tests: one that fails). Only a record proven absent is absent; a failed inspection is not.
    internal Func<string, FileAttributes> Inspect { get; init; } = File.GetAttributes;
    bool Absent(string path)
    {
        try { Inspect(path); return false; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
    }

    public UpdateReconciler.RecoveryActions Actions => new(StopFailedPair, StartPreviousPair, Account);

    public const string FailedPairFile = "switch-failed-pair.json";
    // The failed pair's processes once identified, kept across retries and relaunches: one whose parent has gone since
    // (its launcher ended, it did not) can no longer be told by its ancestry, but is still ended by pid and exact start.
    public sealed record Process(int Id, long Started, string Kind);
    // EvidenceLost: a kept record for this generation was damaged, so a process it named may no longer be told: the stop
    // is then never proven (recovery ends terminal rather than leave one running).
    // Every member required: a record missing one is damaged, never one that clears a recorded loss.
    public sealed record FailedPair(long Generation, List<Process> Processes, bool EvidenceLost);

    bool StopFailedPair(UpdateTransaction.Record record)
    {
        var path = Path.Combine(root, FailedPairFile);
        FailedPair kept;
        // Held open by another process (a scanner, a backup): the stop stays pending, nothing is ended.
        try { kept = Kept(path, record.Generation); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"switch recovery: {FailedPairFile} could not be read: {e.Message}");
            return false;
        }
        var (known, lost) = (kept.Processes, kept.EvidenceLost);
        // Launches fenced before any census (#9651 IFXav): no launcher of the profile starts a host while a stop marker stands,
        // and one started in the moment before looks for it and stops, so no host the census misses goes on serving.
        if (!Fence(record)) { return false; }
        var running = install.In(record.Next.Slot.RelativePath);
        // A launcher whose parent cannot be told (its image, or a root alias's start, unknown) may sit under an alias still
        // running: the stop stays unproven and that launcher is not orphaned behind it.
        var above = (running ?? []).Where(IsLauncher).Select(l => install.RootAliasAbove(l)).ToList();
        // And the profile's root alias by its own record, one in flight (yet to start its launcher) too (#9651 IFXbI); one
        // that cannot be read leaves the stop unproven.
        var (aliasKnown, recorded) = Recorded(HostLauncherContract.RootAliasRecord, "alias");
        // Kept when it supervises the previous pair (one outliving the cutoff, #9661): ended, that launcher's next restart
        // would go to no alias and leave no host.
        var previous = record.Previous?.Slot.RelativePath ?? "current";
        if (recorded is { } held && (install.In(previous) ?? []).Where(IsLauncher)
            .Any(l => install.RootAliasAbove(l) is (true, { } a) && a.Id == held.Id && a.StartedAt?.UtcTicks == held.Started)) { recorded = null; }
        var doubt = !aliasKnown || above.Any(a => !a.Known);
        var found = (running ?? []).Select(p => new Process(p.Id, p.StartedAt!.Value.UtcTicks, IsLauncher(p) ? "launcher" : "host"))
            .Concat(above.Select(a => a.Alias).OfType<PeerProcess>().Select(a => new Process(a.Id, a.StartedAt!.Value.UtcTicks, "alias")))
            .Concat(recorded is { } r ? [r] : [])
            .Distinct().Where(p => !known.Contains(p)).ToList();
        try
        {
            if (found.Count > 0 || Absent(path))
            {
                known = [.. known, .. found];
                Write(path, new FailedPair(record.Generation, known, lost));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"switch recovery: {FailedPairFile} could not be written: {e.Message}");
            return false;
        }
        var live = (alive ?? WriterIntent.Alive);
        // Every stop is an effect of its own: none is begun past the transaction's deadline, and the real one waits no longer
        // than what is left of it, so recovery reaches its terminal state on time.
        TimeSpan Left() => UpdateTransaction.Deadline(record) - Time.GetUtcNow();
        var ending = end ?? ((pid, started) => End(pid, started, Left));
        bool Stop(Process p)
        {
            if (Left() <= TimeSpan.Zero) { return false; }
            ending(p.Id, p.Started);
            return true;
        }
        // Root aliases first, and the rest only once those are gone (none restarts another; an alias is tried again).
        var aliases = known.Where(p => p.Kind == "alias").ToList();
        foreach (var a in aliases) { if (!Stop(a)) { return false; } }
        if (doubt || aliases.Any(a => live(a.Id, a.Started))) { return false; }
        var launchers = known.Where(p => p.Kind == "launcher").ToList();
        // A census that cannot be read may hide a kept launcher's alias: no launcher is ended then, and the hosts only once
        // none of those runs (a host whose launcher has gone is still ended).
        if (running is not null) { foreach (var l in launchers) { if (!Stop(l)) { return false; } } }
        // A launcher still running could restart its host: the hosts wait until every one has gone.
        if (launchers.Any(l => live(l.Id, l.Started))) { return false; }
        foreach (var p in known.Where(p => p.Kind == "host")) { if (!Stop(p)) { return false; } }
        // Nor is the proof's census begun past it.
        if (Left() <= TimeSpan.Zero) { return false; }
        return !lost && !known.Any(p => live(p.Id, p.Started)) && install.In(record.Next.Slot.RelativePath) is [];
    }

    // This generation's kept processes. An earlier generation's record is stale (generations only grow); a later one's, like
    // a damaged one, is set aside under this generation's name and counts as lost evidence, as does none beside such a copy
    // (a crash between).
    FailedPair Kept(string path, long generation)
    {
        var aside = $"switch-failed-pair.damaged-g{generation}-";
        // A loss once set aside stays recorded, whatever the main record says.
        var lost = Directory.EnumerateFiles(root, aside + "*.json").Any();
        if (Absent(path)) { return new(generation, [], lost); }
        try
        {
            // A link is never followed (it may name a file outside the root): damaged, and the link itself set aside.
            if (Linked(path)) { throw new JsonException("linked"); }
            // Whole or damaged: every member, a generation, and every process named by pid, start and kind.
            if (JsonSerializer.Deserialize<FailedPair>(File.ReadAllBytes(path), JournalJson) is { Generation: > 0, Processes: { } processes } read
                && processes.All(p => p is { Id: > 0, Started: > 0, Kind: "alias" or "launcher" or "host" }))
            {
                return read.Generation == generation ? read with { EvidenceLost = read.EvidenceLost || lost }
                    : read.Generation < generation ? new(generation, [], lost)
                    : throw new JsonException("a later generation");
            }
        }
        catch (JsonException) { }
        File.Move(path, Path.Combine(root, $"{aside}{Time.GetUtcNow().UtcTicks}.json"));
        return new(generation, [], true);
    }

    static bool Linked(string path) => new FileInfo(path).LinkTarget is not null;

    // Stands this recovery's own stop marker, under its lock, unless one stands already (a person's, the switch's): that is
    // left as it is. StartPreviousPair clears only this recovery's own. False when it could not be had or written.
    bool Fence(UpdateTransaction.Record record)
    {
        var left = UpdateTransaction.Deadline(record) - Time.GetUtcNow();
        if (left <= TimeSpan.Zero) { return false; }
        try
        {
            using var held = HostLauncherContract.LockStopMarker(profileFolder, left < LockWait ? left : LockWait);
            if (held is null) { Log("switch recovery: the stop marker's lock was held; nothing is stopped yet"); return false; }
            // Had past the deadline (its timeout is looked at only on a failed try): no stop effect is begun then.
            if (Time.GetUtcNow() >= UpdateTransaction.Deadline(record)) { return false; }
            var marker = Path.Combine(profileFolder, HostLauncherContract.StopMarker);
            if (File.Exists(marker)) { return true; }
            // An unlocked stop (a person's MarkStopped) may land at any time: publish by a move that never overwrites it.
            var temp = Path.Combine(profileFolder, $"{HostLauncherContract.StopMarker}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temp, LegacySwitch.MarkerText(record.Generation));
                BeforeFencePublish?.Invoke();
                try { File.Move(temp, marker, overwrite: false); }
                catch (IOException) when (File.Exists(marker)) { }
            }
            finally { File.Delete(temp); }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"switch recovery: launches could not be fenced: {e.Message}");
            return false;
        }
    }

    // A process the profile records by pid and exact start (HostLauncherContract.LauncherRecord, RootAliasRecord): none when
    // there is no record; not Known when it cannot be read or is part-written, since it may name one.
    (bool Known, Process? Named) Recorded(string name, string kind)
    {
        try
        {
            using var file = new FileStream(Path.Combine(profileFolder, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return HostLauncherContract.TryParseLauncher(reader.ReadToEnd(), out var pid, out var started) && pid > 0
                ? (true, new Process(pid, started, kind)) : (false, null);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (true, null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, null); }
    }

    // Whether a launcher of the previous folder runs under no root alias (one whose alias died before that launcher held its
    // record or started a host: #9651 IHO-D), or might (the folder cannot be told). One under a live alias, another
    // profile's, holds nothing back.
    bool Orphaned(string previous) => install.In(previous) is not { } found
        || found.Where(IsLauncher).Any(l => install.RootAliasAbove(l) is not (true, not null));

    // Whether a host holds the profile (HostLauncherContract.HostLockFile), or might: its lock cannot be had for a moment.
    bool HostHoldsProfile()
    {
        try
        {
            using var _ = new FileStream(Path.Combine(profileFolder, HostLauncherContract.HostLockFile), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    static void Write<T>(string path, T value)
    {
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(JsonSerializer.SerializeToUtf8Bytes(value));
                file.Flush(flushToDisk: true);
            }
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    // As InstallProcesses names it: on Windows, file names in any case.
    static bool IsLauncher(PeerProcess p) => string.Equals(Path.GetFileNameWithoutExtension(p.Image), "agent-bridge-hostw",
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    bool StartPreviousPair(UpdateTransaction.Record record)
    {
        var previous = record.Previous?.Slot.RelativePath ?? "current";
        var live = alive ?? WriterIntent.Alive;
        // This profile's: the pair under its recorded launcher, and its recorded root alias (#9651 IFXbZ); another profile's
        // pair from the same folder is not its previous pair, nor does another's alias hold its start back. The update's own
        // watchdog and observer run the root image too, but hold no record: no root alias. One unread may run.
        bool Serving() => Recorded(HostLauncherContract.LauncherRecord, "launcher") is (true, { } l) && install.PairIn(previous, (l.Id, l.Started)) is not null;
        bool AliasMayRun() => Recorded(HostLauncherContract.RootAliasRecord, "alias") switch
        {
            (false, _) => true,
            (_, { } a) => live(a.Id, a.Started),
            _ => false,
        };
        var running = Serving();
        if (!running && AliasMayRun()) { return false; }
        // The lock's wait never outlasts the transaction's deadline, and past it nothing is changed or started.
        var left = UpdateTransaction.Deadline(record) - Time.GetUtcNow();
        if (left <= TimeSpan.Zero) { return false; }
        using var held = HostLauncherContract.LockStopMarker(profileFolder, left < LockWait ? left : LockWait);
        if (held is null || Time.GetUtcNow() >= UpdateTransaction.Deadline(record)) { return false; }
        // Proven again under the lock: a pair that ended while it was awaited is not done; the next look takes the start path.
        if (running && !Serving()) { return false; }
        // A root alias that launched the previous pair and exited meanwhile (7Hh2ZY): that pair is started, not a second.
        if (!running && Serving()) { running = true; }
        // And a root alias that came up meanwhile (a person's, or the launcher restarting) is not started a second time.
        if (!running && AliasMayRun()) { return false; }
        // Nor while either recorded old process still runs (a legacy switch timed out after its host exited, before that
        // launcher saw the stop: Hvexy; a host started outside HostJob that outlived its launcher: #9651 IFXcA), or any host
        // still holds the profile: cleared, the marker would let it serve beside, or block, the root alias's pair.
        if (!running && (live(record.OldPair.LauncherPid, record.OldPair.LauncherStarted) || live(record.OldPair.HostPid, record.OldPair.HostStarted)
            || HostHoldsProfile() || Orphaned(previous)))
        {
            Log("switch recovery: the old pair or a host of this profile still runs; the previous pair is not started yet");
            return false;
        }
        var marker = Path.Combine(profileFolder, HostLauncherContract.StopMarker);
        // This switch's own marker is cleared even when the previous pair already runs (a legacy pair that outlived the
        // switch's deadline): left standing it would stop that launcher's restarts and refuse the next switch.
        string? text;
        if (!PutBackSetAside(marker, LegacySwitch.MarkerText(record.Generation))) { return false; }
        // Only a missing marker is absent; one held open by another process leaves the step pending.
        // Read, never asked first: File.Exists says false on an access error too.
        try { text = ReadShared(marker, WhileMarkerOpen); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { text = null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"switch recovery: the stop marker could not be read: {e.Message}");
            return false;
        }
        if (text is not null)
        {
            if (text != LegacySwitch.MarkerText(record.Generation))
            {
                if (!running) { Log("switch recovery: the host was stopped by a person; the previous pair is not started"); }
                return running;
            }
            if (Time.GetUtcNow() >= UpdateTransaction.Deadline(record)) { return false; }
            BetweenReadAndDelete?.Invoke();
            if (!ClearOwnMarker(marker, text)) { return false; }
        }        if (running) { return true; }
        if (Time.GetUtcNow() >= UpdateTransaction.Deadline(record)) { return false; }
        // Started while the lock is held. One that cannot be started leaves the step pending (the next look tries again).
        try { (start ?? ObserverHosts.Start)(ObserverHosts.RootAliasStart(root, profile)); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            Log($"switch recovery: the previous pair could not be started: {e.Message}");
        }
        return false;
    }

    static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

    // For a test alone: a Stop put between the read of this switch's marker and its delete (LauncherFiles has the same).
    internal Action? BetweenReadAndDelete { get; init; }
    // And one written while another was set aside to be put back.
    internal Action? BeforePutBack { get; init; }
    // And one an app writes unlocked (HostManager.MarkStopped past its lock wait) just before the fence stands its own.
    internal Action? BeforeFencePublish { get; init; }
    // And one written while the marker is open to be read.
    internal Action? WhileMarkerOpen { get; init; }
    // And one written after this switch's marker was compared, before a Stop set aside replaces it.
    internal Action? BeforeSwap { get; init; }

    // #10585 (CCR 5090754379): read sharing write and delete, so an app whose wait for the lock ran out is never refused its unlocked Stop
    // (that writer swallows a failed write, #10583) by this read.
    static string ReadShared(string path, Action? open = null)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        open?.Invoke();
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    // Q18 P2 (U4c note): a person's Stop written between the read of this switch's marker and its delete (an app whose
    // wait for the lock ran out writes it unlocked) is never erased, nor refused (that writer swallows a failed write).
    // The marker is moved aside in one step and read again there: only this switch's own is deleted; another is put back,
    // unless a later Stop already stands in its place. A marker another process holds open is not moved: the step stays
    // pending. True once this switch's marker is gone.
    bool ClearOwnMarker(string marker, string ours)
    {
        var aside = $"{marker}.{Guid.NewGuid():N}.clearing";
        try { File.Move(marker, aside); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"switch recovery: the stop marker could not be cleared: {e.Message}");
            return false;
        }
        try
        {
            if (File.ReadAllText(aside) == ours) { File.Delete(aside); return true; }
            Log("switch recovery: the host was stopped meanwhile; that stop is kept");
            BeforePutBack?.Invoke();
            // Never over a Stop written since: that newer one stands, and the copy set aside is dropped.
            try { File.Move(aside, marker, overwrite: false); }
            catch (IOException) when (File.Exists(marker)) { File.Delete(aside); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"switch recovery: the stop marker set aside as {Path.GetFileName(aside)} could not be checked or put back: {e.Message}");
        }
        return false;
    }

    // #10585 (CCR 5090754421): a marker left set aside (a clear cut short, or a put-back that failed) is settled under the lock
    // before the marker is read: this switch's own is deleted; a person's Stop is put back, over this switch's own marker but never
    // over another Stop. False (the step stays pending) while one cannot be settled.
    bool PutBackSetAside(string marker, string ours)
    {
        try
        {
            // Q40: newest first (a move keeps the time it was written), so of two Stops set aside the newer is the one put back,
            // and only the older is dropped.
            foreach (var aside in Directory.GetFiles(profileFolder, $"{HostLauncherContract.StopMarker}.*.clearing").OrderByDescending(File.GetLastWriteTimeUtc))
            {
                if (ReadShared(aside) == ours) { File.Delete(aside); continue; }
                try { File.Move(aside, marker, overwrite: false); }
                catch (IOException) when (File.Exists(marker))
                {
                    // CCR 5094654868: never overwrite. This switch's own marker is cleared as ClearOwnMarker does (moved aside in one
                    // step and read there), then the Stop set aside goes back with no overwrite: a newer Stop in place stands.
                    if (ReadShared(marker) != ours) { File.Delete(aside); continue; }
                    BeforeSwap?.Invoke();
                    if (!ClearOwnMarker(marker, ours))
                    {
                        if (File.Exists(marker) && ReadShared(marker) != ours) { File.Delete(aside); continue; }
                        return false;
                    }
                    try { File.Move(aside, marker, overwrite: false); }
                    catch (IOException) when (File.Exists(marker)) { File.Delete(aside); continue; }
                }
                Log("switch recovery: a stop set aside earlier is kept");
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"switch recovery: a stop marker set aside earlier could not be settled: {e.Message}");
            return false;
        }
    }

    void Account(UpdateTransaction.Record record)
    {
        var path = Path.Combine(root, FailuresFile);
        Journal journal;
        try
        {
            // Absent: a fresh history, unless damaged evidence says one was lost (a crash after it was set aside).
            journal = !File.Exists(path) ? new(Directory.EnumerateFiles(root, "switch-failures.damaged-*.json").Any(), [])
                : Linked(path) ? throw new JsonException("linked")
                : JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(path), JournalJson) is { Failures: { } failures } read
                    && failures.All(f => f is { Release.Length: > 0, Generation: > 0 } && f.At != default) ? read
                : throw new JsonException("incomplete");
        }
        catch (JsonException)
        {
            // Kept aside, never lost; the new journal says history before it is unknown.
            File.Move(path, Path.Combine(root, $"switch-failures.damaged-{Time.GetUtcNow().UtcTicks}.json"));
            journal = new(true, []);
        }
        if (journal.Failures.Any(f => f.Generation == record.Generation)) { return; }
        journal.Failures.Add(new(record.Release, record.Generation, Time.GetUtcNow()));
        Write(path, journal);
    }

    // Ends that exact process; true once it has (or another process now has its id).
    // left: what remains of the deadline, asked again before each effect and wait.
    internal static bool End(int pid, long started, Func<TimeSpan> left)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            // The handle first, then the start time through it, and the kill and wait through the same handle: the process
            // checked is the one ended, never one that took its pid since (HostManager.Adopt).
            _ = process.SafeHandle;
            if (process.StartTime.ToUniversalTime().Ticks != started) { return true; }
            if (left() <= TimeSpan.Zero) { return false; }
            process.Kill(entireProcessTree: false);
            var wait = left();
            return wait > TimeSpan.Zero && process.WaitForExit(wait < TimeSpan.FromSeconds(5) ? wait : TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException) { return true; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
    }
}