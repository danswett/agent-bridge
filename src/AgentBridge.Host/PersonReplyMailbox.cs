using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// #5874 (docs/design/doorbell-mailbox-delivery.md, Q1): a person's session.reply (the app, the host CLI or a pinned
// person device) is owner mail when the lane would leave it untyped: the mailbox is chosen, or the shared store refuses,
// so the cap holds on both routes. A wired lane that cannot choose (refused, stopped, journal in doubt) refuses and types
// nothing. Otherwise null, and the reply keeps today's typed path, attachments and clear included.
// Authority is the session's incarnation, the signed-in account and a writable host (delivery.readOnly, G5), never the
// sending channel, which may close first.
// If the route turns typed between the look and the offer, the lane types the words on its own typed route, and the
// answer carries no mailboxed stage.
internal sealed class PersonReplyMailbox(LaneComposition lane, ISessionSource source, Func<string?> account, IAgentHaBridgeProbe readOnly, TimeProvider time,
    Func<string, string?>? held = null)
{
    // Longer than ReplyService remembers a settled reply (15 minutes after it settles), with room for one still in flight.
    static readonly TimeSpan RouteFor = TimeSpan.FromHours(24);
    // Each UUID's route this run, claimed before either path proceeds: a typed one is never filed, and one offered to the lane
    // is never typed, even when an uncertain write left no record. Offered UUIDs stay until restart, when recovery owns them;
    // only typed routes age out (#5874).
    readonly Dictionary<Guid, (bool Mailed, DateTimeOffset At)> routes = [];
    // Offers whose write failed after the lane took them: the record may have landed, so a retry stays unconfirmed this run.
    readonly Dictionary<Guid, (string Peer, string Body)> doubted = [];
    // Outermost, and guards routes: concurrent repeats cannot both file and type a UUID.
    readonly object claim = new();

    // repeat: answered from the lane's history (this run's or one before a restart), so nothing new was filed or typed.
    internal ReplyResult? Offer(ReplyRequest request, string peer, out bool repeat)
    {
        repeat = false;
        if (!Guid.TryParseExact(request.Request, "D", out var id)) { return null; }
        lock (claim)
        {
            try { return Claim(request, id, peer, out repeat); }
            catch (Exception e) when (Unavailable(e))
            { return new(AnswerOutcome.Refused, "the delivery journal or mailbox store is unavailable; nothing was typed"); }
        }
    }

    static bool Unavailable(Exception e) => e is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException or
        System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException;
    static ReplyResult Doubted() => new(AnswerOutcome.Unconfirmed, "the mailbox write may have landed; check the session's mail before sending again");

    ReplyResult? Claim(ReplyRequest request, Guid id, string peer, out bool repeat)
    {
        repeat = false;
        var now = time.GetUtcNow();
        foreach (var old in routes.Where(r => !r.Value.Mailed && now - r.Value.At > RouteFor).ToArray()) { routes.Remove(old.Key); }
        // A cold lane (after a restart) has not loaded its journal yet: load it first, even with lane delivery off, so mail filed
        // before the restart is seen below even when the route would now be typed (mailbox or lane off, no reader proven). A wired
        // lane that cannot load it cannot tell, so it types nothing. An unwired lane opens nothing and keeps today's typed path.
        if (lane.OpenMailbox is not null && (lane.Resolve().Status is LaneStatus.Refused or LaneStatus.Stopped || !lane.Recall()))
        { return new(AnswerOutcome.Refused, "lane delivery cannot load its history now; nothing was typed"); }
        var sender = new DeliverySender(peer, Owner: true);
        var person = request.Intent == ReplyIntent.Steer;
        // Only text is ever filed: a retry that adds attachments or a clear is never answered from history, as they were never sent.
        var plain = person && request.Attachments is not { Count: > 0 } && request.Clear is null;
        var body = DeliveryEnvelope.NormalizeBody(request.Text ?? "");
        if (plain && lane.Status(id, request.Id, sender) is { } known && lane.SameBody(id, body) &&
            (!lane.Mailed(id) || lane.SameAccount(id, account())))
        { repeat = true; return Map(known, lane.Mailed(id)); }
        if (plain && doubted.TryGetValue(id, out var doubt) && doubt == (peer, body)) { repeat = true; return Doubted(); }
        // A UUID the lane holds, or was offered, is never typed as well, whoever repeats it.
        if (lane.Holds(id) || routes.TryGetValue(id, out var route) && route.Mailed)
        { return new(AnswerOutcome.Refused, "the request belongs to another sender, target or authorization; check the original reply before sending again"); }
        // PersonRoute keeps an off lane typed even once its pump stops (#6436). A person's reply, whatever it carries, must not type
        // while a wired lane is stopped or its journal is in doubt: an earlier write may yet land, and typing it too would deliver twice.
        if (person && !routes.ContainsKey(id) && lane.OpenMailbox is not null && (!lane.Accepting || lane.Uncertain))
        { return new(AnswerOutcome.Refused, "lane delivery cannot choose a route now; nothing was typed"); }
        // An open question or a launch hold keeps the typed path, whose admission refuses it as for any reply.
        if (routes.ContainsKey(id) || !plain || Replies.Check(request) is not null ||
            source.GetForDelivery(request.Id) is not { ProcessId: { } pid, Question: null } session || held?.Invoke(session.Id) is not null ||
            source.ProcessOf(request.Id) is not { Id: > 0, StartedAt: not null } process || process.Id != pid ||
            account() is not { Length: > 0 } signedIn)
        { return Route(id, mailed: false); }
        var durable = new DeliveryQueueItem(id, request.Id, request.Id, sender, body, signedIn, process, time.GetUtcNow());
        if (readOnly.Active() is { } refused) { return new(AnswerOutcome.Refused, refused); }
        var chosen = lane.PersonRoute(durable);
        if (chosen == MessageRoute.Typed) { return Route(id, mailed: false); }
        if (chosen == MessageRoute.Refused) { return new(AnswerOutcome.Refused, "lane delivery cannot choose a route now; nothing was typed"); }
        // As LiteDeliver: only a known other account or incarnation revokes; signed out or an unknown start time holds.
        bool Revoked() => account() is { Length: > 0 } now && now != signedIn ||
            source.ProcessOf(request.Id) is { Id: > 0, StartedAt: not null } live && live != process;
        // The person's pin must hold until the lane has filed the reply; filed mail is then delivered on the session's authority.
        var filed = false;
        bool Current() => (filed || request.Intent == ReplyIntent.Steer) && readOnly.Active() is null && account() == signedIn &&
            source.ProcessOf(request.Id) == process && source.GetForDelivery(request.Id) is { ProcessId: { } still } && still == pid;
        Route(id, mailed: true);
        DeliveryOfferStatus offered;
        try { offered = lane.Offer(id, request.Id, sender, body, Current, Revoked, durable: durable); filed = true; }
        catch (Exception e) when (Unavailable(e)) { doubted[id] = (peer, body); return Doubted(); }
        return Map(offered, lane.Mailed(id), fresh: true);
    }

    ReplyResult? Route(Guid id, bool mailed)
    {
        routes[id] = (mailed, time.GetUtcNow());
        return null;
    }

    // Filed mail answers unconfirmed until the session reads it; a read is its delivery record. Words the lane queued to type
    // instead (the route turned typed under its lock) carry no mailboxed stage.
    static ReplyResult Map(DeliveryOfferStatus status, bool mailed, bool fresh = false) => status.State switch
    {
        DeliveryOfferState.Delivered => new(AnswerOutcome.Delivered, status.Reason),
        DeliveryOfferState.Pending or DeliveryOfferState.Queued => new(AnswerOutcome.Unconfirmed, status.Reason) { Stage = mailed ? ReplyStage.Mailboxed : null },
        DeliveryOfferState.Unconfirmed => new(AnswerOutcome.Unconfirmed, status.Reason) { Stage = ReplyStage.Typed },
        // As LiteDeliver: a fresh refusal's code (lowDisk, storeFull) is what the person can act on; the journal's answer to a
        // retry already carries the saved code as its reason.
        _ => new(AnswerOutcome.Refused, fresh ? status.Code ?? status.Reason : status.Reason),
    };
}
