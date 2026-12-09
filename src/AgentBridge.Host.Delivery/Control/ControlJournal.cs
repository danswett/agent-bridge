using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host.Delivery.Control;

public enum ControlVerb { CancelTurn, NextTurnSend }
// Everything that identifies one control. A reused control id must carry the same request, or it
// is an identity conflict, never a second effect. TurnId is null for a next-turn send (it expects
// idle); PayloadDigest is null for a cancel.
public sealed record ControlRequest(Guid ControlId, ControlVerb Verb, string RuntimeEpoch, string? TurnId, long OwnerRevision, string? PayloadDigest);
// Outcome null means the request was recorded and the effect may have been attempted: a replay
// reports Uncertain and never issues it again.
public sealed record ControlRecord(ControlRequest Request, ControlOutcome? Outcome);

public interface IControlJournal
{
    // Records the request without an outcome; false if the id is already recorded, by anyone.
    bool TryClaim(ControlRequest request);
    ControlRecord? Find(Guid controlId);
    void Save(ControlRecord record);
}

// Interim durable journal: one write-through file per control. A claim never overwrites, so two
// callers cannot both own an id; the outcome then replaces it atomically. Retention of settled
// records belongs to the runtime-neutral store that will replace this.
public sealed class ControlJournal(string folder, Action<string>? sync = null) : IControlJournal
{
    readonly Action<string> sync = sync ?? SyncDirectory;
    bool linked; // another process may have created the folder without syncing its link yet
    static readonly JsonSerializerOptions Json = new() { RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, Converters = { new JsonStringEnumConverter() } };
    string PathOf(Guid controlId) => Path.Combine(folder, controlId.ToString("N") + ".json");
    public ControlRecord? Find(Guid controlId)
    {
        var path = PathOf(controlId);
        if (!File.Exists(path)) { return null; }
        // Shares delete: a replay read must never block the owner's atomic replace.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var record = JsonSerializer.Deserialize<ControlRecord>(stream, Json) is { Request: not null } read ? read : throw new JsonException("empty control record");
        return record.Request.ControlId == controlId ? record : throw new JsonException("control record under another id");
    }

    public bool TryClaim(ControlRequest request)
    {
        try { Write(new(request, null), overwrite: false); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(PathOf(request.ControlId))) { return false; }
    }
    public void Save(ControlRecord record) => Write(record, overwrite: true);

    void Write(ControlRecord record, bool overwrite)
    {
        if (!linked) { Link(Path.GetFullPath(folder)); linked = true; }
        var path = PathOf(record.Request.ControlId);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) { JsonSerializer.Serialize(stream, record, Json); stream.Flush(flushToDisk: true); }
            // Windows: the write-through rename is on disk on return. Unix: link() fails atomically on an existing id; File.Move checks, then renames.
            if (!(OperatingSystem.IsWindows() ? MoveWindows(temp, path, 0x8 | (overwrite ? 0x1 : 0)) : (overwrite ? RenameUnix(temp, path) : LinkUnix(temp, path)) == 0)) { throw new IOException($"control record publish failed ({Marshal.GetLastPInvokeError()})"); }
        }
        finally { File.Delete(temp); }
        sync(folder);
    }

    // Unix syncs every link up to the root: an existing ancestor may be unsynced after a crashed init. NTFS
    // logs metadata in order and needs no root access, so Windows syncs links back to the nearest existing ancestor.
    void Link(string full)
    {
        var stop = OperatingSystem.IsWindows() ? Path.GetDirectoryName(full) : null;
        while (stop is not null && !Directory.Exists(stop)) { stop = Path.GetDirectoryName(stop); }
        Directory.CreateDirectory(full);
        for (var dir = full; dir != stop && Path.GetDirectoryName(dir) is { } parent; dir = parent) { sync(parent); }
    }

    // A create or rename is durable only once its directory is flushed (fsync on Unix,
    // FlushFileBuffers on a backup-semantics write handle on Windows); failing to flush throws.
    internal static void SyncDirectory(string directory)
    {
        var closeOnExec = OperatingSystem.IsLinux() ? 0x80000 : OperatingSystem.IsMacOS() ? 0x1000000 : 0;
        using var handle = OperatingSystem.IsWindows() ? OpenWindows(directory, 0x40000000, 7, 0, 3, 0x02000000, 0) : new SafeFileHandle(OpenUnix(directory, closeOnExec), ownsHandle: true);
        if (handle.IsInvalid || !(OperatingSystem.IsWindows() ? FlushWindows(handle) : SyncUnix(handle) == 0)) { throw new IOException($"control journal directory sync failed ({Marshal.GetLastPInvokeError()})"); }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)] static extern int OpenUnix(string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] static extern int SyncUnix(SafeFileHandle handle);
    [DllImport("libc", EntryPoint = "link", SetLastError = true)] static extern int LinkUnix(string from, string to);
    [DllImport("libc", EntryPoint = "rename", SetLastError = true)] static extern int RenameUnix(string from, string to);
    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle OpenWindows(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32", EntryPoint = "FlushFileBuffers", SetLastError = true)] static extern bool FlushWindows(SafeFileHandle handle);
    [DllImport("kernel32", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool MoveWindows(string from, string to, int flags);
}
