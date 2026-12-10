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
    // Expiry never removes a request for which active returns true (an attempt still in flight).
    bool Hold(LiteCustodyItem item, Func<Guid, bool>? active = null);
    void Release(Guid request);
}

// F02 slice 1 (#6399): the sender host's durable outbox, one DPAPI-protected file per request id in a private folder,
// like the receiver's delivery queue. Bounded by count and age; full is a visible refusal, never a silent drop.
// Nothing resends from it yet: a later slice retries the same request id from here and answers receipt lookups.
public sealed class LiteSenderOutbox(string profileFolder, TimeProvider? time = null, int maxItems = LiteSenderOutbox.MaxItems, Action<string>? sync = null) : ILiteSenderCustody
{
    public const int MaxItems = 1024;
    public static readonly TimeSpan Expiry = TimeSpan.FromHours(24);
    public const string Reused = "requestReused", Full = "custodyFull", Unwritable = "custodyUnavailable";
    public static bool IsRefusal(string? code) => code is Reused or Full or Unwritable;
    const int MaxItemBytes = 64 * 1024;
    static readonly byte[] Entropy = "agent-bridge lite sender custody v1"u8.ToArray();
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly TimeProvider time = time ?? TimeProvider.System;
    readonly Action<string> sync = sync ?? AgentBridge.Host.Delivery.Control.ControlJournal.SyncDirectory;
    readonly object gate = new();
    string? folder, ancestor;
    // Loaded once from disk, so a restart sees every item still held and the bounds hold across restarts.
    Dictionary<Guid, DateTimeOffset>? held;

    string Folder => folder ??= EnsureFolder();
    string EnsureFolder()
    {
        var path = Path.GetFullPath(Path.Combine(profileFolder, "lite-outbox")); ancestor ??= Path.GetDirectoryName(path);
        while (ancestor is not null && !Directory.Exists(ancestor)) { ancestor = Path.GetDirectoryName(ancestor); }
        PrivateFolder.Ensure(path, "the sender custody folder", "no cross-machine message is sent");
        for (var dir = path; dir != ancestor && Path.GetDirectoryName(dir) is { } parent; dir = parent) { sync(parent); }
        return path;
    }
    string FileOf(Guid request) => Path.Combine(Folder, request.ToString("N") + ".bin");

    public bool Hold(LiteCustodyItem item, Func<Guid, bool>? active = null)
    {
        lock (gate)
        {
            try
            {
                var index = Index();
                if (index.ContainsKey(item.Request))
                {
                    // The same request id is the same operation: it may never carry another message.
                    if (Read(FileOf(item.Request)) with { At = item.At } != item) { throw new LiteCustodyException(Reused); }
                    sync(Folder); return false;
                }
                var now = time.GetUtcNow();
                foreach (var old in index.Where(p => now - p.Value > Expiry && active?.Invoke(p.Key) != true).Select(p => p.Key).ToList()) { File.Delete(FileOf(old)); index.Remove(old); }
                if (index.Count >= maxItems) { throw new LiteCustodyException(Full); }
                var plain = JsonSerializer.SerializeToUtf8Bytes(item, Json);
                try
                {
                    if (plain.Length > MaxItemBytes) { throw new InvalidDataException("Custody item exceeds its byte limit."); }
                    var path = FileOf(item.Request);
                    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var stream = PrivateFolder.CreateNew(temp)) { stream.Write(Protect(plain, unprotect: false)); stream.Flush(true); }
                        if (!MoveWindows(temp, path, 0x8)) { throw new IOException("sender custody publish failed", Marshal.GetHRForLastWin32Error()); } // WRITE_THROUGH, no replace
                        sync(Folder);
                    }
                    finally { if (File.Exists(temp)) { File.Delete(temp); } }
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
                index[item.Request] = item.At;
                return true;
            }
            catch (Exception e) when (Unavailable(e)) { held = null; throw new LiteCustodyException(Unwritable); }
        }
    }

    // Best effort: the outcome is already known, and an item left behind still expires.
    public void Release(Guid request)
    {
        lock (gate)
        {
            try { File.Delete(FileOf(request)); held?.Remove(request); }
            catch (Exception e) when (Unavailable(e)) { }
        }
    }

    // Every readable item still held; an unreadable file is skipped, never guessed at.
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

    Dictionary<Guid, DateTimeOffset> Index() => held ??= ReadAll().ToDictionary(i => i.Request, i => i.At);

    static bool Unavailable(Exception e) =>
        e is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException or PlatformNotSupportedException;

    static LiteCustodyItem Read(string path)
    {
        // Sized before anything is allocated: a damaged oversized file is skipped, never read whole.
        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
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
            // An id still in flight is never expired, so it stays bound to its message until its last attempt ends.
            var fresh = custody.Hold(item, flights.ContainsKey);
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
            // Delivered settles the request id whichever attempt it answers. A send that never left, or a refusal made before delivery
            // (an off receiver refuses with no request id), releases only custody this flight took, once its last attempt ends and
            // none of its attempts may have left: overlapping attempts that all never left must not pin the outbox until expiry.
            // Pending, queued, unconfirmed, any other refusal, an answer for another request and a lost answer keep the item.
            // Under the lock, so no new attempt can join between the check and the release.
            lock (flights)
            {
                if (ack is { Status: "delivered" } && ack.Request == id) { flight.Settled = true; }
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
