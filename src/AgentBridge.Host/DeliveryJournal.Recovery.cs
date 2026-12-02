using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed partial class DeliveryJournal
{
    readonly Dictionary<(string, string), long> laneOrder = [];
    readonly HashSet<Guid> unavailablePayloads = [];
    long position;

    internal DeliveryJournalRecord[] PendingRecords()
    {
        lock (gate) { return latest.Values.Where(record => record.State is "enqueued" or "demoted")
            .OrderBy(record => laneOrder[(record.Session, record.Header.Id)]).ToArray(); }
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
            if (Uncertain || unavailablePayloads.Contains(request) || handoffs.ContainsKey(key) || handoffHistory.Contains(key) || droppedHistory.Contains(key) ||
                !latest.TryGetValue(key, out var record) || record.State is not ("enqueued" or "demoted") ||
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
