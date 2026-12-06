using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed partial class DeliveryJournal
{
    readonly Dictionary<(string, string), long> laneOrder = [];
    // First enqueue time of each pending typed item (#5934 migration TTL); a demotion keeps it.
    readonly Dictionary<(string, string), DateTimeOffset> acceptedAt = [];
    readonly Dictionary<string, SortedDictionary<long, DeliveryJournalRecord>> pendingBySession = new(StringComparer.Ordinal);
    readonly HashSet<Guid> unavailablePayloads = [];
    long position;

    internal DeliveryJournalRecord[] PendingRecords()
    {
        lock (gate) { return latest.Values.Where(record => record.State is "enqueued" or "demoted" && !Migrated(record))
            .OrderBy(record => laneOrder[(record.Session, record.Header.Id)]).ToArray(); }
    }

    internal DeliveryJournalRecord[] PendingRecords(string session)
    {
        lock (gate) { return pendingBySession.TryGetValue(session, out var pending) ? pending.Values.Where(r => !Migrated(r)).ToArray() : []; }
    }

    // A typed record whose UUID a committed migration batch moved to the mailbox (#5934) is no longer pending.
    bool Migrated(DeliveryJournalRecord record) => mailbox.ContainsKey(record.Header.Id) || held.Contains(record.Header.Id);

    // Both replay and committed transitions replace the lane entry; demotion moves it to the tail.
    void SetLatest(DeliveryJournalRecord record)
    {
        if (terminals.TryGetValue(record.Header.Id, out var terminal) && record != terminal && record.State != "acked")
        { return; }
        var id = (record.Session, record.Header.Id);
        if (pendingBySession.TryGetValue(record.Session, out var pending) && laneOrder.TryGetValue(id, out var previous))
        { pending.Remove(previous); }
        latest[id] = record;
        laneOrder[id] = ++position;
        if (record.State == "enqueued") { acceptedAt.TryAdd(id, DateTimeOffset.FromUnixTimeMilliseconds(record.RecordedAt.ToUnixTimeMilliseconds())); }
        else if (record.State != "demoted") { acceptedAt.Remove(id); }
        if (record.State is "enqueued" or "demoted")
        {
            if (pending is null) { pendingBySession[record.Session] = pending = []; }
            pending.Add(position, record);
        }
        else if (pending is { Count: 0 }) { pendingBySession.Remove(record.Session); }
    }

    internal void PayloadUnavailable(Guid id)
    {
        lock (gate)
        {
            unavailablePayloads.Add(id);
            if (Find(id) is { State: "enqueued" or "demoted" } record)
            { unverified.Add((record.Session, record.Header.Id)); }
        }
    }

    // Recovered payloads must match the authenticated pre-handoff record. Any historical handoff
    // or drop stays inert, even if a later authentic record claims "enqueued" or "demoted".
    internal bool RecoverPending(string session, Guid request, string body, out DeliveryHeader? header)
    {
        lock (gate)
        {
            header = null;
            var key = (session, request.ToString("D"));
            if (Recoverable(key, request, body) is not { } record) { return false; }
            // A protected body authenticates pending delivery, never quarantined priority authority.
            unverified.Remove(key);
            replayed.Remove(key);
            header = record.Header;
            return true;
        }
    }

    // Caller holds the gate. A UUID moved to (or held by) the mailbox is never typed again.
    DeliveryJournalRecord? Recoverable((string, string) key, Guid request, string body)
    {
        if (Uncertain || terminals.ContainsKey(key.Item2) || unavailablePayloads.Contains(request) || handoffs.ContainsKey(key) || handoffHistory.Contains(key) || droppedHistory.Contains(key) ||
            mailbox.ContainsKey(key.Item2) || held.Contains(key.Item2) ||
            !latest.TryGetValue(key, out var record) || record.State is not ("enqueued" or "demoted") ||
            unverified.Contains(key) && record.Header.N == 0 ||
            record.Capability is not null || record.PriorityReason is not null ||
            record.PriorityPrevious is not null || record.PriorityBinding is not null ||
            record.Header.Seq is not null || !Matches(record, DeliveryEnvelope.NormalizeBody(body)))
        { return null; }
        return record;
    }
}
