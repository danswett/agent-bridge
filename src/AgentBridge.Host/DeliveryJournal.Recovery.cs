using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed partial class DeliveryJournal
{
    readonly Dictionary<(string, string), long> laneOrder = [];
    readonly Dictionary<string, SortedDictionary<long, DeliveryJournalRecord>> pendingBySession = new(StringComparer.Ordinal);
    readonly HashSet<Guid> unavailablePayloads = [];
    long position;

    internal DeliveryJournalRecord[] PendingRecords()
    {
        lock (gate) { return latest.Values.Where(record => record.State is "enqueued" or "demoted" or "promoted")
            .OrderBy(record => laneOrder[(record.Session, record.Header.Id)]).ToArray(); }
    }

    internal DeliveryJournalRecord[] PendingRecords(string session)
    {
        lock (gate) { return pendingBySession.TryGetValue(session, out var pending) ? pending.Values.ToArray() : []; }
    }

    // Both replay and committed transitions replace the lane entry; demotion moves it to the tail.
    void SetLatest(DeliveryJournalRecord record)
    {
        if (terminals.TryGetValue(record.Header.Id, out var terminal) && record != terminal && record.State != "acked")
        { return; }
        var id = (record.Session, record.Header.Id);
        var order = record.State == "promoted" && latest.TryGetValue(id, out var prior) && prior.Header.Priority == "urgent"
            ? laneOrder[id] : ++position;
        if (pendingBySession.TryGetValue(record.Session, out var pending) && laneOrder.TryGetValue(id, out var previous))
        { pending.Remove(previous); }
        latest[id] = record;
        laneOrder[id] = order;
        if (record.State is "enqueued" or "demoted" or "promoted")
        {
            if (pending is null) { pendingBySession[record.Session] = pending = []; }
            pending.Add(order, record);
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
            if (Uncertain || terminals.ContainsKey(key.Item2) || unavailablePayloads.Contains(request) || handoffs.ContainsKey(key) || handoffHistory.Contains(key) || droppedHistory.Contains(key) ||
                !latest.TryGetValue(key, out var record) || record.State is not ("enqueued" or "demoted" or "promoted") ||
                unverified.Contains(key) && record.Header.N == 0 ||
                record.Capability is not null || record.PriorityReason is not null ||
                record.PriorityPrevious is not null || record.PriorityBinding is not null ||
                record.Header.Seq is not null || !Matches(record, DeliveryEnvelope.NormalizeBody(body)))
            { return false; }
            // A protected body authenticates pending delivery, never quarantined priority authority.
            unverified.Remove(key);
            replayed.Remove(key);
            header = record.Header;
            return true;
        }
    }
}
