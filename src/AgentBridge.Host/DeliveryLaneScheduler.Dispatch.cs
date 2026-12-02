using AgentBridge.Host.Delivery;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal enum DeliveryOfferState { Pending, Queued, Unconfirmed, Delivered, Dropped, Refused }
internal sealed record DeliveryOfferStatus(DeliveryOfferState State, string? Reason = null);

internal sealed partial class DeliveryLaneScheduler
{
    readonly Dictionary<(string, string), (DeliverySender Sender, Func<bool> Current, Func<bool> Revoked)> fences = [];
    readonly HashSet<string> dispatching = [];
    readonly HashSet<Guid> recoverable = [];
    sealed class TargetRateHeldException : Exception;
    public Func<ReplyRequest, CancellationToken, Task<ReplyResult>>? Dispatch { private get; init; }
    public Func<IDisposable>? BeginFence { private get; init; }
    internal DeliveryQueueStore? QueueStore { private get; init; }

    public DeliveryOfferStatus Offer(Guid request, string target, DeliverySender sender, string body, Func<bool> current,
        Func<bool>? revoked = null, DeliveryPriorityRequest? priority = null, GrantAudience? receiver = null, string? preview = null,
        DeliveryQueueItem? durable = null)
    {
        if (request == Guid.Empty || string.IsNullOrWhiteSpace(target) ||
            string.IsNullOrWhiteSpace(sender.Id) || body is null)
        { return new(DeliveryOfferState.Refused, $"Target {target}: invalid offer."); }
        var id = request.ToString("D");
        lock (sync)
        {
            if (journal.Find(request) is { } prior)
            {
                if (!SameSender(prior, target, sender) || !journal.MatchesOffer(prior, body))
                { return new(DeliveryOfferState.Refused, $"Target {target}: UUID belongs to another sender, target or body."); }
                if (journal.State(target, id) == DeliveryState.Dropped && prior.State != "dropped")
                { Record(target, prior.Header, body, DeliveryState.Dropped, "restart: pending payload unavailable"); }
                return Query(request, target, sender);
            }
            var first = Invisible.First(DeliveryEnvelope.NormalizeBody(body));
            if (first is null) { return new(DeliveryOfferState.Refused, $"Target {target}: the reply is empty."); }
            if (first is '/' or '!')
            { return new(DeliveryOfferState.Refused, $"Target {target}: a reply cannot start with / or !; type commands at the machine."); }
            var revokedProof = false;
            bool Revoked() => revokedProof |= revoked?.Invoke() == true;
            if (Dispatch is null || Revoked() || !current())
            { return new(DeliveryOfferState.Refused, $"Target {target}: no dispatcher or revoked authority."); }
            if (durable is not null && (durable.Request != request || durable.Target != target ||
                durable.Sender != sender || durable.Body != DeliveryEnvelope.NormalizeBody(body)))
            { return new(DeliveryOfferState.Refused, $"Target {target}: invalid durable binding."); }
            var header = new DeliveryHeader(sender.From, id, null, time.GetUtcNow(), "normal", 0);
            GrantAudience? granted = null;
            // Owner urgent and plain normal offers keep their existing path with no capability or quota.
            if (!sender.Owner && priority is not null && priority.Priority != "normal")
            {
                if (uncertain) { throw new InvalidOperationException($"Target {target}: delivery journal uncertain."); }
                // A malformed offer must fail before the decision can spend a grant.
                var (prepared, text) = DeliveryEnvelope.Prepare(header, body);
                _ = DeliveryEnvelope.Format(prepared with { Seq = "q1" }, text);
                PriorityDecision decision;
                try
                {
                    decision = journal.DecidePriority(request, target, sender, body, priority, receiver, header.At,
                        _ => true);
                }
                finally { LatchJournalUncertainty(); }
                if (!decision.Accepted) { return new(DeliveryOfferState.Refused, $"Target {target}: priority {decision.Reason}."); }
                header = header with { Priority = decision.Priority };
                if (decision.Priority == "urgent") { granted = receiver; }
            }
            LatchJournalUncertainty();
            if (uncertain) { throw new InvalidOperationException("The delivery journal is uncertain; no offer can be saved."); }
            if (QueueStore is not null && durable is not null)
            {
                if (!QueueStore.Save(durable)) { return new(DeliveryOfferState.Refused, $"Target {target}: queued UUID is unavailable or bound to another offer."); }
                recoverable.Add(request);
            }
            fences[(target, id)] = (sender, current, Revoked);
            Enqueue(target, header, body, sender.Owner ? DeliveryClass.Owner : DeliveryClass.Agent, granted, preview);
            return Query(request, target, sender);
        }
    }

    public string? BoundTarget(Guid request, DeliverySender sender)
    {
        lock (sync)
        {
            return journal.Find(request) is { } record && SameSender(record, record.Session, sender) ? record.Session : null;
        }
    }

    public DeliveryOfferStatus Query(Guid request, string target, DeliverySender sender)
    {
        lock (sync)
        {
            if (journal.Find(request) is not { } record || !SameSender(record, target, sender))
            { return new(DeliveryOfferState.Refused, $"Target {target}: unknown UUID or different sender/target."); }
            var state = journal.State(target, record.Header.Id) switch
            {
                DeliveryState.Delivered or DeliveryState.Acked => DeliveryOfferState.Delivered,
                DeliveryState.Handoff or DeliveryState.Typed or DeliveryState.Unconfirmed => DeliveryOfferState.Unconfirmed,
                DeliveryState.Dropped => DeliveryOfferState.Dropped,
                _ => recoverable.Contains(request) ? DeliveryOfferState.Queued : DeliveryOfferState.Pending,
            };
            var demoted = journal.PriorityOutcome(request) is { } outcome ? $"Priority demoted to normal: {outcome}. " : "";
            // The demotion reason sits beside, never instead of, the delivery reason; a demoted record's own reason repeats it.
            var latest = demoted.Length > 0 && record.State == "demoted" ? null : record.Reason;
            var text = (demoted + (latest ?? (state == DeliveryOfferState.Pending ? "Memory only; not durable acceptance." :
                state == DeliveryOfferState.Queued ? "Recoverable on this host; awaiting a safe point." :
                state == DeliveryOfferState.Dropped ? "Restart: pending payload unavailable." : null))).Trim();
            return new(state, text.Length > 0 ? text : null);
        }
    }

    // A grant that lapsed (revoked, expired, journal doubt) fails closed: the item may only wait as normal.
    bool GrantLapsed(string session, Item item, DeliverySender sender)
    {
        if (item.Sender != DeliveryClass.Agent || item.Header.Priority != "urgent") { return false; }
        try { return !journal.PriorityCurrent(Guid.Parse(item.Header.Id), session, sender, item.Receiver, time.GetUtcNow()); }
        catch (InvalidOperationException) { return true; }
        finally { LatchJournalUncertainty(); }
    }

    static bool SameSender(DeliveryJournalRecord record, string target, DeliverySender sender) =>
        record.Session == target && record.Header.From.Split(" (", StringSplitOptions.None)[0] ==
            new DeliverySender(sender.Id, Owner: sender.Owner).From;

    Item? Head(string session)
    {
        if (!sessions.TryGetValue(session, out var lanes)) { return null; }
        var lane = lanes.Urgent.Count > 0 ? lanes.Urgent : lanes.Queueable;
        return lane.OrderBy(i => lane == lanes.Urgent ? (int)i.Sender : 0).FirstOrDefault();
    }

    void RemoveItem(string session, string id)
    {
        var lanes = sessions[session];
        lanes.Urgent.RemoveAll(i => i.Header.Id == id);
        lanes.Queueable.RemoveAll(i => i.Header.Id == id);
    }

    Item[] Batch(string session, IEnumerable<Item> candidates, Item head, int limit = 16 * 1024, bool checkAuthority = true)
    {
        if (head.Sender != DeliveryClass.Agent || head.Header.Priority == "urgent") { return [head]; }
        List<Item> batch = [];
        var bytes = 0;
        foreach (var item in candidates.Take(20))
        {
            var size = FrameBytes(item);
            if (batch.Count > 0 && (item.Sender != DeliveryClass.Agent || bytes + size > limit ||
                checkAuthority && (!fences.TryGetValue((session, item.Header.Id), out var authority) || authority.Revoked() || !authority.Current())))
            { break; }
            batch.Add(item); bytes += size;
        }
        return [.. batch];
    }

    static int FrameBytes(Item item) => System.Text.Encoding.UTF8.GetByteCount(DeliveryEnvelope.Format(
        item.Header with { Seq = "q9223372036854775807" }, item.Body)) + 1;

    async Task<LaneResult> DispatchNextAsync(string session, CancellationToken cancellation)
    {
        using var admission = gate.TryEnterDelivery();
        var attempt = Guid.NewGuid();
        Item item; Item[] batch; Func<bool> batchCurrent; SubmitKey submit;
        (DeliverySender Sender, Func<bool> Current, Func<bool> Revoked) authority;
        List<LaneNotice> notices = [];
        try
        {
            lock (sync)
            {
                using var snapshot = BeginFence?.Invoke();
                if (admission is null || uncertain || dispatching.Contains(session) || Head(session) is not { } head ||
                    !fences.TryGetValue((session, head.Header.Id), out authority))
                { return LaneResult.Waiting; }
                if (authority.Revoked())
                {
                    Record(session, head.Header, head.Body, DeliveryState.Dropped, "revoked authority");
                    RemoveItem(session, head.Header.Id); fences.Remove((session, head.Header.Id));
                    notices.Add(new(session, head.Header, $"Target {session}: dropped id={head.Header.Id} reason=revoked authority.", DeliveryNoticeCause.RevokedAuthority));
                    return LaneResult.Waiting;
                }
                if (GrantLapsed(session, head, authority.Sender))
                {
                    Demote(session, sessions[session], head, "priority no longer current", "lapsed priority", notices);
                    return LaneResult.Waiting;
                }
                var box = screen(session);
                if (QueueSubmitPolicy.Select(DeliveryTerminalKind.Unknown, box.Idle, box.Empty, head.Header.Priority == "urgent") is not { } key)
                { return LaneResult.Waiting; }
                if (head.Sender == DeliveryClass.Agent && !TypingRate.Allows(session)) { return LaneResult.Waiting; }
                item = head; batch = Batch(session, sessions[session].Queueable, head); submit = key; dispatching.Add(session);
                var captured = batch.Select(i => (Item: i, Authority: fences[(session, i.Header.Id)])).ToArray();
                batchCurrent = () => captured.Take(batch.Length).All(p => !p.Authority.Revoked() && p.Authority.Current() &&
                    !GrantLapsed(session, p.Item, p.Authority.Sender));
            }
        }
        finally { foreach (var n in notices) { notice(n); } }
        List<(Item Item, DeliveryHeader Header)> handedOff = [];
        bool Current()
        {
            lock (sync)
            {
                using var snapshot = BeginFence?.Invoke();
                var box = screen(session);
                return !uncertain && !cancellation.IsCancellationRequested &&
                    batchCurrent() &&
                    (handedOff.Count > 0 || ReferenceEquals(Head(session), item)) &&
                    (handedOff.Count > 0 || item.Sender != DeliveryClass.Agent || TypingRate.Allows(session)) &&
                    // After handoff the composer is filled; ReplyService owns its fresh, complete Enter fence.
                    (handedOff.Count > 0 || QueueSubmitPolicy.Select(DeliveryTerminalKind.Unknown, box.Idle, box.Empty, item.Header.Priority == "urgent") == submit);
            }
        }
        string Handoff()
        {
            lock (sync)
            {
                if (handedOff.Count > 0 || !Current()) { throw new InvalidOperationException($"Target {session}: handoff is no longer current."); }
                // Admission never spends this window; reserve only at the final fenced handoff.
                if (item.Sender == DeliveryClass.Agent && !TypingRate.Allows(session, spend: true)) { throw new TargetRateHeldException(); }
                try
                {
                    foreach (var member in batch)
                    {
                        var header = journal.ReserveHandoff(session, member.Header, member.Body, member.Header.Priority == "urgent" ? 'u' : 'q');
                        handedOff.Add((member, header));
                    }
                }
                catch { uncertain = true; gate.MarkJournalUncertain(); throw; }
                finally
                {
                    if (item.Header.Priority == "urgent")
                    { if (handedOff.Count > 0) { RemoveItem(session, item.Header.Id); } }
                    else { sessions[session].Queueable.RemoveRange(0, handedOff.Count); }
                }
                return string.Join(" ", handedOff.Select(h => DeliveryEnvelope.Format(h.Header, h.Item.Body)));
            }
        }
        try
        {
            var result = await Dispatch!(new ReplyRequest { Id = session, Request = attempt.ToString("D"), Sender = authority.Sender,
                Text = string.Join(" ", batch.Select(i => i.Body)), RequireIdle = item.Header.Priority != "urgent" && submit != SubmitKey.Queue, QueueSubmit = submit == SubmitKey.Queue,
                StillCurrent = Current, HandoffText = Handoff,
                LimitHandoff = columns => { lock (sync) { batch = Batch(session, batch, item, columns, checkAuthority: false);
                    return FrameBytes(item) <= columns; } } }, cancellation);
            if (handedOff.Count == 0) { return LaneResult.Waiting; }
            var delivered = true;
            lock (sync)
            {
                foreach (var member in handedOff)
                {
                    var state = result.Outcome == AnswerOutcome.Delivered && !journal.Uncertain ? DeliveryState.Delivered : DeliveryState.Unconfirmed;
                    delivered &= journal.Write(session, member.Header, member.Item.Body, state, reason: result.Reason) == DeliveryState.Delivered;
                }
                if (journal.Uncertain) { uncertain = true; gate.MarkJournalUncertain(); }
            }
            if (delivered) { return LaneResult.HandedOff; }
            Unconfirmed();
            return LaneResult.Unconfirmed;
        }
        catch (TargetRateHeldException) when (handedOff.Count == 0) { return LaneResult.Waiting; }
        catch
        {
            if (handedOff.Count > 0)
            {
                lock (sync)
                {
                    uncertain = true; gate.MarkWorkerUncertain(null);
                    foreach (var member in handedOff) { journal.Write(session, member.Header, member.Item.Body, DeliveryState.Unconfirmed); }
                }
                Unconfirmed();
            }
            throw;
        }
        finally
        {
            lock (sync)
            {
                dispatching.Remove(session);
                foreach (var member in handedOff) { fences.Remove((session, member.Header.Id)); }
            }
        }

        // Raised after this method has left the scheduler lock; the sink keeps it for a later re-offer (S5).
        void Unconfirmed()
        {
            foreach (var member in handedOff)
            {
                if (journal.State(session, member.Header.Id) != DeliveryState.Delivered)
                { notice(new(session, member.Header, $"Target {session}: handoff unconfirmed; no retry.", DeliveryNoticeCause.Unconfirmed)); }
            }
        }
    }
}
