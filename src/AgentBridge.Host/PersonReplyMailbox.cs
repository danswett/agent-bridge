using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
namespace AgentBridge.Host;
// #5874, design Q1: eligible person text is owner mail; null preserves the existing typed path.
// Filed mail uses session/account/host authority, not the sending channel's lifetime.
internal sealed class PersonReplyMailbox(LaneComposition lane, ISessionSource source, Func<string?> account, IAgentHaBridgeProbe readOnly, TimeProvider time,
    Func<string, string?>? held = null)
{
    static readonly TimeSpan RouteFor = TimeSpan.FromHours(24);
    // Only typed routes age out; an ambiguous lane write must never fall back to typing.
    readonly Dictionary<Guid, (bool Mailed, DateTimeOffset At)> routes = [];
    readonly Dictionary<Guid, (DeliveryQueueItem Item, ReplyResult Result)> outcomes = [];
    readonly object claim = new();
    internal ReplyResult? Offer(ReplyRequest request, string peer, out bool repeat, Func<bool>? disconnected = null)
    {
        repeat = false;
        if (!Guid.TryParseExact(request.Request, "D", out var id)) { return null; }
        lock (claim)
        {
            try { return Claim(request, id, peer, out repeat, disconnected); }
            catch (Exception e) when (Unavailable(e))
            { return new(AnswerOutcome.Refused, "the delivery journal or mailbox store is unavailable; nothing was typed"); }
        }
    }
    static bool Unavailable(Exception e) => e is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException or
        System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException;
    static ReplyResult Doubted() => new(AnswerOutcome.Unconfirmed, "the mailbox write may have landed; check the session's mail before sending again");
    static ReplyResult Foreign() => new(AnswerOutcome.Refused, "the request belongs to another sender, target or authorization; check the original reply before sending again");
    ReplyResult? Claim(ReplyRequest request, Guid id, string peer, out bool repeat, Func<bool>? disconnected)
    {
        repeat = false;
        var now = time.GetUtcNow();
        foreach (var old in routes.Where(r => !r.Value.Mailed && now - r.Value.At > RouteFor).ToArray()) { routes.Remove(old.Key); }
        if (lane.OpenMailbox is not null && (lane.Resolve().Status is LaneStatus.Refused or LaneStatus.Stopped || !lane.Recall()))
        { return new(AnswerOutcome.Refused, "lane delivery cannot load its history now; nothing was typed"); }
        var sender = new DeliverySender(peer, Owner: true);
        var person = request.Intent == ReplyIntent.Steer;
        var plain = person && request.Attachments is not { Count: > 0 } && request.Clear is null;
        var body = DeliveryEnvelope.NormalizeBody(request.Text ?? "");
        bool Same(DeliveryQueueItem item) => item.Sender == sender && item.Body == body && item.Target == request.Id &&
            item.Account == account() && item.Process == source.ProcessOf(request.Id);
        bool Person() => disconnected?.Invoke() != true && request.Intent == ReplyIntent.Steer;
        if (plain && lane.Status(id, request.Id, sender) is { } known && lane.SameBody(id, body) &&
            (lane.Mailed(id) ? account() is { Length: > 0 } owner && source.ProcessOf(request.Id) is { } incarnation &&
                lane.SameMail(new(id, request.Id, request.Id, sender, body, owner, incarnation, now))
                : outcomes.TryGetValue(id, out var original) && Same(original.Item)))
        { repeat = true; var result = Map(known, lane.Mailed(id)); return Person() ? result : Foreign(); }
        if (plain && outcomes.TryGetValue(id, out var kept) && Same(kept.Item))
        { repeat = true; return Person() ? kept.Result : Foreign(); }
        if (lane.Holds(id) || routes.TryGetValue(id, out var route) && route.Mailed)
        { return Foreign(); }
        if (person && !routes.ContainsKey(id) && lane.OpenMailbox is not null && (!lane.Accepting || lane.Uncertain))
        { return new(AnswerOutcome.Refused, "lane delivery cannot choose a route now; nothing was typed"); }
        var session = source.GetForDelivery(request.Id);
        if (plain && !routes.ContainsKey(id) && session?.Question is not null) { return new(AnswerOutcome.Refused, "the session is asking a question; answer it before replying"); }
        if (plain && !routes.ContainsKey(id) && session is not null && held?.Invoke(session.Id) is { } hold) { return new(AnswerOutcome.Refused, hold); }
        if (routes.ContainsKey(id) || !plain || Replies.Check(request) is not null ||
            session is not { ProcessId: { } pid, Question: null, Status: SessionStatus.Idle or SessionStatus.Working } ||
            source.ProcessOf(request.Id) is not { Id: > 0, StartedAt: not null } process || process.Id != pid ||
            account() is not { Length: > 0 } signedIn)
        { return Route(id, mailed: false); }
        var durable = new DeliveryQueueItem(id, request.Id, request.Id, sender, body, signedIn, process, time.GetUtcNow());
        if (readOnly.Active() is { } refused) { return new(AnswerOutcome.Refused, refused); }
        var chosen = lane.PersonRoute(durable);
        if (chosen == MessageRoute.Typed) { return Route(id, mailed: false); }
        if (chosen == MessageRoute.Refused) { return new(AnswerOutcome.Refused, "lane delivery cannot choose a route now; nothing was typed"); }
        var filed = lane.MailedProbe(id);
        bool Revoked() => !filed() && disconnected?.Invoke() == true || account() is { Length: > 0 } now && now != signedIn ||
            source.ProcessOf(request.Id) is { Id: > 0, StartedAt: not null } live && live != process;
        // The person's pin must hold until the lane has filed the reply; filed mail is then delivered on the session's authority.
        bool Current() => readOnly.Active() is null && account() == signedIn && source.ProcessOf(request.Id) == process &&
            source.GetForDelivery(request.Id) is { ProcessId: { } still, Status: SessionStatus.Idle or SessionStatus.Working } live && still == pid &&
            (filed() || live.Question is null && held?.Invoke(request.Id) is null && Person());
        using var admission = lane.TryEnterDelivery();
        if (admission is null) { return new(AnswerOutcome.Refused, "delivery is held for a lifecycle operation; nothing was typed"); }
        Route(id, mailed: true);
        var mailing = false;
        ReplyResult answer;
        try { answer = Map(lane.Offer(id, request.Id, sender, body, Current, Revoked, durable: durable, recoverTyped: false,
            mailing: () => mailing = true, trust: () => readOnly.Active() is null), lane.Mailed(id), fresh: true); }
        catch (Exception e) when (Unavailable(e))
        { answer = mailing && (lane.Uncertain || lane.Mailed(id)) ? Doubted() : new(AnswerOutcome.Refused,
            !mailing && lane.Uncertain ? "the reply was not queued for typing; nothing was typed" : "the delivery journal or mailbox store is unavailable; nothing was typed"); }
        outcomes[id] = (durable, answer);
        return answer;
    }
    ReplyResult? Route(Guid id, bool mailed)
    {
        routes[id] = (mailed, time.GetUtcNow());
        return null;
    }
    static ReplyResult Map(DeliveryOfferStatus status, bool mailed, bool fresh = false) => status.State switch
    {
        DeliveryOfferState.Delivered => new(AnswerOutcome.Delivered, status.Reason),
        DeliveryOfferState.Pending or DeliveryOfferState.Queued => new(AnswerOutcome.Unconfirmed, status.Reason) { Stage = mailed ? ReplyStage.Mailboxed : null },
        DeliveryOfferState.Unconfirmed => new(AnswerOutcome.Unconfirmed, status.Reason) { Stage = ReplyStage.Typed },
        _ => new(AnswerOutcome.Refused, fresh ? status.Code ?? status.Reason : status.Reason),
    };
}
