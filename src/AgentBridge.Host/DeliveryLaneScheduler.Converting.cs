namespace AgentBridge.Host;

// Convert to headless (inbox-contract §7.6): mail already accepted for a session's console (typed lane items, pending journal records,
// unread mailbox entries) would be dropped as target-ended once that console exits, though the session lives on headless. So the
// conversion is refused while any is held (damaged mailbox history is unreadable; a handoff in flight or parked has left the queue
// but not settled, so it refuses too), and the count and the hold are taken under sync, which every Offer admits under: from the
// moment it is counted empty until the hold is disposed (after the exit and adopt), a new offer to the session is refused busy instead.
internal sealed partial class DeliveryLaneScheduler
{
    readonly HashSet<string> converting = new(StringComparer.Ordinal);

    internal (string? Refusal, IDisposable? Hold) HoldForHeadless(string session)
    {
        lock (sync)
        {
            int held;
            try
            {
                if (uncertain || journal.Uncertain || journal.MailboxDamaged) { return (Unreadable, null); }
                if (dispatching.Contains(session) || parked.ContainsKey(session)) { return ("the session is delivering to its console; try again once it settles", null); }
                var ids = new HashSet<string>(StringComparer.Ordinal);
                if (sessions.TryGetValue(session, out var lanes)) { ids.UnionWith(lanes.Urgent.Concat(lanes.Queueable).Select(i => i.Header.Id)); }
                ids.UnionWith(journal.PendingRecords(session).Select(r => r.Header.Id));
                ids.UnionWith(journal.Mailbox(session).Where(e => e.State is "mailboxed" or "held").Select(e => e.Accepted.Header.Id));
                held = ids.Count;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return (Unreadable, null); }
            if (held > 0) { return ($"the session still has {held} message(s) waiting for its console; try again once they are delivered", null); }
            if (!converting.Add(session)) { return ("the session is already converting to headless", null); }
            return (null, new Release(this, session));
        }
    }

    const string Unreadable = "the session's waiting console mail could not be read; try again later";

    bool Converting(string session) => converting.Contains(session);

    sealed class Release(DeliveryLaneScheduler lane, string session) : IDisposable
    {
        int done;
        public void Dispose() { if (Interlocked.Exchange(ref done, 1) == 0) { lock (lane.sync) { lane.converting.Remove(session); } } }
    }
}
