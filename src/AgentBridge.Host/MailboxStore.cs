using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal enum MailboxAdmission { Queued, Known, StoreFull, LowDisk, Damaged, AuthorityChanged }

// Host-wide (design section 2, Q6): every class's blobs count, including retained read and expired ones.
internal sealed record MailboxCaps(long Store = 64L << 20, long OwnerReserve = 4L << 20, long DiskFloor = 1L << 30, int TtlMinutes = 60)
{
    // The TTL ceiling is config.json's messageDelivery.ttlMinutes; the byte caps are fixed.
    internal static MailboxCaps For(MessageDeliverySettings settings) => new() { TtlMinutes = settings.TtlMinutes };
}

// Per-session mailbox over the delivery journal (the authority) and DeliveryQueueStore (the only body
// store). The index file is a cache for later readers and is never read back for a decision.
// Store only: no read verb (with its durable in-flight page fence), doorbell or wiring yet (#5864; later leaves of #5863).
internal sealed partial class MailboxStore
{
    // DPAPI adds a header well under this to each blob, so the charged size bounds the stored size.
    const int BlobOverhead = 1024;
    static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    const string UnrungFile = "unrung.txt";
    // A closed message is kept, and its expiry summarized, only inside the retention window.
    internal DateTimeOffset RetainedSince => time.GetUtcNow() - Retention;
    static readonly Regex SessionId = new(@"\A[A-Za-z0-9-]{1,64}\z", RegexOptions.CultureInvariant);
    readonly DeliveryJournal journal;
    readonly Func<DeliveryQueueItem, bool> save;
    readonly Action<Guid> remove;
    readonly Func<long> freeDisk;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly MailboxCaps caps;
    readonly string indexFolder;
    readonly Func<long> scratchDebt;
    readonly object store = new();
    readonly ConcurrentDictionary<string, object> sessions = new(StringComparer.Ordinal);
    readonly HashSet<Guid> trimmed = [];

    internal MailboxStore(string folder, DeliveryJournal journal, DeliveryQueueStore queue, Action<string> log, TimeProvider? time = null, MailboxCaps? caps = null)
        : this(folder, journal, queue.Save, queue.Exists, queue.Remove,
            () => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace, log, time, caps, () => queue.ScratchDebt, queue.TryLoad,
            () => queue.ProtectLegacyScratch(log))
    { queue.CollectScratch(journal, log); }

    internal MailboxStore(string folder, DeliveryJournal journal, Func<DeliveryQueueItem, bool> save, Func<Guid, bool> exists,
        Action<Guid> remove, Func<long> freeDisk, Action<string> log, TimeProvider? time = null, MailboxCaps? caps = null, Func<long>? scratchDebt = null,
        Func<Guid, DeliveryQueueItem?>? load = null, Action? protectScratch = null)
    {
        (this.journal, this.save, this.remove, this.freeDisk, this.log) = (journal, save, remove, freeDisk, log);
        this.time = time ?? TimeProvider.System;
        this.caps = caps ?? new();
        this.scratchDebt = scratchDebt ?? (() => 0);
        indexFolder = Path.GetFullPath(Path.Combine(folder, "mailbox"));
        void OpenIndex()
        {
            PrivateFolder.Ensure(indexFolder, "the mailbox index folder", "no mailbox index is written");
            foreach (var marker in journal.ScratchHistoryAvailable && !journal.NeedsScratchEpoch ? [] : Directory.EnumerateFiles(indexFolder, "*.pending").ToArray())
            { using var held = new FileStream(Path.ChangeExtension(marker, ".held"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); held.Flush(true); }
        }
        _ = journal.VerifyScratchHistory(load);
        if (protectScratch is not null && journal.NeedsScratchEpoch)
        { journal.EstablishScratchEpoch(() => { OpenIndex(); protectScratch(); }); }
        else if (journal.ScratchHistoryAvailable) { OpenIndex(); }
        else { journal.ProtectScratch(OpenIndex); }
        TransactionScratch.Collect(indexFolder, target => target.EndsWith(".json", StringComparison.Ordinal) &&
            SessionId.IsMatch(target[..^5]) || target == UnrungFile, log);
        // #6669 slice 1: a sidecar, not a journal record, so an older host reading this journal sees nothing new.
        var unrung = Path.Combine(indexFolder, UnrungFile);
        string? kept = null;
        try { kept = File.Exists(unrung) ? File.ReadAllText(unrung) : null; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { log($"mailbox unrung read failed ({x.GetType().Name}); status only"); }
        journal.LoadUnrung(kept, text =>
        {
            try { TransactionScratch.Write(unrung, System.Text.Encoding.UTF8.GetBytes(text), 1024 * 1024); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { log($"mailbox unrung write failed ({x.GetType().Name}); status only"); }
        });
        // A payload saved before a crash or failed append is reclaimed unless its UUID reached the journal,
        // so every retained mailbox blob is journaled and counted against the cap (damaged history keeps every
        // blob; one a rejected record named is uncounted, so the disk floor bounds it). An uncertain journal cannot tell.
        // A missing-history hold remains until its body is gone or has an authenticated route, including when a prior
        // version already removed its pending marker. Unverifiable legacy history cannot prove another UUID unreferenced.
        foreach (var marker in !journal.ScratchHistoryAvailable || journal.Uncertain || !journal.VerifyScratchHistory(load) ? []
            : Directory.EnumerateFiles(indexFolder, "*.pending").Concat(Directory.EnumerateFiles(indexFolder, "*.held"))
                .Select(path => Path.ChangeExtension(path, ".pending")).Distinct())
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(marker), "N", out var id)) { continue; }
            var hold = Path.ChangeExtension(marker, ".held");
            if (!exists(id) || load?.Invoke(id) is { } item && journal.AuthenticatesStoredBody(item)) { Forget(hold); }
            if (!journal.Routed(id) && !File.Exists(hold)) { remove(id); }
            if (!File.Exists(hold)) { Forget(marker); }
        }
        var entries = journal.Mailbox();
        trimmed.UnionWith(entries.Where(e => e.State != "mailboxed" && !exists(e.Id)).Select(e => e.Id));
        foreach (var session in entries.Select(e => e.Accepted.Session).Distinct().Where(s => SessionId.IsMatch(s)))
        { WriteIndex(session, onlyIfStale: true); }
    }

    internal static long Charge(DeliveryQueueItem item)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(item, DeliveryQueueStore.PayloadJson);
        try { return plain.Length + BlobOverhead; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal string? Shared(DeliveryQueueItem item, string senderClass) { lock (store) { if (freeDisk() < caps.DiskFloor) { return "lowDisk"; }
        var size = Charge(item); Trim(size); return Total() + size > caps.Store + (senderClass == "owner" ? caps.OwnerReserve : 0) ? "storeFull" : null; } }

    // Shared's answer without its trim: room a trim would make is not counted, since the trim can fail, so a lookup that needs
    // one takes the lane, whose offer trims under its lock; nothing is removed until an offer is admitted (#6335 review).
    internal string? Fits(DeliveryQueueItem item, string senderClass) { lock (store) { if (freeDisk() < caps.DiskFloor) { return "lowDisk"; }
        return Total() + Charge(item) > caps.Store + (senderClass == "owner" ? caps.OwnerReserve : 0) ? "storeFull" : null; } }

    // Payload blob flushed, then `mailboxed` flushed, then the index: only then is `queued` answered.
    internal MailboxAdmission Accept(DeliveryQueueItem item, string senderClass, string priority, Func<bool>? current = null)
    {
        // The class comes from the authenticated ingress principal, so an agent is never filed as owner.
        if (senderClass is not ("owner" or "system" or "agent") || !OwnerMatches(senderClass, item.Sender) ||
            priority is not ("urgent" or "normal" or "fyi") || !SessionId.IsMatch(item.Target))
        { throw new ArgumentException("Mailbox offer lacks its authenticated class or session.", nameof(senderClass)); }
        lock (sessions.GetOrAdd(item.Target, _ => new()))
        lock (store)
        {
            var same = journal.SameOffer(item, senderClass, live: true);
            if (same == true) { return MailboxAdmission.Known; }
            // Damaged history names its own reason (#5895): a held UUID, or an agent or system offer to an
            // unrepaired session. Owner words are admitted; the disk floor and caps still bound them.
            if (same == false && journal.Quarantined(item, senderClass))
            { log($"mailbox offer refused: reason=mailbox-damaged class={senderClass}"); return MailboxAdmission.Damaged; }
            if (same == false) { throw new InvalidDataException("Delivery UUID belongs to another offer."); }
            if (journal.Uncertain) { throw new InvalidOperationException("Delivery journal is uncertain; no mailbox admission."); }
            if (freeDisk() < caps.DiskFloor) { log("mailbox offer refused: reason=lowDisk"); return MailboxAdmission.LowDisk; }
            var size = Charge(item);
            Trim(size);
            // The owner reserve keeps an agent flood from locking a person out.
            if (Total() + size > caps.Store + (senderClass == "owner" ? caps.OwnerReserve : 0))
            { log($"mailbox offer refused: reason=storeFull class={senderClass}"); return MailboxAdmission.StoreFull; }
            var pending = Path.Combine(indexFolder, item.Request.ToString("N") + ".pending");
            // A missing-history hold owns its markers and body: a failed retry of that UUID leaves all three in place.
            var held = File.Exists(Path.ChangeExtension(pending, ".held"));
            try
            {
                if (!held) { using var marker = PrivateFolder.CreateNew(pending); marker.Flush(true); }
                if (!save(item)) { throw new InvalidDataException("Mailbox payload does not match its UUID."); }
            }
            catch { if (!held) { Forget(pending); } throw; }
            bool accepted;
            try { accepted = journal.Mailboxed(item, senderClass, priority, size, current); }
            catch { if (!journal.Uncertain && !held) { remove(item.Request); Forget(pending); } throw; }
            if (!accepted)
            {
                if (!held) { remove(item.Request); Forget(pending); }
                log("mailbox offer refused: reason=authorityChanged"); return MailboxAdmission.AuthorityChanged;
            }
            if (!held) { Forget(pending); }
            WriteIndex(item.Target);
            return MailboxAdmission.Queued;
        }
    }

    // The one owner rule, on admission and again on read: only the owner class carries the owner flag, so a blob
    // altered after admission cannot raise an agent to owner (or lower an owner) before authorization.
    internal static bool OwnerMatches(string senderClass, DeliverySender sender) => (senderClass == "owner") == sender.Owner;

    internal void Commit(string session, IReadOnlyList<MailboxChange> changes)
    {
        lock (sessions.GetOrAdd(session, _ => new()))
        {
            RefuseHeldDrops(session, changes);
            journal.CommitMailbox(session, changes);
            WriteIndex(session);
        }
    }

    internal object SessionLock(string session) => sessions.GetOrAdd(session, _ => new());
    internal void Trim() { lock (store) { Trim(0); } }
    internal bool Trimmed(Guid id) { lock (store) { return trimmed.Contains(id); } }

    // A reader's fences, page and commit run under the session lock that every mailbox transition takes.
    internal T Locked<T>(string session, Func<T> read) { try { lock (sessions.GetOrAdd(session, _ => new())) { return read(); } } finally { Doubt(); } }
    // #6191: the reader's and the sweep's journal writes latch the host's delivery gate before they return, as the lane's do.
    internal Action? Doubted { get; init; }
    void Doubt() { if (journal.Uncertain) { Doubted?.Invoke(); } }

    // Retained terminal blobs go after 7 days, or earlier, oldest first, while over the store cap.
    // Unread blobs are never removed to make room; journal metadata always stays.
    void Trim(long need)
    {
        var now = time.GetUtcNow();
        var total = Total();
        foreach (var e in journal.Mailbox().Where(e => e.Closed is not null && !trimmed.Contains(e.Id)).OrderBy(e => e.Closed))
        {
            if (now - e.Closed!.Value < Retention && total + need <= caps.Store) { break; }
            try { remove(e.Id); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            { log($"mailbox blob trim failed ({x.GetType().Name}); it stays counted"); break; }
            trimmed.Add(e.Id);
            total -= e.Size;
        }
    }

    // #6697: mail the inbox now holds keeps no retained blob: it goes once its close is durable, not after Trim's 7 days. A failed delete
    // stays counted, for Trim to retry; an uncertain journal keeps it, as Trim does not run then either.
    internal void HandedOver(Guid id)
    {
        lock (store)
        {
            if (journal.Uncertain || trimmed.Contains(id)) { return; }
            try { remove(id); trimmed.Add(id); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { log($"mailbox blob removal failed ({x.GetType().Name}); trim retries it"); }
        }
    }

    long Total() => checked(journal.Mailbox().Where(e => !trimmed.Contains(e.Id)).Sum(e => e.Size) +
        scratchDebt() + TransactionScratch.Debt(indexFolder));

    void WriteIndex(string session, bool onlyIfStale = false)
    {
        var path = Path.Combine(indexFolder, session + ".json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(journal.Mailbox(session).Select(e => new
        {
            seq = "m" + e.M, id = e.Accepted.Header.Id, sender = e.Class, senderId = e.Accepted.Mailbox!.SenderId,
            priority = e.Accepted.Header.Priority, accepted = e.Accepted.RecordedAt, size = e.Size, state = e.State,
        }), ProtocolJson.Options);
        try
        {
            if (onlyIfStale && File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) { return; }
            TransactionScratch.Write(path, bytes, 1024 * 1024);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        { log($"mailbox index write failed ({x.GetType().Name}); the journal stays authoritative"); }
    }

    // Cleanup is never fatal: a stale marker or temp file is reconciled or ignored on the next start.
    static void Forget(string path) { try { File.Delete(path); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { } }
}
