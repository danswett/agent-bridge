namespace AgentBridge.Host;

// A closed set, so a consumer never reads text to decide (same convention as DeliveryNoticeCause).
internal enum DeliveryBacklogReason { JournalUncertain, RecoveryIncomplete, PayloadUnbound, IdentityMismatch, InvalidTime }

// Unavailable is never a depth of 0: only Available with Depth 0 is a known empty queue.
// OldestAt/OldestAge come from the persisted pending envelope Header.At, so they measure age since
// prepare/send, NOT queue residence, and this is not complete queue-residency telemetry.
internal sealed record DeliveryBacklog(bool Available, DateTimeOffset ObservedAt, int Depth = 0, int Urgent = 0,
    int Normal = 0, int Fyi = 0, DateTimeOffset? OldestAt = null, TimeSpan? OldestAge = null,
    DeliveryBacklogReason? Reason = null, string? OldestId = null);

// Read-only: its one caller is the reaper's backlog notice (#4887 G3), which files a system notice and nothing else. The distinct sender count is deferred
// because rendered Header.From is not an authenticated identity.
internal sealed partial class DeliveryLaneScheduler
{
    internal DeliveryBacklog ReadBacklog(string session)
    {
        lock (sync)
        {
            var now = time.GetUtcNow();
            DeliveryBacklog Unavailable(DeliveryBacklogReason reason) => new(false, now, Reason: reason);
            if (uncertain || journal.Uncertain || priorities.Uncertain) { return Unavailable(DeliveryBacklogReason.JournalUncertain); }
            var loaded = sessions.TryGetValue(session, out var lanes)
                ? lanes.Urgent.Concat(lanes.Queueable).Select(i => i.Header).ToArray() : [];
            var pending = journal.PendingRecords(session);
            var loadedIds = loaded.GroupBy(h => h.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            // A pending record with no restored payload is incomplete recovery, never a smaller queue.
            if (pending.Any(r => !loadedIds.ContainsKey(r.Header.Id))) { return Unavailable(DeliveryBacklogReason.RecoveryIncomplete); }
            if (loaded.Length != pending.Length || pending.Select(r => r.Header.Id).Distinct(StringComparer.Ordinal).Count() != pending.Length ||
                pending.Any(r => loadedIds[r.Header.Id].Priority != r.Header.Priority || loadedIds[r.Header.Id].At != r.Header.At))
            { return Unavailable(DeliveryBacklogReason.IdentityMismatch); }
            if (QueueStore is not null && !pending.All(r => Guid.TryParse(r.Header.Id, out var id) && recoverable.Contains(id)))
            { return Unavailable(DeliveryBacklogReason.PayloadUnbound); }
            if (pending.Any(r => r.Header.Priority is not ("urgent" or "normal" or "fyi"))) { return Unavailable(DeliveryBacklogReason.IdentityMismatch); }
            // No skew tolerance and no clamping: a missing or future timestamp makes the whole aggregate unknown.
            if (pending.Any(r => r.Header.At == default || r.Header.At > now)) { return Unavailable(DeliveryBacklogReason.InvalidTime); }
            if (pending.Length == 0) { return new(true, now); }
            // The oldest message names a backlog episode: it is durable, and delivering it ends the episode.
            var first = pending.OrderBy(r => r.Header.At).ThenBy(r => r.Header.Id, StringComparer.Ordinal).First().Header;
            var oldest = first.At;
            return new(true, now, pending.Length, pending.Count(r => r.Header.Priority == "urgent"),
                pending.Count(r => r.Header.Priority == "normal"), pending.Count(r => r.Header.Priority == "fyi"),
                oldest, now - oldest, OldestId: first.Id);
        }
    }
}
