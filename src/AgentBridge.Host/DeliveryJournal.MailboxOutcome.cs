using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Older is what a client that predates the mailbox sees (design section 3): read maps to delivered,
// expired and purged to deliveryDropped.
internal sealed record MailboxSenderOutcome(string Request, string Outcome, string Older, DateTimeOffset At);

public sealed partial class DeliveryJournal
{
    // Durable: built only from replayed, committed journal records, bound to the target and the authenticated sender.
    internal MailboxSenderOutcome? MailboxOutcome(Guid request, string target, DeliverySender sender)
    {
        lock (gate)
        {
            if (!mailbox.TryGetValue(request.ToString("D"), out var e) || e.Accepted.Session != target ||
                e.Accepted.Mailbox!.SenderId != sender.Id || (e.Class == "owner") != sender.Owner) { return null; }
            var (outcome, older) = (e.State, e.Reason) switch
            {
                ("read", _) => ("read", "delivered"),
                ("dropped", "ttl") => ("expired", "deliveryDropped"),
                ("dropped", _) => ("purged", "deliveryDropped"),
                _ => ("queued", "queued"),
            };
            return new(e.Accepted.Header.Id, outcome, older, e.Closed ?? e.Accepted.RecordedAt);
        }
    }
}
