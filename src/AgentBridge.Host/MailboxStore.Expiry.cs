using System.Collections.Concurrent;

namespace AgentBridge.Host;

// Count only (design section 4, Q4): no bodies or ranges; at most 16 senders, largest first, then "+k more senders".
internal sealed record MailboxExpiredSummary(IReadOnlyList<(string Sender, int Count)> Senders, int MoreSenders, DateTimeOffset Through);

// TTL expiry (#5867; docs/design/doorbell-mailbox-delivery.md, section 4). Dedupe needs nothing here: a
// re-offer of a known UUID, expired or not, is answered Known by Accept and changes nothing.
internal sealed partial class MailboxStore
{
    const int SummarySenders = 16;
    static readonly TimeSpan SweepPeriod = TimeSpan.FromMinutes(1);
    // Session, then page token, then the ids that page holds. Guarded by the session lock.
    readonly ConcurrentDictionary<string, Dictionary<string, HashSet<Guid>>> inFlight = new(StringComparer.Ordinal);

    // #5217: a served but uncommitted page, or a message mid-parts, is never expired, dropped or re-sent, so
    // its replay returns exactly that page. The read verb holds it while served and releases it after its
    // commit or once its reader is gone; a restart drops the holds, and recovered parts must hold again.
    // Only still-unread ids are held, under the lock expiry takes: the caller serves exactly the returned ids.
    // Holds are owned by page token: overlapping pages each keep their own, so one page's release never
    // exposes a message another page still serves, and a replay of the same page holds nothing twice.
    // An overdue id is held only by a replay of the page already serving it, as one an unacked page already serves
    // (`served`, the reader's in-flight set), or as the continuation of a
    // message mid-parts (durable `parts`, so also after restart): expiry may be deferred a millisecond
    // (TtlBatchedNow), and a new page must never serve a fresh one as live meanwhile. An uncertain
    // journal may have landed a read or TTL batch it never applied, so it holds nothing until recovery.
    internal IReadOnlyList<Guid> Hold(string session, string page, IEnumerable<Guid> ids, IReadOnlySet<Guid>? served = null)
    {
        lock (sessions.GetOrAdd(session, _ => new()))
        {
            if (journal.Uncertain) { throw new InvalidOperationException("Mailbox journal uncertain; recovery comes first."); }
            // Sampled under the lock: a wait for it may cross a message's deadline.
            var now = Now();
            var pages = inFlight.GetOrAdd(session, _ => new(StringComparer.Ordinal));
            var own = pages.TryGetValue(page, out var p) ? p : pages[page] = [];
            var unread = journal.Mailbox(session).Where(e => e.State == "mailboxed" && (!Overdue(e, now) || own.Contains(e.Id) || e.Parts || served?.Contains(e.Id) == true))
                .Select(e => e.Id).ToHashSet();
            var held = ids.Where(unread.Contains).Distinct().ToArray();
            own.UnionWith(held);
            return held;
        }
    }

    internal void Release(string session, string page)
    {
        lock (sessions.GetOrAdd(session, _ => new())) { if (inFlight.TryGetValue(session, out var pages)) { pages.Remove(page); } }
    }

    // Caller holds the session lock.
    internal bool Held(string session, Guid id) => inFlight.TryGetValue(session, out var pages) && pages.Values.Any(p => p.Contains(id));

    // The reader's served, uncommitted ids for a session (MailboxReader.InFlight); it takes only the reader's gate.
    internal Func<string, IReadOnlySet<Guid>>? Served { get; set; }

    // Caller holds the session lock. A read commit of a held message is its normal release path; a drop is
    // refused, and so is a second TTL batch within one journal millisecond (see TtlBatchedNow). Only a page
    // holding a message may fix its parts, so a parts record never revives an overdue message.
    void RefuseHeldDrops(string session, IReadOnlyList<MailboxChange> changes)
    {
        if (changes.Any(c => c.State is not ("read" or "parts" or "read-part") && Held(session, c.Id)))
        { throw new InvalidOperationException("A message on a served page is never dropped before its commit."); }
        if (changes.Any(c => c.State == "parts" && !Held(session, c.Id)))
        { throw new InvalidOperationException("Only a page holding a message fixes its parts."); }
        if (changes.Any(c => c.Reason == "ttl") && TtlBatchedNow(session))
        { throw new InvalidOperationException("One TTL batch per journal millisecond."); }
    }

    // Journal times are whole milliseconds: one TTL batch per millisecond keeps a summary's Through exact.
    internal bool TtlBatchedNow(string session)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds());
        return journal.Mailbox(session).Any(e => e.Reason == "ttl" && e.Closed >= now);
    }

    // #6415: only what MessageRetention lets expire is ever due, at its own TTL capped by the host setting; reliable words never.
    bool Overdue(MailboxEntry e, DateTimeOffset now) => Due(e.Class, e.Accepted.Header.Priority, e.Accepted.RecordedAt, now);
    bool Due(string senderClass, string? priority, DateTimeOffset accepted, DateTimeOffset now) => MessageRetention.Ttl(senderClass, priority) is { } ttl &&
        accepted <= now - TimeSpan.FromMinutes(Math.Min(ttl.TotalMinutes, caps.TtlMinutes));
    internal bool Overdue(MailboxEntry e) => Overdue(e, Now());

    DateTimeOffset Now()
    {
        // At most the 7-day blob retention, so an expired body is still there for a person's show.
        if (caps.TtlMinutes is < 1 or > MessageDeliverySettings.MaxTtlMinutes) { throw new InvalidOperationException("Mailbox TTL is out of range."); }
        return time.GetUtcNow();
    }

    // Run at ring, at read and by the sweep. Unread expiring messages (an agent's fyi notice) expire TTL after host
    // acceptance as one committed batch. Reliable words, read messages and messages mid-parts never expire.
    internal int Expire(string session) => Expire(session, () => new HashSet<Guid>(), out _);
    internal int Expire(string session, Func<IReadOnlySet<Guid>> served, out bool deferred)
    {
        lock (sessions.GetOrAdd(session, _ => new()))
        {
            var now = Now();
            var due = journal.Mailbox(session).Where(e => e.State == "mailboxed" && Overdue(e, now) && !e.Parts && !Held(session, e.Id))
                .ExceptBy((Served?.Invoke(session) ?? new HashSet<Guid>()).ToArray().Concat(served()), e => e.Id).Select(e => new MailboxChange(e.Id, "dropped", "ttl")).ToArray();
            if ((deferred = due.Length > 0 && TtlBatchedNow(session)) || due.Length == 0) { return 0; }
            journal.CommitMailbox(session, due);
            WriteIndex(session);
            var ids = due.Select(d => d.Id).ToHashSet();
            var unrung = journal.Mailbox(session).Count(e => ids.Contains(e.Id) && journal.Unrung(e));
            log($"mailbox expiry: session={session}, expired={due.Length}" + (unrung > 0 ? $", unrung={unrung}" : ""));
            return due.Length;
        }
    }

    internal int Sweep() =>
        journal.Mailbox().Where(e => e.State == "mailboxed").Select(e => e.Accepted.Session).Distinct().Where(s => SessionId.IsMatch(s)).Sum(Expire);

    // Once a minute. A failed sweep (for example an uncertain journal) is logged and tried again next tick;
    // nothing escapes into the timer thread, where it would end the host.
    internal ITimer StartSweep() => time.CreateTimer(_ =>
    {
        try { Sweep(); Trim(); }
        catch (Exception x) when (x is not OutOfMemoryException)
        { log($"mailbox expiry sweep failed ({x.GetType().Name}); it runs again next minute"); }
        finally { Doubt(); }
    }, null, SweepPeriod, SweepPeriod);

    // Expiries closed after `since`. The read verb passes back the Through of the summary it served (not its
    // commit time), so an expiry between serve and commit is counted on the next read rather than lost.
    internal MailboxExpiredSummary ExpiredSummary(string session, DateTimeOffset since = default)
    {
        var expired = journal.Mailbox(session).Where(e => e is { State: "dropped", Reason: "ttl" } && e.Closed > since).ToArray();
        var counts = expired.GroupBy(e => e.Accepted.Mailbox!.SenderId ?? "", StringComparer.Ordinal).Select(g => (Sender: g.Key, Count: g.Count()))
            .OrderByDescending(s => s.Count).ThenBy(s => s.Sender, StringComparer.Ordinal).ToArray();
        return new(counts.Take(SummarySenders).ToArray(), Math.Max(0, counts.Length - SummarySenders),
            expired.Length == 0 ? since : expired.Max(e => e.Closed!.Value));
    }
}
