using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Transport;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host;

public enum ReplyClaimState { Acquired, Claimed, Delivered, Unconfirmed, Released, Expired, RequestReused, Stale, Full, Unavailable, Missing, Queued }
public sealed record ReplyClaimResult(ReplyClaimState State, Guid Generation = default);

// Reply identity authority only: no payload, injector evidence or network state.
public sealed partial class ReplyClaimLedger
{
    public const string FolderName = "reply-claims", JournalName = "journal.bin",
        MarkerName = "reply-claims-marker.bin", MigrationName = "reply-claims-migration.bin";
    const int MaxBytes = 8 * 1024 * 1024;
    static readonly string Genesis = new('0', 64);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, MaxDepth = 8 };
    sealed record Control(int V, string Profile, string Phase, long Sequence, string Hash);
    sealed record QueueBinding(Guid Request, string Peer);
    sealed record Row(int V, long Sequence, string Previous, string Session, string Request, string Text,
        string Attachments, Guid Generation, DateTimeOffset First, ReplyClaimState State, QueueBinding? Queue = null);
    sealed record Replay(Dictionary<(string, string), Row> Rows, Control Tip, int Frames = 0, long Length = 0, bool HasSnapshot = false);
    readonly object gate = new();
    readonly string profile, folder, path, markerPath, migrationPath, binding;
    readonly P256KeyPair key;
    readonly Action<string> log;
    readonly Action<string, byte[]> write;
    readonly Action<string> sync;
    readonly Action<string, string, string> replace;
    readonly Action<TimeSpan>? wait;
    readonly TimeProvider time;
    readonly int maxClaims, maxBytes;
    readonly long compactBytes;
    byte[]? frameKey;
    bool failed;
    internal Func<string, Guid, string, DateTimeOffset?>? QueueCompleted { get; set; }

    public ReplyClaimLedger(string profileFolder, P256KeyPair key, Action<string> log, TimeProvider? time = null)
        : this(profileFolder, key, log, time, null) { }
    internal ReplyClaimLedger(string profileFolder, P256KeyPair key, Action<string> log, TimeProvider? time,
        Action<string, byte[]>? write, int maxClaims = 4096, Action<string>? sync = null, long compactBytes = MaxBytes / 2,
        Action<string, string, string>? replace = null, int maxBytes = MaxBytes, Action<TimeSpan>? wait = null)
    {
        this.wait = wait;
        if (maxBytes is < 1 or > MaxBytes) { throw new ArgumentOutOfRangeException(nameof(maxBytes)); }
        this.maxBytes = maxBytes;
        this.compactBytes = compactBytes; this.replace = replace ?? ((source, target, backup) => File.Replace(source, target, backup));
        if (maxClaims is < 1 or > 4096) { throw new ArgumentOutOfRangeException(nameof(maxClaims)); }
        profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileFolder)); folder = Path.Combine(profile, FolderName);
        path = Path.Combine(folder, JournalName); markerPath = Path.Combine(profile, MarkerName);
        migrationPath = Path.Combine(profile, MigrationName);
        binding = Hash(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? profile.ToUpperInvariant() : profile));
        this.key = key; this.log = log; this.time = time ?? TimeProvider.System; this.maxClaims = maxClaims;
        // The replace is atomic (a fresh temporary, then one rename), so trying it again after a sharing violation repeats nothing.
        this.write = write ?? ((file, bytes) => Briefly(() => { DeviceMacFile.Write(file, bytes, log, writeThrough: true); return 0; }));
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

    public ReplyClaimResult Acquire(string session, string request, string textHash, string attachmentHash) =>
        Read(session, request, textHash, attachmentHash, acquire: true);

    public ReplyClaimResult Find(string session, string request, string textHash, string attachmentHash) =>
        Read(session, request, textHash, attachmentHash, acquire: false);

    internal ReplyClaimResult Queue(string session, string request, string textHash, string attachmentHash, Guid uuid, string peer) =>
        Read(session, request, textHash, attachmentHash, acquire: true, queued: new(uuid, peer));
    ReplyClaimResult Read(string session, string request, string textHash, string attachmentHash, bool acquire, QueueBinding? queued = null)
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
            if (!acquire) { return new(ReplyClaimState.Missing); }
            if (state.Rows.Values.Count(r => r.Session == session && Live(r)) >= maxClaims)
            { log("reply claim refused (capacity)"); return new(ReplyClaimState.Full); }
            if (old is not null && old.State is not (ReplyClaimState.Released or ReplyClaimState.Expired))
            { state = Append(state, old with { State = ReplyClaimState.Expired }); }
            var row = new Row(1, 0, Genesis, session, id, textHash.ToUpperInvariant(), attachmentHash.ToUpperInvariant(),
                Guid.NewGuid(), time.GetUtcNow(), queued is null ? ReplyClaimState.Claimed : ReplyClaimState.Queued, queued);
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
                || old.State == ReplyClaimState.Queued && next == ReplyClaimState.Unconfirmed
                || (old.State == ReplyClaimState.Unconfirmed && next == ReplyClaimState.Released)) { return new(old.State, old.Generation); }
            _ = Append(state, old with { State = next }); return new(next, generation);
        }, new(noKeysSent ? ReplyClaimState.Unavailable : ReplyClaimState.Unconfirmed, generation));
    }

    ReplyClaimResult Transaction(Func<Replay, ReplyClaimResult> change, ReplyClaimResult? unavailable = null) => Run(() =>
    {
        if (ReadControl(migrationPath)?.Phase != "complete" || ReadControl(markerPath) is not { Phase: "active" } marker)
        { throw new InvalidDataException("migration not complete"); }
        return change(Compacted(Load(marker)));
    }, unavailable ?? new(ReplyClaimState.Unavailable));

    T Run<T>(Func<T> operation, T unavailable)
    {
        lock (gate)
        {
            if (failed) { return unavailable; }
            var locked = false;
            try { PrivateFolder.Ensure(profile); using var held = AgentAuditLog.Lock(markerPath); locked = true; return operation(); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException
                or JsonException or System.Security.SecurityException)
            {
                // #7789: with the profile lock not taken, nothing was read or written, so only this call holds and the next
                // asks again. Latching here let one busy lock file refuse every person reply until the host restarted.
                if (!locked && e is IOException or UnauthorizedAccessException)
                { log($"reply claim ledger busy ({e.GetType().Name}); this reply holds"); return unavailable; }
                failed = true; log($"reply claim ledger unavailable ({e.GetType().Name}); delivery must hold"); return unavailable;
            }
        }
    }

    // #7789: a scanner, indexer or backup briefly holds a file it has just seen written. An open changes nothing, so it is
    // tried again for the same bounded wait the answer ledger uses (#1389), rather than failing the transaction and, through
    // the latch above, every reply after it. A missing file is not transient; a failure that outlasts the wait still holds.
    T Briefly<T>(Func<T> open) => AgentBridge.Host.Delivery.AttemptLedger.Transient(open, wait);

    Replay Load(Control marker, string? file = null)
    {
        file ??= path; CheckPrivate(file); CheckPrivate(folder);
        using var stream = Briefly(() => new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)); // writable, so Flush(true) reaches disk
        if (stream.Length > maxBytes) { throw new InvalidDataException("journal bound"); }
        var tip = marker with { Sequence = 0, Hash = Genesis };
        var covered = marker.Sequence == 0 && marker.Hash == Genesis;
        Dictionary<(string, string), Row> rows = [];
        int frames = 0, owed = 0;
        var hasSnapshot = false;
        while (stream.Position < stream.Length)
        {
            var start = stream.Position;
            if (ReadFrame(stream) is not { } bytes)
            {
                // A crashed append leaves at most one cut frame at EOF, never one the marker or a snapshot vouched for.
                // Genesis appends nothing, so any bytes there are unexplained.
                if (!covered || owed > 0 || marker.Phase != "active") { throw new InvalidDataException("incomplete frame"); }
                stream.SetLength(start); stream.Flush(true); log("reply claim journal torn tail dropped"); break;
            }
            if (frames++ == 0 && IsSnapshot(bytes))
            {
                var snapshot = JsonSerializer.Deserialize<Snapshot>(bytes, Json) ?? throw new InvalidDataException("missing snapshot");
                if (snapshot.V != 1 || snapshot.Sequence < 1 || !Digest(snapshot.Previous) || snapshot.Claims < 0)
                { throw new InvalidDataException("invalid snapshot"); }
                hasSnapshot = true;
                covered |= snapshot.Sequence - 1 == marker.Sequence && snapshot.Previous == marker.Hash;
                tip = tip with { Sequence = snapshot.Sequence, Hash = Hash(bytes) }; owed = snapshot.Claims;
                if (tip.Sequence == marker.Sequence && tip.Hash == marker.Hash) { covered = true; }
                continue;
            }
            var row = JsonSerializer.Deserialize<Row>(bytes, Json) ?? throw new InvalidDataException("missing row");
            if (row.V != 1 || row.Sequence != tip.Sequence + 1 || row.Previous != tip.Hash
                || string.IsNullOrWhiteSpace(row.Session) || row.Session.Length > 1024 || !Digest(row.Request)
                || !Digest(row.Text) || !Digest(row.Attachments) || row.Generation == Guid.Empty || row.First.Offset != TimeSpan.Zero
                || row.State is not (ReplyClaimState.Claimed or ReplyClaimState.Delivered or ReplyClaimState.Unconfirmed
                    or ReplyClaimState.Released or ReplyClaimState.Expired or ReplyClaimState.Queued))
            { throw new InvalidDataException("invalid row"); }
            rows[(row.Session, row.Request)] = row; owed = Math.Max(0, owed - 1);
            tip = tip with { Sequence = row.Sequence, Hash = Hash(bytes) };
            if (tip.Sequence == marker.Sequence && tip.Hash == marker.Hash) { covered = true; }
        }
        if (!covered || owed > 0) { throw new InvalidDataException("missing high-water chain"); }
        if (file == path && tip.Sequence != marker.Sequence)
        {
            if (marker.Phase != "active") { throw new InvalidDataException("nonempty genesis"); }
            stream.Flush(true); Save(markerPath, tip); // an appender that died before its disk flush can leave the tail cached only
        }
        return new(rows, tip, frames, stream.Length, hasSnapshot);
    }

    Replay Append(Replay state, Row row)
    {
        row = row with { Sequence = state.Tip.Sequence + 1, Previous = state.Tip.Hash };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(row, Json);
        CheckPrivate(path);
        using (var stream = Briefly(() => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None)))
        {
            if (stream.Length > maxBytes - bytes.Length - 36) { throw new IOException("journal full; compaction required"); }
            stream.Seek(0, SeekOrigin.End);
            WriteFrame(stream, bytes); stream.Flush(true);
        }
        var tip = state.Tip with { Sequence = row.Sequence, Hash = Hash(bytes) };
        Save(markerPath, tip);
        state.Rows[(row.Session, row.Request)] = row; return new(state.Rows, tip);
    }

    Control? ReadControl(string file)
    {
        try { CheckPrivate(file); }
        catch (FileNotFoundException) { return null; }
        using var stream = Briefly(() => File.OpenRead(file));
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
        && (row.State == ReplyClaimState.Queued
            // Only durable terminal evidence starts retention; missing evidence keeps the reservation indefinitely.
            ? row.Queue is not { } queued || QueueCompleted?.Invoke(row.Session, queued.Request, queued.Peer) is not { } at ||
                time.GetUtcNow() - at < TimeSpan.FromHours(24)
            : time.GetUtcNow() - row.First < TimeSpan.FromHours(24));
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
