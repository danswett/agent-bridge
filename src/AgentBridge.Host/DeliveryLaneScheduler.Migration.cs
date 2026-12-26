namespace AgentBridge.Host;

// #5934: moves a session's typed lanes into the mailbox (MailboxStore.Migrate), wired by #6192.
// Refused while a handoff is dispatching or parked, so a reserved or handed-off item is never moved or replayed.
internal sealed partial class DeliveryLaneScheduler
{
    // Owner P0: heads too large to verify in the visible composer (RefuseTooLarge), which migration files even as owner words.
    readonly HashSet<string> oversize = new(StringComparer.Ordinal);

    internal bool MigrateMailbox(string session, CancellationToken cancellation)
    {
        if (Mailbox is null) { return false; }
        using var admission = gate.TryEnterDelivery();
        lock (sync)
        {
            using var fence = BeginFence?.Invoke();
            try
            {
                LatchJournalUncertainty();
                return admission is not null && !cancellation.IsCancellationRequested && !uncertain && !gate.Uncertain && Head(session) is not null &&
                    TargetFailure?.Invoke(session) is null && QueueStore is { } queue && Mailbox.Migrate(session, this,
                        id => fences.TryGetValue((session, id.ToString("D")), out var a) && !a.Revoked() && a.Current() ? queue.TryLoad(id) : null) == true;
            }
            finally { LatchJournalUncertainty(); }
        }
    }

    internal int MigrateToMailbox(string session, MailboxStore store, Func<Guid, DeliveryQueueItem?> load) =>
        MigrateToMailbox(session, store, load, out _);

    // deferred: the store refused this pass for a TTL batch (MailboxStore.Migrate).
    internal int MigrateToMailbox(string session, MailboxStore store, Func<Guid, DeliveryQueueItem?> load, out bool deferred)
    {
        deferred = false;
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
                .Where(x => x.Item is { Owner: null } || x.Item is { } owner && oversize.Contains(owner.Request.ToString("D")))
                .Select(x => (x.Item!, x.Class)).ToArray();
            // The offer fences are published before the move, so a reader never sees migrated mail without them;
            // any not moved (or all, if the move throws) are forgotten again.
            var ids = items.Select(i => i.Item1.Request).ToArray();
            foreach (var id in ids)
            { if (fences.TryGetValue((session, id.ToString("D")), out var a)) { Mailbox?.Remember(id, a.Current, a.Revoked, a.Trust); } }
            IReadOnlyList<Guid>? moved = null;
            try { moved = store.Migrate(session, items, out deferred); }
            finally
            {
                LatchJournalUncertainty();
                foreach (var id in moved is null ? ids : ids.Except(moved)) { Mailbox?.Forget(id); }
            }
            foreach (var id in moved)
            {
                RemoveItem(session, id.ToString("D"));
                fences.Remove((session, id.ToString("D")));
                recoverable.Remove(id);
            }
            return moved.Count;
        }
    }
}
