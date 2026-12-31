using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record DeliveryQueueItem(Guid Request, string Target, string Address, DeliverySender Sender,
    string Body, string Account, SessionProcess Process, DateTimeOffset At)
{
    public OwnerReplyAuthority? Owner { get; init; }
    // #5672: a relay store-and-forward message; its recovery fence is relay trust, never launch records.
    public bool? Relay { get; init; }
}

// Payload recovery is separate from the metadata journal: a payload alone never authorizes keys.
internal sealed class DeliveryQueueStore
{
    const int MaxItemBytes = 128 * 1024;
    static readonly byte[] Entropy = "agent-bridge delivery queue v1"u8.ToArray();
    internal static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    readonly string folder;
    // Test-only seam for this async flow. Production renames write-through and never replaces, so the name is durable before queued.
    internal static readonly AsyncLocal<Func<string, string, bool>?> PublishOverride = new();

    internal DeliveryQueueStore(string folder)
    {
        this.folder = PrivateFolder.Ensure(Path.Combine(folder, "delivery-queue"),
            "the delivery queue folder", "no queued payload is accepted");
    }

    string FileOf(Guid request) => Path.Combine(folder, request.ToString("N") + ".bin");

    // Both recovery paths keep missing-history holds in the sibling mailbox index folder.
    internal bool Held(Guid request) =>
        File.Exists(Path.Combine(Path.GetDirectoryName(folder)!, "mailbox", request.ToString("N") + ".held"));
    internal void Hold(Guid request)
    {
        var index = PrivateFolder.Ensure(Path.Combine(Path.GetDirectoryName(folder)!, "mailbox"));
        using var held = new FileStream(Path.Combine(index, request.ToString("N") + ".held"),
            FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        held.Flush(true);
    }
    internal long ScratchDebt => checked(TransactionScratch.Debt(folder) + TransactionScratch.HeldDebt(folder));
    internal void ProtectLegacyScratch(Action<string> log)
    {
        if (!TransactionScratch.Quarantine(folder, OwnsScratch, log, historyMissing: true))
        { throw new IOException("Legacy scratch protection is incomplete; no upgrade epoch is written."); }
    }
    internal void CollectScratch(DeliveryJournal journal, Action<string> log) => journal.ProtectScratch(() =>
    {
        foreach (var file in journal.ScratchHistoryAvailable ? [] : Directory.EnumerateFiles(folder, "*.bin"))
        { if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) { Hold(id); } }
        if (!TransactionScratch.Quarantine(folder, OwnsScratch, log, !journal.ScratchHistoryAvailable) ||
            !journal.ScratchHistoryAvailable || journal.Uncertain || !journal.VerifyScratchHistory(TryLoad)) { return; }
        TransactionScratch.Collect(folder, target => OwnsScratch(target) &&
            !journal.Routed(Guid.ParseExact(target[..^4], "N")), log);
        TransactionScratch.Collect(TransactionScratch.HeldFolder(folder), _ => false, log, (file, target) =>
        {
            if (!OwnsScratch(target)) { return false; }
            var id = Guid.ParseExact(target[..^4], "N");
            var item = TryLoad(id);
            return item is not null && journal.AuthenticatesStoredBody(item) && TryRead(file, id) == item;
        });
    });

    static bool OwnsScratch(string target) => target.EndsWith(".bin", StringComparison.Ordinal) &&
        Guid.TryParseExact(target[..^4], "N", out _);

    internal bool Save(DeliveryQueueItem item)
    {
        Validate(item);
        var path = FileOf(item.Request);
        if (File.Exists(path))
        {
            try { return Read(path) with { At = item.At } == item; }
            catch (Exception e) when (Unavailable(e)) { return false; }
        }
        var plain = JsonSerializer.SerializeToUtf8Bytes(item, PayloadJson);
        try
        {
            if (plain.Length > MaxItemBytes) { throw new InvalidDataException("Queued payload exceeds the message byte limit."); }
            var bytes = Protect(plain, unprotect: false);
            // A publish that may not be durable throws, as a failed move did, so the offer is never answered queued.
            TransactionScratch.Write(path, bytes, MaxItemBytes + 8192, overwrite: false,
                publish: PublishOverride.Value ?? ((from, to) => MoveWindows(from, to, 0x8))); // WRITE_THROUGH, no replace
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    static void Validate(DeliveryQueueItem item)
    {
        if (item.Request == Guid.Empty || string.IsNullOrWhiteSpace(item.Target) ||
            string.IsNullOrWhiteSpace(item.Address) || string.IsNullOrWhiteSpace(item.Account) ||
            item.Sender is null || string.IsNullOrWhiteSpace(item.Sender.Id) || item.Process is not { Id: > 0, StartedAt: not null } ||
            string.IsNullOrWhiteSpace(item.Body) || item.Body != DeliveryEnvelope.NormalizeBody(item.Body))
        { throw new InvalidDataException("Queued delivery lacks its authenticated binding."); }
    }

    internal DeliveryQueueItem[] ReadAll(Action<string> log, Action<Guid>? unavailable = null)
    {
        List<DeliveryQueueItem> items = [];
        foreach (var file in Directory.EnumerateFiles(folder, "*.bin"))
        {
            try { items.Add(Read(file)); }
            catch (Exception e) when (Unavailable(e))
            {
                log($"queued payload unavailable ({e.GetType().Name}); no recovery or delivery claim");
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) { unavailable?.Invoke(id); }
            }
        }
        return [.. items];
    }

    // A host start's cache warm, outside every lane lock: the first open of each payload costs ~10 s per 2,000 files on a busy
    // machine, and the lane open that follows holds the lane's lock (which health and offers wait on) while it reads them all.
    // Raw bytes only, never decrypted; opened with ReadWrite|Delete sharing so it never blocks a concurrent save, move or delete,
    // and a file held exclusively or unreadable is skipped. It runs before PrivateFolder.Ensure, so it reads only a queue Ensure would take
    // as it is: never through a link (Copilot r5050836777), nor one others can reach. A payload of a size Read refuses is skipped, and no
    // more than that is read of one growing meanwhile (r5050836804). Returns how many payloads it read.
    internal static int Prefetch(string profile, Func<bool> stop)
    {
        var folder = Path.Combine(profile, "delivery-queue");
        if (!Directory.Exists(folder) || new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint) || !PrivateFolder.IsPrivate(folder)) { return 0; }
        var (buffer, read) = (new byte[16 * 1024], 0);
        foreach (var file in Directory.EnumerateFiles(folder, "*.bin"))
        {
            if (stop()) { break; }
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                if (stream.Length is < 1 or > MaxItemBytes + 4096) { continue; }
                for (int left = MaxItemBytes + 4096, n; left > 0 && (n = stream.Read(buffer, 0, Math.Min(buffer.Length, left))) > 0; left -= n) { }
                read++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return read;
    }

    // Null when the payload is gone or unreadable: the reader holds that message rather than guessing.
    internal DeliveryQueueItem? TryLoad(Guid request) => TryRead(FileOf(request));
    DeliveryQueueItem? TryRead(string path, Guid? request = null) { try { return Read(path, request); } catch (Exception e) when (Unavailable(e)) { return null; } }

    static bool Unavailable(Exception e) =>
        e is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException;

    DeliveryQueueItem Read(string path, Guid? request = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > MaxItemBytes + 4096) { throw new InvalidDataException("Invalid queued payload size."); }
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        var plain = Protect(bytes, unprotect: true);
        try
        {
            var item = JsonSerializer.Deserialize<DeliveryQueueItem>(plain, PayloadJson)
                ?? throw new InvalidDataException("Invalid queued payload.");
            Validate(item);
            if (request is { } expected ? item.Request != expected : Path.GetFileName(path) != item.Request.ToString("N") + ".bin")
            { throw new InvalidDataException("Queued payload filename does not match its UUID."); }
            return item;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal void Remove(Guid request) => File.Delete(FileOf(request));
    internal bool Exists(Guid request) => File.Exists(FileOf(request));

    [DllImport("kernel32", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool MoveWindows(string from, string to, int flags);
    static byte[] Protect(byte[] bytes, bool unprotect)
    {
        if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("The delivery queue requires DPAPI."); }
        return unprotect ? ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser) :
            ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
    }
}
