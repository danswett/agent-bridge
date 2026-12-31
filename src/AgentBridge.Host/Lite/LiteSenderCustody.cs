using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Transport;
using Codec = AgentBridge.Roster.Codec;

namespace AgentBridge.Host.Lite;

// What the sender's custody did with an attempt that found its host offline (#6952): None without custody, Released (nothing kept:
// undeliverable), Held (idle, resent under the same request id when the host is back: pending), Kept (an earlier or overlapping
// attempt may have left: unconfirmed, never a fallback).
public enum LiteCustodyFate { None, Released, Held, Kept }

// The sender's own custody could not take the message, so nothing was sent (#6399). Code names why.
public sealed class LiteCustodyException(string code) : Exception("refused: " + code)
{
    public string Code { get; } = code;
}

// One cross-machine send in the sender host's custody: the request id and the immutable message, never the signed envelope,
// which expires in 120 s and so cannot be the durable operation. Credential, Kind and ReplyTo (from the first envelope) let the
// host re-seal the same message under the same request id; an item without them (held before they existed) is never resent.
public sealed record LiteCustodyItem(Guid Request, string Peer, string Account, string Session, string Sender, string Text,
    string Priority, string? Reason, string? Topic, DateTimeOffset At, string? Credential = null, string? Kind = null, Guid? ReplyTo = null);

// #9847 `outbox status`: the on-disk outbox and archive, as another process sees them.
public sealed record LiteOutboxSurvey(int Held, long Bytes, int Unreadable, int Archived, int Abandoned, TimeSpan? Oldest, int MaxItems, long MaxBytes);

public interface ILiteSenderCustody
{
    // Throws LiteCustodyException when the item cannot be held; holding the same operation again is a no-op that returns false.
    // Only explicit release removes custody, or archiving an aged item once the outbox nears full (#9847).
    bool Hold(LiteCustodyItem item);
    void Release(Guid request);
    // Before an attempt can leave: the request is no longer resendable (durably), so a crash mid-attempt never looks unsent.
    void Attempting(Guid request) { }
    // Every attempt so far is proven never to have left this host: the request may be resent under the same id.
    void Idle(Guid request) { }
    // Held and marked idle: no attempt of it may have left.
    bool IsIdle(Guid request) => false;
    // Held at all, idle or not.
    bool Holds(Guid request) => false;
    // #9847: the periodic pass that archives aged items once the outbox nears full.
    void Reap() { }
}

// F02 slice 1 (#6399): the sender host's durable outbox, one DPAPI-protected file per request id in a private folder,
// like the receiver's delivery queue. Bounded by count and bytes; full is a visible refusal, never a silent drop.
// An `<id>.idle` marker beside an item means every attempt so far is proven never to have left: LiteSenderResend may resend it.
// Its absence (an attempt in flight or of unknown fate, or an item from before markers existed) means it is never resent.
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
    readonly TimeProvider time;
    int archived, abandoned;
    bool nearly;

    // #9847: from 75% full, aged items move to lite-outbox-archive (never deleted): a kept item after a day (its fate is unknown, so it
    // is never resent anyway), an idle one after a week (abandoned: its sender is told). An item with an attempt in flight never moves.
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(1), IdleFor = TimeSpan.FromDays(7);
    public Action<string>? Log { get; set; }
    // An idle item archived unsent: its sender session learns the message id (Program wires a system notice).
    public Action<LiteCustodyItem>? Archived { get; set; }
    public Func<Guid, bool>? InFlight { get; set; }
    // CustodialLiteLink's flight lock, always taken before the gate, so the tick's Reap orders its locks as every attempt does.
    internal object? FlightLock { get; set; }

    public LiteSenderOutbox(string profileFolder, TimeProvider? time = null, int maxItems = MaxItems, Action<string>? sync = null, long maxBytes = MaxBytes)
    {
        this.profileFolder = profileFolder;
        this.time = time ?? TimeProvider.System;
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
        // An idle marker whose item was released (a crash between the two deletes) marks nothing.
        foreach (var idle in Directory.EnumerateFiles(path, "*.idle"))
        { if (!File.Exists(Path.ChangeExtension(idle, ".bin"))) { try { File.Delete(idle); } catch (Exception e) when (Unavailable(e)) { } } }
        for (var dir = path; dir != ancestor && Path.GetDirectoryName(dir) is { } parent; dir = parent) { sync(parent); }
        return path;
    }
    string FileOf(Guid request) => Path.Combine(Folder, request.ToString("N") + ".bin");
    string IdleOf(Guid request) => Path.Combine(Folder, request.ToString("N") + ".idle");

    public void Attempting(Guid request)
    {
        lock (gate)
        {
            try { if (File.Exists(IdleOf(request))) { File.Delete(IdleOf(request)); sync(Folder); } }
            catch (Exception e) when (Unavailable(e)) { throw new LiteCustodyException(Unwritable); }
        }
    }

    // Best effort: a marker that cannot be written leaves the item held and not resent, as before.
    public void Idle(Guid request)
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(FileOf(request)) || File.Exists(IdleOf(request))) { return; }
                using (PrivateFolder.CreateNew(IdleOf(request))) { }
                sync(Folder);
            }
            catch (Exception e) when (Unavailable(e)) { }
        }
    }

    public bool Holds(Guid request) { lock (gate) { try { return File.Exists(FileOf(request)); } catch (Exception e) when (Unavailable(e)) { return false; } } }

    public bool IsIdle(Guid request) { lock (gate) { try { return File.Exists(FileOf(request)) && File.Exists(IdleOf(request)); } catch (Exception e) when (Unavailable(e)) { return false; } } }

    // When the item was last marked idle (its marker's write time), or null when it is not marked: LiteSenderResend's back-off after a restart.
    public DateTimeOffset? IdleSince(Guid request)
    {
        lock (gate)
        {
            try { return File.Exists(IdleOf(request)) ? new DateTimeOffset(File.GetLastWriteTimeUtc(IdleOf(request)), TimeSpan.Zero) : null; }
            catch (Exception e) when (Unavailable(e)) { return null; }
        }
    }

    // Readable items marked idle: held, and no attempt of theirs may have left. Only marked items are read (decrypted).
    public LiteCustodyItem[] Resendable()
    {
        lock (gate)
        {
            if (folder is null && !Directory.Exists(Path.Combine(profileFolder, "lite-outbox"))) { return []; }
            List<LiteCustodyItem> items = [];
            foreach (var idle in Directory.EnumerateFiles(Folder, "*.idle"))
            {
                try { items.Add(Read(Path.ChangeExtension(idle, ".bin"))); }
                catch (Exception e) when (Unavailable(e)) { }
            }
            return [.. items];
        }
    }

    public bool Hold(LiteCustodyItem item)
    {
        lock (gate)
        {
            try
            {
                var path = FileOf(item.Request);
                if (File.Exists(path))
                {
                    // The same request id is the same operation: it may never carry another message. An item held before items
                    // carried their principal compares without it, and so stays one that is never resent.
                    var held = Read(path);
                    if (held with { At = item.At } != (held.Kind is null ? item with { Credential = null, Kind = null, ReplyTo = null } : item))
                    { throw new LiteCustodyException(Reused); }
                    sync(Folder); return false;
                }
                var usage = ReadUsage();
                if ((usage.Count >= maxItems || usage.Bytes >= maxBytes) && ReapLocked() > 0) { usage = ReadUsage(); }
                if (usage.Count >= maxItems) { throw new LiteCustodyException(Full); }
                var plain = JsonSerializer.SerializeToUtf8Bytes(item, Json);
                try
                {
                    if (plain.Length > MaxItemBytes) { throw new LiteCustodyException(Full); }
                    var protectedBytes = Protect(plain, unprotect: false);
                    if (protectedBytes.LongLength > maxBytes - usage.Bytes && ReapLocked() > 0) { usage = ReadUsage(); }
                    if (protectedBytes.LongLength > maxBytes - usage.Bytes) { throw new LiteCustodyException(Full); }
                    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var stream = PrivateFolder.CreateNew(temp)) { stream.Write(protectedBytes); stream.Flush(true); }
                        if (!MoveWindows(temp, path, 0x8)) { throw new IOException("sender custody publish failed", Marshal.GetHRForLastWin32Error()); } // WRITE_THROUGH, no replace
                        sync(Folder);
                    }
                    finally { if (File.Exists(temp)) { File.Delete(temp); } }
                    Watermark((usage.Count + 1, usage.Bytes + protectedBytes.LongLength));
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
            // The marker goes first: a crash between the deletes leaves an item that is held but not resent.
            try { File.Delete(IdleOf(request)); File.Delete(FileOf(request)); }
            catch (Exception e) when (Unavailable(e)) { }
        }
    }

    bool High((int Count, long Bytes) u) => u.Count * 4L >= maxItems * 3L || u.Bytes * 4 >= maxBytes * 3;

    // One warning per crossing of 75%; it re-arms once the outbox drops below.
    void Watermark((int Count, long Bytes) u)
    {
        var high = High(u);
        if (high && !nearly) { Log?.Invoke($"Sender outbox: nearly full ({u.Count}/{maxItems} items, {u.Bytes / 1048576} MiB); cross-machine sends are refused when full"); }
        nearly = high;
    }

    // The tick's pass (LiteSenderResend): archives only from 75%, so a quiet outbox keeps even old items.
    public void Reap()
    {
        lock (FlightLock ?? gate)
        {
            lock (gate)
            {
                try { if (High(ReadUsage()) && ReapLocked() > 0) { Watermark(ReadUsage()); } }
                catch (Exception e) when (Unavailable(e)) { }
            }
        }
    }

    // Under the gate. Moves each aged item (never one in flight) to the archive; returns how many moved.
    int ReapLocked()
    {
        var now = time.GetUtcNow().UtcDateTime;
        string? archive = null;
        var moved = 0;
        foreach (var path in Directory.GetFiles(Folder, "*.bin"))
        {
            // An unnamed file still counts toward the caps, so it ages out too; only a valid id can be in flight or idle.
            var named = Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id);
            if (named && InFlight?.Invoke(id) == true) { continue; }
            var name = named ? id.ToString("D") : Path.GetFileName(path);
            var idle = named && File.Exists(IdleOf(id));
            var age = now - File.GetLastWriteTimeUtc(path);
            if (age < (idle ? IdleFor : KeptFor)) { continue; }
            LiteCustodyItem? item = null;
            try { item = Read(path); } catch (Exception e) when (Unavailable(e)) { }
            try
            {
                archive ??= PrivateFolder.Ensure(Path.GetFullPath(Path.Combine(profileFolder, "lite-outbox-archive")), "the sender custody archive", "aged items stay held");
                var to = Path.Combine(archive, Path.GetFileName(path));
                if (File.Exists(to)) { to = Path.ChangeExtension(to, now.Ticks + ".bin"); } // a reused id archived again
                // The idle marker moves first (a crash between leaves an item held, never resent) and stays beside it: abandoned on disk.
                if (idle) { File.Move(IdleOf(id), Path.ChangeExtension(to, ".idle")); }
                File.Move(path, to);
            }
            catch (Exception e) when (Unavailable(e)) { Log?.Invoke($"Sender outbox: cannot archive {name}: {e.Message}"); continue; }
            moved++; archived++;
            var what = item is null ? "unreadable" : $"to {item.Session} on {item.Peer}";
            if (idle)
            {
                abandoned++;
                Log?.Invoke($"Sender outbox: archived {name} ({what}), unsettled and unsent for {age.TotalDays:0} days; its sender is told");
                if (item is not null) { try { Archived?.Invoke(item); } catch (Exception e) { Log?.Invoke($"Sender outbox: cannot tell the sender of {id:D}: {e.Message}"); } }
            }
            else { Log?.Invoke($"Sender outbox: archived {name} ({what}), its fate unknown for {age.TotalHours:0} hours"); }
        }
        if (moved > 0) { sync(Folder); sync(archive!); }
        return moved;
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

        string? Line((int Count, long Bytes, int) k, int bad) => k.Count == 0 ? null
            : $"Sender outbox: {k.Count} held ({(k.Bytes / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} MB), {bad} unreadable"
                + (k.Count >= maxItems || k.Bytes >= maxBytes ? "; full, cross-machine sends are refused" : High((k.Count, k.Bytes)) ? $"; nearly full ({k.Count}/{maxItems})" : "")
                + (archived > 0 ? $"; {archived} archived ({abandoned} abandoned)" : "");
    }

    // #9847 `outbox status`: read-only, from another process. Never creates a folder or touches a file; missing folders read as empty.
    public static LiteOutboxSurvey Survey(string profileFolder, DateTimeOffset now)
    {
        var held = Files(Path.Combine(profileFolder, "lite-outbox"), "*.bin");
        var archive = Path.Combine(profileFolder, "lite-outbox-archive");
        var oldest = held.Length == 0 ? (TimeSpan?)null : now.UtcDateTime - held.Min(f => f.LastWriteTimeUtc);
        return new(held.Length, held.Sum(f => f.Length), held.Count(f => !Readable(f.FullName)), Files(archive, "*.bin").Length,
            Files(archive, "*.idle").Length, oldest, MaxItems, MaxBytes);

        static FileInfo[] Files(string dir, string pattern)
        { try { return Directory.Exists(dir) ? new DirectoryInfo(dir).GetFiles(pattern) : []; } catch (Exception e) when (Unavailable(e)) { return []; } }
    }

    static bool Readable(string path) { try { Read(path); return true; } catch (Exception e) when (Unavailable(e)) { return false; } }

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
    internal static bool IsBeforeDelivery(string? code) => code is not null && BeforeDelivery.Contains(code);

    readonly TimeProvider time = time ?? TimeProvider.System;
    // Each request with attempts in flight. Custody is released only when the last one ends, so the id stays bound to its message
    // while any attempt may still answer, and a late answer cannot release a later operation that reused the id.
    // Fresh: this flight took the custody (an inherited item stays held). Left: some attempt may have reached the receiver's lane.
    // Settled: an answer released it. Other: some attempt ended other than proven offline. Clean: when this flight began, no earlier
    // attempt may have left (fresh, or marked idle); only a clean flight whose every attempt was proven offline marks the item idle.
    sealed class Flight { public int Out; public bool Fresh, Left, Settled, Other, Clean, Gone, Resend; }
    public const string Stale = "resendStale";
    // #9847: the outbox never archives an item with an attempt in flight, and takes this lock before its own, as every attempt does.
    readonly Dictionary<Guid, Flight> flights = Wire(custody);

    static Dictionary<Guid, Flight> Wire(ILiteSenderCustody custody)
    {
        Dictionary<Guid, Flight> flights = [];
        if (custody is LiteSenderOutbox outbox)
        {
            outbox.FlightLock = flights;
            outbox.InFlight = id => { lock (flights) { return flights.ContainsKey(id); } };
        }
        return flights;
    }
    // #10218: ids whose resend shared its flight with another attempt; that attempt may have delivered or be unsettled.
    readonly HashSet<Guid> overlapped = [];
    // #10228: ids whose resend round has begun and not ended; any other attempt meanwhile overlaps.
    readonly HashSet<Guid> resending = [];

    public string Self => inner.Self;
    public string Account => inner.Account;
    public IReadOnlyList<PresenceEntry> Presence => inner.Presence;

    public Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct) => Send(peerId, account, request, false, ct);

    // LiteSenderResend's attempt: it goes only while the item is still held and idle (every attempt clears the mark first), checked under the
    // same lock every attempt takes, so a stale resend never reoffers ambiguous work or recreates released custody (refused Stale).
    internal Task<LiteAck> ResendAsync(string peerId, string account, object request, CancellationToken ct) => Send(peerId, account, request, true, ct);

    // #6952 slice 2: the host is absent now but was present lately (AgentLiteSender decides), so nothing is sent. A fresh agent's message
    // is held idle for LiteSenderResend (Held); an item already idle stays Held; any other existing item (an attempt in flight has cleared
    // its mark, or one may have left) is Kept, never answered as undeliverable; a fresh item that cannot be held for resend is Released.
    internal Task<LiteAck> HoldAbsentAsync(string peerId, string account, object request, CancellationToken ct)
    {
        if (peerId == inner.Self || Item(peerId, account, request) is not { } item) { throw new LitePeerOfflineException("absent"); }
        lock (flights)
        {
            var fresh = custody.Hold(item);
            if (fresh && Resendable(item)) { custody.Idle(item.Request); }
            if (custody.IsIdle(item.Request)) { throw new LitePeerOfflineException("absent") { Fate = LiteCustodyFate.Held }; }
            if (fresh) { custody.Release(item.Request); }
            throw new LitePeerOfflineException("absent") { Fate = fresh ? LiteCustodyFate.Released : LiteCustodyFate.Kept };
        }
    }

    internal bool Holds(Guid request) => custody.Holds(request);

    // Reads and clears whether another attempt overlapped this id's resend.
    internal bool Overlapped(Guid request) { lock (flights) { return overlapped.Remove(request); } }
    // Ends the id's resend round, clearing its mark and any overlap left unread.
    internal void EndResend(Guid request) { lock (flights) { resending.Remove(request); overlapped.Remove(request); } }

    // Only an agent's message carrying its principal can be re-sealed, so only it is held for resend.
    static bool Resendable(LiteCustodyItem item) => item is { Kind: "agent", Credential: not null };

    async Task<LiteAck> Send(string peerId, string account, object request, bool resend, CancellationToken ct)
    {
        if (peerId == inner.Self || Item(peerId, account, request) is not { } item)
        { return resend ? throw new LiteCustodyException(Stale) : await inner.SendAsync(peerId, account, request, ct); }
        return await Attempt(peerId, account, request, item, resend, ct);
    }

    async Task<LiteAck> Attempt(string peerId, string account, object request, LiteCustodyItem item, bool resend, CancellationToken ct)
    {
        Flight flight;
        lock (flights)
        {
            if (resend && !custody.IsIdle(item.Request)) { throw new LiteCustodyException(Stale); }
            if (resend) { resending.Add(item.Request); } else if (resending.Contains(item.Request)) { overlapped.Add(item.Request); }
            // Custody keeps an id bound to its message until explicit settlement.
            var fresh = custody.Hold(item);
            // A message with attachments is never resent: the resend re-seals the text alone, and the files are staged for this attempt only.
            var clean = (fresh || custody.IsIdle(item.Request)) && Resendable(item) && !(request is IDictionary<string, object?> m && m.ContainsKey("attachments"));
            try { custody.Attempting(item.Request); }
            catch { if (fresh && !flights.ContainsKey(item.Request)) { custody.Release(item.Request); } throw; }
            if (!flights.TryGetValue(item.Request, out flight!)) { flights[item.Request] = flight = new() { Fresh = fresh, Clean = clean, Resend = resend }; }
            else { if (resend || flight.Resend) { overlapped.Add(item.Request); } flight.Resend |= resend; }
            flight.Out++;
        }
        var id = item.Request.ToString("D");
        LiteAck? ack = null;
        var (left, offline) = (true, false);
        LitePeerOfflineException? away = null;
        var fate = LiteCustodyFate.Kept;
        try { return ack = await inner.SendAsync(peerId, account, request, ct); }
        // Both are raised before the channel carried anything. An offline attempt's answer waits for its custody fate, decided below.
        catch (LitePeerOfflineException e) { (left, offline, away) = (false, true, e); }
        catch (LitePeerNotTrustedException) { left = false; throw; }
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
                // #10727 review (2): an inbox-busy (an older receiver says it pending) took nothing; the sender is told nothingSent, so it pins nothing.
                var before = ack is { Status: "refused" } && ((ack.Request == id && BeforeDelivery.Contains(ack.Code ?? "")) || ack is { Request: "", Code: LiteReceiver.Off })
                    || ack is { Status: "refused" or "pending" } && ack.Request == id && LiteDeliver.IsInboxBusy(ack.Code);
                if (ack is { Status: "delivered" } or { Status: "queued", Durable: true } && ack.Request == id) { flight.Settled = true; }
                else if (left && !before) { flight.Left = true; }
                // #6854: a resend refused before delivery is never kept silently. Rate, off or inbox-busy may pass, so it stays idle for a later round;
                // any other such refusal (the session ended, the sender not allowed) will not, so its custody is released.
                flight.Other |= !offline && !(resend && before);
                flight.Gone |= resend && before && ack!.Code is not (LiteReceiver.Rate or LiteReceiver.Off) && !LiteDeliver.IsInboxBusy(ack.Code);
                if (--flight.Out == 0)
                {
                    flights.Remove(item.Request);
                    // A clean item whose every attempt here found its host offline stays held and is resent once the host returns (#6952).
                    if (!flight.Settled && !flight.Left && !flight.Other && !flight.Gone && flight.Clean) { custody.Idle(item.Request); }
                    var released = flight.Settled || ((flight.Fresh || flight.Gone) && !flight.Left && !custody.IsIdle(item.Request));
                    if (released) { custody.Release(item.Request); }
                    // Decided here, under the lock: held for resend, released with nothing delivered, or kept (an attempt may have left,
                    // or one was settled by a delivery: never undeliverable then, which would invite a duplicate fallback).
                    fate = custody.IsIdle(item.Request) ? LiteCustodyFate.Held : released && !flight.Settled ? LiteCustodyFate.Released : LiteCustodyFate.Kept;
                }
            }
        }
        // Only an offline attempt gets here. While another attempt is still out, its fate is unknown: Kept, never undeliverable.
        throw new LitePeerOfflineException(away!.Message) { Fate = fate };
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
                Optional("priority") ?? "normal", Optional("reason"), Optional("topic"), time.GetUtcNow(), body.Principal.Credential, body.Principal.Kind,
                data.TryGetProperty("replyTo", out var replyTo) && replyTo.ValueKind == JsonValueKind.String ? replyTo.GetGuid() : null);

            string? Optional(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        // An own request that cannot be read back cannot be held, so it is not sent.
        catch (Exception e) when (e is EnvelopeException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or InvalidDataException)
        { throw new LiteCustodyException(LiteSenderOutbox.Unwritable); }
    }
}
