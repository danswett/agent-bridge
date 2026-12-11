using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Transport;
using Codec = AgentBridge.Roster.Codec;

namespace AgentBridge.Host.Lite;

// The sender's own custody could not take the message, so nothing was sent (#6399). Code names why.
public sealed class LiteCustodyException(string code) : Exception("refused: " + code)
{
    public string Code { get; } = code;
}

// One cross-machine send in the sender host's custody: the request id and the immutable message, never the signed envelope,
// which expires in 120 s and so cannot be the durable operation.
public sealed record LiteCustodyItem(Guid Request, string Peer, string Account, string Session, string Sender, string Text,
    string Priority, string? Reason, string? Topic, DateTimeOffset At);

public interface ILiteSenderCustody
{
    // Throws LiteCustodyException when the item cannot be held; holding the same operation again is a no-op that returns false.
    // Only explicit release removes custody; an attempt's age never does.
    bool Hold(LiteCustodyItem item);
    void Release(Guid request);
}

// F02 slice 1 (#6399): the sender host's durable outbox, one DPAPI-protected file per request id in a private folder,
// like the receiver's delivery queue. Bounded by count and bytes; full is a visible refusal, never a silent drop.
// Nothing resends from it yet: a later slice retries the same request id from here and answers receipt lookups.
public sealed class LiteSenderOutbox : ILiteSenderCustody
{
    public const int MaxItems = 1024;
    public const long MaxBytes = 64L * 1024 * 1024;
    public const string Reused = "requestReused", Full = "custodyFull", Unwritable = "custodyUnavailable";
    public static bool IsRefusal(string? code) => code is Reused or Full or Unwritable;
    const int MaxItemBytes = 64 * 1024;
    static readonly byte[] Entropy = "agent-bridge lite sender custody v1"u8.ToArray();
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly string profileFolder;
    readonly int maxItems;
    readonly long maxBytes;
    readonly Action<string> sync;
    readonly object gate = new();
    string? folder, ancestor;
    // StatusLine's last unreadable count, keyed on the cheap listing (count, bytes, names), so any change on disk recounts it.
    ((int Count, long Bytes, int Names) Key, int Unreadable)? counted;

    // Keep the clock argument for existing callers; retention no longer depends on a clock.
    public LiteSenderOutbox(string profileFolder, TimeProvider? time = null, int maxItems = MaxItems, Action<string>? sync = null, long maxBytes = MaxBytes)
    {
        this.profileFolder = profileFolder;
        this.maxItems = maxItems;
        this.maxBytes = maxBytes;
        this.sync = sync ?? AgentBridge.Host.Delivery.Control.ControlJournal.SyncDirectory;
    }

    string Folder => folder ??= EnsureFolder();
    string EnsureFolder()
    {
        var path = Path.GetFullPath(Path.Combine(profileFolder, "lite-outbox")); ancestor ??= Path.GetDirectoryName(path);
        while (ancestor is not null && !Directory.Exists(ancestor)) { ancestor = Path.GetDirectoryName(ancestor); }
        PrivateFolder.Ensure(path, "the sender custody folder", "no cross-machine message is sent");
        // A crash mid-publish leaves a temp file nothing counts. Only this host writes here, and Folder is first opened under the gate.
        foreach (var temp in Directory.EnumerateFiles(path, "*.tmp")) { try { File.Delete(temp); } catch (Exception e) when (Unavailable(e)) { } }
        for (var dir = path; dir != ancestor && Path.GetDirectoryName(dir) is { } parent; dir = parent) { sync(parent); }
        return path;
    }
    string FileOf(Guid request) => Path.Combine(Folder, request.ToString("N") + ".bin");

    public bool Hold(LiteCustodyItem item)
    {
        lock (gate)
        {
            try
            {
                var path = FileOf(item.Request);
                if (File.Exists(path))
                {
                    // The same request id is the same operation: it may never carry another message.
                    if (Read(path) with { At = item.At } != item) { throw new LiteCustodyException(Reused); }
                    sync(Folder); return false;
                }
                var usage = ReadUsage();
                if (usage.Count >= maxItems) { throw new LiteCustodyException(Full); }
                var plain = JsonSerializer.SerializeToUtf8Bytes(item, Json);
                try
                {
                    if (plain.Length > MaxItemBytes) { throw new LiteCustodyException(Full); }
                    var protectedBytes = Protect(plain, unprotect: false);
                    if (protectedBytes.LongLength > maxBytes - usage.Bytes) { throw new LiteCustodyException(Full); }
                    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var stream = PrivateFolder.CreateNew(temp)) { stream.Write(protectedBytes); stream.Flush(true); }
                        if (!MoveWindows(temp, path, 0x8)) { throw new IOException("sender custody publish failed", Marshal.GetHRForLastWin32Error()); } // WRITE_THROUGH, no replace
                        sync(Folder);
                    }
                    finally { if (File.Exists(temp)) { File.Delete(temp); } }
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
                return true;
            }
            catch (Exception e) when (Unavailable(e)) { throw new LiteCustodyException(Unwritable); }
        }
    }

    // Best effort: the outcome is already known; failed deletion leaves counted custody debt.
    public void Release(Guid request)
    {
        lock (gate)
        {
            try { File.Delete(FileOf(request)); }
            catch (Exception e) when (Unavailable(e)) { }
        }
    }

    // For a person (host status, Settings): what the outbox holds, including unreadable debt nothing releases. Null when empty.
    public string? StatusLine()
    {
        (string Path, long Length)[] files;
        (int Count, long Bytes, int Names) key;
        lock (gate)
        {
            if (folder is null && !Directory.Exists(Path.Combine(profileFolder, "lite-outbox"))) { return null; }
            try { files = [.. new DirectoryInfo(Folder).EnumerateFiles("*.bin").Select(f => (f.FullName, f.Length))]; }
            catch (Exception e) when (Unavailable(e)) { return "Sender outbox: cannot be read"; }
            key = (files.Length, files.Sum(f => f.Length), files.Aggregate(0, (h, f) => h ^ StringComparer.Ordinal.GetHashCode(f.Path)));
            if (counted is { } known && known.Key == key) { return Line(key, known.Unreadable); }
        }
        // Decrypting is slow, so it runs outside the gate: a send never waits on a status poll. A file released meanwhile changes the key.
        var bad = files.Count(f => File.Exists(f.Path) && !Readable(f.Path));
        lock (gate) { counted = (key, bad); }
        return Line(key, bad);

        static bool Readable(string path) { try { Read(path); return true; } catch (Exception e) when (Unavailable(e)) { return false; } }
        string? Line((int Count, long Bytes, int) k, int bad) => k.Count == 0 ? null
            : $"Sender outbox: {k.Count} held ({(k.Bytes / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} MB), {bad} unreadable"
                + (k.Count >= maxItems || k.Bytes >= maxBytes ? "; full, cross-machine sends are refused" : "");
    }

    // Every retained file counts, including unreadable or oversized debt. Recheck disk rather than caching readable items.
    public (int Count, long Bytes) ReadUsage()
    {
        lock (gate)
        {
            int count = 0;
            long bytes = 0;
            foreach (var file in Directory.EnumerateFiles(Folder, "*.bin")) { count++; bytes = checked(bytes + new FileInfo(file).Length); }
            return (count, bytes);
        }
    }

    // Readable payloads only; ReadUsage also exposes unreadable debt.
    public LiteCustodyItem[] ReadAll()
    {
        lock (gate)
        {
            List<LiteCustodyItem> items = [];
            foreach (var file in Directory.EnumerateFiles(Folder, "*.bin"))
            {
                try { items.Add(Read(file)); }
                catch (Exception e) when (Unavailable(e)) { }
            }
            return [.. items];
        }
    }

    static bool Unavailable(Exception e) =>
        e is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException or PlatformNotSupportedException;

    static LiteCustodyItem Read(string path)
    {
        // Sized before anything is allocated: a damaged oversized file is skipped, never read whole.
        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            if (stream.Length is < 1 or > MaxItemBytes + 4096) { throw new InvalidDataException("Invalid custody item size."); }
            bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
        }
        var plain = Protect(bytes, unprotect: true);
        try
        {
            var item = JsonSerializer.Deserialize<LiteCustodyItem>(plain, Json) ?? throw new InvalidDataException("Invalid custody item.");
            if (Path.GetFileName(path) != item.Request.ToString("N") + ".bin") { throw new InvalidDataException("Custody filename does not match its request id."); }
            return item;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    [DllImport("kernel32", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool MoveWindows(string from, string to, int flags);
    static byte[] Protect(byte[] bytes, bool unprotect)
    {
        if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("Sender custody requires DPAPI."); }
        return unprotect ? ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser) :
            ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
    }
}

// Puts every cross-machine send into custody before it leaves and keeps it there until the receiver answers terminally.
// The same-host fast path and receipt probes (no text) pass straight through: neither crosses the relay.
public sealed class CustodialLiteLink(ILiteLink inner, ILiteSenderCustody custody, TimeProvider? time = null) : ILiteLink
{
    // Refusals the receiver makes before any delivery attempt, codes the lane never reports, so this attempt typed nothing.
    // Any other refusal (busy, notReplyTarget, deliveryFailed, a refused reoffer) may follow typed keys and keeps custody.
    static readonly HashSet<string> BeforeDelivery = [LiteReceiver.Off, LiteReceiver.Malformed, LiteReceiver.Sender, LiteReceiver.AddMismatch, LiteReceiver.Target, LiteReceiver.Rate];

    readonly TimeProvider time = time ?? TimeProvider.System;
    // Each request with attempts in flight. Custody is released only when the last one ends, so the id stays bound to its message
    // while any attempt may still answer, and a late answer cannot release a later operation that reused the id.
    // Fresh: this flight took the custody (an inherited item stays held). Left: some attempt may have reached the receiver's lane.
    // Settled: an answer released it.
    sealed class Flight { public int Out; public bool Fresh, Left, Settled; }
    readonly Dictionary<Guid, Flight> flights = [];

    public string Self => inner.Self;
    public string Account => inner.Account;
    public IReadOnlyList<PresenceEntry> Presence => inner.Presence;

    public async Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct)
    {
        if (peerId == inner.Self || Item(peerId, account, request) is not { } item) { return await inner.SendAsync(peerId, account, request, ct); }
        Flight flight;
        lock (flights)
        {
            // Custody keeps an id bound to its message until explicit settlement.
            var fresh = custody.Hold(item);
            if (!flights.TryGetValue(item.Request, out flight!)) { flights[item.Request] = flight = new() { Fresh = fresh }; }
            flight.Out++;
        }
        var id = item.Request.ToString("D");
        LiteAck? ack = null;
        var left = true;
        try { return ack = await inner.SendAsync(peerId, account, request, ct); }
        // Both are raised before the channel carried anything.
        catch (Exception e) when (e is LitePeerOfflineException or LitePeerNotTrustedException) { left = false; throw; }
        finally
        {
            // Delivered, or a durable queued (the receiver flushed the payload and its journal record first, so it now holds the message),
            // settles the request id whichever attempt it answers. A send that never left, or a refusal made before delivery
            // (an off receiver refuses with no request id), releases only custody this flight took, once its last attempt ends and
            // none of its attempts may have left: overlapping attempts that all never left must not pin the outbox indefinitely.
            // Pending, a memory-only queued, unconfirmed, any other refusal, an answer for another request and a lost answer keep the item.
            // Under the lock, so no new attempt can join between the check and the release.
            lock (flights)
            {
                if (ack is { Status: "delivered" } or { Status: "queued", Durable: true } && ack.Request == id) { flight.Settled = true; }
                else if (left && !(ack is { Status: "refused" } &&
                    ((ack.Request == id && BeforeDelivery.Contains(ack.Code ?? "")) || ack is { Request: "", Code: LiteReceiver.Off })))
                { flight.Left = true; }
                if (--flight.Out == 0)
                {
                    flights.Remove(item.Request);
                    if (flight.Settled || (flight.Fresh && !flight.Left)) { custody.Release(item.Request); }
                }
            }
        }
    }

    LiteCustodyItem? Item(string peerId, string account, object request)
    {
        try
        {
            var data = JsonSerializer.SerializeToElement(request);
            var text = data.GetProperty("text").GetString();
            if (string.IsNullOrEmpty(text)) { return null; }
            if (!Codec.TryBase64Url(data.GetProperty("envelope").GetString() ?? "", out var bytes)) { throw new InvalidDataException(); }
            var body = Envelope.Parse(bytes).Body;
            return new(Guid.ParseExact(body.Request, "D"), peerId, account, body.Target.Session ?? throw new InvalidDataException(), body.Principal.SenderId, text,
                Optional("priority") ?? "normal", Optional("reason"), Optional("topic"), time.GetUtcNow());

            string? Optional(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        // An own request that cannot be read back cannot be held, so it is not sent.
        catch (Exception e) when (e is EnvelopeException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or InvalidDataException)
        { throw new LiteCustodyException(LiteSenderOutbox.Unwritable); }
    }
}
