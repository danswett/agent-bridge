namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    internal string[] PendingTargets()
    {
        lock (sync)
        {
            return sessions.Keys.Where(id => Head(id) is not null || parked.ContainsKey(id) || Watching(id)).Union(Mailbox?.Owing() ?? [])
                .Union((Mailbox?.RingingSessions() ?? []).Where(id => RingParked(id) is not null)).Union(Mailbox?.Waking() ?? []).ToArray();
        }
    }

    internal void Restore(IEnumerable<DeliveryQueueItem> payloads,
        Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)> authority)
    {
        lock (sync)
        {
            var items = payloads.ToDictionary(item => item.Request);
            // Lane-entry order includes demotions, even when receipt timestamps tie.
            foreach (var record in journal.PendingRecords())
            {
                if (!Guid.TryParseExact(record.Header.Id, "D", out var id) || !items.TryGetValue(id, out var saved) ||
                    saved.Target != record.Session || saved.Sender.From != record.Header.From ||
                    !journal.RecoverPending(saved.Target, id, saved.Body, out var header) || header is null)
                { continue; }
                if (AgentBridge.Protocol.Invisible.First(AgentBridge.Protocol.DeliveryEnvelope.NormalizeBody(saved.Body)) is null or '/' or '!')
                {
                    Record(saved.Target, header, saved.Body, DeliveryState.Dropped, "invalid restored reply body");
                    continue;
                }
                var fence = authority(saved);
                var revoked = new RevocationLatch(fence.Revoked);
                fences[(saved.Target, header.Id)] = new(saved.Sender, fence.Current, revoked.Probe, null, null);
                if (!sessions.TryGetValue(saved.Target, out var lanes)) { sessions[saved.Target] = lanes = new(); }
                var sender = MailboxSenderClass.Of(saved.Sender);
                (header.Priority == "urgent" ? lanes.Urgent : lanes.Queueable).Add(new(header, saved.Body, sender,
                    Preview: AgentBridge.Protocol.Limits.KeepStart(saved.Body, 160)!));
                recoverable.Add(id);
            }
        }
    }
}
