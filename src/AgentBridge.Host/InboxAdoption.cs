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
//   served stay in the mailbox and are reported, never typed; a later hand-over takes what is then free. The lane's queued items are slice 2.
internal static class InboxAdoption
{
    internal sealed record Result(int Moved, IReadOnlyList<(Guid Id, string Reason)> Left);

    internal static Result HandOver(string session, string account, InboxStore inbox, MailboxStore mailbox, DeliveryJournal journal,
        Func<Guid, DeliveryQueueItem?> load, DateTimeOffset now)
    {
        var (moved, left) = (0, new List<(Guid, string)>());
        foreach (var entry in journal.Mailbox(session).Where(e => e.State == "mailboxed"))
        {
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
                var envelope = Envelope(account, session, current, item, now);
                if (inbox.Load(entry.Id) is { } existing)
                {
                    // A rerun after a crash: the inbox already holds this very message (same session and payload; only its creation time
                    // differs), so it is closed without a second append. Anything else under the id is not this message.
                    if (existing.Fields.Destination.LogicalSessionId != session || existing.Fields.PayloadDigest != envelope.Fields.PayloadDigest)
                    { left.Add((entry.Id, "identity-conflict")); continue; }
                }
                else
                {
                    if (InboxEnvelope.Validate(envelope, account, now) is { } invalid) { left.Add((entry.Id, invalid)); continue; }
                    var (receipt, refused) = inbox.Admit(envelope);
                    if (receipt is null || receipt.State == ReceiptState.IdentityConflict) { left.Add((entry.Id, refused ?? "identity-conflict")); continue; }
                }
                mailbox.Commit(session, [new MailboxChange(entry.Id, "dropped", "inbox")]);
                moved++;
            }
        }
        return new(moved, left);
    }

    // The body names its sender as the mailbox reader would, since the runtime's prompt carries no sender of its own; owner words stay bare.
    static InboxEnvelope Envelope(string account, string session, MailboxEntry entry, DeliveryQueueItem item, DateTimeOffset now)
    {
        var owner = entry.Class == "owner";
        var bytes = Encoding.UTF8.GetBytes(owner ? item.Body : $"[ab:from={item.Sender.Id}|id={entry.Id:D}]\n{item.Body}");
        var origin = owner ? new Origin(OriginKind.Person, "local", null) : new Origin(OriginKind.Agent, "local", item.Sender.Id);
        return InboxEnvelope.Create(new(1, entry.Id, account, new(session, AddressMode.SuccessorAllowed, null), entry.Id, 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes, now, null, entry.Id.ToString("D"), null, null), origin);
    }
}
