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
        if (!linked) { Directory.CreateDirectory(folder); sync(Path.GetDirectoryName(Path.GetFullPath(folder))!); linked = true; }
        var path = PathOf(record.Request.ControlId);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, record, Json);
            stream.Flush(flushToDisk: true);
        }
        try { File.Move(temp, path, overwrite); }
        finally { File.Delete(temp); }
        sync(folder);
    }

    // Unix makes a create or rename durable only once its directory is fsynced; Windows has no
    // managed directory flush and NTFS journals the rename.
    static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) { return; }
        var closeOnExec = OperatingSystem.IsLinux() ? 0x80000 : OperatingSystem.IsMacOS() ? 0x1000000 : 0;
        using var handle = new SafeFileHandle(OpenUnix(directory, closeOnExec), ownsHandle: true);
        if (handle.IsInvalid || SyncUnix(handle) != 0) { throw new IOException($"control journal directory sync failed ({Marshal.GetLastPInvokeError()})"); }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)] static extern int OpenUnix(string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] static extern int SyncUnix(SafeFileHandle handle);
}
