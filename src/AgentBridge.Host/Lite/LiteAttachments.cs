using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Delivery.Staging;
using Microsoft.Win32.SafeHandles;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Lite;

// One file an agent sent with a message (Chief m59): already in the receiving host's attachment store under the sender's principal, by
// Id. The signed data binds Name, Size and Sha256 (base64url, as AttachmentStart), never the Id.
public sealed record LiteFile(string Id, string Name, long Size, string Sha256);

// Where a send to another machine seals its files (slice S2): the relay's blob store, for one host (docs/protocol/blobs.md). RelayBlobs.
public interface ILiteBlobs
{
    // The largest file it can seal now; 0 while the host has no relay with a blob store.
    long MaxBytes { get; }
    // Seals the file at path into the store for the host `to`, or throws ArgumentException when it is no longer the file hashed as sha256.
    Task<BlobRef> PutAsync(string to, string path, string sha256, CancellationToken ct);
    Task ForgetAsync(BlobRef blob);
}

// Agent-to-agent attachments: files an agent sends with a message to a headless session. The host reads each file the caller names and
// checks it as an owner upload from this machine's own app is checked (AttachmentLimits: at most PerReply files of DirectBytes each).
// To a session here (S1) it puts each in its attachment store under the sender's principal: the peer the inbox claims it as (#7518's
// custody). To another machine (S2) it seals each into the relay's blob store for that host, then asks that host (Op, on their end-to-end
// channel) to fetch them into its own store under the same principal, as it fetches an owner's large upload. A typed session refuses them.
public static partial class LiteAttachments
{
    public const string Unsupported = "unsupported:attachments", Failed = "attachmentFailed";
    // Host to host: fetch these blobs into your attachment store for this sender, and say how far each has got.
    public const string Op = "agent.lite.attach";
    const string Field = "attachments";
    // A byte no UTF-8 text starts with: data that binds files can never be the bytes of some text alone.
    const byte Marker = 0xFF;

    // The peer a file is held under: the receiver's LiteDeliver names the sender the same way when it hands the mail to the inbox.
    public static string Peer(string machine, string session) => LiteDeliver.AgentPeer(machine, session);

    // What the envelope signs: the text alone without files (as before); with them, the marker, each file's sha256, size and
    // length-prefixed name, then the text.
    public static byte[] Bind(string text, IReadOnlyList<LiteFile> files)
    {
        if (files.Count == 0) { return Encoding.UTF8.GetBytes(text); }
        var head = new StringBuilder("agent-bridge files v1\n").Append(files.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var f in files)
        {
            head.Append(f.Sha256).Append(' ').Append(f.Size.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(Encoding.UTF8.GetByteCount(f.Name).ToString(CultureInfo.InvariantCulture)).Append(' ').Append(f.Name).Append('\n');
        }
        return [Marker, .. Encoding.UTF8.GetBytes(head.ToString()), .. Encoding.UTF8.GetBytes(text)];
    }

    // The files a received message names, or null when they are malformed. None is an empty list.
    public static IReadOnlyList<LiteFile>? Read(JsonElement data) => ReadList(data, Field, blob: false)?.Select(f => f.File).ToList();

    static List<(LiteFile File, BlobRef? Blob)>? ReadList(JsonElement data, string field, bool blob)
    {
        if (!data.TryGetProperty(field, out var list) || list.ValueKind == JsonValueKind.Null) { return blob ? null : []; }
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > AttachmentLimits.PerReply) { return null; }
        var files = new List<(LiteFile, BlobRef?)>();
        foreach (var f in list.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.Object || Text(f, "id") is not { } id || !Guid.TryParseExact(id, "D", out var parsed) || parsed.ToString("D") != id
                || Text(f, "name") is not { } name || Text(f, "sha256") is not { } sha || Attachments.Sha256(sha) is null
                || !f.TryGetProperty("size", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt64(out var size)
                || size is <= 0 or > AttachmentLimits.DirectBytes || !GoodName(name) || files.Any(x => x.Item1.Id == id)) { return null; }
            BlobRef? where = null;
            if (blob)
            {
                if (!f.TryGetProperty("blob", out var b) || b.ValueKind != JsonValueKind.Object || Text(b, "id") is not { } ticket || Text(b, "key") is not { } key) { return null; }
                where = new BlobRef { Id = ticket, Key = key };
            }
            files.Add((new(id, name, size, sha), where));
        }
        return files;
    }

    public static void Write(Dictionary<string, object?> message, IReadOnlyList<LiteFile> files)
    {
        if (files.Count > 0) { message[Field] = files.Select(f => Entry(f, null)).ToList(); }
    }

    static Dictionary<string, object> Entry(LiteFile f, BlobRef? blob)
    {
        var entry = new Dictionary<string, object> { ["id"] = f.Id, ["name"] = f.Name, ["size"] = f.Size, ["sha256"] = f.Sha256 };
        if (blob is not null) { entry["blob"] = new Dictionary<string, object> { ["id"] = blob.Id, ["key"] = blob.Key }; }
        return entry;
    }

    // What a sending host asks the target host to fetch (Op): the sender's session, and each file with its blob.
    public static Dictionary<string, object?> Stage(string session, IReadOnlyList<(LiteFile File, BlobRef Blob)> files) =>
        new() { ["session"] = session, ["files"] = files.Select(f => Entry(f.File, f.Blob)).ToList() };

    // A name the person would see: what an owner upload may be called, and no control characters (a name is one line in a prompt).
    static bool GoodName(string name) => !string.IsNullOrWhiteSpace(name) && Encoding.UTF8.GetByteCount(name) <= AttachmentLimits.Name && !name.Any(char.IsControl);

    // A full path to a local file. On Windows, never a share or a device (\\server\share, \\?\, \\.\, or the same with forward slashes):
    // the host would reach out over the network as the person, or open a device, for a file an agent only names.
    public static bool LocalPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)
        && !(OperatingSystem.IsWindows() && path.Length >= 2 && path[0] is '\\' or '/' && path[1] is '\\' or '/');

    // Why a full local path is still not one to open, on Windows (null when it may be): a DOS device name (CON, NUL, COM1.txt...), which
    // opens the device whatever folder it is in; a drive letter mapped to a share; or a link on the way that leads to a share. Each would
    // have the host open a device, or reach out over the network as the person, for a file an agent only names (#8435). `networkDrive`
    // says whether a drive root ("Z:\") is a mapped network drive (null: cannot tell), and `attributes` reads a path's attributes; tests stand in with them.
    public static string? Refusal(string path, Func<string, bool?>? networkDrive = null, Func<string, FileAttributes>? attributes = null)
    {
        if (!OperatingSystem.IsWindows()) { return null; }
        // A stream (NUL:foo, CON::$DATA) opens the device as its extension does (COM1.txt): ':' ends the stem as '.' does.
        var stem = Path.GetFileName(path).Split('.', ':')[0].TrimEnd(' ');
        if (DeviceName().IsMatch(stem)) { return $"{Path.GetFileName(path)} names a Windows device, not a file"; }
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return "an attachment's path cannot be read as a path on this machine"; }
        return Remote(full, networkDrive ?? NetworkDrive, attributes ?? File.GetAttributes, 0);
    }

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(COM|LPT)[0-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    // Null when the drive's kind cannot be read (no such root, Unknown, or the lookup fails): it may be a share by the time it is opened.
    static bool? NetworkDrive(string root)
    {
        try
        {
            return new DriveInfo(root).DriveType switch { DriveType.Network => true, DriveType.Unknown or DriveType.NoRootDirectory => null, _ => false };
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    const string NotLocal = "an attachment must be on this machine's own disks, not a network drive or a link to a share";

    // Walks `path` from its root, following each link (at most 32), and says why it reaches a share; null when it stays on local disks.
    // A link to a local volume (\\?\Volume{...}\, \\?\C:\) is walked like a drive: a link beneath it can still lead to a share (#8737).
    static string? Remote(string path, Func<string, bool?> networkDrive, Func<string, FileAttributes> attributes, int hops)
    {
        if (hops > 32) { return "an attachment's path has too many links"; }
        var volume = path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase);
        var drive = path.Length >= 6 && path.StartsWith(@"\\?\", StringComparison.Ordinal) && char.IsAsciiLetter(path[4]) && path[5] == ':';
        if (!volume && !drive && !LocalPath(path)) { return NotLocal; }
        var root = Path.GetPathRoot(path)!;
        // A volume GUID (\\?\Volume{...}\) names one of this machine's own volumes; DriveInfo cannot read its kind.
        switch (volume ? false : networkDrive(drive ? root[4..] : root))
        {
            case true: return NotLocal;
            case null: return "cannot tell whether the attachment's drive is one of this machine's own disks";
        }
        var parts = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var at = root;
        for (var i = 0; i < parts.Length; i++)
        {
            var next = Path.Combine(at, parts[i]);
            try { if ((attributes(next) & FileAttributes.ReparsePoint) == 0) { at = next; continue; } }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; } // not there: opening it fails
            // Any other failure (denied, in use) hides whether this part is a link to a share: refuse rather than let the open follow it.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "cannot tell whether the attachment's path stays on this machine's own disks"; }
            if (!LinkTarget(next, out var target)) { return "cannot tell where a link on the attachment's path leads"; }
            if (target is not null)
            {
                var to = Path.IsPathFullyQualified(target) ? target : Path.GetFullPath(target, at);
                return Remote(Path.Combine([to, .. parts[(i + 1)..]]), networkDrive, attributes, hops + 1);
            }
            at = next;
        }
        return null;
    }

    // Where the link at `path` leads, as Windows stores it: false when it cannot be read; null target when the reparse point is not a link.
    // FileInfo.LinkTarget drops the \??\ of an absolute target, so \??\Volume{...}\ and \??\GLOBALROOT\Device\Mup\... came back as names
    // relative to the link's folder (#8737). An absolute target outside \??\ (\Device\...) is no drive path: it maps to \\?\GLOBALROOT\.
    static bool LinkTarget(string path, out string? target)
    {
        target = null;
        using var handle = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero); // read attributes; backup semantics, open the reparse point
        var buffer = new byte[16 * 1024];
        if (handle.IsInvalid || !DeviceIoControl(handle, 0x000900A8, IntPtr.Zero, 0, buffer, buffer.Length, out var read, IntPtr.Zero) || read < 8) { return false; }
        var tag = BitConverter.ToUInt32(buffer, 0);
        if (tag is not (0xA000000C or 0xA0000003)) { return true; } // a symlink or a junction; other reparse points open the file itself
        var names = tag == 0xA000000C ? 20 : 16;
        int offset = BitConverter.ToUInt16(buffer, 8), length = BitConverter.ToUInt16(buffer, 10);
        if (read < names + offset + length) { return false; }
        var name = Encoding.Unicode.GetString(buffer, names + offset, length);
        target = tag == 0xA000000C && (BitConverter.ToUInt32(buffer, 16) & 1) != 0 ? name
            : name.StartsWith(@"\??\", StringComparison.Ordinal) ? @"\\?\" + name[4..] : @"\\?\GLOBALROOT" + name;
        return true;
    }

    // Refusal checks a path, then the path is opened: a part of it swapped for a link to a share in between would be opened anyway. So the
    // opened handle's own final path is checked too, before a byte is read (#8705). Null when it is on one of this machine's own disks.
    public static string? OpenedRefusal(string? final, Func<string, bool?>? networkDrive = null)
    {
        const string Unknown = "cannot tell whether the opened attachment is on this machine's own disks";
        if (final is null) { return Unknown; }
        if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) { return NotLocal; }
        if (final.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) { return null; }
        if (final.Length < 7 || !final.StartsWith(@"\\?\", StringComparison.Ordinal) || !char.IsAsciiLetter(final[4]) || final[5] != ':' || final[6] != '\\') { return Unknown; }
        return (networkDrive ?? NetworkDrive)(final[4..7]) switch { true => NotLocal, false => null, null => Unknown };
    }

    // The handle's final path: \\?\C:\..., \\?\UNC\server\share\... for a share, or \\?\Volume{...}\... on a volume with no drive letter; null when unreadable.
    public static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        foreach (var kind in new[] { 0, 1 }) // VOLUME_NAME_DOS, then VOLUME_NAME_GUID
        {
            var n = GetFinalPathNameByHandle(handle, buffer, buffer.Length, kind);
            if (n >= buffer.Length) { buffer = new char[n + 1]; n = GetFinalPathNameByHandle(handle, buffer, buffer.Length, kind); } // a long path: n was the size it needs
            if (n > 0 && n < buffer.Length) { return new string(buffer, 0, n); }
        }
        return null;
    }

    [DllImport("kernel32", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern int GetFinalPathNameByHandle(SafeFileHandle file, char[] path, int size, int flags);

    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, int share, IntPtr security, int disposition, int flags, IntPtr template);

    [DllImport("kernel32", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

    static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Opens each named file, checks it may be sent (a full path, a good name, 1 byte to `max`) and hashes it, naming it as `put` does.
    // Throws ArgumentException when the caller's file is not one it may send.
    static async Task ForEachAsync(string peer, IReadOnlyList<string> paths, long max, CancellationToken ct, string? request, byte[]? key,
        Func<LiteFile, FileStream, Task> put)
    {
        if (paths.Count > AttachmentLimits.PerReply) { throw new ArgumentException($"at most {AttachmentLimits.PerReply} attachments go with one message"); }
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            if (!LocalPath(path)) { throw new ArgumentException("an attachment must be a full path to a file on this machine's own disks"); }
            var name = Path.GetFileName(path);
            if (!GoodName(name)) { throw new ArgumentException($"the attachment's name must be at most {AttachmentLimits.Name} bytes, with no control characters"); }
            if (Refusal(path) is { } why) { throw new ArgumentException(why); }
            FileStream file;
            try { file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { throw new ArgumentException($"cannot read the attachment {name} ({e.GetType().Name})"); }
            await using (file)
            {
                if (OperatingSystem.IsWindows() && OpenedRefusal(FinalPath(file.SafeFileHandle)) is { } opened) { throw new ArgumentException(opened); }
                if (file.Length <= 0 || file.Length > max) { throw new ArgumentException($"{name} must be a file of 1 byte to {max / (1024 * 1024)} MiB"); }
                var size = file.Length;
                var sha = Attachments.Base64Url(await SHA256.HashDataAsync(file, ct));
                var id = key is null || request is null ? Guid.NewGuid().ToString("D") : Id(key, peer, request, i, name, size, sha);
                await put(new(id, name, size, sha), file);
            }
        }
    }

    // Puts each named file in the store under `peer`, or throws ArgumentException (the caller's file is not one it may send) or
    // InvalidOperationException (the store cannot take it), having discarded any it put. A file that changes while it is read is refused
    // by the store's sha256 check.
    // With a `key`, each file's id is derived from it, the request and the file: a retry of the same request with the same files names the
    // same ids, so the store answers one already taken as complete and the inbox finds the first attempt's staged files (the same mail).
    public static async Task<IReadOnlyList<LiteFile>> PutAsync(AttachmentStore store, string peer, IReadOnlyList<string> paths, CancellationToken ct,
        string? request = null, byte[]? key = null)
    {
        var put = new List<LiteFile>();
        try
        {
            await ForEachAsync(peer, paths, AttachmentLimits.DirectBytes, ct, request, key, async (f, file) =>
            {
                var state = store.Start(peer, new AttachmentStart { Attachment = f.Id, Name = f.Name, Type = AttachmentFiles.MimeType(f.Name), Size = f.Size, Sha256 = f.Sha256 }, direct: true);
                put.Add(f);
                if (state.Complete) { return; }
                // From the start: the store skips chunks it already has from an earlier attempt.
                file.Position = 0;
                var buffer = new byte[AttachmentLimits.Chunk];
                long offset = 0;
                while (offset < f.Size)
                {
                    var n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, f.Size - offset)), ct);
                    if (n == 0) { throw new ArgumentException($"{f.Name} changed while it was read; send it again"); }
                    store.Chunk(peer, new AttachmentChunk { Attachment = f.Id, Offset = offset, Data = Convert.ToBase64String(buffer, 0, n) });
                    offset += n;
                }
            });
            return put;
        }
        catch
        {
            Discard(store, peer, put);
            throw;
        }
    }

    // S2: hashes and names each file as PutAsync does, for a send to another machine; the caller seals each into the blob store by path.
    public static async Task<IReadOnlyList<(LiteFile File, string Path)>> HashAsync(string peer, IReadOnlyList<string> paths, long max, CancellationToken ct,
        string request, byte[] key)
    {
        var hashed = new List<(LiteFile, string)>();
        await ForEachAsync(peer, paths, Math.Min(max, AttachmentLimits.BlobBytes), ct, request, key, (f, file) => { hashed.Add((f, file.Name)); return Task.CompletedTask; });
        return hashed;
    }

    static string Id(byte[] key, string peer, string request, int index, string name, long size, string sha)
    {
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"agent-bridge file id v1\n{peer}\n{request}\n{index}\n{sha}\n{size}\n{name}"));
        var bytes = mac[..16];
        bytes[7] = (byte)(bytes[7] & 0x0F | 0x40);
        bytes[8] = (byte)(bytes[8] & 0x3F | 0x80);
        return new Guid(bytes).ToString("D");
    }

    public static void Discard(AttachmentStore store, string peer, IReadOnlyList<LiteFile> files)
    {
        foreach (var f in files) { store.Discard(peer, f.Id); }
    }

    // S2, on the target host: Op from a present host of this account (LiteKill's channel rule), with messaging on. Starts each file's fetch
    // from the blob store into this host's attachment store under the sending agent's principal (the sending host's device id, from the
    // channel, and the session it names), or reports how far an earlier start has got. Fetching runs in the store; asking again is how the
    // sender waits. Only that agent's signed message can then claim them (LiteDeliver); unclaimed, they expire with the store's hold.
    public sealed class Receiver(ILiteMode mode, Func<AttachmentStore?> store)
    {
        public object Serve(LiteChannel channel, JsonElement data)
        {
            if (channel.Untrusted is { } why) { return new { refused = why }; }
            if (!mode.On) { return new { refused = LiteReceiver.Off }; }
            if (store() is not { BlobBytes: > 0 } s) { return new { refused = Unsupported }; }
            if (data.ValueKind != JsonValueKind.Object || Text(data, "session") is not { Length: > 0 and <= 256 } session || session.Any(char.IsControl)
                || ReadList(data, "files", blob: true) is not { } files) { return new { refused = LiteReceiver.Malformed }; }
            var peer = Peer(channel.PeerId, session);
            var states = new List<object>();
            foreach (var (f, blob) in files)
            {
                try
                {
                    var state = s.Start(peer, new AttachmentStart { Attachment = f.Id, Name = f.Name, Type = AttachmentFiles.MimeType(f.Name), Size = f.Size, Sha256 = f.Sha256, Blob = blob });
                    states.Add(new { id = f.Id, received = state.Received, complete = state.Complete });
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException) { states.Add(new { id = f.Id, error = e.Message }); }
            }
            return new { files = states };
        }
    }
}