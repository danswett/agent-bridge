using System.Text;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Observation only, for the dispatch pump and status: neither takes work, writes a record or changes a lane.
internal sealed partial class DeliveryLaneScheduler
{
    internal SessionQueue ReadQueue(string session, string? cursor = null, string? request = null)
    {
        lock (sync)
        {
            if (cursor is not null && request is not null ||
                request is not null && !Guid.TryParseExact(request, "D", out _))
            { throw new ArgumentException("queueRequest must be a UUID and cannot accompany queueCursor"); }
            // Lane order, not arrival order: Promote(through) batches by lane, so what is shown is what a choice takes.
            var pending = journal.PendingRecords(session);
            var pendingIds = pending.Select(r => r.Header.Id).ToHashSet();
            var items = (sessions.TryGetValue(session, out var lanes) ? lanes.Urgent.Concat(lanes.Queueable) : [])
                .Where(i => pendingIds.Contains(i.Header.Id))
                .OrderBy(i => i.Header.Priority == "urgent" ? (int)i.Sender : 3).ToArray();
            var count = items.Length;
            var durable = QueueStore is not null && !uncertain && !journal.Uncertain && count == pending.Length &&
                items.All(i => Guid.TryParse(i.Header.Id, out var id) && recoverable.Contains(id));
            var stamp = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
                session + "\n" + string.Join('\n', items.Select(i => i.Header.Id + ":" + i.Header.Priority)))));
            string Cursor(int offset) => Convert.ToBase64String(Encoding.ASCII.GetBytes(stamp + ":" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            var start = 0;
            if (cursor is not null)
            {
                string decoded;
                try { decoded = Encoding.ASCII.GetString(Convert.FromBase64String(cursor)); }
                catch (FormatException) { throw new ArgumentException("invalid or stale queue cursor"); }
                if (!int.TryParse(decoded.Split(':').Last(), out start) || start <= 0 || start >= count || Cursor(start) != cursor)
                { throw new ArgumentException("invalid or stale queue cursor"); }
            }
            var selected = request is null ? items.Skip(start).Take(20).ToArray() :
                items.Where(i => i.Header.Id == Guid.Parse(request).ToString("D")).ToArray();
            if (request is not null && selected.Length == 0) { throw new ArgumentException("queued message is no longer pending"); }
            var messages = new List<PendingMessage>();
            SessionQueue Result() => new(true, count, messages.ToArray(), request is null && start + messages.Count < count)
            { Durable = durable, Next = request is null && start + messages.Count < count ? Cursor(start + messages.Count) : null };
            var now = time.GetUtcNow();
            foreach (var item in selected)
            {
                var h = item.Header;
                messages.Add(new(h.Id, Limits.KeepStart(h.From, 192)!, h.At,
                    Math.Max(0, (long)(now - h.At).TotalSeconds), h.Priority, Encoding.UTF8.GetByteCount(item.Body), item.Preview)
                    { Text = request is null ? null : item.Body, Owner = item.Sender == DeliveryClass.Owner ? true : null });
                // Escaped JSON can cost more than the per-field UTF-8 limits.
                if (ProtocolJson.ByteCount(Result()) > 8 * 1024)
                {
                    if (request is not null) { throw new ArgumentException("queued message text exceeds the 8 KiB response limit"); }
                    messages.RemoveAt(messages.Count - 1); break;
                }
            }
            return Result();
        }
    }

    // #5979 F4: unchanged unread mail waiting for its reminder is not pending work, so a wake then does not refresh the console;
    // the pump's WakeAt timer returns when it is due.
    internal bool HasPending(string session)
    {
        lock (sync)
        {
            return Head(session) is not null && (Probing(session) is not { Owed: false } || RecoveryDue(session) || RefusedExpiryDue(session)) && !Refiling(session) || parked.ContainsKey(session) || Watching(session) ||
                Mailbox?.Owed(session) is not null && Mailbox.WakeAt(session) is null && TargetRefusal?.Invoke(session) is null || RingParked(session) is not null ||
                Mailbox?.Endable(session) == true && TargetFailure?.Invoke(session) is not null;
        }
    }

    internal DateTimeOffset? WakeAt(string session)
    {
        DateTimeOffset? probe, refused = null;
        lock (sync) { probe = ProbeWake(session) ?? (Refiling(session) ? refile[session] : null); }
        // #9085 S3c: a refused target is not pending work, but its refusal may be a transient unreadable check; look again.
        if (Mailbox?.Owed(session) is not null && TargetRefusal?.Invoke(session) is not null) { refused = time.GetUtcNow() + TimeSpan.FromMinutes(1); }
        return new[] { Mailbox?.WakeAt(session), probe, refused }.Min();
    }

    // #5968 F3: a doorbell whose Enter was refused or unconfirmed, or recovered unknown after a restart, stays parked and observed
    // (never re-typed) until that ring settles or retires; a ring merely awaiting its sighting is not pending work. Under sync.
    // Since is the ringer's park time, not this first read's: a late first look must not understate the stall.
    readonly Dictionary<string, ((string Id, DateTimeOffset Since, string Blocker) Ring, QueueDeferral Deferral)> ringParked = new(StringComparer.Ordinal);
    QueueDeferral? RingParked(string session)
    {
        if (dispatching.Contains(session) || Mailbox?.ParkedRing(session) is not { } ring) { ringParked.Remove(session); return null; }
        if (ringParked.TryGetValue(session, out var known) && known.Ring == ring) { return known.Deferral; }
        // The fleet wire admits only LaneErrors' closed reasons; the local Reason keeps the precise cause.
        ringParked[session] = (ring, new("doorbell-parked", ring.Since, ring.Since, 0, false) { LaneError = "composer-unverified", Blocker = ring.Blocker });
        return ringParked[session].Deferral;
    }

    // #6191: with no mailbox open, dispatch still stops at a journaled pending ring before any readiness verdict, and nothing can
    // settle it; diagnostics name it from its record time. Status only: pending work and wakes stay as they were. Under sync.
    QueueDeferral? RingDeferral(string session) => RingParked(session) ??
        (Mailbox is null && journal.Rings(session).FirstOrDefault(r => r.Pending) is { } pending
            ? new("doorbell-parked", pending.At, pending.At, 0, false) { LaneError = "composer-unverified",
                Blocker = journal.Uncertain ? "journal-uncertain" : journal.RingsDamaged ? "journal-damaged" : "mailbox-unavailable" } : null);

    // #5865: the doorbell's safe point, under the same fences as a typed handoff: typed items first, then only an idle,
    // positively empty composer of the same live target. Claims the session's dispatch slot for the ring.
    // #9085 S3c: a target that refuses input (elevated) is never rung; its mail waits for a read and the receipt says why.
    DoorbellTarget? RingReady(string session, MailboxDelivery mail, bool admitted)
    {
        lock (sync)
        {
            using var snapshot = BeginFence?.Invoke();
            // #5968 F2: a failed revoked-mail drop inside Authorized latches the scheduler and the shared gate, as a ring's would.
            try
            {
                // Owner HOLD: mail the mailbox could not file does not keep the doorbell from announcing what it did file, so a read makes room.
                if (!admitted || uncertain || gate.HasUncertainWorker || dispatching.Contains(session) || Head(session) is not null && !HeldUnfiled(session) ||
                    parked.ContainsKey(session)) { return null; }
                if (mail.Owed(session) is not { } target) { unrung.Remove(session); return null; }
                if (TargetFailure?.Invoke(session) is not null || TargetRefusal?.Invoke(session) is not null || !MailboxRouting.Rings(Adapter(session))) { return null; }
                // #10113: a box that cannot take the doorbell now says why, and is flagged once it stays unready (not busy) for StuckAfter.
                var box = screen(session);
                if (box is not { Idle: true, Empty: true }) { NoteUnrung(session, mail, SubmitGuard.Cause(box.Idle, box.Empty), box.Idle == false); return null; }
                if (!mail.Authorized(session)) { return null; }
                dispatching.Add(session);
                return target;
            }
            finally { LatchJournalUncertainty(); }
        }
    }

    // True once a journal write failed or a handoff is unconfirmed: nothing more is admitted or dispatched.
    internal bool Uncertain
    {
        get { lock (sync) { return uncertain; } }
    }
}
