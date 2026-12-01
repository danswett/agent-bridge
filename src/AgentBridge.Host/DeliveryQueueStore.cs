using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record DeliveryQueueItem(Guid Request, string Target, string Address, DeliverySender Sender,
    string Body, string Account, SessionProcess Process, DateTimeOffset At);

// Payload recovery is separate from the metadata journal: a payload alone never authorizes keys.
internal sealed class DeliveryQueueStore
{
    const int MaxItemBytes = 128 * 1024;
    static readonly byte[] Entropy = "agent-bridge delivery queue v1"u8.ToArray();
    internal static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    readonly string folder;

    internal DeliveryQueueStore(string folder)
    {
        this.folder = PrivateFolder.Ensure(Path.Combine(folder, "delivery-queue"),
            "the delivery queue folder", "no queued payload is accepted");
    }

    string FileOf(Guid request) => Path.Combine(folder, request.ToString("N") + ".bin");

    internal bool Save(DeliveryQueueItem item) => Save(item, out _);

    internal bool Save(DeliveryQueueItem item, out DeliveryQueueItem persisted)
    {
        Validate(item);
        persisted = item;
        var path = FileOf(item.Request);
        if (File.Exists(path))
        {
            try { persisted = Read(path); return persisted with { At = item.At } == item; }
            catch (Exception e) when (Unavailable(e)) { return false; }
        }
        var plain = JsonSerializer.SerializeToUtf8Bytes(item, PayloadJson);
        try
        {
            if (plain.Length > MaxItemBytes) { throw new InvalidDataException("Queued payload exceeds the message byte limit."); }
            var bytes = Protect(plain, unprotect: false);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = PrivateFolder.CreateNew(temp))
                {
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                File.Move(temp, path);
                return true;
            }
            finally { if (File.Exists(temp)) { File.Delete(temp); } }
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

    static bool Unavailable(Exception e) =>
        e is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException;

    DeliveryQueueItem Read(string path)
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
            if (Path.GetFileName(path) != item.Request.ToString("N") + ".bin")
            { throw new InvalidDataException("Queued payload filename does not match its UUID."); }
            return item;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal void Remove(Guid request) => File.Delete(FileOf(request));

    internal void Retire(DeliveryJournal journal, string target, Guid request, string from, string body, Action<string> log)
    {
        if (!journal.CanRetirePayload(target, request, from, body)) { return; }
        try
        {
            if (!journal.MatchesPayload(Read(FileOf(request))))
            { log("terminal queued payload binding unverified; retained"); return; }
            Remove(request);
        }
        catch (FileNotFoundException) { }
        catch (Exception e) when (Unavailable(e))
        { log($"terminal queued payload cleanup failed ({e.GetType().Name}); retained for retry at recovery"); }
    }

    static byte[] Protect(byte[] bytes, bool unprotect)
    {
        if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("The delivery queue requires DPAPI."); }
        return unprotect ? ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser) :
            ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
    }
}
