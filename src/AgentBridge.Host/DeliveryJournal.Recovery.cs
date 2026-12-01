using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed partial class DeliveryJournal
{
    internal DeliveryJournalRecord[] PendingRecords()
    {
        lock (gate) { return latest.Values.Where(record => record.State is "enqueued" or "demoted").ToArray(); }
    }

    internal void PayloadUnavailable(Guid id)
    {
        lock (gate)
        {
            if (Find(id) is { State: "enqueued" or "demoted" } record)
            { unverified.Add((record.Session, record.Header.Id)); }
        }
    }

    // Recovered payloads must match the authenticated pre-handoff record. A handoff anywhere in
    // history stays inert, even if a later record claims "enqueued" after an uncertain submission.
    internal bool RecoverPending(string session, Guid request, string body, out DeliveryHeader? header)
    {
        lock (gate)
        {
            header = null;
            var key = (session, request.ToString("D"));
            if (Uncertain || unverified.Contains(key) || handoffs.ContainsKey(key) ||
                !latest.TryGetValue(key, out var record) || record.State is not ("enqueued" or "demoted") ||
                record.Header.Seq is not null || !Matches(record, DeliveryEnvelope.NormalizeBody(body)))
            { return false; }
            replayed.Remove(key);
            header = record.Header;
            return true;
        }
    }
}
