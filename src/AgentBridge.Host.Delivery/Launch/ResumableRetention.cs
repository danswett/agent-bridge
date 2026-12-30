using System.Diagnostics;

namespace AgentBridge.Host.Delivery.Launch;

// Bounds the Copilot sessions a host keeps resumable (#6230): one host had 1150, and every
// launch form and fleet list paid for reading them. Past the newest Keep, a session quiet for
// longer than MinAge is moved, never deleted, to session-state-archive beside session-state,
// where Restore brings it back. Never a session in use, one the caller protects (live, waiting
// or asking), or one active within the last hour, whatever the limits say.
public sealed record ResumableFolder(string Id, DateTimeOffset LastActivity, bool InUse);

public sealed record RetentionLimits(int Keep, TimeSpan MinAge, bool DryRun = false);

// In a dry run Archived counts the folders a real pass would move; none is moved.
public sealed record RetentionResult(int Total, int Archived, int Kept, int Failed);

public interface IResumableFolders
{
    IReadOnlyList<ResumableFolder> List();

    // False, moving nothing, when the folder is in use or was active after `seen` was listed.
    bool Archive(ResumableFolder seen);

    // Archive's checks without the move: what a dry run counts.
    bool CanArchive(ResumableFolder seen);

    bool Restore(string id);
}

public sealed class ResumableRetention(IResumableFolders folders, TimeProvider time, Action<string> log)
{
    public static readonly TimeSpan Quiet = TimeSpan.FromHours(1);

    public RetentionResult Prune(RetentionLimits limits, Func<string, bool> isProtected)
    {
        var listed = folders.List().OrderByDescending(f => f.LastActivity).ToList();
        var now = time.GetUtcNow();
        var age = limits.MinAge > Quiet ? limits.MinAge : Quiet;
        int archived = 0, failed = 0;
        for (var i = Math.Max(0, limits.Keep); i < listed.Count; i++)
        {
            var f = listed[i];
            if (f.InUse || isProtected(f.Id) || now - f.LastActivity < age) { continue; }
            if (limits.DryRun ? folders.CanArchive(f) : folders.Archive(f))
            {
                archived++;
                if (!limits.DryRun) { log($"resumable retention: archived {f.Id} (last active {f.LastActivity:O})"); }
            }
            else
            {
                failed++;
                log($"resumable retention: {(limits.DryRun ? "would not" : "could not")} archive {f.Id}");
            }
        }
        var result = new RetentionResult(listed.Count, archived, listed.Count - archived, failed);
        log(limits.DryRun ? $"resumable retention: dry run, would archive {archived}, keep {result.Kept} of {listed.Count}"
            : $"resumable retention: {archived} archived, {result.Kept} kept of {listed.Count}, {failed} failed");
        return result;
    }
}

// A session's reservation across host processes and profiles (#8616): <home>/agent-bridge-holds/<id>.hold. A resume, and the keeper that
// runs a headless session for its whole life, open it shared; retention moves a folder only while it has the file alone, so nothing
// another process is resuming or running is moved. A hold that cannot be taken fails closed: the resume or keeper start is refused.
public static class ResumableHold
{
    static string? PathOf(string copilotHome, string id) =>
        Guid.TryParseExact(id, "D", out var g) ? Path.Combine(copilotHome, "agent-bridge-holds", g.ToString("D") + ".hold") : null;

    static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(50);

    // Waits out a move in progress (one rename) for up to `within` (5 s), then gives up and returns null. An id no session folder can have
    // (not a GUID) has nothing to hold and is answered with a hold that holds nothing.
    public static async Task<IDisposable?> ShareAsync(string copilotHome, string id, CancellationToken ct = default, TimeSpan? within = null, TimeProvider? time = null)
    {
        if (PathOf(copilotHome, id) is not { } path) { return Nothing.Instance; }
        // #8678 review: one monotonic deadline, each wait only what is left of it.
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var wait = within ?? TimeSpan.FromSeconds(5);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var left = wait - clock.GetElapsedTime(started);
                if (left <= TimeSpan.Zero) { return null; }
                await Task.Delay(left < Retry ? left : Retry, clock, ct);
            }
        }
    }

    sealed class Nothing : IDisposable { public static readonly Nothing Instance = new(); public void Dispose() { } }

    // Null while anyone holds it. The file is kept (#8678 review): deleting it would let a sharer that opened it as the move let go
    // hold a file the next move no longer sees, as share modes are advisory locks on Unix.
    public static IDisposable? Alone(string copilotHome, string id)
    {
        if (PathOf(copilotHome, id) is not { } path) { return null; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}

// Copilot's own store: <home>/session-state/<id>/, archived to <home>/session-state-archive/<id>/.
// A folder is in use while an inuse.<pid>.lock in it names a running process; an unreadable
// folder or lock counts as in use.
public sealed class CopilotResumableFolders(string copilotHome, Func<int, bool>? running = null) : IResumableFolders
{
    readonly string root = Path.Combine(copilotHome, "session-state");
    readonly string archive = Path.Combine(copilotHome, "session-state-archive");
    readonly Func<int, bool> running = running ?? Running;

    public IReadOnlyList<ResumableFolder> List()
    {
        if (!Directory.Exists(root)) { return []; }
        var list = new List<ResumableFolder>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var id = Path.GetFileName(dir);
            if (!Guid.TryParseExact(id, "D", out _)) { continue; }
            list.Add(Read(dir, id));
        }
        return list;
    }

    public bool CanArchive(ResumableFolder seen)
    {
        if (!Guid.TryParseExact(seen.Id, "D", out _)) { return false; }
        var from = Path.Combine(root, seen.Id);
        if (!Directory.Exists(from) || Directory.Exists(Path.Combine(archive, seen.Id))) { return false; }
        var now = Read(from, seen.Id);
        return !now.InUse && now.LastActivity <= seen.LastActivity;
    }

    public bool Archive(ResumableFolder seen)
    {
        try
        {
            if (!CanArchive(seen)) { return false; }
            Directory.CreateDirectory(archive);
            Directory.Move(Path.Combine(root, seen.Id), Path.Combine(archive, seen.Id));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public bool Restore(string id)
    {
        if (!Guid.TryParseExact(id, "D", out _)) { return false; }
        var from = Path.Combine(archive, id);
        var to = Path.Combine(root, id);
        try
        {
            if (!Directory.Exists(from) || Directory.Exists(to)) { return false; }
            Directory.CreateDirectory(root);
            Directory.Move(from, to);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // The latest write to the folder or any file directly in it: Copilot appends to events.jsonl
    // and session.db in place, which does not touch the folder's own time.
    ResumableFolder Read(string dir, string id)
    {
        try
        {
            var last = Directory.GetLastWriteTimeUtc(dir);
            var inUse = false;
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles())
            {
                if (file.LastWriteTimeUtc > last) { last = file.LastWriteTimeUtc; }
                if (file.Name.StartsWith("inuse.", StringComparison.Ordinal) && file.Name.EndsWith(".lock", StringComparison.Ordinal)) { inUse |= Held(file.Name); }
            }
            return new ResumableFolder(id, new DateTimeOffset(last, TimeSpan.Zero), inUse);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new ResumableFolder(id, DateTimeOffset.MaxValue, true); }
    }

    bool Held(string lockName)
    {
        var pid = lockName["inuse.".Length..^".lock".Length];
        return !int.TryParse(pid, out var n) || running(n);
    }

    static bool Running(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (Exception) { return true; }
    }
}
