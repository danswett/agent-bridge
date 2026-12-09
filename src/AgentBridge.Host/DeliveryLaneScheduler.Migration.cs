namespace AgentBridge.Host;

// #5934: moves a session's typed lanes into the mailbox (MailboxStore.Migrate). Unwired; #5865 calls it.
// Refused while a handoff is dispatching or parked, so a reserved or handed-off item is never moved or replayed.
internal sealed partial class DeliveryLaneScheduler
{
    internal int MigrateToMailbox(string session, MailboxStore store, Func<Guid, DeliveryQueueItem?> load)
    {
        lock (sync)
        {
            LatchJournalUncertainty();
            if (uncertain || dispatching.Contains(session) || parked.ContainsKey(session) || !sessions.TryGetValue(session, out var lanes))
            { return 0; }
            // Dispatch order: urgent by class (owner, system, agent), then the queueable lane. A granted urgent agent
            // item stays typed: its grant receiver and authority fence live only in this lane.
            var items = lanes.Urgent.Where(i => i.Sender != DeliveryClass.Agent && i.Receiver is null)
                .OrderBy(i => (int)i.Sender).Concat(lanes.Queueable)
                .Select(i => (Item: Guid.TryParseExact(i.Header.Id, "D", out var id) ? load(id) : null, Class: i.Sender))
                .Where(x => x.Item is not null).Select(x => (x.Item!, x.Class)).ToArray();
            IReadOnlyList<Guid> moved;
            try { moved = store.Migrate(session, items); }
            finally { LatchJournalUncertainty(); }
            foreach (var id in moved)
            {
                RemoveItem(session, id.ToString("D"));
                fences.Remove((session, id.ToString("D")));
                recoverable.Remove(id);
            }
            return moved.Count;
        }
    }

    internal void ObserveRetired(string session)
    {
        try { Mailbox?.ObserveRetired(session); }
        finally { lock (sync) { LatchJournalUncertainty(); } }
    }
}
