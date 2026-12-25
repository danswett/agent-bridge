using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Adoption hand-over, slice 2 (Chief S53, Dec 13; NATIVE #7244 section 4): once the session is inbox-owned and its legacy lane stopped, the
// lane's queued items (owner words included) move into the inbox, in dispatch order, each exactly once. A handoff already in flight (typing,
// parked or a pending ring) settles or reconciles first: that is the one refusal, and the caller retries; `first` (the mailbox's hand-over)
// runs under the same lock only after that check, so a refusal never follows anything moved. `admit` returns null once the inbox
// holds the item, so it is then recorded "dropped" with reason "inbox" (its sender sees queued); a revoked item or one without its durable
// payload stays, reported, never typed (the session's typing is retired); so does one whose stored payload is not the queued offer
// (payload-mismatch), and agent words on damaged, unrepaired history (mailbox-damaged).
internal sealed partial class DeliveryLaneScheduler
{
    internal const string Inbox = "inbox";

    internal (int Moved, List<(Guid Id, string Reason)> Left, bool Pending) HandOverToInbox(string session,
        Func<Guid, DeliveryQueueItem?> load, Func<DeliveryQueueItem, string?> admit, Func<(int Moved, IEnumerable<(Guid Id, string Reason)> Left)>? first = null)
    {
        var (moved, left) = (0, new List<(Guid, string)>());
        lock (sync)
        {
            LatchJournalUncertainty();
            if (uncertain || dispatching.Contains(session) || parked.ContainsKey(session) || journal.Rings(session).Any(r => r.Pending))
            { return (0, left, true); }
            if (first?.Invoke() is { } done) { moved = done.Moved; left.AddRange(done.Left); }
            if (!sessions.TryGetValue(session, out var lanes)) { return (moved, left, false); }
            foreach (var queued in lanes.Urgent.OrderBy(i => (int)i.Sender).Concat(lanes.Queueable).ToArray())
            {
                var id = Guid.Parse(queued.Header.Id);
                if (fences.TryGetValue((session, queued.Header.Id), out var authority) && authority.Revoked()) { left.Add((id, "revoked")); continue; }
                // Damaged, unrepaired history refuses agent words here as it refuses a fresh offer (a restart restores them unchecked).
                if (journal.Refuses(session, queued.Header)) { left.Add((id, "mailbox-damaged")); continue; }
                if (load(id) is not { } item || item.Request != id || item.Target != session) { left.Add((id, "payload-unavailable")); continue; }
                // The stored payload must be this offer: its sender and words, not another item's under the same id.
                if (item.Sender.From != queued.Header.From || DeliveryEnvelope.NormalizeBody(item.Body) != DeliveryEnvelope.NormalizeBody(queued.Body))
                { left.Add((id, "payload-mismatch")); continue; }
                if (admit(item) is { } refused) { left.Add((id, refused)); continue; }
                Record(session, queued.Header, queued.Body, DeliveryState.Dropped, Inbox);
                RemoveItem(session, queued.Header.Id);
                fences.Remove((session, queued.Header.Id));
                recoverable.Remove(id);
                // #6697: the inbox holds it now and the journal says so, so its transport payload goes at once (a crash first: the rerun does it).
                if (!journal.Uncertain) { RemovePayload(id); }
                moved++;
            }
        }
        return (moved, left, false);
    }
}
