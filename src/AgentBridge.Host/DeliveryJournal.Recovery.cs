using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed partial class DeliveryJournal
{
    bool recoveryQuarantined;

    internal string BindPayload(DeliveryQueueItem item)
    {
        lock (gate)
        {
            return Convert.ToBase64String(hmac.ComputeHash(StrictUtf8.GetBytes(
                "queued-payload-v1\n" + JsonSerializer.Serialize(item, DeliveryQueueStore.PayloadJson))));
        }
    }

    bool PayloadMatches(DeliveryJournalRecord record, DeliveryQueueItem item) =>
        record.Session == item.Target && record.Header.Id == item.Request.ToString("D") &&
        record.Header.From == item.Sender.From && record.Header.At.ToUnixTimeSeconds() == item.At.ToUnixTimeSeconds() &&
        record.PayloadBinding is not null && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(record.PayloadBinding), Encoding.UTF8.GetBytes(BindPayload(item)));

    internal bool MatchesPayload(DeliveryQueueItem item)
    {
        lock (gate)
        { return latest.TryGetValue((item.Target, item.Request.ToString("D")), out var record) && PayloadMatches(record, item); }
    }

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
    internal bool RecoverPending(string session, Guid request, string body, out DeliveryHeader? header) =>
        RecoverPending(session, request, body, null, out header);

    internal bool RecoverPending(DeliveryQueueItem item, out DeliveryHeader? header) =>
        RecoverPending(item.Target, item.Request, item.Body, item, out header);

    bool RecoverPending(string session, Guid request, string body, DeliveryQueueItem? saved, out DeliveryHeader? header)
    {
        lock (gate)
        {
            header = null;
            var key = (session, request.ToString("D"));
            if (Uncertain || recoveryQuarantined || !replayed.Contains(key) ||
                (saved is null && unverified.Contains(key)) || handoffs.ContainsKey(key) ||
                !latest.TryGetValue(key, out var record) || record.State is not ("enqueued" or "demoted") ||
                record.Capability is not null || record.PriorityReason is not null ||
                record.PriorityPrevious is not null || record.PriorityBinding is not null ||
                (saved is null ? record.PayloadBinding is not null : !PayloadMatches(record, saved)) ||
                record.Header.Seq is not null || !Matches(record, DeliveryEnvelope.NormalizeBody(body)))
            { return false; }
            replayed.Remove(key);
            unverified.Remove(key);
            header = record.Header;
            return true;
        }
    }
}
