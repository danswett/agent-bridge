using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Route metadata of a mailbox record (docs/design/doorbell-mailbox-delivery.md, section 2). Absent
// (null) on every typed record, so historical MACs are unchanged. StartedAt is exact UTC ticks.
public sealed record MailboxFields(string Route, long? M = null, string? Class = null, string? SenderId = null,
    string? Account = null, int? Pid = null, long? StartedAt = null, long? Size = null, string? Batch = null,
    int? Tag = null, long? First = null, long? Position = null);

internal sealed record MailboxEntry(DeliveryJournalRecord Accepted, string State = "mailboxed", string? Reason = null,
    DateTimeOffset? Closed = null)
{
    public Guid Id => Guid.Parse(Accepted.Header.Id);
    public long M => Accepted.Mailbox!.M!.Value;
    public string Class => Accepted.Mailbox!.Class!;
    public long Size => Accepted.Mailbox!.Size!.Value;
}

internal sealed record MailboxChange(Guid Id, string State, string? Reason = null);

// The journal stays the only authority for mailbox state: bodies stay in DeliveryQueueStore,
// and the index is a cache rebuilt from these records.
public sealed partial class DeliveryJournal
{
    readonly Dictionary<string, MailboxEntry> mailbox = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> mailboxSeq = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<DeliveryJournalRecord>> openBatches = new(StringComparer.Ordinal);
    int mailboxRejected;

    internal MailboxEntry[] Mailbox(string? session = null)
    {
        lock (gate) { return mailbox.Values.Where(e => session is null || e.Accepted.Session == session).OrderBy(e => e.M).ToArray(); }
    }

    // Null for an unrouted UUID; true only when its mailbox record binds this target, class, sender, account and body.
    internal bool? SameOffer(DeliveryQueueItem item, string senderClass)
    {
        lock (gate)
        {
            var id = item.Request.ToString("D");
            if (!mailbox.TryGetValue(id, out var e)) { return Find(item.Request) is null ? null : false; }
            return e.Accepted.Session == item.Target && e.Class == senderClass && e.Accepted.Mailbox!.SenderId == item.Sender.Id &&
                e.Accepted.Mailbox.Account == item.Account && Matches(e.Accepted, DeliveryEnvelope.Prepare(e.Accepted.Header, item.Body).Body);
        }
    }

    // Flushed at acceptance, after the payload blob and before `queued` is answered.
    internal void Mailboxed(DeliveryQueueItem item, string senderClass, string priority, long size)
    {
        lock (gate)
        {
            if (Uncertain || SameOffer(item, senderClass) is not null) { throw new InvalidOperationException("Delivery UUID already has a route."); }
            var m = checked(mailboxSeq.GetValueOrDefault(item.Target) + 1);
            var (header, body) = DeliveryEnvelope.Prepare(new(senderClass == "system" ? "system" : item.Sender.From,
                item.Request.ToString("D"), "m" + m, item.At, priority, 0), item.Body);
            var record = Sealed(item.Target, header, "mailboxed", body, new("mailbox", m, senderClass, item.Sender.Id,
                item.Account, item.Process.Id, item.Process.StartedAt?.UtcTicks, size));
            if (!Applies(record)) { throw new InvalidOperationException("Mailbox acceptance lacks durable evidence."); }
            Apply(AppendMailbox(record));
        }
    }

    // A multi-message transition is one batch; recovery applies it only if its commit record is present.
    internal void CommitMailbox(string session, IReadOnlyList<MailboxChange> changes)
    {
        lock (gate)
        {
            var batch = Guid.NewGuid().ToString("D");
            var members = changes.Select(c => mailbox.TryGetValue(c.Id.ToString("D"), out var e) && e.Accepted.Session == session
                ? Sealed(session, e.Accepted.Header, c.State, "", new("mailbox", Batch: batch), c.Reason) : null).ToArray();
            if (Uncertain || members.Length == 0 || members.Any(r => r is null) || !Valid(members!))
            { throw new InvalidOperationException("Mailbox transition lacks durable evidence."); }
            var marker = new DeliveryHeader("system", batch, null, Now(), "normal", members.Length);
            AppendMailbox(Sealed(session, marker, "batch-begin", "", new("mailbox", Batch: batch)));
            var written = members.Select(r => AppendMailbox(r!)).ToArray();
            AppendMailbox(Sealed(session, marker, "batch-commit", "", new("mailbox", Batch: batch)));
            foreach (var r in written) { Apply(r); }
        }
    }

    // Replay: an unauthenticated record, a member outside an open batch or an uncommitted batch changes nothing.
    void ReplayMailbox(DeliveryJournalRecord r)
    {
        var batch = r.Mailbox!.Batch;
        if (!Authentic(r)) { mailboxRejected++; }
        else if (r.Mailbox.Route == "doorbell" && RingApplies(r)) { ApplyRing(r); }
        else if (r.State == "batch-begin" && batch is not null) { openBatches[batch] = []; }
        else if (r.State == "batch-commit" && batch is not null && openBatches.Remove(batch, out var members) &&
            members.Count == r.Header.N && Valid(members)) { members.ForEach(Apply); }
        else if (batch is not null && r.State is not ("batch-begin" or "batch-commit") &&
            openBatches.TryGetValue(batch, out var open)) { open.Add(r); }
        else if (batch is null && Applies(r)) { Apply(r); }
        else { mailboxRejected++; }
    }

    void FinishMailboxReplay()
    {
        if (mailbox.Count > 0 || mailboxRejected > 0 || openBatches.Count > 0)
        { log($"mailbox replay: messages={mailbox.Count}, uncommitted batches={openBatches.Count}, rejected={mailboxRejected}"); }
        openBatches.Clear();
    }

    bool Valid(IReadOnlyCollection<DeliveryJournalRecord> members) =>
        members.Select(r => r.Header.Id).Distinct(StringComparer.Ordinal).Count() == members.Count && members.All(Applies);

    bool Applies(DeliveryJournalRecord r)
    {
        if (r.State == "mailboxed")
        {
            return !mailbox.ContainsKey(r.Header.Id) && Guid.TryParseExact(r.Header.Id, "D", out _) &&
                r.Mailbox is { M: > 0 and var m, Class: "owner" or "system" or "agent", Size: >= 0 } &&
                m > mailboxSeq.GetValueOrDefault(r.Session) && r.Header.Seq == "m" + m;
        }
        // Read and dropped are terminal; owner words never take the TTL drop.
        return mailbox.TryGetValue(r.Header.Id, out var e) && e.Accepted.Session == r.Session && e.State == "mailboxed" &&
            (r.State == "read" && r.Reason is null || r.State == "dropped" && r.Reason is "purged" ||
                r.State == "dropped" && r.Reason is "ttl" && e.Class != "owner");
    }

    void Apply(DeliveryJournalRecord r)
    {
        if (r.State == "mailboxed")
        {
            mailbox[r.Header.Id] = new(r);
            mailboxSeq[r.Session] = r.Mailbox!.M!.Value;
        }
        else { mailbox[r.Header.Id] = mailbox[r.Header.Id] with { State = r.State, Reason = r.Reason, Closed = r.RecordedAt }; }
    }

    DateTimeOffset Now() => DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds());

    // Hmac binds the body when one is given; TerminalHmac, domain-separated, authenticates the
    // metadata so replay can verify every mailbox record without its payload.
    DeliveryJournalRecord Sealed(string session, DeliveryHeader header, string state, string body, MailboxFields fields,
        string? reason = null)
    {
        var record = new DeliveryJournalRecord(session, header, state, Now(), "", Reason: reason) { Mailbox = fields };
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
        { Uncertain = true; log($"delivery journal mailbox write failed ({x.GetType().Name}); no success acknowledgement"); throw; }
        return JsonSerializer.Deserialize<DeliveryJournalRecord>(bytes, ProtocolJson.Options)!;
    }
}
