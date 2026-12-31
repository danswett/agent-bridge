namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    // As MailboxStore.Retention: how long a routed body the journal no longer needs is kept for review.
    static readonly TimeSpan SpentAfter = TimeSpan.FromDays(7);
    // #8315: how often a running host collects never-routed bodies past SpentAfter, and how many it keeps at most.
    internal static readonly TimeSpan OrphanSweepPeriod = TimeSpan.FromHours(1);
    internal int OrphanCount { get; set; } = 256;
    internal long OrphanBytes { get; set; } = 8 * 1024 * 1024;
    internal Action<string>? Log { get; set; }
    // Never-routed bodies Restore kept (S8): request -> (saved at, body bytes).
    readonly Dictionary<Guid, (DateTimeOffset At, long Bytes)> orphans = [];

    // #6401: a clear-only recovery restored after a host restart (ReplyService.ResumeResidue) parks the session's lane as its interrupted
    // paste did, with nothing of its own to deliver: later sends wait behind it until it takes the host's words back out or the box reads
    // empty, never typed beside them. A lane already parked keeps its own recovery.
    internal bool ParkResidue(string session, Func<Task<string?>> resume)
    {
        lock (sync)
        {
            if (parked.ContainsKey(session)) { return false; }
            if (!sessions.ContainsKey(session)) { sessions[session] = new(); }
            var since = time.GetUtcNow();
            parked[session] = new(resume, [], new("composer-unverified", since, since, 0, false) { LaneError = "composer-unverified" });
            return true;
        }
    }
    internal string[] PendingTargets()
    {
        lock (sync)
        {
            return sessions.Keys.Where(id => Head(id) is not null || parked.ContainsKey(id) || Watching(id)).Union(Mailbox?.Owing() ?? [])
                .Union((Mailbox?.RingingSessions() ?? []).Where(id => RingParked(id) is not null)).Union(Mailbox?.Waking() ?? [])
                .Union((Mailbox?.Endable() ?? []).Where(id => TargetFailure?.Invoke(id) is not null)).ToArray();
        }
    }

    internal void Restore(IEnumerable<DeliveryQueueItem> payloads,
        Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)> authority)
    {
        lock (sync)
        {
            var items = payloads.ToDictionary(item => item.Request);
            journal.ReconcileHandoffs(items);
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
                    Preview: AgentBridge.Protocol.Limits.KeepStart(saved.Body, 160)!, PersonUrgent: record.State == "promoted"));
                recoverable.Add(id);
            }
            // #6428: a payload the journal never routed (a crash before its append) or is done with is collected.
            // Uncertain or damaged history keeps every blob, and the mailbox's own blobs share this store.
            // A failed delete is not deferred: a retry may readmit that UUID, so the next restart tries again instead.
            if (journal.Uncertain || journal.MailboxDamaged) { return; }
            // A routed body goes once the journal is done with it (DeliveryJournal.Spent): at once for an authenticated terminal of any
            // outcome, and after the mailbox's 7-day retention for unsigned or possible-send history no reconciliation needs.
            var unrecovered = items.Where(item => !recoverable.Contains(item.Key) && !journal.MailboxOwns(item.Key)).ToArray();
            var routed = journal.Routed(unrecovered.Select(item => item.Key), items.Values);
            var before = time.GetUtcNow() - SpentAfter;
            foreach (var (id, saved) in unrecovered)
            {
                if (routed.Contains(id) && !journal.Spent(id, saved.Target, saved.Sender, saved.Body, before)) { continue; }
                // S8: a body never routed (a crash before its append) is the only proof of the original while its sender can
                // still offer it again, so a colliding offer cannot take the UUID first. It goes after the same 7 days.
                if (!routed.Contains(id) && saved.At > before) { orphans[id] = (saved.At, System.Text.Encoding.UTF8.GetByteCount(saved.Body)); continue; }
                // Missing history is never proof of an orphan, even without a mailbox marker.
                if (!journal.ScratchHistoryAvailable)
                {
                    journal.ProtectScratch(() => QueueStore?.Hold(id));
                    continue;
                }
                if (QueueStore?.Held(id) == true) { continue; }
                try { QueueStore?.Remove(id); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { journal.PayloadRemovalFailed(e); }
            }
            CollectOrphans();
        }
    }

    // #8315: past SpentAfter, or over the count or byte cap oldest first, a kept never-routed body is collected as Restore
    // collects it; one the journal has since routed (its sender offered it again) is the journal's from then on.
    internal int CollectOrphans()
    {
        lock (sync)
        {
            if (orphans.Count == 0 || journal.Uncertain || journal.MailboxDamaged || QueueStore is not { } store) { return 0; }
            foreach (var id in orphans.Keys.Where(journal.Routed).ToArray()) { orphans.Remove(id); }
            var before = time.GetUtcNow() - SpentAfter;
            var (count, bytes, collected) = (orphans.Count, orphans.Values.Sum(o => o.Bytes), 0);
            foreach (var (id, (at, size)) in orphans.OrderBy(o => o.Value.At).ToArray())
            {
                var expired = at <= before;
                if (!expired && count <= OrphanCount && bytes <= OrphanBytes) { break; }
                // Missing history is never proof of an orphan; a held body stays.
                if (!journal.ScratchHistoryAvailable || store.Held(id)) { continue; }
                try { store.Remove(id); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { journal.PayloadRemovalFailed(e); continue; }
                orphans.Remove(id);
                (count, bytes, collected) = (count - 1, bytes - size, collected + 1);
                Log?.Invoke($"delivery queue: collected never-routed payload {id:D} ({(expired ? "older than 7 days" : $"over the cap of {OrphanCount} payloads or {OrphanBytes} bytes")})");
            }
            return collected;
        }
    }

    internal ITimer StartOrphanSweep() => time.CreateTimer(_ =>
    {
        try { CollectOrphans(); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log?.Invoke($"delivery queue: never-routed payload sweep failed: {e.GetType().Name}"); }
    }, null, OrphanSweepPeriod, OrphanSweepPeriod);
}
