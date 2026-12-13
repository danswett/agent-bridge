using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Transport;

namespace AgentBridge.Host;

internal sealed class RelayOutboxMessage(DurableMessageBinding binding, long keyVersion, byte[] capsule)
{
    readonly byte[] capsule = capsule.ToArray();
    internal DurableMessageBinding Binding { get; } = binding;
    internal long KeyVersion { get; } = keyVersion;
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
        Func<(byte[] PublicKey, long Version)> resolve, Func<byte[], byte[]>? wrap = null)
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
                    if (original.Binding != binding || !CryptographicOperations.FixedTimeEquals(original.Digest, digest))
                    { throw new CapsuleException("binding"); }
                    return Message(original);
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
                var plain = JsonSerializer.SerializeToUtf8Bytes(saved, Json);
                try
                {
                    if (plain.Length > MaxRecordBytes) { throw new InvalidDataException("Relay sender record exceeds its byte bound."); }
                    // Nothing reaches a caller/relay before the protected, flushed commit. A
                    // failed/uncertain commit is explicit; a later attempt always re-reads disk.
                    write(FileOf(binding.Request), Protect(plain, unprotect: false));
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
                return Message(saved);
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
                return Message(Read(request) ?? throw new IOException("Relay sender record disappeared."));
            }).ToArray();
        }
    }

    string FileOf(Guid request) => Path.Combine(folder, request.ToString("N") + ".bin");
    static RelayOutboxMessage Message(Saved saved) => new(saved.Binding, saved.KeyVersion, saved.Capsule);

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
