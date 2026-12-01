namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    internal string[] PendingTargets()
    {
        lock (sync) { return sessions.Keys.Where(id => Head(id) is not null).ToArray(); }
    }

    internal void Restore(IEnumerable<DeliveryQueueItem> payloads,
        Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)> authority)
    {
        lock (sync)
        {
            var items = payloads.ToDictionary(item => item.Request);
            foreach (var saved in items.Values)
            { QueueStore?.Retire(journal, saved.Target, saved.Request, saved.Sender.From, saved.Body, PayloadLog); }
            // Journal insertion order preserves FIFO even for offers with identical receipt timestamps.
            foreach (var record in journal.PendingRecords())
            {
                if (fences.ContainsKey((record.Session, record.Header.Id)) ||
                    !Guid.TryParseExact(record.Header.Id, "D", out var id) || !items.TryGetValue(id, out var saved))
                { continue; }
                if (!journal.RecoverPending(saved, out var header) || header is null)
                {
                    journal.PayloadUnavailable(id);
                    PayloadLog("queued payload recovery binding unverified; held unconfirmed");
                    continue;
                }
                var fence = authority(saved);
                fences[(saved.Target, header.Id)] = (saved.Sender, fence.Current, fence.Revoked);
                if (!sessions.TryGetValue(saved.Target, out var lanes)) { sessions[saved.Target] = lanes = new(); }
                var sender = saved.Sender.Owner ? DeliveryClass.Owner : DeliveryClass.Agent;
                (header.Priority == "urgent" ? lanes.Urgent : lanes.Queueable).Add(new(header, saved.Body, sender));
                recoverable.Add(id);
            }
        }
    }
}
