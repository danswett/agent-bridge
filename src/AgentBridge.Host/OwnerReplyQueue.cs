using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

internal sealed record OwnerReplyAuthority(string Peer, TrustedPeerLease? Pin = null, bool Local = false)
{
    internal static OwnerReplyAuthority? Capture(IProtocolChannel channel, ReplyIntent intent, RemoteAuthorization trust) =>
        channel.Closed.IsCompleted ? null :
        channel is AgentBridge.Local.LocalChannel && intent == ReplyIntent.Steer ? new(channel.PeerId, Local: true) :
        channel is SecureChannel remote && (trust.Enabled ? trust.IsPinnedPerson(remote) :
            remote.Relay.Presence.Any(p => p.Id == remote.PeerId && p.Kind is "app" or "pwa" or "phone"))
            ? new(channel.PeerId, trust.Enabled ? trust.Lease(remote.PeerStatic, remote.Relay.AccountId) : null) : null;

    internal bool Current(RemoteAuthorization trust, string? account) => Local ? Pin is null :
        Pin is null ? !trust.Enabled : trust.Enabled && Pin.Role == TrustedPeerStore.Person && trust.Store.Current(Pin, account);
}

internal sealed class OwnerReplyQueue
{
    readonly ISessionReplier replier;
    readonly LaneComposition lane;
    readonly ISessionSource source;
    readonly IConsoleInjector injector;
    readonly Func<string?> account, readOnly;
    readonly Func<OwnerReplyAuthority, bool> authorized;
    readonly Func<string, string?> launchHeld;
    readonly Action<string> log;
    internal Action? BeforeAdmission { get; init; }
    // L5: a session whose input the inbox owns is never admitted here (its console is fenced, so a queued reply would never be typed); the
    // owner's reply falls through to the replier, whose inbox route appends it. A same-ID lane replay still answers first.
    internal IInputOwnership? InputOwnership { get; init; }
    internal OwnerReplyQueue(LaneComposition lane, ISessionSource source, ISessionReplier replier,
        IConsoleInjector injector, Func<string?> account, Func<OwnerReplyAuthority, bool> authorized,
        Func<string?> readOnly, Func<string, string?> launchHeld, Action<string>? log = null)
    {
        this.lane = lane; this.source = source; this.replier = replier; this.injector = injector;
        this.account = account; this.authorized = authorized; this.readOnly = readOnly; this.launchHeld = launchHeld;
        this.log = log ?? (_ => { });
        lane.OwnerRecovery = Recovery;
        if (replier is ReplyService { History: PersonReplyHistory history }) { history.Observe(lane); }
    }

    internal async Task<ReplyResult?> OfferAsync(ReplyRequest request, OwnerReplyAuthority authority, Func<bool> ingress)
    {
        static ReplyResult Refuse(string reason) => new(AnswerOutcome.Refused, reason) { KeyDisposition = ReplyKeyDisposition.NoKeysSent };
        if (Replies.Check(request) is { } invalid) { return Refuse(invalid); }
        if (!Guid.TryParseExact(request.Request, "D", out var id) || id == Guid.Empty) { return Refuse("the reply needs a request UUID"); }
        if (!ingress() || !authorized(authority)) { return Refuse("the person's reply authority is no longer current"); }
        var sender = new DeliverySender(authority.Peer, Owner: true);
        var unsupported = request.Clear is not null || request.Attachments is { Count: > 0 };
        if (lane.Replay(id, request.Id, sender, request.Text ?? "") is { } replay)
        { return unsupported ? Refuse("a queued text reply cannot become a clear or attachment reply") : Result(replay); }
        if (InputOwnership?.InboxOwns(request.Id) == true) { return null; }
        var resolution = lane.Resolve();
        if (resolution.Status != LaneStatus.Ready)
        {
            return lane.Saved(id) ? new(AnswerOutcome.Unconfirmed, "the existing queued reply was not resent; queue delivery is unavailable") : null;
        }
        var known = resolution.Scheduler?.BoundTarget(id, sender);
        // A retry never falls through to direct typing, even if its composer or payload changed.
        if (known is null && (unsupported ||
            source.GetForDelivery(request.Id)?.Agent != AgentKind.Copilot)) { return null; }
        if (unsupported) { return Refuse("a queued text reply cannot become a clear or attachment reply"); }
        if (known is not null) { return Result(lane.Offer(id, request.Id, sender, request.Text ?? "", () => false)); }
        // A direct delivery leaves only a person claim; after a restart its retry must not become new lane work (#6411).
        ReplyResult? Prior()
        {
            try { return (replier as ReplyService)?.History?.Find(request, authority.Peer, request.Intent == ReplyIntent.Steer); }
            catch (Exception e) when (e is not OutOfMemoryException)
            { return new(AnswerOutcome.Unconfirmed, $"durable reply history could not be checked ({e.GetType().Name}); retry the same UUID to recheck history, not a new reply") { KeyDisposition = ReplyKeyDisposition.NoKeysSent }; }
        }
        if (Prior() is { } prior) { return prior; }
        if (source.GetForDelivery(request.Id) is not { Question: null, Status: SessionStatus.Idle or SessionStatus.Working } live ||
            source.ProcessOf(request.Id) is not { Id: > 0, StartedAt: not null } process || live.ProcessId != process.Id)
        { return Refuse("the session is not available for a queued reply"); }
        if ((readOnly() ?? launchHeld(request.Id)) is { } held) { return Refuse(held); }
        var acceptedAccount = account();
        if (string.IsNullOrEmpty(acceptedAccount)) { return Refuse("the host's account is not available"); }
        ConsoleScreen? screen = null;
        try
        {
            screen = await injector.ReadScreenAsync(process.Id);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { log($"owner reply screen unavailable ({e.GetType().Name}); no keys sent"); }
        // A parked handoff owns its paste proof; only its recovery may distinguish ours from a person's draft.
        if (resolution.Scheduler?.CanResume(request.Id) != true
            && screen?.Rows is { } rows && SubmitGuard.ReadCopilot(rows) is { Seen: true, Problem: not null })
        { return await replier.ReplyAsync(request, authority.Peer); }
        BeforeAdmission?.Invoke();
        // #6215: sized against the composer this offer read, so a reply it cannot show is filed or refused now, never queued to fail.
        var fit = screen?.Rows is { } read && SubmitGuard.ReadCopilot(read).Box is { } box ? CopilotInputBoxReader.Fit(box) : null;
        var saved = new DeliveryQueueItem(id, request.Id, request.Id, sender, DeliveryEnvelope.NormalizeBody(request.Text ?? ""),
            acceptedAccount, process, lane.Time.GetUtcNow()) { Owner = authority };
        var fence = Recovery(saved);
        var accepting = true;
        bool Current() => fence.Current() && (!accepting || ingress());
        // #6850: the owner's queue mode asks for the normal lane, which waits for the turn; steer (or none) stays urgent.
        var admitted = false;
        Task<ReplyResult> Admit()
        {
            admitted = true;
            return Task.FromResult(Result(lane.Offer(id, request.Id, sender, saved.Body, Current, fence.Revoked,
                priority: request.Mode == ReplyMode.Queue ? new DeliveryPriorityRequest() : null, durable: saved, composerFit: fit)));
        }
        try
        {
            var result = replier is ReplyService { History: { } history }
                ? await history.DeliverAsync(request, authority.Peer, Admit, queued: true) : await Admit();
            // #6850 review: an overlapping retry in another mode claimed the UUID first (the claim binds the mode). Its lane offer is
            // this reply's answer; the lane itself still refuses another sender, target or body.
            return !admitted && result.Outcome == AnswerOutcome.Refused
                && lane.Replay(id, request.Id, sender, request.Text ?? "") is { } recorded ? Result(recorded) : result;
        }
        finally { accepting = false; }
    }

    static ReplyResult Result(DeliveryOfferStatus status) => new(status.State switch
    {
        DeliveryOfferState.Queued => AnswerOutcome.Queued,
        DeliveryOfferState.Delivered => AnswerOutcome.Delivered,
        DeliveryOfferState.Unconfirmed or DeliveryOfferState.Pending => AnswerOutcome.Unconfirmed,
        _ => AnswerOutcome.Refused,
    }, status.Reason) { KeyDisposition = status.State is DeliveryOfferState.Queued or DeliveryOfferState.Refused
        ? ReplyKeyDisposition.NoKeysSent : ReplyKeyDisposition.MayHaveBeenSent,
        // #6850: the lane it was journaled in, so a retry with another mode still reports the original.
        Mode = status.State == DeliveryOfferState.Refused ? null
            : status.Priority switch { "urgent" => ReplyMode.Steer, "normal" => ReplyMode.Queue, _ => null } };

    internal (Func<bool> Current, Func<bool> Revoked) Recovery(DeliveryQueueItem item)
    {
        // The queued incarnation is still the target across a restart that re-estimates its start within StartSlack (#8939).
        bool Same(SessionProcess? live) => live is not null && live.Is(item.Process.Id, item.Process.StartedAt?.UtcTicks);
        bool Revoked() => item.Owner is null || !authorized(item.Owner) ||
            account() is { Length: > 0 } signedIn && signedIn != item.Account ||
            // Copilot review (#9653): only another process revokes; the same pid at a start outside the slack is held, never
            // dropped (#8939 design note), and Current's Same keeps it from typing.
            source.ProcessOf(item.Target) is { Id: > 0, StartedAt: not null } process && process.Id != item.Process.Id;
        // A discovery hold is no fence: the item pins its process incarnation, and typing proves that process live again.
        bool Current() => !Revoked() && item.Sender.Owner && item.Owner?.Peer == item.Sender.Id &&
            readOnly() is null && launchHeld(item.Target) is null &&
            account() == item.Account && Same(source.ProcessOf(item.Target)) &&
            source.GetForDelivery(item.Target) is { Agent: AgentKind.Copilot, Question: null, Status: SessionStatus.Idle or SessionStatus.Working } live &&
            live.ProcessId == item.Process.Id && item.Address == item.Target;
        return (Current, Revoked);
    }
}
