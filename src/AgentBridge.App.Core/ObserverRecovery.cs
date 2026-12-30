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
// running: the slot stays theirs until they end (its lease and reclaim are a later slice). Starting the previous pair and
// accounting the failure are the next slice. No caller yet.
public sealed class ObserverRecovery(string root, InstallProcesses install, Func<int, long, bool>? end = null, Func<int, long, bool>? alive = null)
{
    // Every member present, and once: one missing or repeated is damage, never a healthy record.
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

    public const string FailedPairFile = "switch-failed-pair.json";
    // The failed pair's processes once identified, kept across retries and relaunches: one whose parent has gone since
    // (its launcher ended, it did not) can no longer be told by its ancestry, but is still ended by pid and exact start.
    public sealed record Process(int Id, long Started, string Kind);
    // EvidenceLost: a kept record for this generation was damaged, so a process it named may no longer be told: the stop
    // is then never proven (recovery ends terminal rather than leave one running).
    // Every member required: a record missing one is damaged, never one that clears a recorded loss.
    public sealed record FailedPair(long Generation, List<Process> Processes, bool EvidenceLost);

    public bool StopFailedPair(UpdateTransaction.Record record)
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
        var running = install.In(record.Next.Slot.RelativePath);
        // A launcher whose parent cannot be told (its image, or a root alias's start, unknown) may sit under an alias still
        // running: the stop stays unproven and that launcher is not orphaned behind it.
        var above = (running ?? []).Where(IsLauncher).Select(l => install.RootAliasAbove(l)).ToList();
        var doubt = above.Any(a => !a.Known);
        var found = (running ?? []).Select(p => new Process(p.Id, p.StartedAt!.Value.UtcTicks, IsLauncher(p) ? "launcher" : "host"))
            .Concat(above.Select(a => a.Alias).OfType<PeerProcess>().Select(a => new Process(a.Id, a.StartedAt!.Value.UtcTicks, "alias")))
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
