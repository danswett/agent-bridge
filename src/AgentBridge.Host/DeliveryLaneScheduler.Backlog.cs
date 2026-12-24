using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// A closed set, so a consumer never reads text to decide (same convention as DeliveryNoticeCause).
internal enum DeliveryBacklogReason { JournalUncertain, RecoveryIncomplete, PayloadUnbound, IdentityMismatch, InvalidTime, NotMailbox }

// Unavailable is never a depth of 0: only Available with Depth 0 is a known empty queue.
// OldestAt/OldestAge come from the persisted pending envelope Header.At, so they measure age since
// prepare/send, NOT queue residence, and this is not complete queue-residency telemetry.
internal sealed record DeliveryBacklog(bool Available, DateTimeOffset ObservedAt, int Depth = 0, int Urgent = 0,
    int Normal = 0, int Fyi = 0, DateTimeOffset? OldestAt = null, TimeSpan? OldestAge = null,
    DeliveryBacklogReason? Reason = null, string? OldestId = null);

// Read-only: its one caller is the reaper's backlog notice (#4887 G3), which files a system notice and nothing else. The distinct sender count is deferred
// because rendered Header.From is not an authenticated identity. Unread mailbox messages count with typed ones; the host's own system
// notices do not, so a notice never adds to the backlog it reports (#9831).
internal sealed partial class DeliveryLaneScheduler
{
    // Measured only for a session a backlog notice can reach: FileNotice files only to this incarnation's mailbox route (#9831).
    internal DeliveryBacklog ReadBacklog(string session, SessionProcess process)
    {
        var now = time.GetUtcNow();
        var probe = new DeliveryQueueItem(Guid.Empty, session, session, SystemNotices.Host, "", "", process, now);
        return Mailbox is { Off: false } mail && mail.Route(probe) == MessageRoute.Mailbox
            ? ReadBacklog(session) : new(false, now, Reason: DeliveryBacklogReason.NotMailbox);
    }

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
            var all = pending.Select(r => r.Header).Concat(journal.Mailbox(session)
                .Where(e => e.State == "mailboxed" && e.Class != "system").Select(e => e.Accepted.Header)).ToArray();
            if (all.Any(h => h.Priority is not ("urgent" or "normal" or "fyi"))) { return Unavailable(DeliveryBacklogReason.IdentityMismatch); }
            // No skew tolerance and no clamping: a missing or future timestamp makes the whole aggregate unknown.
            if (all.Any(h => h.At == default || h.At > now)) { return Unavailable(DeliveryBacklogReason.InvalidTime); }
            if (all.Length == 0) { return new(true, now); }
            // The oldest message names a backlog episode: it is durable, and delivering it ends the episode.
            var first = all.OrderBy(h => h.At).ThenBy(h => h.Id, StringComparer.Ordinal).First();
            var oldest = first.At;
            return new(true, now, all.Length, all.Count(h => h.Priority == "urgent"),
                all.Count(h => h.Priority == "normal"), all.Count(h => h.Priority == "fyi"),
                oldest, now - oldest, OldestId: first.Id);
        }
    }
}
