namespace AgentBridge.Host;

// One doorbell's durable state (docs/design/doorbell-mailbox-delivery.md, section 1). Ring records never change
// message state, and they hold ids only: the exact text is rebuilt from these fields and the session id.
internal sealed record DoorbellRing(string Id, int Tag, int N, long First, long Last, long Position, int Pid, long StartedAt,
    DateTimeOffset At, string State = "ring", string? Reason = null, DateTimeOffset? Closed = null)
{ public bool Pending => State == "ring"; }

public sealed partial class DeliveryJournal
{
    readonly Dictionary<string, List<DoorbellRing>> rings = new(StringComparer.Ordinal);

    internal DoorbellRing[] Rings(string session) { lock (gate) { return rings.TryGetValue(session, out var list) ? [.. list] : []; } }
    internal string[] RingingSessions() { lock (gate) { return [.. rings.Where(p => p.Value.Any(r => r.Pending)).Select(p => p.Key)]; } }

    // A rejected record may have been a pending ring of any session; doorbells stay parked (recovery is a later leaf).
    internal bool RingsDamaged { get { lock (gate) { return mailboxRejected > 0; } } }

    // Flushed before any key, so a crash after it recovers the ring as pending and never re-types it.
    internal DoorbellRing Ring(string session, DoorbellRing ring) => AppendRing(session, ring, "ring", null,
        new("doorbell", ring.Last, Pid: ring.Pid, StartedAt: ring.StartedAt, Tag: ring.Tag, First: ring.First, Position: ring.Position));

    internal DoorbellRing CloseRing(string session, DoorbellRing ring, string state, string? reason = null) =>
        AppendRing(session, ring, state, reason, new("doorbell"));

    DoorbellRing AppendRing(string session, DoorbellRing ring, string state, string? reason, MailboxFields fields)
    {
        lock (gate)
        {
            var record = Sealed(session, new("system", ring.Id, null, Now(), "normal", ring.N), state, "", fields, reason);
            if (Uncertain || !RingApplies(record)) { throw new InvalidOperationException("Doorbell transition lacks durable evidence."); }
            // A stale retry (#737 S3): a ring for mail an earlier ring already announced and that is still unread. A ring
            // retired not-typed announced nothing.
            var retry = state == "ring" && rings.GetValueOrDefault(session)?.Any(x => x.Last >= ring.First && x.Reason != "not-typed") == true;
            ApplyRing(record = AppendMailbox(record));
            Diagnose(record, retry ? Core.Diagnostics.DeliveryReasonCode.StaleRetry : null);
            return rings[session].Single(r => r.Id == ring.Id);
        }
    }

    // At most one pending ring per session; only a pending ring retires, and only with a closed reason.
    bool RingApplies(DeliveryJournalRecord r)
    {
        var list = rings.GetValueOrDefault(r.Session) ?? [];
        if (r.State == "ring")
        {
            return Guid.TryParseExact(r.Header.Id, "D", out _) && list.All(x => !x.Pending && x.Id != r.Header.Id) &&
                r.Mailbox is { First: long first, M: long last, Tag: >= 0 and < 100, Position: >= 0, Pid: not null, StartedAt: not null } &&
                first > 0 && last >= first && r.Header.N is >= 1 and <= 999;
        }
        var ring = list.Find(x => x.Id == r.Header.Id);
        return r.State == "ring-settled" && ring is { State: "ring" or "ring-retired" } ||
            r.State == "ring-retired" && ring is { Pending: true } && r.Reason is "target-ended" or "lane-clear" or "not-typed";
    }

    void ApplyRing(DeliveryJournalRecord r)
    {
        if (!rings.TryGetValue(r.Session, out var list)) { rings[r.Session] = list = []; }
        var f = r.Mailbox!;
        if (r.State == "ring")
        {
            list.Add(new(r.Header.Id, f.Tag!.Value, r.Header.N, f.First!.Value, f.M!.Value, f.Position!.Value, f.Pid!.Value,
                f.StartedAt!.Value, r.RecordedAt));
            return;
        }
        var i = list.FindIndex(x => x.Id == r.Header.Id);
        list[i] = list[i] with { State = r.State, Reason = r.Reason, Closed = r.RecordedAt };
    }
}
