using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Transport;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host;

public enum ReplyClaimState { Acquired, Claimed, Delivered, Unconfirmed, Released, Expired, RequestReused, Stale, Full, Unavailable }
public sealed record ReplyClaimResult(ReplyClaimState State, Guid Generation = default);

// Immediate local reply authority only: no payload, queue, injector evidence or network state.
public sealed class ReplyClaimLedger
{
    public const string FolderName = "reply-claims", JournalName = "journal.bin",
        MarkerName = "reply-claims-marker.bin", MigrationName = "reply-claims-migration.bin";
    const int MaxBytes = 8 * 1024 * 1024, FrameRoom = 4 + 8192 + 32;
    static readonly string Genesis = new('0', 64);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, MaxDepth = 8 };
    sealed record Control(int V, string Profile, string Phase, long Sequence, string Hash);
    sealed record Row(int V, long Sequence, string Previous, string Session, string Request, string Text,
        string Attachments, Guid Generation, DateTimeOffset First, ReplyClaimState State);
    sealed record Replay(Dictionary<(string, string), Row> Rows, Control Tip);
    readonly object gate = new();
    readonly string profile, folder, path, markerPath, migrationPath, binding;
    readonly P256KeyPair key;
    readonly Action<string> log;
    readonly Action<string, byte[]> write;
    readonly Action<string> sync;
    readonly TimeProvider time;
    readonly int maxClaims, maxBytes;
    byte[]? frameKey;
    bool failed;

    public ReplyClaimLedger(string profileFolder, P256KeyPair key, Action<string> log, TimeProvider? time = null)
        : this(profileFolder, key, log, time, null) { }
    internal ReplyClaimLedger(string profileFolder, P256KeyPair key, Action<string> log, TimeProvider? time,
        Action<string, byte[]>? write, int maxClaims = 4096, Action<string>? sync = null, int maxBytes = MaxBytes)
    {
        if (maxClaims is < 1 or > 4096) { throw new ArgumentOutOfRangeException(nameof(maxClaims)); }
        if (maxBytes is < 4 * FrameRoom or > MaxBytes) { throw new ArgumentOutOfRangeException(nameof(maxBytes)); }
        this.maxBytes = maxBytes;
        profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileFolder)); folder = Path.Combine(profile, FolderName);
        path = Path.Combine(folder, JournalName); markerPath = Path.Combine(profile, MarkerName);
        migrationPath = Path.Combine(profile, MigrationName);
        binding = Hash(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? profile.ToUpperInvariant() : profile));
        this.key = key; this.log = log; this.time = time ?? TimeProvider.System; this.maxClaims = maxClaims;
        this.write = write ?? ((file, bytes) => DeviceMacFile.Write(file, bytes, log, writeThrough: true));
        this.sync = sync ?? SyncDirectory;
    }

    public bool Initialize() => Run(() =>
    {
        var migration = ReadControl(migrationPath);
        var marker = ReadControl(markerPath);
        if (migration is null)
        {
            if (marker is null && Directory.Exists(folder)) { throw new InvalidDataException("unwitnessed store"); }
            migration = new(1, binding, "initializing", 0, Genesis); Save(migrationPath, migration);
        }
        if (migration.Phase is not ("initializing" or "complete")) { throw new InvalidDataException("migration phase"); }
        if (marker is null)
        {
            if (migration.Phase == "complete" || File.Exists(path)) { throw new InvalidDataException("missing marker"); }
            marker = new(1, binding, "initializing", 0, Genesis); Save(markerPath, marker);
        }
        if (marker.Phase == "initializing")
        {
            if (migration.Phase == "complete" || marker.Sequence != 0 || marker.Hash != Genesis)
            { throw new InvalidDataException("inconsistent genesis"); }
            if (!File.Exists(path))
            {
                PrivateFolder.Ensure(folder);
                using var empty = PrivateFolder.CreateNew(path);
                if (OperatingSystem.IsWindows()) { AgentAuditLog.NarrowFileWindows(path); }
                empty.Flush(true);
            }
            sync(folder); sync(profile); // also on resume: a crashed run may have left the new entries unsynced
            if (Load(marker).Tip.Sequence != 0) { throw new InvalidDataException("nonempty genesis"); }
            marker = marker with { Phase = "active" }; Save(markerPath, marker);
        }
        if (marker.Phase != "active") { throw new InvalidDataException("marker phase"); }
        _ = Load(marker);
        if (migration.Phase != "complete") { Save(migrationPath, migration with { Phase = "complete" }); }
        return true;
    }, false);

    public ReplyClaimResult Acquire(string session, string request, string textHash, string attachmentHash)
    {
        Validate(session, request);
        if (!Digest(textHash) || !Digest(attachmentHash)) { throw new ArgumentException("reply hashes must be SHA-256 hex"); }
        return Transaction(state =>
        {
            var id = Hash(Encoding.UTF8.GetBytes(request));
            state.Rows.TryGetValue((session, id), out var old);
            if (old is not null && Live(old))
            {
                if (old.Text == textHash.ToUpperInvariant() && old.Attachments == attachmentHash.ToUpperInvariant())
                { return new(old.State, old.Generation); }
                log("reply claim refused (request-reused)"); return new(ReplyClaimState.RequestReused);
            }
            if (state.Rows.Values.Count(r => r.Session == session && Live(r)) >= maxClaims)
            { log("reply claim refused (capacity)"); return new(ReplyClaimState.Full); }
            if (old is not null && old.State is not (ReplyClaimState.Released or ReplyClaimState.Expired))
            { state = Append(state, old with { State = ReplyClaimState.Expired }); }
            var row = new Row(1, 0, Genesis, session, id, textHash.ToUpperInvariant(), attachmentHash.ToUpperInvariant(),
                Guid.NewGuid(), time.GetUtcNow(), ReplyClaimState.Claimed);
            _ = Append(state, row); return new(ReplyClaimState.Acquired, row.Generation);
        });
    }

    public ReplyClaimResult Complete(string session, string request, Guid generation, bool delivered) =>
        Change(session, request, generation, delivered ? ReplyClaimState.Delivered : ReplyClaimState.Unconfirmed, false);
    public ReplyClaimResult Release(string session, string request, Guid generation, bool noKeysSent) =>
        Change(session, request, generation, noKeysSent ? ReplyClaimState.Released : ReplyClaimState.Unconfirmed, noKeysSent);

    ReplyClaimResult Change(string session, string request, Guid generation, ReplyClaimState next, bool noKeysSent)
    {
        Validate(session, request);
        return Transaction(state =>
        {
            if (!state.Rows.TryGetValue((session, Hash(Encoding.UTF8.GetBytes(request))), out var old)
                || old.Generation != generation || !Live(old)) { return new(ReplyClaimState.Stale); }
            if (old.State == ReplyClaimState.Delivered || old.State == next
                || (old.State == ReplyClaimState.Unconfirmed && next == ReplyClaimState.Released)) { return new(old.State, old.Generation); }
            _ = Append(state, old with { State = next }); return new(next, generation);
        }, new(noKeysSent ? ReplyClaimState.Unavailable : ReplyClaimState.Unconfirmed, generation));
    }

    ReplyClaimResult Transaction(Func<Replay, ReplyClaimResult> change, ReplyClaimResult? unavailable = null) => Run(() =>
    {
        if (ReadControl(migrationPath)?.Phase != "complete" || ReadControl(markerPath) is not { Phase: "active" } marker)
        { throw new InvalidDataException("migration not complete"); }
        return change(Load(marker));
    }, unavailable ?? new(ReplyClaimState.Unavailable));

    T Run<T>(Func<T> operation, T unavailable)
    {
        lock (gate)
        {
            if (failed) { return unavailable; }
            try { PrivateFolder.Ensure(profile); using var held = AgentAuditLog.Lock(markerPath); return operation(); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException
                or JsonException or System.Security.SecurityException)
            { failed = true; log($"reply claim ledger unavailable ({e.GetType().Name}); delivery must hold"); return unavailable; }
        }
    }

    Replay Load(Control marker)
    {
        CheckPrivate(path); CheckPrivate(folder);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read); // writable, so Flush(true) reaches disk
        if (stream.Length > maxBytes) { throw new InvalidDataException("journal bound"); }
        var tip = marker with { Sequence = 0, Hash = Genesis };
        var covered = marker.Sequence == 0 && marker.Hash == Genesis;
        var snapshotEnd = -1L;
        Dictionary<(string, string), Row> rows = [];
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        while (stream.Position < stream.Length)
        {
            var start = stream.Position == 0;
            var length = reader.ReadInt32();
            if (length is < 1 or > 8192) { throw new InvalidDataException("frame length"); }
            var bytes = new byte[length]; stream.ReadExactly(bytes);
            var tag = new byte[32]; stream.ReadExactly(tag);
            if (!CryptographicOperations.FixedTimeEquals(tag, FrameTag(bytes)))
            { throw new InvalidDataException("frame authentication"); }
            var row = JsonSerializer.Deserialize<Row>(bytes, Json) ?? throw new InvalidDataException("missing row");
            if (start && row.V == 2 && row.Sequence > 1 && Digest(row.Previous) && row.Session.StartsWith("snapshot ", StringComparison.Ordinal)
                && int.TryParse(row.Session.AsSpan(9), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {   // authenticated compaction snapshot: continues the chain the marker last witnessed, once all its rows are read
                tip = tip with { Sequence = row.Sequence - 1, Hash = row.Previous };
                if (tip.Sequence == marker.Sequence && tip.Hash == marker.Hash) { snapshotEnd = row.Sequence + count; }
            }
            else if (row.V != 1) { throw new InvalidDataException("invalid row"); }
            if (row.Sequence != tip.Sequence + 1 || row.Previous != tip.Hash
                || string.IsNullOrWhiteSpace(row.Session) || row.Session.Length > 1024 || !Digest(row.Request)
                || !Digest(row.Text) || !Digest(row.Attachments) || row.Generation == Guid.Empty || row.First.Offset != TimeSpan.Zero
                || row.State is not (ReplyClaimState.Claimed or ReplyClaimState.Delivered or ReplyClaimState.Unconfirmed
                    or ReplyClaimState.Released or ReplyClaimState.Expired))
            { throw new InvalidDataException("invalid row"); }
            if (row.V == 1) { rows[(row.Session, row.Request)] = row; }
            tip = tip with { Sequence = row.Sequence, Hash = Hash(bytes) };
            if ((tip.Sequence == marker.Sequence && tip.Hash == marker.Hash) || tip.Sequence == snapshotEnd) { covered = true; }
        }
        if (!covered) { throw new InvalidDataException("missing high-water chain"); }
        if (tip.Sequence != marker.Sequence)
        {
            if (marker.Phase != "active") { throw new InvalidDataException("nonempty genesis"); }
            stream.Flush(true); Save(markerPath, tip); // an appender that died before its disk flush can leave the tail cached only
        }
        return new(rows, tip);
    }

    Replay Append(Replay state, Row row)
    {
        CheckPrivate(path);
        if (new FileInfo(path).Length > maxBytes - FrameRoom) { state = Compact(state); }
        row = row with { Sequence = state.Tip.Sequence + 1, Previous = state.Tip.Hash };
        string hash;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.Seek(0, SeekOrigin.End); hash = WriteFrame(stream, row); stream.Flush(true);
        }
        var tip = state.Tip with { Sequence = row.Sequence, Hash = hash };
        Save(markerPath, tip);
        state.Rows[(row.Session, row.Request)] = row; return new(state.Rows, tip);
    }

    // Rewrites only live rows behind an authenticated snapshot frame that links to the old tip, then swaps the file in.
    // A crash before the marker save is covered by that link; a restored older journal fails the marker high-water check.
    Replay Compact(Replay state)
    {
        var temp = path + ".tmp"; File.Delete(temp);
        Dictionary<(string, string), Row> rows = [];
        var tip = state.Tip;
        using (var stream = PrivateFolder.CreateNew(temp))
        {
            if (OperatingSystem.IsWindows()) { AgentAuditLog.NarrowFileWindows(temp); }
            var lives = state.Rows.Values.Where(Live).OrderBy(r => r.Sequence).ToList();
            var header = new Row(2, tip.Sequence + 1, tip.Hash, $"snapshot {lives.Count}", Genesis, Genesis, Genesis,
                Guid.NewGuid(), time.GetUtcNow(), ReplyClaimState.Expired);
            tip = tip with { Sequence = header.Sequence, Hash = WriteFrame(stream, header) };
            foreach (var live in lives)
            {
                var row = live with { Sequence = tip.Sequence + 1, Previous = tip.Hash };
                tip = tip with { Sequence = row.Sequence, Hash = WriteFrame(stream, row) };
                rows[(row.Session, row.Request)] = row;
            }
            if (stream.Length > maxBytes / 2) { throw new IOException("journal full of live claims"); }
            stream.Flush(true);
        }
        File.Move(temp, path, overwrite: true); sync(folder);
        Save(markerPath, tip); log("reply claim journal compacted");
        return new(rows, tip);
    }

    string WriteFrame(Stream stream, Row row)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(row, Json);
        if (bytes.Length > 8192) { throw new IOException("frame too large"); }
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(bytes.Length); writer.Write(bytes); writer.Write(FrameTag(bytes)); writer.Flush();
        return Hash(bytes);
    }

    Control? ReadControl(string file)
    {
        try { CheckPrivate(file); }
        catch (FileNotFoundException) { return null; }
        using var stream = File.OpenRead(file);
        if (stream.Length is < 33 or > 1024) { throw new InvalidDataException("control size"); }
        var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes);
        var body = bytes[..^32];
        if (!CryptographicOperations.FixedTimeEquals(bytes[^32..], DeviceMacFile.Mac(body, key, Encoding.UTF8.GetBytes(Path.GetFileName(file)))))
        { throw new CryptographicException("control authentication"); }
        var control = JsonSerializer.Deserialize<Control>(body, Json) ?? throw new InvalidDataException("missing control");
        if (control.V != 1 || control.Profile != binding || control.Sequence < 0 || !Digest(control.Hash))
        { throw new InvalidDataException("control binding"); }
        return control;
    }
    void Save(string file, Control control)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(control, Json);
        write(file, [.. body, .. DeviceMacFile.Mac(body, key, Encoding.UTF8.GetBytes(Path.GetFileName(file)))]);
        sync(Path.GetDirectoryName(file)!);
    }
    // Replay adopts frames past the marker, so an unkeyed checksum would let a journal-only writer forge them.
    byte[] FrameTag(byte[] bytes) =>
        HMACSHA256.HashData(frameKey ??= DeviceMacFile.Mac(Encoding.UTF8.GetBytes(binding), key, "reply-claims-frame"u8), bytes);
    // Unix makes a create or rename durable only once its directory is fsynced. Windows has no managed directory flush:
    // controls instead replace write-through, which also hardens the earlier creates logged ahead of it (NTFS orders metadata).
    static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) { return; }
        var closeOnExec = OperatingSystem.IsLinux() ? 0x80000 : OperatingSystem.IsMacOS() ? 0x1000000 : 0;
        using var handle = new SafeFileHandle((nint)OpenUnix(directory, closeOnExec), ownsHandle: true);
        if (handle.IsInvalid || SyncUnix(handle) != 0) { throw new IOException($"claim directory sync failed ({Marshal.GetLastPInvokeError()})"); }
    }
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] static extern int OpenUnix(string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] static extern int SyncUnix(SafeFileHandle handle);
    bool Live(Row row) => row.State is not (ReplyClaimState.Released or ReplyClaimState.Expired)
        && time.GetUtcNow() - row.First < TimeSpan.FromHours(24);
    static void CheckPrivate(string file)
    {
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0
            || !(Directory.Exists(file) ? PrivateFolder.IsPrivate(file) : DeviceMacFile.IsPrivate(file)))
        { throw new InvalidDataException("claim evidence is not private"); }
    }
    static void Validate(string session, string request)
    {
        if (string.IsNullOrWhiteSpace(session) || session.Length > 1024 || string.IsNullOrWhiteSpace(request) || request.Length > 4096)
        { throw new ArgumentException("canonical session and request required"); }
    }
    static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
