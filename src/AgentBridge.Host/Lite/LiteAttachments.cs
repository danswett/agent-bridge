using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Lite;

// One file an agent sent with a message (Chief m59, slice S1): already in the receiving host's attachment store under the sender's
// principal, by Id. The signed data binds Name, Size and Sha256 (base64url, as AttachmentStart), never the Id, so a retry that puts the
// same files again under new ids is the same message.
public sealed record LiteFile(string Id, string Name, long Size, string Sha256);

// Agent-to-agent attachments, slice S1: files an agent sends with a message to a headless session on this same machine. The host reads
// each file the caller names, checks it as an owner upload from this machine's own app is checked (AttachmentLimits: at most PerReply files
// of DirectBytes each), and puts it in its attachment store under the sender's principal: the peer the inbox claims it as (#7518's custody).
// Another machine, and a typed session, refuse them for now (Unsupported).
public static class LiteAttachments
{
    public const string Unsupported = "unsupported:attachments";
    public const string Remote = "attachments go only to a session on this machine for now; nothing was sent";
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
    public static IReadOnlyList<LiteFile>? Read(JsonElement data)
    {
        if (!data.TryGetProperty(Field, out var list) || list.ValueKind == JsonValueKind.Null) { return []; }
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > AttachmentLimits.PerReply) { return null; }
        var files = new List<LiteFile>();
        foreach (var f in list.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.Object || Text(f, "id") is not { } id || !Guid.TryParseExact(id, "D", out var parsed) || parsed.ToString("D") != id
                || Text(f, "name") is not { } name || Text(f, "sha256") is not { } sha || Attachments.Sha256(sha) is null
                || !f.TryGetProperty("size", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt64(out var size)
                || size is <= 0 or > AttachmentLimits.DirectBytes || !GoodName(name) || files.Any(x => x.Id == id)) { return null; }
            files.Add(new(id, name, size, sha));
        }
        return files;
    }

    public static void Write(Dictionary<string, object?> message, IReadOnlyList<LiteFile> files)
    {
        if (files.Count > 0) { message[Field] = files.Select(f => new Dictionary<string, object> { ["id"] = f.Id, ["name"] = f.Name, ["size"] = f.Size, ["sha256"] = f.Sha256 }).ToList(); }
    }

    // A name the person would see: what an owner upload may be called, and no control characters (a name is one line in a prompt).
    static bool GoodName(string name) => !string.IsNullOrWhiteSpace(name) && Encoding.UTF8.GetByteCount(name) <= AttachmentLimits.Name && !name.Any(char.IsControl);

    static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Puts each named file in the store under `peer`, or throws ArgumentException (the caller's file is not one it may send) or
    // InvalidOperationException (the store cannot take it), having discarded any it put. A file that changes while it is read is refused
    // by the store's sha256 check.
    // With a `key`, each file's id is derived from it, the request and the file: a retry of the same request with the same files names the
    // same ids, so the store answers one already taken as complete and the inbox finds the first attempt's staged files (the same mail).
    public static async Task<IReadOnlyList<LiteFile>> PutAsync(AttachmentStore store, string peer, IReadOnlyList<string> paths, CancellationToken ct,
        string? request = null, byte[]? key = null)
    {
        if (paths.Count > AttachmentLimits.PerReply) { throw new ArgumentException($"at most {AttachmentLimits.PerReply} attachments go with one message"); }
        var put = new List<LiteFile>();
        try
        {
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) { throw new ArgumentException("an attachment must be a full path to a file"); }
                var name = Path.GetFileName(path);
                if (!GoodName(name)) { throw new ArgumentException($"the attachment's name must be at most {AttachmentLimits.Name} bytes, with no control characters"); }
                FileStream file;
                try { file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ArgumentException($"cannot read the attachment {name} ({e.GetType().Name})"); }
                await using (file)
                {
                    if (file.Length is <= 0 or > AttachmentLimits.DirectBytes) { throw new ArgumentException($"{name} must be a file of 1 byte to {AttachmentLimits.DirectBytes / (1024 * 1024)} MiB"); }
                    var size = file.Length;
                    var sha = Attachments.Base64Url(await SHA256.HashDataAsync(file, ct));
                    var id = key is null || request is null ? Guid.NewGuid().ToString("D") : Id(key, peer, request, put.Count, name, size, sha);
                    var state = store.Start(peer, new AttachmentStart { Attachment = id, Name = name, Type = AttachmentFiles.MimeType(name), Size = size, Sha256 = sha }, direct: true);
                    put.Add(new(id, name, size, sha));
                    if (state.Complete) { continue; }
                    // From the start: the store skips chunks it already has from an earlier attempt.
                    file.Position = 0;
                    var buffer = new byte[AttachmentLimits.Chunk];
                    long offset = 0;
                    while (offset < size)
                    {
                        var n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - offset)), ct);
                        if (n == 0) { throw new ArgumentException($"{name} changed while it was read; send it again"); }
                        store.Chunk(peer, new AttachmentChunk { Attachment = id, Offset = offset, Data = Convert.ToBase64String(buffer, 0, n) });
                        offset += n;
                    }
                }
            }
            return put;
        }
        catch
        {
            Discard(store, peer, put);
            throw;
        }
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
}
