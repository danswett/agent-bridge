using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

internal sealed class RelayOutboxMessage(DurableMessageBinding binding, long keyVersion, byte[] capsule, Lite.RoleSeatPut? seat = null)
{
    readonly byte[] capsule = capsule.ToArray();
    internal DurableMessageBinding Binding { get; } = binding;
    internal long KeyVersion { get; } = keyVersion;
    // The role seat the first attempt was resolved through (#6866, R2b), kept with the capsule: a retry re-puts it, never re-resolves.
    internal Lite.RoleSeatPut? Seat { get; } = seat;
    internal byte[] Capsule => capsule.ToArray();
}

internal sealed class RelayMessageOutbox : IDisposable
{
    const int MaxRecordBytes = 32 * 1024;
    static readonly byte[] Entropy = "agent-bridge relay sender outbox v1"u8.ToArray();
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 4,
    };
    sealed record Saved(int Version, DurableMessageBinding Binding, long KeyVersion, byte[] Digest, byte[] Capsule);
    // The seat beside a record names the capsule it was written with, so one left by an attempt whose record never landed is not
    // taken for another record under the same id (one an earlier host made after a rollback, say).
    sealed record SeatFile(string RoleId, int Epoch, string Holder, byte[] Capsule);
    readonly Lock gate = new();
    readonly string folder;
    readonly FileStream ownership;
    readonly Action<string, byte[]> write;
    bool disposed;

    internal RelayMessageOutbox(string folder, Action<string> log, Action<string, byte[]>? write = null)
    {
        this.folder = PrivateFolder.Ensure(Path.Combine(folder, "relay-message-outbox"),
            "the relay sender outbox", "no relay message is prepared");
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
        ownership = new FileStream(Path.Combine(this.folder, "writer.lock"), options);
        this.write = write ?? ((path, bytes) => DeviceMacFile.Write(path, bytes, log, writeThrough: true));
    }

    // Inert sender custody, not admission or a relay acceptance receipt. Resolve supplies a
    // trusted-roster key only for a new request; retries must survive unavailable/changed keys.
    internal RelayOutboxMessage Prepare(DurableMessageBinding binding, ReadOnlySpan<byte> message,
        Func<(byte[] PublicKey, long Version)> resolve, Func<byte[], byte[]>? wrap = null, Lite.RoleSeatPut? seat = null)
    {
        lock (gate)
        {
            Ready();
            if (binding is null || binding.Request == Guid.Empty) { throw new CapsuleException("binding"); }
            if (message.Length is < 1 or > DurableMessageCapsule.MaxPlaintextBytes) { throw new CapsuleException("size"); }
            var body = message.ToArray();
            try
            {
                var digest = SHA256.HashData(body);
                var original = Read(binding.Request);
                if (original is not null)
                {
                    // A retry names the same role or none, as the first did; the seat (and its epoch) the first held is what is put.
                    var held = ReadSeat(binding.Request, original.Capsule);
                    if (original.Binding != binding || !CryptographicOperations.FixedTimeEquals(original.Digest, digest) || held?.RoleId != seat?.RoleId)
                    { throw new CapsuleException("binding"); }
                    return Message(original, held);
                }
                var key = resolve();
                if (key.Version < 1) { throw new CapsuleException("key-unavailable"); }
                // O1: the capsule plaintext may wrap the text with its sender evidence; the digest stays over the text alone,
                // so a retry of the same text matches whatever evidence the first attempt sealed.
                var sealedText = wrap is null ? body : wrap(body);
                byte[] capsule;
                try { capsule = DurableMessageCapsule.Seal(sealedText, binding, key.PublicKey); }
                finally { if (!ReferenceEquals(sealedText, body)) { CryptographicOperations.ZeroMemory(sealedText); } }
                var saved = new Saved(1, binding, key.Version, digest, capsule);
                // The seat (R2b) is its own file beside the record, written first: the record stays the v1 one an earlier host reads
                // (it ignores the seat and puts as before), and a record is never left without the seat its send was made with. A
                // seat left by a new request whose record was never written goes before a send without one takes the id.
                var seatPath = SeatOf(binding.Request);
                if (seat is not null)
                {
                    var seatPlain = JsonSerializer.SerializeToUtf8Bytes(new SeatFile(seat.RoleId, seat.Epoch, seat.Holder, SHA256.HashData(capsule)), Json);
                    write(seatPath, Protect(seatPlain, unprotect: false));
                }
                else if (File.Exists(seatPath)) { File.Delete(seatPath); }
                var plain = JsonSerializer.SerializeToUtf8Bytes(saved, Json);
                try
                {
                    if (plain.Length > MaxRecordBytes) { throw new InvalidDataException("Relay sender record exceeds its byte bound."); }
                    // Nothing reaches a caller/relay before the protected, flushed commit. A
                    // failed/uncertain commit is explicit; a later attempt always re-reads disk.
                    write(FileOf(binding.Request), Protect(plain, unprotect: false));
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
                return Message(saved, seat);
            }
            finally { CryptographicOperations.ZeroMemory(body); }
        }
    }

    internal RelayOutboxMessage[] Pending()
    {
        lock (gate)
        {
            Ready();
            // File-system entries, not files only: a directory standing in for a record must reach
            // Read's plain-file guard and throw, or restart recovery silently drops the request.
            return Directory.EnumerateFileSystemEntries(folder, "*.bin").Select(path =>
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var request))
                { throw new InvalidDataException("Relay sender record has an invalid filename."); }
                return Message(Read(request) ?? throw new IOException("Relay sender record disappeared."), request);
            }).ToArray();
        }
    }

    string FileOf(Guid request) => Path.Combine(folder, request.ToString("N") + ".bin");
    string SeatOf(Guid request) => Path.Combine(folder, request.ToString("N") + ".seat");
    static RelayOutboxMessage Message(Saved saved, Lite.RoleSeatPut? seat) => new(saved.Binding, saved.KeyVersion, saved.Capsule, seat);
    RelayOutboxMessage Message(Saved saved, Guid request) => Message(saved, ReadSeat(request, saved.Capsule));

    Lite.RoleSeatPut? ReadSeat(Guid request, byte[] capsule)
    {
        var path = SeatOf(request);
        byte[] bytes;
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            { throw new InvalidDataException("Relay sender seat is not a plain file."); }
            bytes = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException) { return null; }
        if (bytes.Length is < 1 or > 4096) { throw new InvalidDataException("Invalid relay sender seat size."); }
        var seat = JsonSerializer.Deserialize<SeatFile>(Protect(bytes, unprotect: true), Json);
        if (seat is null || !Guid.TryParseExact(seat.RoleId, "D", out var id) || id.ToString("D") != seat.RoleId || seat.Epoch < 1 || !FleetSessionId.IsCanonical(seat.Holder) || seat.Capsule is not { Length: 32 })
        { throw new InvalidDataException("Relay sender seat is damaged."); }
        // Another capsule's seat is an orphan: this record was made without one.
        return CryptographicOperations.FixedTimeEquals(seat.Capsule, SHA256.HashData(capsule)) ? new Lite.RoleSeatPut(seat.RoleId, seat.Epoch, seat.Holder) : null;
    }

    Saved? Read(Guid request)
    {
        var path = FileOf(request);
        FileStream stream;
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            { throw new InvalidDataException("Relay sender record is not a plain file."); }
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (FileNotFoundException) { return null; }
        using (stream)
        {
            if (stream.Length is < 1 or > MaxRecordBytes + 4096) { throw new InvalidDataException("Invalid relay sender record size."); }
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var plain = Protect(bytes, unprotect: true);
            try
            {
                var saved = JsonSerializer.Deserialize<Saved>(plain, Json);
                if (saved is not { Version: 1, Binding: { Version: 1 }, KeyVersion: > 0, Digest.Length: 32, Capsule.Length: > 130 }
                    || saved.Capsule.Length > DurableMessageCapsule.MaxBytes || saved.Binding.Request != request)
                { throw new InvalidDataException("Relay sender record is damaged or incorrectly bound."); }
                return saved;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }

    static byte[] Protect(byte[] bytes, bool unprotect)
    {
        if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("The relay sender outbox requires DPAPI."); }
        return unprotect ? ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser) :
            ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
    }

    void Ready() => ObjectDisposedException.ThrowIf(disposed, this);
    public void Dispose()
    {
        lock (gate) { if (!disposed) { ownership.Dispose(); disposed = true; } }
    }
}
