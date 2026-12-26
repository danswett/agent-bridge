using AgentBridge.Host.Delivery;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal enum DeliveryClass { Owner, System, Agent }
internal enum LaneResult { Waiting, HandedOff, Unconfirmed }
// Why the lane is telling anyone: a closed set, so a consumer never reads the reason text to decide (S5).
internal enum DeliveryNoticeCause { Unknown, Overflow, LaneFull, DemotedForOwner, Unconfirmed, RevokedAuthority, TargetEnded, TooLargeToVerify, Expired, Superseded, Reoffered, RecoveryPending, Discarded }

// Again: the fresh request id a Reoffered item went out under (an id, never message text).
internal sealed record LaneNotice(string Target, DeliveryHeader Item, string Reason, DeliveryNoticeCause Cause = DeliveryNoticeCause.Unknown) { public string From => "system"; public Guid? Again { get; init; } }

// Host-only scheduler; the dispatch adapter lets ReplyService own its claim and typing slot.
internal sealed partial class DeliveryLaneScheduler(DeliveryJournal journal, DeliveryGate gate,
    Func<string, (bool? Idle, bool? Empty)> screen,
    Func<string, DeliveryHeader, string, Task> send, Action<LaneNotice> notice,
    TimeProvider time, TargetTypingRate? typingRate = null, DeliveryJournal? priorityJournal = null)
{
    internal TargetTypingRate TypingRate { get; } = typingRate ?? new(time);
    readonly DeliveryJournal priorities = priorityJournal ?? journal;
    sealed record Item(DeliveryHeader Header, string Body, DeliveryClass Sender, GrantAudience? Receiver = null, string Preview = "", string? Topic = null,
        bool PersonUrgent = false);
    sealed class Lanes { public readonly List<Item> Urgent = []; public readonly List<Item> Queueable = []; }
    readonly object sync = new();
    readonly Dictionary<string, Lanes> sessions = new(StringComparer.Ordinal);
    bool uncertain;

    // Propagates the journal's real uncertainty (never a mere clock refusal) to the scheduler and the shared gate.
    void LatchJournalUncertainty()
    {
        if (journal.Uncertain || priorities.Uncertain) { uncertain = true; gate.MarkJournalUncertain(); }
    }

    void Record(string session, DeliveryHeader header, string body, DeliveryState state, string? reason = null)
    {
        try { journal.Write(session, header, body, state, reason: reason); }
        catch (Exception x) when (x is not MailboxDamagedException) { uncertain = true; gate.MarkJournalUncertain(); throw; }
    }

    public bool Enqueue(string session, DeliveryHeader header, string body, DeliveryClass sender) =>
        Enqueue(session, header, body, sender, null);

    // Only Offer passes a grant, after the journal decided it; a caller-supplied agent "urgent" stays normal.
    // #6850: ownerNormal is the owner's own choice to wait for the turn; an owner reply is otherwise urgent, as before.
    bool Enqueue(string session, DeliveryHeader header, string body, DeliveryClass sender, GrantAudience? granted, string? preview = null, string? topic = null,
        bool ownerNormal = false)
    {
        lock (sync)
        {
            if (uncertain) { throw new InvalidOperationException($"Target {session}: delivery journal uncertain."); }
            if (!Enum.IsDefined(sender)) { throw new ArgumentException($"Target {session}: unknown sender class."); }
            if (journal.State(session, header.Id) is not null) { return true; }
            var urgent = sender == DeliveryClass.Owner ? !ownerNormal : sender != DeliveryClass.Agent || granted is not null && header.Priority == "urgent";
            var offered = preview ?? body;
            var newline = offered.IndexOfAny(['\r', '\n']);
            preview = Limits.KeepStart(DeliveryEnvelope.NormalizeBody(newline < 0 ? offered : offered[..newline]), 160)!;
            (header, body) = DeliveryEnvelope.Prepare(header with { Seq = null, At = time.GetUtcNow(),
                Priority = urgent ? "urgent" : header.Priority == "fyi" ? "fyi" : "normal" }, body);
            _ = DeliveryEnvelope.Format(header with { Seq = "q1" }, body);
            if (!sessions.TryGetValue(session, out var lanes)) { sessions[session] = lanes = new(); }
            if (lanes.Urgent.Count + lanes.Queueable.Count == 0) { NoteReadiness(session, (null, null), ready: true); }
            Record(session, header, body, DeliveryState.Enqueued);
            (urgent ? lanes.Urgent : lanes.Queueable).Add(new(header, body, sender, sender == DeliveryClass.Agent ? granted : null, preview, topic));
            return true;
        }
    }

    void Demote(string session, Lanes lanes, Item item, string reason, string noticeFor, List<LaneNotice> notices)
    {
        var moved = item with { Header = item.Header with { Priority = "normal" }, Receiver = null };
        Record(session, moved.Header, moved.Body, DeliveryState.Demoted, reason);
        if (item.Receiver is not null && fences.TryGetValue((session, item.Header.Id), out var authority))
        {
            // Best effort while the journal stays certain (a clock refusal); a real append failure latches and propagates.
            try { priorities.RecordDemotion(Guid.Parse(item.Header.Id), session, authority.Sender, reason, time.GetUtcNow()); }
            catch (InvalidOperationException) when (!priorities.Uncertain) { }
            finally { LatchJournalUncertainty(); }
        }
        lanes.Urgent.Remove(item);
        lanes.Queueable.Add(moved);
        notices.Add(new(session, moved.Header, $"Target {session}: demoted to queueable for {noticeFor}.", DeliveryNoticeCause.DemotedForOwner));
    }

    public async Task<LaneResult> DeliverNextAsync(string session, CancellationToken cancellation = default)
    {
        if (Flag is not null) { SendFlags(); }
        if (Dispatch is not null) { return await DispatchNextAsync(session, cancellation); }
        using var admission = gate.TryEnterDelivery();
        var claim = Guid.NewGuid();
        if (admission is null || !gate.TryClaim(session, claim)) { return LaneResult.Waiting; }
        try
        {
            await gate.WaitToTypeAsync(cancellation);
            try
            {
                Item item;
                lock (sync)
                {
                    if (uncertain || !sessions.TryGetValue(session, out var lanes)) { return LaneResult.Waiting; }
                    var lane = lanes.Urgent.Count > 0 ? lanes.Urgent : lanes.Queueable;
                    if (lane.Count == 0) { return LaneResult.Waiting; }
                    var box = screen(session);
                    var ready = box.Empty == true && box.Idle is not null && (lane != lanes.Queueable || box.Idle == true);
                    NoteReadiness(session, box, ready);
                    if (!ready)
                    { return LaneResult.Waiting; }
                    item = lane.OrderBy(i => lane == lanes.Urgent ? (int)i.Sender : 0).First();
                    try { item = item with { Header = journal.ReserveHandoff(session, item.Header, item.Body, lane == lanes.Urgent ? 'u' : 'q') }; }
                    catch (MailboxDamagedException) { DropRefused(session, item.Header.Id); return LaneResult.Waiting; }
                    catch { uncertain = true; gate.MarkJournalUncertain(); throw; }
                    lane.RemoveAll(i => i.Header.Id == item.Header.Id);
                }
                try { await send(session, item.Header, Text(item.Header, item)); }
                catch
                {
                    lock (sync) { uncertain = true; }
                    gate.MarkWorkerUncertain(null);
                    journal.Write(session, item.Header, item.Body, DeliveryState.Unconfirmed);
                    notice(new(session, item.Header, $"Target {session}: handoff unconfirmed; no retry.", DeliveryNoticeCause.Unconfirmed));
                    throw;
                }
                if (journal.Write(session, item.Header, item.Body, DeliveryState.Typed) == DeliveryState.Unconfirmed)
                {
                    lock (sync) { uncertain = true; }
                    gate.MarkJournalUncertain();
                    notice(new(session, item.Header, $"Target {session}: handoff unconfirmed; no retry.", DeliveryNoticeCause.Unconfirmed));
                    return LaneResult.Unconfirmed;
                }
                return LaneResult.HandedOff;
            }
            finally { gate.DoneTyping(); }
        }
        finally { gate.Release(session, claim); }
    }
}
