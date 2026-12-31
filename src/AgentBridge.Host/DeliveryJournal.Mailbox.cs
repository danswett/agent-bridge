using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Route metadata of a mailbox record (docs/design/doorbell-mailbox-delivery.md, section 2). Absent
// (null) on every typed record, so historical MACs are unchanged. StartedAt is exact UTC ticks. Damage is
// the fingerprint of the rejected history an acceptance or repair was made under (#5895), absent while intact.
public sealed record MailboxFields(string Route, long? M = null, string? Class = null, string? SenderId = null,
    string? Account = null, int? Pid = null, long? StartedAt = null, long? Size = null, string? Batch = null,
    int? Tag = null, long? First = null, long? Position = null, string? Page = null, string? Damage = null,
    int[]? Ends = null, int? Part = null, int? End = null);

// Ends: a durable `parts` record fixed this message's split as UTF-16 end offsets of its prepared body (design
// section 3), so it is mid-parts until read; ReadParts counts the parts whose page committed (`read-part`).
// Page: the committed page that read it or reported its expiry (MailboxReader's evidence), so pages survive a restart;
// Order: when that was applied, in journal order, the same live and on replay.
internal sealed record MailboxEntry(DeliveryJournalRecord Accepted, string State = "mailboxed", string? Reason = null,
    DateTimeOffset? Closed = null, int[]? Ends = null, int ReadParts = 0, string? Page = null, long Order = 0)
{
    public bool Parts => Ends is not null;
    public Guid Id => Guid.Parse(Accepted.Header.Id);
    public long M => Accepted.Mailbox!.M!.Value;
    public string Class => Accepted.Mailbox!.Class!;
    public long Size => Accepted.Mailbox!.Size!.Value;
}

internal sealed record MailboxChange(Guid Id, string State, string? Reason = null, string? Page = null, int[]? Ends = null,
    int? Part = null, int? End = null);

// The journal stays the only authority for mailbox state: bodies stay in DeliveryQueueStore,
// and the index is a cache rebuilt from these records.
public sealed partial class DeliveryJournal
{
    readonly Dictionary<string, MailboxEntry> mailbox = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> mailboxSeq = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<DeliveryJournalRecord>> openBatches = new(StringComparer.Ordinal);
    // UUIDs named by damaged mailbox history: never read as absent, so never re-admitted, typed or moved on.
    readonly HashSet<string> held = new(StringComparer.Ordinal);
    int mailboxRejected;
    long mailboxOrder;
    // A rejected record's UUID and session are unauthenticated, so the UUID it replaced is unknown: after
    // replay any rejection holds every unread entry it may have closed and refuses new agent and system
    // routes, until the person repairs a session (DeliveryJournal.MailboxRepair.cs). Owner words still pass.
    bool mailboxDamaged;

    internal MailboxEntry[] Mailbox(string? session = null)
    {
        lock (gate) { return mailbox.Values.Where(e => session is null || e.Accepted.Session == session).OrderBy(e => e.M).ToArray(); }
    }

    // One message's entry by id, without scanning its session's mailbox (#8824: every read judges each item).
    internal MailboxEntry? MailboxOf(Guid id)
    {
        lock (gate) { return mailbox.TryGetValue(id.ToString("D"), out var e) ? e : null; }
    }

    // Null for an unrouted UUID; true only when its mailbox record binds this target, incarnation, class, sender, account and body.
    // `evenHeld` (a retry, #5979 F3) compares a held entry's authentic acceptance rather than refusing it. The incarnation is exact: a stored
    // blob binds its record's start as written (#8927 design). Only `live`, a retry carrying the sender's live process as a restarted host
    // re-estimates it, matches within SessionProcess.StartSlack (#9648 review).
    internal bool? SameOffer(DeliveryQueueItem item, string senderClass, bool evenHeld = false, bool live = false)
    {
        lock (gate)
        {
            var id = item.Request.ToString("D");
            if (!evenHeld && held.Contains(id)) { return false; }
            if (!mailbox.TryGetValue(id, out var e))
            { return senderClass != "owner" && Damaged(item.Target) || Find(item.Request) is not null ? false : null; }
            var f = e.Accepted.Mailbox!;
            return e.Accepted.Session == item.Target && e.Class == senderClass && f.SenderId == item.Sender.Id &&
                f.Account == item.Account && (live ? item.Process.Is(f.Pid, f.StartedAt) : f.Pid == item.Process.Id && f.StartedAt == item.Process.StartedAt?.UtcTicks) &&
                Matches(e.Accepted, DeliveryEnvelope.Prepare(e.Accepted.Header, item.Body).Body);
        }
    }

    // A retry's body against its authentic mailbox record, held or not (#5979 F3); an unknown UUID never matches.
    internal bool MailboxBody(Guid request, string body)
    {
        lock (gate)
        {
            return mailbox.TryGetValue(request.ToString("D"), out var e) &&
                Matches(e.Accepted, DeliveryEnvelope.Prepare(e.Accepted.Header, DeliveryEnvelope.NormalizeBody(body)).Body);
        }
    }

    // Flushed at acceptance, after the payload blob and before `queued` is answered.
    internal bool Mailboxed(DeliveryQueueItem item, string senderClass, string priority, long size, Func<bool>? current = null)
    {
        lock (gate)
        {
            if (Uncertain || SameOffer(item, senderClass) is not null) { throw new InvalidOperationException("Delivery UUID already has a route."); }
            var m = checked(mailboxSeq.GetValueOrDefault(item.Target) + 1);
            var (header, body) = DeliveryEnvelope.Prepare(new(senderClass == "system" ? "system" : item.Sender.From,
                item.Request.ToString("D"), "m" + m, item.At, priority, 0), item.Body);
            var record = Sealed(item.Target, header, "mailboxed", body, new("mailbox", m, senderClass, item.Sender.Id,
                item.Account, item.Process.Id, item.Process.StartedAt?.UtcTicks, size, Damage: mailboxDamaged ? damage : null));
            if (!Applies(record)) { throw new InvalidOperationException("Mailbox acceptance lacks durable evidence."); }
            if (current?.Invoke() == false) { return false; }
            Apply(record = AppendMailbox(record));
            Diagnose(record);
            return true;
        }
    }

    // A multi-message transition is one batch; recovery applies it only if its commit record is present.
    internal void CommitMailbox(string session, IReadOnlyList<MailboxChange> changes)
    {
        lock (gate)
        {
            var batch = Guid.NewGuid().ToString("D");
            var members = changes.Select(c => mailbox.TryGetValue(c.Id.ToString("D"), out var e) && e.Accepted.Session == session
                ? Sealed(session, e.Accepted.Header, c.State, "",
                    new("mailbox", Batch: batch, Page: c.Page, Ends: c.Ends, Part: c.Part, End: c.End), c.Reason) : null).ToArray();
            if (Uncertain || members.Length == 0 || members.Any(r => r is null) || !Valid(members!))
            { throw new InvalidOperationException("Mailbox transition lacks durable evidence."); }
            AppendBatch(session, batch, members!);
        }
    }

    // Caller holds the gate and validated the members.
    void AppendBatch(string session, string batch, IReadOnlyCollection<DeliveryJournalRecord> members)
    {
        var marker = new DeliveryHeader("system", batch, null, Now(), "normal", members.Count);
        AppendMailbox(Sealed(session, marker, "batch-begin", "", new("mailbox", Batch: batch)));
        var written = members.Select(AppendMailbox).ToArray();
        AppendMailbox(Sealed(session, marker, "batch-commit", "", new("mailbox", Batch: batch)));
        foreach (var r in written) { Apply(r); }
        foreach (var r in written) { Diagnose(r); }
    }

    // Replay applies only authentic records and committed batches. A rejected record holds its UUID and
    // every member of its batch: a damaged acceptance or terminal is held, never revived or forgotten.
    void ReplayMailbox(DeliveryJournalRecord r)
    {
        var batch = r.Mailbox!.Batch;
        var authentic = Authentic(r);
        Chain(r, authentic);
        // A live stamp always equals the damage replay has seen at its position; any other came from other history, so it
        // is a rejection: the record then fails every stamp check and FinishMailboxReplay holds it.
        if (authentic && r.Mailbox.Damage is { } stamp && stamp != damage) { Rejected(); }
        if (authentic && r.Mailbox.Route == "doorbell" && RingApplies(r)) { ApplyRing(r); }
        else if (authentic && r.State == "repaired" && batch is null) { ReplayRepair(r); }
        else if (authentic && r.State == "batch-begin" && batch is not null) { openBatches[batch] = []; }
        else if (authentic && batch is not null && r.State != "batch-commit" && openBatches.TryGetValue(batch, out var open))
        { open.Add(r); }
        else if (authentic && batch is null && Applies(r)) { Apply(r); }
        else
        {
            var members = batch is not null && openBatches.Remove(batch, out var m) ? m : [];
            if (authentic && r.State == "batch-commit" && members.Count == r.Header.N && Valid(members)) { members.ForEach(Apply); }
            else { Rejected(); Hold(members.Select(x => x.Header.Id).Append(r.Header.Id)); }
        }
    }

    void FinishMailboxReplay()
    {
        mailboxDamaged = mailboxRejected > 0;
        // An open batch is a crash cut, unless damage elsewhere may have been its commit record; a rejected
        // terminal may have closed any entry. Only an entry admitted under exactly this rejected history, so
        // after every rejected record, is still trusted as unread.
        if (mailboxDamaged)
        {
            Hold(openBatches.Values.SelectMany(b => b).Select(x => x.Header.Id).Concat(mailbox.Keys)
                .Where(id => mailbox.GetValueOrDefault(Canon(id))?.Accepted.Mailbox!.Damage != damage).ToArray());
        }
        if (mailbox.Count > 0 || mailboxRejected > 0 || openBatches.Count > 0)
        {
            log($"mailbox replay: messages={mailbox.Count}, uncommitted batches={openBatches.Count}, held={held.Count}" +
                (mailboxDamaged ? $"; damaged history refuses agent and system routes, repaired sessions={Repaired()}" : ""));
        }
        openBatches.Clear();
    }

    void Hold(IEnumerable<string> ids)
    {
        foreach (var id in ids.OfType<string>().Select(Canon).Where(held.Add).Where(id => mailbox.GetValueOrDefault(id)?.State == "mailboxed"))
        { mailbox[id] = mailbox[id] with { State = "held" }; }
    }

    // The pending-marker sweep knows no session, so damaged history keeps every blob.
    internal bool Routed(Guid id) { lock (gate) { return mailboxDamaged || Mailed(id.ToString("D"), "", true) ||
        terminals.ContainsKey(id.ToString("D")) || latest.Values.Any(r => r.Header.Id == id.ToString("D")); } }

    // #6428: the restore sweep reads the records once, not once per payload as Find would.
    // A UUID two sessions share counts as routed here, where Find would throw.
    internal HashSet<Guid> Routed(IEnumerable<Guid> ids, IEnumerable<DeliveryQueueItem>? payloads = null)
    {
        lock (gate)
        {
            var records = latest.Values.ToArray();
            var known = records.Select(r => r.Header.Id).Concat(terminals.Keys).ToHashSet(StringComparer.Ordinal);
            // Retain every unresolved record, including ones latest overwrote or an authentic terminal suppressed.
            var bodies = (payloads ?? []).ToDictionary(i => i.Request.ToString("D"), i => DeliveryEnvelope.NormalizeBody(i.Body));
            replayEvidence.RemoveWhere(r => (!replayed.Contains((r.Session, r.Header.Id)) || terminals.ContainsKey(r.Header.Id)) &&
                bodies.TryGetValue(r.Header.Id, out var body) && Matches(r, body));
            var unreconciled = replayEvidence.Count != 0;
            if (unreconciled) { log("delivery payload collection held: typed history cannot be reconciled"); }
            return ids.Where(id => unreconciled || mailboxDamaged || Mailed(id.ToString("D"), "", true) || known.Contains(id.ToString("D"))).ToHashSet();
        }
    }

    // True when an agent or system offer to this session must be refused for damaged history.
    internal bool MailboxDamagedFor(string session) { lock (gate) { return Damaged(session); } }

    // An admission refusal, not a journal failure: the lane drops the item without latching uncertainty.
    internal bool Refuses(string session, DeliveryHeader header)
    {
        lock (gate) { return Refused(header.Id, session, header.From.StartsWith("owner:", StringComparison.Ordinal)); }
    }

    // Host-wide, whatever a session's repair: migration, the restart drop and the mailbox route need every record to be readable.
    internal bool MailboxDamaged { get { lock (gate) { return mailboxDamaged; } } }

    // A held UUID is quarantined for every sender; an unrepaired session refuses all but owner words.
    internal bool Quarantined(DeliveryQueueItem item, string senderClass)
    { lock (gate) { return held.Contains(item.Request.ToString("D")) || senderClass != "owner" && Damaged(item.Target); } }

    internal bool MailboxOwns(Guid id) { lock (gate) { return Migrated(id.ToString("D")); } }

    // A read page's evidence, keyed and domain-separated as Binding is: page text holds bodies, so an unkeyed digest
    // in the journal would let a journal copy confirm guesses of short bodies.
    internal string PageHash(string text) { lock (gate) { return Convert.ToHexStringLower(hmac.ComputeHash(
        StrictUtf8.GetBytes(JsonSerializer.Serialize(new[] { "mailbox-page", text }))))[..16]; } }

    // A host system notice's UUID, keyed and domain-separated as PageHash is: stable for this host, unguessable to an agent,
    // so no agent offer can take a notice's UUID first and block it.
    internal Guid NoticeId(string session, string key)
    {
        byte[] bytes;
        lock (gate) { bytes = hmac.ComputeHash(StrictUtf8.GetBytes(JsonSerializer.Serialize(new[] { "system-notice-v1", session, key })))[..16]; }
        bytes[6] = (byte)(bytes[6] & 0x0F | 0x80);
        bytes[8] = (byte)(bytes[8] & 0x3F | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    bool Mailed(string id, string session, bool owner) => Refused(id, session, owner) || mailbox.ContainsKey(Canon(id));

    bool Refused(string id, string session, bool owner) => !owner && Damaged(session) || held.Contains(Canon(id));

    // Damage may change only a UUID's casing; quarantine keys on the canonical form.
    static string Canon(string id) => Guid.TryParse(id, out var g) ? g.ToString("D") : id;

    // Distinct UUIDs, each applying, except that a migration batch may expire a member it files (#5934): one
    // `dropped` ttl after its `mailboxed`, never for owner words. Filed sequence numbers rise within the batch.
    bool Valid(IEnumerable<DeliveryJournalRecord> members)
    {
        var seen = new Dictionary<string, DeliveryJournalRecord>(StringComparer.Ordinal);
        var last = 0L;
        foreach (var r in members)
        {
            if (seen.TryAdd(r.Header.Id, r))
            {
                if (!Applies(r) || r.State == "mailboxed" && r.Mailbox!.M!.Value <= last) { return false; }
                if (r.State == "mailboxed") { last = r.Mailbox!.M!.Value; }
            }
            else if (seen[r.Header.Id] is not { State: "mailboxed" } filed || filed.Mailbox!.Class == "owner" ||
                r is not { State: "dropped", Reason: "ttl" } || r.Session != filed.Session) { return false; }
            else { seen[r.Header.Id] = r; }
        }
        return true;
    }

    bool Applies(DeliveryJournalRecord r)
    {
        if (r.State == "mailboxed")
        {
            return !Mailed(r.Header.Id, r.Session, r.Mailbox?.Class == "owner") && Guid.TryParseExact(r.Header.Id, "D", out _) &&
                r.Mailbox is { M: > 0 and var m, Class: "owner" or "system" or "agent", Size: >= 0 } &&
                m > mailboxSeq.GetValueOrDefault(r.Session) && r.Header.Seq == "m" + m;
        }
        // `reported`: a committed page showed this TTL expiry in its summary, once; the entry stays dropped.
        if (r.State == "reported")
        {
            return mailbox.TryGetValue(r.Header.Id, out var d) && d.Accepted.Session == r.Session &&
                d is { State: "dropped", Reason: "ttl", Page: null } && r.Reason is null && r.Mailbox?.Page is not null;
        }
        // Read and dropped are terminal; parts is not, and is fixed once: ascending positive UTF-16 ends. Each read-part
        // names the next part, never the last, and its end; read comes only with the last part. Owner words never take
        // the TTL drop, and a message mid-parts is dropped only when its sender's authority is revoked. A changed binding drops
        // with account-changed or target-ended; an adopted session's whole message drops with inbox once the inbox holds it (InboxAdoption).
        return mailbox.TryGetValue(r.Header.Id, out var e) && e.Accepted.Session == r.Session && e.State == "mailboxed" &&
            (r.State == "read" && r.Reason is null && (e.Ends is null || e.ReadParts == e.Ends.Length - 1) ||
                r.State == "parts" && r.Reason is null && !e.Parts && r.Mailbox?.Ends is [> 0, ..] ends &&
                    ends.Zip(ends.Skip(1)).All(p => p.First < p.Second) ||
                r.State == "read-part" && r.Reason is null && e.Ends is { } have && e.ReadParts + 1 < have.Length &&
                    r.Mailbox?.Part == e.ReadParts + 1 && r.Mailbox.End == have[e.ReadParts] ||
                r.State == "dropped" && (r.Reason == "revoked" || !e.Parts && (r.Reason is "purged" or "account-changed" or "target-ended" or "inbox" ||
                    r.Reason is "ttl" && e.Class != "owner")));
    }

    void Apply(DeliveryJournalRecord r)
    {
        if (r.State == "mailboxed")
        {
            mailbox[r.Header.Id] = new(r);
            mailboxSeq[r.Session] = r.Mailbox!.M!.Value;
        }
        else if (r.State == "parts") { mailbox[r.Header.Id] = mailbox[r.Header.Id] with { Ends = r.Mailbox!.Ends }; }
        else if (r.State == "read-part") { mailbox[r.Header.Id] = mailbox[r.Header.Id] with { ReadParts = r.Mailbox!.Part!.Value }; }
        else if (r.State == "reported") { mailbox[r.Header.Id] = mailbox[r.Header.Id] with { Page = r.Mailbox!.Page, Order = ++mailboxOrder }; }
        else { mailbox[r.Header.Id] = mailbox[r.Header.Id] with { State = r.State, Reason = r.Reason, Closed = r.RecordedAt, Page = r.Mailbox!.Page, Order = ++mailboxOrder }; }
    }

    DateTimeOffset Now() => DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds());

    // Hmac binds the body when one is given; TerminalHmac, domain-separated, authenticates the
    // metadata so replay can verify every mailbox record without its payload.
    DeliveryJournalRecord Sealed(string session, DeliveryHeader header, string state, string body, MailboxFields fields,
        string? reason = null, DateTimeOffset? at = null)
    {
        var record = new DeliveryJournalRecord(session, header, state, at ?? Now(), "", Reason: reason) { Mailbox = fields };
        record = record with { Hmac = Convert.ToBase64String(Mac(record, body)) };
        return record with { TerminalHmac = Convert.ToBase64String(TerminalMac(record)) };
    }

    bool Authentic(DeliveryJournalRecord r)
    {
        try
        {
            return r.TerminalHmac is not null && r.Hmac is not null && System.Security.Cryptography.CryptographicOperations
                .FixedTimeEquals(Convert.FromBase64String(r.TerminalHmac), TerminalMac(r));
        }
        catch (FormatException) { return false; }
    }

    // Returns the record as replay will read it, so live and recovered state are identical.
    DeliveryJournalRecord AppendMailbox(DeliveryJournalRecord record)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, ProtocolJson.Options);
        // The record may have landed: latch like a typed write, so neither route admits until recovery.
        try { append(bytes); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or InvalidDataException)
        { Uncertain = true; log($"delivery journal mailbox write failed ({x.GetType().Name}); no success acknowledgement"); DiagnoseFailed(record); throw; }
        return JsonSerializer.Deserialize<DeliveryJournalRecord>(bytes, ProtocolJson.Options)!;
    }
}
