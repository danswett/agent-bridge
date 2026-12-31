using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Older is what a client that predates the mailbox sees (design section 3): read maps to delivered,
// expired, purged and accountChanged to deliveryDropped, targetEnded to its existing targetEnded.
// Rung: a ring the agent sighted covers it (#9951 r5094148286), so a later refusal names no "no doorbell".
internal sealed record MailboxSenderOutcome(string Request, string Outcome, string Older, DateTimeOffset At, bool Unrung = false, bool Rung = false);

public sealed partial class DeliveryJournal
{
    // Durable: built only from replayed, committed journal records, bound to the target and the authenticated sender.
    // A held UUID is damaged history: held and logged, never shown, even when it reached read or dropped before
    // the damage. An uncertain journal may have landed a terminal it never applied, so unread shows nothing.
    internal MailboxSenderOutcome? MailboxOutcome(Guid request, string target, DeliverySender sender)
    {
        lock (gate)
        {
            var id = request.ToString("D");
            if (held.Contains(id) || !mailbox.TryGetValue(id, out var e) || e.Accepted.Session != target ||
                e.Accepted.Mailbox!.SenderId != sender.Id || (e.Class == "owner") != sender.Owner) { return null; }
            (string, string)? mapped = (e.State, e.Reason) switch
            {
                ("mailboxed", _) when !Uncertain => ("queued", "queued"),
                ("read", _) => ("read", "delivered"),
                ("dropped", "ttl") => ("expired", "deliveryDropped"),
                ("dropped", "inbox") => ("queued", "queued"), // handed to the adopted session's inbox, whose receipt carries it on
                ("dropped", "target-ended") => ("targetEnded", "targetEnded"),
                ("dropped", "account-changed") => ("accountChanged", "deliveryDropped"),
                ("dropped", _) => ("purged", "deliveryDropped"),
                _ => null,
            };
            if (mapped is not { } m) { return null; }
            var (outcome, older) = m;
            return new(e.Accepted.Header.Id, outcome, older, e.Closed ?? e.Accepted.RecordedAt, Unrung(e), Rung(target, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, e.M));
        }
    }

    // #6669 slice 1: unread or TTL-expired mail that no ring ever announced because the console was too narrow.
    internal bool Unrung(MailboxEntry e)
    {
        lock (gate) { return (e.State, e.Reason) is ("mailboxed", _) or ("dropped", "ttl") && Unrung(e.Accepted.Session, e.M, e.Closed ?? DateTimeOffset.MaxValue); }
    }

    // #5979 F3: an authentic acceptance binding this target and sender, held or not, so an unavailable outcome waits, never refuses.
    internal bool MailboxAccepted(Guid request, string target, DeliverySender sender)
    {
        lock (gate)
        {
            return mailbox.TryGetValue(request.ToString("D"), out var e) && e.Accepted.Session == target &&
                e.Accepted.Mailbox!.SenderId == sender.Id && (e.Class == "owner") == sender.Owner;
        }
    }
}
