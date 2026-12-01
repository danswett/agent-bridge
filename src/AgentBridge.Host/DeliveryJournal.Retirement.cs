using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed partial class DeliveryJournal
{
    internal bool CanRetirePayload(string session, Guid request, string from, string body)
    {
        lock (gate)
        {
            if (Uncertain || priorityQuarantined ||
                !latest.TryGetValue((session, request.ToString("D")), out var record) ||
                record.State is not ("delivered" or "acked" or "dropped") || record.Header.From != from ||
                !Matches(record, DeliveryEnvelope.NormalizeBody(body)))
            { return false; }
            return record.State == "dropped" || VerifyHandoff(session, record.Header, body);
        }
    }
}
