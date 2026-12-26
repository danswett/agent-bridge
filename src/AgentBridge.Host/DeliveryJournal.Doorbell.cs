using System.Globalization;

namespace AgentBridge.Host;

// One doorbell's durable state (docs/design/doorbell-mailbox-delivery.md, section 1). Ring records never change
// message state, and they hold ids only: the exact text is rebuilt from these fields and the session id.
internal sealed record DoorbellRing(string Id, int Tag, int N, long First, long Last, long Position, int Pid, long StartedAt,
    DateTimeOffset At, string State = "ring", string? Reason = null, DateTimeOffset? Closed = null)
{ public bool Pending => State == "ring"; }

public sealed partial class DeliveryJournal
{
    readonly Dictionary<string, List<DoorbellRing>> rings = new(StringComparer.Ordinal);
    // #6669 slice 1: mail a console too narrow for the pointer never rang (reason width). Closure is derived: a later sighted ring covering it.
    // Kept in a keyed sidecar, never the journal: an older host replaying an unknown record would hold mailbox history damaged.
    readonly Dictionary<string, List<(long First, long Last, DateTimeOffset At)>> unrung = new(StringComparer.Ordinal);
    Action<string>? saveUnrung;

    // Status only: an unreadable or unauthentic sidecar is ignored and names no mail unrung.
    internal void LoadUnrung(string? text, Action<string> save)
    {
        lock (gate)
        {
            saveUnrung = save;
            var cut = text?.LastIndexOf("mac ", StringComparison.Ordinal) ?? -1;
            if (cut < 0 || text![(cut + 4)..].TrimEnd() != UnrungMac(text[..cut])) { return; }
            foreach (var f in text[..cut].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ')))
            {
                if (f.Length == 4 && long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var a) &&
                    long.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out var b) &&
                    long.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out var at))
                { UnrungFor(f[0]).Add((a, b, DateTimeOffset.FromUnixTimeMilliseconds(at))); }
            }
            // A sidecar loaded after a long downtime is pruned and rewritten too, not only on the next refusal.
            if (PruneUnrung()) { SaveUnrung(); }
        }
    }

    // Once per range, wherever it sits among other refusals: it stays open until sighted rings since cover all of it.
    internal void Unrung(string session, long first, long last)
    {
        lock (gate)
        {
            if (unrung.GetValueOrDefault(session)?.Any(u => (u.First, u.Last) == (first, last) && !Covered(session, u.At, first, last)) == true) { return; }
            UnrungFor(session).Add((first, last, Now()));
            PruneUnrung();
            SaveUnrung();
        }
    }

    // Past the 7-day blob retention no expired mail is shown, so older ranges are forgotten, but never one still naming
    // unread mail no sighted ring announced: owner, system and agent mail does not expire.
    bool PruneUnrung()
    {
        var cut = Now() - TimeSpan.FromDays(8);
        var removed = 0;
        foreach (var (session, list) in unrung)
        {
            removed += list.RemoveAll(x => x.At < cut && !mailbox.Values.Any(e => e.Accepted.Session == session && e.State == "mailboxed" &&
                x.First <= e.M && e.M <= x.Last && !Rung(session, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, e.M)));
        }
        return removed > 0;
    }

    void SaveUnrung()
    {
        var body = string.Concat(unrung.SelectMany(p => p.Value.Select(x =>
            string.Create(CultureInfo.InvariantCulture, $"{p.Key} {x.First} {x.Last} {x.At.ToUnixTimeMilliseconds()}\n"))));
        saveUnrung?.Invoke(body + "mac " + UnrungMac(body) + "\n");
    }

    List<(long, long, DateTimeOffset)> UnrungFor(string session) => unrung.TryGetValue(session, out var l) ? l : unrung[session] = [];

    string UnrungMac(string body) => Convert.ToHexStringLower(hmac.ComputeHash(StrictUtf8.GetBytes("mailbox-unrung\n" + body)));

    // Unrung at until: a width refusal covered m by then, and no ring covering m was confirmed (sighted) by then, before
    // or after it: mail a settled ring already announced stays announced when a later, wider pointer is refused.
    bool Unrung(string session, long m, DateTimeOffset until) => unrung.GetValueOrDefault(session)?.Any(u => u.First <= m && m <= u.Last &&
        u.At <= until) == true && !Rung(session, DateTimeOffset.MinValue, until, m);

    // Every message in first..last is covered by a ring sighted since.
    bool Covered(string session, DateTimeOffset since, long first, long last)
    {
        var next = first;
        foreach (var r in (rings.GetValueOrDefault(session) ?? []).Where(r => r.State == "ring-settled" && r.At >= since).OrderBy(r => r.First))
        {
            if (r.First > next) { break; }
            next = Math.Max(next, r.Last + 1);
            if (next > last) { return true; }
        }
        return false;
    }
    // Q12 P2 (#8814): a ring record is intent, flushed before any key; a crash or uncertain keys leave it pending though nothing
    // may have shown. Only its sighting (ring-settled: the agent took the pointer) is notification.
    // Tie rule (#8822): times are whole milliseconds and rings carry no journal order, so a sighting stamped in the same
    // millisecond as until (an expiry) counts as before it: the ring wins, and a tie never hides mail as unrung.
    bool Rung(string session, DateTimeOffset since, DateTimeOffset until, long? m) => rings.GetValueOrDefault(session)?.Any(r => r.State == "ring-settled" &&
        r.At >= since && (r.Closed ?? r.At) <= until && (m is not { } x || r.First <= x && x <= r.Last)) == true;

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
