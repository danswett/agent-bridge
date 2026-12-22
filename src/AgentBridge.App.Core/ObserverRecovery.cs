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
    Func<int, long, bool>? end = null, Action<ProcessStartInfo>? start = null, Func<int, long, bool>? alive = null,
    Func<int, long, bool>? control = null)
{
    public const string FailuresFile = "switch-failures.json";
    public sealed record Failure(string Release, long Generation, DateTimeOffset At);
    // HistoryLost: an earlier journal was damaged, so failures before these are unknown.
    public sealed record Journal(bool HistoryLost, List<Failure> Failures);
    // Every member present, and once: one missing (HistoryLost too) or repeated is damage, never a healthy empty history.
    static readonly JsonSerializerOptions JournalJson = new() { AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true };
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public Action<string> Log { get; init; } = _ => { };
    // Rollback health (U5): the previous pair counts as started only once its host answers on the profile's pipe (a refusal
    // is an answer); until then the step stays undone, and recovery ends in terminal failed recovery at its deadline.
    // Asked with what is left of the transaction's deadline, which it never waits past.
    public Func<TimeSpan, bool> RollbackAnswers { get; init; } = _ => false;
    // This machine's probe, bounded by wait: on a pool thread (the caller holds the package lock on its own thread).
    public static Func<TimeSpan, bool> PipeAnswers(string profileFolder, TimeSpan most) => left =>
    {
        var wait = left < most ? left : most;
        return wait > TimeSpan.Zero && Bounded(wait, async token =>
        {
            try
            {
                await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(profileFolder), wait, token).ConfigureAwait(false);
                await channel.CallAsync(HostOps.Status).WaitAsync(token).ConfigureAwait(false);
                return true;
            }
            catch (HostErrorException) { return true; }
            catch (Exception e) when (e is not OutOfMemoryException) { return false; }
        });
    };

    // The probe's window is the caller's: it starts before the probe is queued and is cancelled the moment the caller stops
    // waiting, so a probe the pool starts late never gets a fresh window past the deadline or outlives a retry.
    internal static bool Bounded(TimeSpan wait, Func<CancellationToken, Task<bool>> probe)
    {
        var bounded = new CancellationTokenSource(wait);
        var run = Task.Run(() => probe(bounded.Token), bounded.Token);
        _ = run.ContinueWith(_ => bounded.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        try
        {
            if (run.Wait(wait)) { return run.Result; }
            try { bounded.Cancel(); } catch (ObjectDisposedException) { }
            return false;
        }
        catch (AggregateException) { return false; }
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
        var kept = Kept(path, record.Generation);
        var (known, lost) = (kept.Processes, kept.EvidenceLost);
        var running = install.In(record.Next.Slot.RelativePath);
        // A launcher whose parent cannot be told (its image, or a root alias's start, unknown) may sit under an alias still
        // running: the stop stays unproven and that launcher is not orphaned behind it.
        var above = (running ?? []).Where(IsLauncher).Select(l => install.RootAliasAbove(l)).ToList();
        var doubt = above.Any(a => !a.Known);
        var found = (running ?? []).Select(p => new Process(p.Id, p.StartedAt!.Value.UtcTicks, IsLauncher(p) ? "launcher" : "host"))
            .Concat(above.Select(a => a.Alias).OfType<PeerProcess>().Select(a => new Process(a.Id, a.StartedAt!.Value.UtcTicks, "alias")))
            .Distinct().Where(p => !known.Contains(p)).ToList();
        if (found.Count > 0 || !File.Exists(path)) { known = [.. known, .. found]; Write(path, new FailedPair(record.Generation, known, lost)); }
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
        else if (launchers.Any(l => live(l.Id, l.Started))) { return false; }
        foreach (var p in known.Where(p => p.Kind == "host")) { if (!Stop(p)) { return false; } }
        // Nor is the proof's census begun past it.
        if (Left() <= TimeSpan.Zero) { return false; }
        return !lost && !known.Any(p => live(p.Id, p.Started)) && install.In(record.Next.Slot.RelativePath) is [];
    }

    // This generation's kept processes. Another generation's record is stale (generations only grow); a damaged one is set
    // aside under this generation's name and counts as lost evidence, as does none beside such a copy (a crash between).
    FailedPair Kept(string path, long generation)
    {
        var aside = $"switch-failed-pair.damaged-g{generation}-";
        // A loss once set aside stays recorded, whatever the main record says.
        var lost = Directory.EnumerateFiles(root, aside + "*.json").Any();
        if (!File.Exists(path)) { return new(generation, [], lost); }
        try
        {
            // A link is never followed (it may name a file outside the root): damaged, and the link itself set aside.
            if (Linked(path)) { throw new JsonException("linked"); }
            // Whole or damaged: every member, a generation, and every process named by pid, start and kind.
            if (JsonSerializer.Deserialize<FailedPair>(File.ReadAllBytes(path), JournalJson) is { Generation: > 0, Processes: { } processes } read
                && processes.All(p => p is { Id: > 0, Started: > 0, Kind: "alias" or "launcher" or "host" }))
            {
                return read.Generation == generation ? read with { EvidenceLost = read.EvidenceLost || lost } : new(generation, [], lost);
            }
        }
        catch (JsonException) { }
        File.Move(path, Path.Combine(root, $"{aside}{Time.GetUtcNow().UtcTicks}.json"));
        return new(generation, [], true);
    }

    static bool Linked(string path) => new FileInfo(path).LinkTarget is not null;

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
        var running = install.PairIn(previous) is not null;
        // The update's own watchdog and observer run the root image too: they are no root alias.
        if (!running && install.RootAliasMayRun(control)) { return false; }
        // The lock's wait never outlasts the transaction's deadline, and past it nothing is changed or started.
        var left = UpdateTransaction.Deadline(record) - Time.GetUtcNow();
        if (left <= TimeSpan.Zero) { return false; }
        using var held = HostLauncherContract.LockStopMarker(profileFolder, left < LockWait ? left : LockWait);
        if (held is null || Time.GetUtcNow() >= UpdateTransaction.Deadline(record)) { return false; }
        // Proven again under the lock: a pair that ended while it was awaited is not done; the next look takes the start path.
        if (running && install.PairIn(previous) is null) { return false; }
        // And a root alias that came up meanwhile (a person's, or the launcher restarting) is not started a second time.
        if (!running && install.RootAliasMayRun(control)) { return false; }
        var marker = Path.Combine(profileFolder, HostLauncherContract.StopMarker);
        // This switch's own marker is cleared even when the previous pair already runs (a legacy pair that outlived the
        // switch's deadline): left standing it would stop that launcher's restarts and refuse the next switch.
        if (File.Exists(marker))
        {
            if (File.ReadAllText(marker) != LegacySwitch.MarkerText(record.Generation))
            {
                if (!running) { Log("switch recovery: the host was stopped by a person; the previous pair is not started"); }
                return running && Answers(record);
            }
            if (Time.GetUtcNow() >= UpdateTransaction.Deadline(record)) { return false; }
            File.Delete(marker);
        }
        if (running) { return Answers(record); }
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

    // How many failed activations of this release the journal records, and whether its history was lost (damaged, incomplete,
    // or missing beside a damaged copy), read only: nothing is moved aside here (Account does that when it next writes).
    // One that cannot be read yet (IO, access) throws: unread is not lost.
    public static (int Failed, bool Lost) FailuresOf(string root, string release)
    {
        var path = Path.Combine(root, FailuresFile);
        try
        {
            if (!File.Exists(path)) { return (0, Directory.EnumerateFiles(root, "switch-failures.damaged-*.json").Any()); }
            if (JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(path), JournalJson) is { Failures: { } failures } read
                && failures.All(f => f is { Release.Length: > 0, Generation: > 0 } && f.At != default))
            {
                return (failures.Count(f => f.Release == release), read.HistoryLost);
            }
        }
        catch (JsonException) { }
        return (0, true);
    }

    bool Answers(UpdateTransaction.Record record)
    {
        var left = UpdateTransaction.Deadline(record) - Time.GetUtcNow();
        if (left > TimeSpan.Zero && RollbackAnswers(left)) { return true; }
        Log("switch recovery: the previous pair runs but its host does not answer on its pipe yet");
        return false;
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