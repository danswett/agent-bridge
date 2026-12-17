using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #5934 (docs/design/doorbell-mailbox-delivery.md, section 5, Migration): only a recoverable typed item, one never
// reserved, handed off or settled, moves; it lands as `mailboxed` and so is never typed again.
public sealed partial class DeliveryJournal
{
    // A system notice is typed from "system"; any other class from its sender. Recoverable proves only the latest
    // record, so the original enqueue, whose time the mailbox signs, must authenticate too.
    internal bool Migratable(string session, DeliveryQueueItem item, string cls)
    {
        lock (gate)
        {
            var id = (session, item.Request.ToString("D"));
            return !mailboxDamaged && item.Target == session && firstEnqueue.TryGetValue(id, out var first) &&
                Recoverable(id, item.Request, item.Body) is { } typed && Matches(first, DeliveryEnvelope.NormalizeBody(item.Body)) &&
                typed.Header.From == (cls == "system" ? "system" : item.Sender.From);
        }
    }

    // One committed batch: a crash before its commit record applies none of it, so every item stays typed.
    // Each entry keeps its typed priority and its journaled enqueue time (milliseconds, kept across demotions), from
    // which the TTL counts; an item `overdue` finds already due (#6415: an agent's fyi notice) expires in the same batch, so no page ever serves it.
    internal void Migrate(string session, IReadOnlyList<(DeliveryQueueItem Item, string Class, long Size)> items, Func<string, string, DateTimeOffset, bool> overdue)
    {
        lock (gate)
        {
            var batch = Guid.NewGuid().ToString("D");
            var m = mailboxSeq.GetValueOrDefault(session);
            var members = new List<DeliveryJournalRecord>();
            var expired = new List<DeliveryJournalRecord>();
            foreach (var (item, cls, size) in items)
            {
                if (!Migratable(session, item, cls)) { throw new InvalidOperationException("Migration lacks a recoverable typed item."); }
                var typed = latest[(session, item.Request.ToString("D"))];
                var at = DateTimeOffset.FromUnixTimeMilliseconds(firstEnqueue[(session, item.Request.ToString("D"))].RecordedAt.ToUnixTimeMilliseconds());
                var (header, body) = DeliveryEnvelope.Prepare(new(cls == "system" ? "system" : item.Sender.From,
                    typed.Header.Id, "m" + ++m, item.At, typed.Header.Priority, 0), item.Body);
                members.Add(Sealed(session, header, "mailboxed", body, new("mailbox", m, cls, item.Sender.Id, item.Account,
                    item.Process.Id, item.Process.StartedAt?.UtcTicks, size, Batch: batch), at: at));
                if (overdue(cls, typed.Header.Priority, at)) { expired.Add(Sealed(session, header, "dropped", "", new("mailbox", Batch: batch), "ttl")); }
            }
            members.AddRange(expired);
            if (Uncertain || members.Count == 0 || !Valid(members)) { throw new InvalidOperationException("Migration lacks durable evidence."); }
            AppendBatch(session, batch, members);
        }
    }
}
