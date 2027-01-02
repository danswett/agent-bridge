using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
using InboxEnvelope = AgentBridge.Inbox.Contract.Envelope;

namespace AgentBridge.Host;

// Adoption hand-over, slice 1 (Chief S53, Dec 13 20:47): when a session becomes inbox-owned (after SetOwner inbox, before its first prompt),
// its unread legacy mailbox mail moves into the inbox store as appends, each exactly once and in mailbox order, so nothing strands in a box
// whose doorbell and typing are retired. INERT: the adoption path (NATIVE) calls it. Narrowest readings, open:
// - the operation id is the mail's own request id, on its own sender stream (epoch 1, sequence 1), as replies to an inbox-owned session are;
// - the inbox admission commits before the mailbox entry closes ("dropped", reason "inbox", which its sender sees as queued); a rerun after a
//   crash between them finds this same message in the inbox (same session and payload) and only closes the entry, never appending twice;
// - only the payload the journal authenticated for the acceptance, of the adopting account, is handed over;
// - mail the inbox cannot take (an identity conflict, an invalid envelope), a message already partly read and one on a page a legacy read
//   served stay in the mailbox and are reported, never typed; a later hand-over takes what is then free. HandOverAll adds the lane's queued
//   items (slice 2, DeliveryLaneScheduler.HandOverToInbox).
internal static class InboxAdoption
{
    internal sealed record Result(int Moved, IReadOnlyList<(Guid Id, string Reason)> Left, bool Pending = false);

    // The one call the adoption path makes (NATIVE, A3 Quiesce): unread mailbox mail, then the lane's queued items, each exactly once; a rerun
    // after a crash moves only what is left. Pending: a handoff is still in flight in the lane, so the caller retries once it settles.
    internal static Result HandOverAll(string session, string account, InboxStore inbox, MailboxStore mailbox, DeliveryJournal journal,
        DeliveryLaneScheduler lane, Func<Guid, DeliveryQueueItem?> load, DateTimeOffset now)
    {
        // The mailbox moves inside the lane's lock, after its pending check: a Pending result has moved nothing.
        var (moved, left, pending) = lane.HandOverToInbox(session, load, item => Admit(session, account, inbox, item, item.Sender.Owner, now),
            () => HandOver(session, account, inbox, mailbox, journal, load, now) is var mail ? (mail.Moved, mail.Left) : default);
        return new(moved, left, pending);
    }

    // Null once the inbox holds this message: newly admitted, or already there from a run a crash cut short (same session and payload).
    static string? Admit(string session, string account, InboxStore inbox, DeliveryQueueItem item, bool owner, DateTimeOffset now)
    {
        if (item.Account != account) { return "account-changed"; }
        var envelope = Envelope(account, session, item.Request, item, owner, now);
        if (inbox.Load(item.Request) is { } existing)
        {
            return existing.Fields.Destination.LogicalSessionId == session && existing.Fields.PayloadDigest == envelope.Fields.PayloadDigest
                ? null : "identity-conflict";
        }
        if (InboxEnvelope.Validate(envelope, account, now) is { } invalid) { return invalid; }
        var (receipt, refused) = inbox.Admit(envelope);
        return receipt is null || receipt.State == ReceiptState.IdentityConflict ? refused ?? "identity-conflict" : null;
    }

    internal static Result HandOver(string session, string account, InboxStore inbox, MailboxStore mailbox, DeliveryJournal journal,
        Func<Guid, DeliveryQueueItem?> load, DateTimeOffset now)
    {
        var (moved, left) = (0, new List<(Guid, string)>());
        foreach (var entry in journal.Mailbox(session))
        {
            // #6697 review: a crash after the close was durable but before its blob went: the rerun removes it (once gone, a no-op).
            if (entry is { State: "dropped", Reason: "inbox" }) { mailbox.HandedOver(entry.Id); continue; }
            if (entry.State != "mailboxed") { continue; }
            // Under the session lock that serves and commits reader pages: a message on a page a legacy read already served is never
            // also appended, or it could arrive twice; it waits for that page's commit and a later hand-over.
            lock (mailbox.SessionLock(session))
            {
                if (journal.Mailbox(session).FirstOrDefault(e => e.Id == entry.Id) is not { State: "mailboxed" } current) { continue; }
                if (current.Parts) { left.Add((entry.Id, "partly-read")); continue; }
                if (mailbox.Held(session, entry.Id) || mailbox.Served?.Invoke(session).Contains(entry.Id) == true)
                { left.Add((entry.Id, "on-a-served-page")); continue; }
                // Another account's mail is never relabeled: the legacy reader fences it as account-changed too.
                if (current.Accepted.Mailbox?.Account != account) { left.Add((entry.Id, "account-changed")); continue; }
                // Only the payload the journal authenticated for this acceptance (request, binding, sender, body) is handed over.
                if (load(entry.Id) is not { } item || journal.SameOffer(item, current.Class) != true) { left.Add((entry.Id, "payload-unavailable")); continue; }
                if (Admit(session, account, inbox, item, current.Class == "owner", now) is { } refused) { left.Add((entry.Id, refused)); continue; }
                mailbox.Commit(session, [new MailboxChange(entry.Id, "dropped", "inbox")]);
                mailbox.HandedOver(entry.Id);
                moved++;
            }
        }
        return new(moved, left);
    }

    // The body names its sender as the mailbox reader would, since the runtime's prompt carries no sender of its own; owner words stay bare.
    static InboxEnvelope Envelope(string account, string session, Guid id, DeliveryQueueItem item, bool owner, DateTimeOffset now)
    {
        var bytes = Encoding.UTF8.GetBytes(owner ? item.Body : $"[ab:from={item.Sender.Id}|id={id:D}]\n{item.Body}");
        var origin = owner ? new Origin(OriginKind.Person, "local", null) : new Origin(OriginKind.Agent, "local", item.Sender.Id);
        return InboxEnvelope.Create(new(1, id, account, new(session, AddressMode.SuccessorAllowed, null), id, 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes, now, null, id.ToString("D"), null, null), origin);
    }
}
