using System.Globalization;
using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Lite;

// L5 of the temporary AP5-lite mode (#1353): types a verified own-agent message into an idle
// session, or offers it to the host-only lane adapter when supplied. The host lane is wired through LaneComposition (S4).
// The caller (L4) has verified the signature; the text is re-bound to the envelope here
// because this is the last step before keys go to a live agent.
public sealed class LiteDeliver(
    IReadOnlyList<IReplyTargetGate> gates,
    ISessionSource source,
    ISessionReplier replier,
    IConsoleInjector injector,
    Action<string> log,
    TimeProvider? clock = null,
    Func<string, Func<bool>>? targetFence = null,
    Func<string?>? account = null) : ILiteDeliver, ILiteReplayQuery, ILiteAttention, ILiteReceiptRecord
{
    public const int MaxChars = 4096;
    public const int MaxPerMinute = TargetTypingRate.MaxPerMinute;
    static readonly string Brand = Product.Name;

    // Audit item 5: the receipt says when this host has stopped lane delivery; typed outcomes and codes are unchanged.
    string? ILiteAttention.Attention => Composition?.DeliveryStopped is { } stop ? LaneDeliveryStop.Text(stop.Reason, stop.Since) : null;
    // #8536: the doorbell-off code for the session a send is routed to, read as it is routed (#8562 review); null when it rings or is unknown.
    internal Func<string, string?>? DoorbellFor { get; init; }
    string? DoorbellOff(string session) { try { return DoorbellFor is { } bell ? bell(session) : Composition?.DoorbellOff(session); } catch (Exception e) when (e is not OutOfMemoryException) { return null; } }

    readonly TimeProvider time = clock ?? TimeProvider.System;
    static readonly TimeSpan SettleMargin = TimeSpan.FromMilliseconds(100);
    readonly TargetTypingRate typingRate = new(clock ?? TimeProvider.System);
    // #8437: request ids a direct (files) send holds, each with its own token: the lane admits and types none of them meanwhile.
    readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, object> directs = new();
    // #8710: request ids a lane send holds from its directs check until its Offer returns (bound by then, BoundTarget protects them).
    // One lock decides between a direct and a lane send of one request, and the side refused never marks itself: a lane inside Offer
    // reads directs in its Current fence, so a direct it already holds off must never show there (both would refuse, the request lost).
    readonly Dictionary<Guid, int> laning = [];
    void Laning(Guid request, int by) { lock (laning) { var n = laning.GetValueOrDefault(request) + by; if (n > 0) { laning[request] = n; } else { laning.Remove(request); } } }
    internal bool ClaimDirect(Guid request, object token) { lock (laning) { return !laning.ContainsKey(request) && directs.TryAdd(request, token); } }
    internal bool ClaimLane(Guid request) { lock (laning) { if (directs.ContainsKey(request)) { return false; } Laning(request, 1); return true; } }
    internal bool DirectHeld(Guid request) => directs.ContainsKey(request);
    // #8562 review: the doorbell reason read as each lane request was routed. A same-ID replay routes nothing, so it reports this one, not
    // the reader's proof now. In memory and bounded: after a restart or an eviction a replay reports none, never a reason that did not apply.
    internal const int RoutedDoorbellsMax = 1024;
    readonly Dictionary<(Guid, DeliverySender), string?> routedDoorbells = [];
    readonly Queue<(Guid, DeliverySender)> routedOrder = new();
    void RoutedDoorbell(Guid request, DeliverySender sender, string? doorbell)
    {
        lock (routedDoorbells)
        {
            if (!routedDoorbells.TryAdd((request, sender), doorbell)) { return; }
            routedOrder.Enqueue((request, sender));
            while (routedOrder.Count > RoutedDoorbellsMax) { routedDoorbells.Remove(routedOrder.Dequeue()); }
        }
    }
    string? RoutedDoorbellOf(Guid request, DeliverySender sender) { lock (routedDoorbells) { return routedDoorbells.GetValueOrDefault((request, sender)); } }
    internal DeliveryLaneScheduler? Lane { get; init; }
    internal AgentBridge.Host.Fleet.Grants.GrantAudience? Receiver { get; init; }
    // Unset or off, delivery keeps the legacy path.
    internal LaneComposition? Composition { get; init; }
    // The pump that drains Composition; held so S6 can stop it. Nothing else reads it.
    internal DeliveryDispatchPump? Pump { get; init; }
    // claudeBusyQueue (docs/message-delivery.md, #3828): read afresh per send; null or throwing means off.
    internal Func<bool>? ClaudeBusyQueue { get; init; }
    // Strict launches require an empty composer; null means never, a throw means strict.
    internal Func<string, bool>? EmptyComposerOnly { get; init; }
    // Memory-only status of busy-Claude sends and the depth cap; used only with ClaudeBusyQueue on.
    internal BusyQueueStore? BusyStore { get; init; }
    // Watches held sends for the prompt Claude takes, up to the 120 s watch; null means no active watch (a taken prompt is still found when the slot is next checked).
    internal BusyQueueWatcher? Watcher { get; init; }
    // Keeps the driver arm of a held send waiting while it stays held; null means the arm lapses as before.
    internal BusyQueueArmKeeper? ArmKeeper { get; init; }
    // S5: what to tell a sender about an item the lane dropped or could not confirm; only a re-offer or replay through this class reads it.
    internal LaneNoticeSink? Notices { get; init; }
    // #5865: the lane's mailbox reads (LocalApi inbox.read); null without a lane.
    internal InboxReadOps? Inbox { get; init; }
    // Design Q1: files the host's own system notice for one session in its mailbox; null without a lane.
    internal SystemNotices? SystemNotices { get; init; }
    // The host's record of who drives each session; unset, a relayed prompt is not marked as the agent's.
    public SessionDrivers? Drivers { get; init; }
    // r-l staging (console-input-retirement.md): the shared sessions.inputOwner gate and where an inbox-owned session's mail goes
    // (the host binds HostInboxDelivery.ReplyAsync, over InboxReplies). Such mail never enters the typed lane, its doorbell or a screen read. Unset changes nothing.
    internal IInputOwnership? InputOwnership { get; init; }
    internal Func<ReplyRequest, string?, CancellationToken, Task<ReplyResult>>? InboxReply { get; init; }

    public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => DeliverAsync(envelope, text, [], ct);

    // With the files an agent sent (LiteAttachments): only a session the inbox owns takes them, by reference into the store.
    public async Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, IReadOnlyList<LiteFile> files, CancellationToken ct)
    {
        var body = envelope.Body;
        var target = body.Target.Session ?? "";
        var sender = body.Principal.Kind == "script" ? Clean(body.Principal.SenderId) : $"{Clean(body.Principal.Machine)}/{Clean(body.Principal.Session)}";
        LiteDelivery outcome;
        var token = new object();
        // Every delivery writes its row, also when deciding it fails (a journal write at Offer): the exception still goes to the caller.
        try { outcome = await DecideAsync(envelope, text, files, target, ct, token: token); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log($"lite deliver: from {sender} to {Clean(target)} request {Clean(body.Request)}: failed ({e.GetType().Name})");
            throw;
        }
        finally { if (Guid.TryParseExact(body.Request, "D", out var held)) { directs.TryRemove(KeyValuePair.Create(held, token)); } }
        log($"lite deliver: from {sender} to {Clean(target)} request {Clean(body.Request)}: {(outcome.Typed ? "typed" : outcome.Code ?? outcome.Outcome?.ToString().ToLowerInvariant())}");
        WatchStall(Clean(target), outcome);
        return outcome;
    }

    // #10725 (Dec 30, 2026): QL's inbox refused all ordinary mail at "backpressure: session" from 12:05 to 18:15 PT, each refusal
    // one ordinary log line, and the fleet stalled waiting on mail it never got. A target that keeps refusing inbox-busy with nothing taken
    // in between is said once as an alarm after StallAlarmAfter, and once more when it takes mail again.
    internal static readonly TimeSpan StallAlarmAfter = TimeSpan.FromMinutes(15);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Since, bool Alarmed, string Code)> stalls = new(StringComparer.Ordinal);

    // Also run on the host's periodic tick (#10727 review), so a target refused once and then left silent still alarms.
    internal void CheckStalls()
    {
        var now = time.GetUtcNow();
        foreach (var (target, stall) in stalls) { Alarm(target, stall, now); }
    }

    void Alarm(string target, (DateTimeOffset Since, bool Alarmed, string Code) stall, DateTimeOffset now)
    {
        if (stall.Alarmed || now - stall.Since < StallAlarmAfter || !stalls.TryUpdate(target, stall with { Alarmed = true }, stall)) { return; }
        log($"inbox stall alarm: {target} has refused mail ({stall.Code}) for {(int)(now - stall.Since).TotalMinutes} min; nothing was taken, so senders must resend once it clears");
    }

    void WatchStall(string target, LiteDelivery outcome)
    {
        var now = time.GetUtcNow();
        if (outcome is { Outcome: LiteKind.Refused, Code: { } code } && IsInboxBusy(code)) { Alarm(target, stalls.GetOrAdd(target, (now, false, code)), now); }
        else if (outcome.Outcome is LiteKind.Delivered or LiteKind.Queued && stalls.TryRemove(target, out var ended) && ended.Alarmed)
        {
            log($"inbox stall cleared: {target} took mail again after {(int)(now - ended.Since).TotalMinutes} min");
        }
    }

    // A receipt probe: the lane's durable history (journal or mailbox row) for this sender's request to this target. Never initializes a
    // lane, never offers; a request the lane does not hold for this sender is null (unknown), and a refusal or drop is not said here.
    LiteDelivery? ILiteReceiptRecord.Recorded(VerifiedEnvelope envelope)
    {
        var body = envelope.Body;
        if ((Lane ?? Composition?.Built) is not { } lane || !Guid.TryParseExact(body.Request, "D", out var request)) { return null; }
        var target = body.Target.Session ?? "";
        // #7468: a relay-routed send (X2b) is held under its relay principal agent:<host>/<session>, not the direct one, so an agent's
        // probe asks under both; the envelope verified for this probe names the same host and session either way.
        string[] senders = body.Principal.Kind == "script" ? [body.Principal.SenderId]
            : [$"{body.Principal.Machine}/{body.Principal.SenderId}", $"agent:{body.Principal.Machine}/{body.Principal.Session}"];
        foreach (var id in senders)
        {
            var sender = new DeliverySender(id);
            var bound = lane.BoundTarget(request, sender);
            var at = bound is not null && (bound == target || NamesNode(bound, target)) ? bound : target;
            var status = lane.Query(request, at, sender);
            // A relay-held body carries the digest its relay envelope verified with, so the sender can match it after a lost relay ack.
            if (status.State is not (DeliveryOfferState.Refused or DeliveryOfferState.Dropped))
            { return FromLane(status) with { DataSha256 = Composition?.RelayDigests.Find(request, id, at) }; }
        }
        return null;
    }

    // A lane binding is history: it still answers for the node id it was addressed by.
    static bool NamesNode(string bound, string target) => SessionNodeId.For(bound) == target;

    // #10732 (B2): a replay re-drives the inbox, so its refusal starts the stall watch (a held one has no outcome). Its Queued may be the
    // inbox's dedup of an old admission, no proof it admits now, so only a fresh send clears a stall.
    Task<LiteDelivery> ILiteReplayQuery.QueryAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => ((ILiteReplayQuery)this).QueryAsync(envelope, text, [], ct);

    async Task<LiteDelivery> ILiteReplayQuery.QueryAsync(VerifiedEnvelope envelope, string text, IReadOnlyList<LiteFile> files, CancellationToken ct, bool held)
    {
        var outcome = await DecideAsync(envelope, text, files, envelope.Body.Target.Session ?? "", ct, query: true, held: held);
        if (outcome.Outcome is LiteKind.Refused) { WatchStall(Clean(envelope.Body.Target.Session ?? ""), outcome); }
        return outcome;
    }

    async Task<LiteDelivery> DecideAsync(VerifiedEnvelope envelope, string text, IReadOnlyList<LiteFile> files, string target, CancellationToken ct, bool query = false, object? token = null, bool held = false)
    {
        ct.ThrowIfCancellationRequested();
        var body = envelope.Body;
        // Unset (production today), nothing here is read and every path below is unchanged. Set, ownership is authoritative: a session the
        // gate names never falls to a typed path, whether discovery lists it now or the sender used its node id.
        var inboxTarget = InputOwnership is { } owners && InboxReply is not null
            ? owners.InboxOwns(target) ? target : FromNodeId(target) is { } named && owners.InboxOwns(named) ? named : null
            : null;
        if (query && inboxTarget is null && Lane is null && Composition?.Enabled() != true) { return Refused(LiteReceiver.Replay); }
        string safe;
        string? preview = null;
        if (string.IsNullOrEmpty(text) || text.Length > MaxChars || !body.BindsData(LiteAttachments.Bind(text, files)) || target.Length == 0 || !Guid.TryParseExact(body.Request, "D", out _)) { return Refused(LiteCodes.NotReplyTarget); }
        if (inboxTarget is not null) { return held ? new(false, InboxBusy + LiteReceiver.Replay) : await InboxAsync(envelope, text, files, target, inboxTarget, InputOwnership!, InboxReply!, ct); }
        // S3: files go to a typed session directly, as a person's attached reply does (OwnerReplyQueue): the lane journals text only, so
        // they never enter it. The replier claims them under the sender's principal, stages them and mentions each as @path.
        var direct = files.Count > 0;
        var id = target;
        Session? session = null;
        var byNode = false;
        var sawHold = false;
        void Resolve()
        {
            session = source.GetForDelivery(target);
            if (session is null && FromNodeId(target, out sawHold) is { } resolved) { id = resolved; byNode = true; session = source.GetForDelivery(id); }
        }
        if (Lane is null || direct) { Resolve(); }
        // A refused journal fails closed here, never to legacy typing.
        var lane = direct ? null : Lane;
        if (lane is null && !direct && Composition is { } composition && (session is null || SubmitGuard.Supports(session.Agent)))
        {
            var resolved = composition.Resolve();
            if (resolved.Status == LaneStatus.Stopped || resolved.Status == LaneStatus.Refused && !composition.Accepting)
            { return Refused(LiteCodes.LaneStopped, LiteRefusalCause.Lane); }
            if (resolved.Status == LaneStatus.Refused) { return Refused(LiteCodes.Busy, LiteRefusalCause.Journal); }
            lane = resolved.Scheduler;
        }
        // A query is never a send: without a lane a replay is refused and nothing is typed.
        if (query && lane is null) { return Refused(LiteReceiver.Replay); }
        // Through the composition, an accepted offer raises Offered, which wakes the pump; the switches ride every later fence.
        var priority = new DeliveryPriorityRequest(envelope.RequestedPriority, envelope.PriorityReason, envelope.Topic);
        var receiver = Receiver;
        DeliveryOfferStatus Offer(Guid offered, string to, DeliverySender from, string text, Func<bool> current, Func<bool>? revoked = null, DeliveryQueueItem? durable = null, Func<string, bool>? fit = null, Func<bool>? trust = null) =>
            Lane is null && Composition is { } host ? host.Offer(offered, to, from, text, current, revoked, priority, receiver, preview: preview, durable: durable, dispatch: Dispatch, verifiedPrincipal: body.Principal, composerFit: fit, trust: trust) :
                lane!.Offer(offered, to, from, text, current, revoked, priority, receiver, preview: preview, durable: durable, dispatch: Dispatch, verifiedPrincipal: body.Principal, composerFit: fit, trust: trust);
        Task<ReplyResult> Dispatch(ReplyRequest request, CancellationToken cancellation) => ReplyAsAgentAsync(request, envelope, cancellation);
        try
        {
            safe = Escape(lane is null ? text : DeliveryEnvelope.NormalizeBody(text));
            if (lane is not null)
            {
                var newline = text.IndexOfAny(['\r', '\n']);
                preview = Escape(DeliveryEnvelope.NormalizeBody(newline < 0 ? text : text[..newline])).Replace("\uFF20", "(at)", StringComparison.Ordinal);
            }
        }
        catch (ArgumentException) { return Refused(LiteCodes.NotReplyTarget); } // not valid Unicode
        var sender = new DeliverySender(body.Principal.Kind == "script" ? body.Principal.SenderId :
            $"{body.Principal.Machine}/{body.Principal.SenderId}");
        var request = Guid.Parse(body.Request);
        // The notice is kept by request id alone, so only a dropped or unconfirmed answer takes it: a refused reuse of the id learns nothing.
        LiteDelivery Told(DeliveryOfferStatus status, string? doorbell)
        {
            if (status.State is DeliveryOfferState.Refused or DeliveryOfferState.Dropped)
            { LiteRefusals.Log(log, target, body.Request, LiteRefusalCause.Lane); }
            // Audit item 6: a host-wide stop outranks the lane's own reason. Read after Query: its stop lock never nests in the lane's.
            if (status.Overdue && Composition?.DeliveryStopped is { } stop) { status = status with { Deferral = new("lane-stopped", stop.Since) }; }
            // Told answers only Offer outcomes except a refused query: any state but refused or dropped took this body against the journal.
            var told = FromLane(status) with { LaneBody = status.State is not (DeliveryOfferState.Refused or DeliveryOfferState.Dropped), Doorbell = doorbell };
            return status.State is DeliveryOfferState.Dropped or DeliveryOfferState.Unconfirmed && Notices?.Describe(request) is { } notice
                ? told with { Code = notice } : told;
        }
        // Journal NFKC must not restore an escaped attachment token.
        var laneBody = safe.Replace("\uFF20", "(at)", StringComparison.Ordinal);
        // The text was signed for one account, and a local send checks it only before this await (#3595): an account
        // switch (or no account) while the composer is read or the typing slot is awaited types nothing, here and at both replier fences.
        bool Signed() => account is null || account() == body.Account;
        if (!Signed()) { return Refused(LiteReceiver.NotSameAccount); }
        // A request the lane already holds stays text: it never becomes an attachment send typed beside it, nor after a restart or with the
        // lane off, while its journal still names it (Saved fails closed).
        if (direct && ((Lane ?? Composition?.Built)?.BoundTarget(request, sender) is not null || Composition?.Saved(request) == true))
        { return Refused(LiteAttachments.Unsupported); }
        // #8437: held from here, the lane's Current refuses this request; bound since the check above, the direct send yields to it.
        bool LaneHolds() => (Lane ?? Composition?.Built)?.BoundTarget(request, sender) is not null;
        if (direct && (token is null || !ClaimDirect(request, token))) { return Refused(LiteCodes.Busy); }
        if (direct && LaneHolds()) { return Refused(LiteAttachments.Unsupported); }
        if (lane is { } history)
        {
            // A known UUID's authenticated target is history, not renewed node routing.
            if (history.BoundTarget(request, sender) is { } bound && NamesNode(bound, target)) { id = bound; }
            var prior = history.Query(request, id, sender);
            // A false fence forbids new admission while Offer verifies the existing body's HMAC.
            if (prior.State != DeliveryOfferState.Refused) { return Told(Offer(request, id, sender, laneBody, () => false), RoutedDoorbellOf(request, sender)); }
            if (query) { return Told(prior, RoutedDoorbellOf(request, sender)); }
            if (Composition?.Accepting == false) { return Refused(LiteCodes.LaneStopped, LiteRefusalCause.Lane); }
        }
        if (lane is not null) { Resolve(); }
        // Ownership is rechecked on the final resolution, which may differ from the first (discovery moved, or a lane binding named it):
        // a session the gate names inbox-owned never reaches a screen read or the typed path. Busy: the sender retries and is routed then.
        bool InboxNow() => InputOwnership is { } gateNow && InboxReply is not null && gateNow.InboxOwns(id);
        if (InboxNow()) { return Refused(LiteCodes.Busy); }
        if (session is null) { return Refused(UnresolvedCode(target, sawHold)); }
        // Codex takes text only through the lane, and images only: no direct send with files.
        if (direct && session.Agent == AgentKind.Codex) { return Refused(LiteAttachments.Unsupported); }
        // #7670 review P1: Copilot's handoff does not take @path mentions, so its files go unfenced; a strict (ask) Copilot target is
        // promised the guarded handoff (host-replies.md), so it refuses files rather than risk sending a draft typed partway.
        if (direct && session.Agent == AgentKind.Copilot && EmptyOnly(id)) { return Refused(LiteAttachments.Unsupported); }
        if (priority.Priority == "urgent" && (lane is null || !SubmitGuard.Supports(session.Agent)))
        { return Refused("urgent-unavailable"); }
        var stillAllowed = targetFence?.Invoke(id);
        var allowed = await AllowedAsync(envelope, id);
        if (lane is not null && Composition?.Accepting == false) { return Refused(LiteCodes.LaneStopped, LiteRefusalCause.Lane); }
        if (!allowed) { return Refused(LiteCodes.NotReplyTarget); }
        if (InboxNow()) { return Refused(LiteCodes.Busy); } // ownership moved to the inbox during the permission await
        // claudeBusyQueue (#3828): a working Claude is typed once and Claude Code queues it. Read once per send; a pending question still refuses.
        var busyQueue = lane is null && !direct && session.Agent == AgentKind.Claude && BusyQueueOn();
        if (!SubmitGuard.Supports(session.Agent) || session.ProcessId is not { } pid ||
            lane is null && session.Agent == AgentKind.Codex)
        { return Refused(LiteCodes.NotReplyTarget); }
        if (lane is not null)
        {
            if (FramedBytes(body.Principal, body.Request, laneBody) > Limits.ReplyText)
            { return Refused(LiteCodes.NotReplyTarget); }
            if (stillAllowed is null) { return Refused(LiteCodes.NotReplyTarget); }
            // #8437: refused before Offer, which would bind the request even as its Current() fails. #8710: marked first, so a direct
            // send that claims the request during the composer read below sees this one and yields before typing.
            if (!ClaimLane(request)) { return Refused(LiteCodes.Busy); }
            try
            {
            if (session.Question is not null || session.Status is not (SessionStatus.Idle or SessionStatus.Working))
            { return Refused(LiteCodes.Busy, session.Question is not null ? LiteRefusalCause.Question : LiteRefusalCause.State); }
            var incarnation = source.ProcessOf(id) is { Id: > 0, StartedAt: not null } captured && captured.Id == pid ? captured : null;
            bool Revoked() => account?.Invoke() is { Length: > 0 } signedIn && signedIn != body.Account ||
                incarnation is not null && source.ProcessOf(id) is { Id: > 0, StartedAt: not null } live && live != incarnation;
            bool Current() => Signed() && stillAllowed() && (!byNode || FromNodeId(target) == id) && !InboxNow() && !directs.ContainsKey(request) &&
                source.GetForDelivery(id) is { Question: null } live && live.Agent == session.Agent && live.ProcessId == pid &&
                (incarnation is null || source.ProcessOf(id) == incarnation) &&
                live.Status is SessionStatus.Idle or SessionStatus.Working;
            var durable = incarnation is null ? null : new DeliveryQueueItem(request, id, target, sender, laneBody,
                body.Account, incarnation, time.GetUtcNow());
            // #5876: the first answer is all this sender hears, so every new offer reads the composer now; a cached size missed cold targets
            // and shrunk windows. A readable too-small box refuses (tooLargeToVerify) at Offer; an unreadable one (null) never does. Offer rechecks every fence after this await.
            // Owner P0, messages never time out: mail the mailbox files skips the read (Offer never sizes filed mail). It waited on the
            // injector's One behind typing and screen reads, gate allowed to queued up to 21 s (Dec 14), past the sender's ack timeout.
            var fit = lane.Files(durable, sender, priority) ? null : await ComposerFitAsync(pid, ct);
            // #8824 Q17: no launch capture; recovery judges the target anew
            var offered = Offer(request, id, sender, laneBody, Current, Revoked, durable, fit, () => Signed() && (!byNode || FromNodeId(target) == id));
            var bell = DoorbellOff(id);
            if (offered.State is not (DeliveryOfferState.Refused or DeliveryOfferState.Dropped)) { RoutedDoorbell(request, sender, bell); }
            return Told(offered, bell);
            }
            finally { Laning(request, -1); }
        }
        if (!Ready(session, busyQueue)) { return Refused(LiteCodes.Busy, session.Question is not null ? LiteRefusalCause.Question : LiteRefusalCause.State); }
        var strict = EmptyOnly(id);
        // #7670 review: files to Claude go through the fenced handoff (its per-chunk read-back, screen checks and separately verified Enter,
        // around the text and its @path mentions alike), so its box must be positively empty, as a strict target's is.
        var claudeFiles = direct && session.Agent == AgentKind.Claude;
        var emptyBox = busyQueue || strict || claudeFiles;
        var composer = await ComposerAsync(session, pid, busyQueue, emptyBox, ct);
        if (composer.Idle != true || composer.Empty != true)
        {
            // A proven-empty busy screen is not a dirty composer; unknown/occupied idle targets still forbid HA fallback.
            return Refused(composer is { Idle: false, Empty: true } || session is { Agent: AgentKind.Copilot, Status: SessionStatus.Working } ? LiteCodes.Busy : LiteCodes.ComposerNotEmpty,
                composer.Idle == false ? LiteRefusalCause.State : composer.Empty == false ? LiteRefusalCause.Composer : LiteRefusalCause.Other);
        }
        // Check before handing off; RequireIdle also rechecks once the replier holds the typing slot.
        // A node id is resolved again: a sibling or a hold that appeared while the composer was read
        // makes it ambiguous now, whatever it named a moment ago.
        if (source.GetForDelivery(id) is not { } now || now.ProcessId != pid || (byNode && FromNodeId(target) != id)) { return Refused(byNode && source.Held is not null ? LiteCodes.SessionResolutionIncomplete : LiteCodes.NoSuchSession); }
        if (!Ready(now, busyQueue)) { return Refused(LiteCodes.Busy, now.Question is not null ? LiteRefusalCause.Question : LiteRefusalCause.State); }
        var handoff = (!direct || claudeFiles) && session.Agent is AgentKind.Claude or AgentKind.Copilot && emptyBox && (!busyQueue || strict);
        if (handoff) { safe = Escape(DeliveryEnvelope.NormalizeBody(text)); if (safe.Length == 0) { return Refused(LiteCodes.NotReplyTarget); } }
        // Busy-Claude queue (#3856): one relay message per session at a time. A held slot or a full store refuses before any key, with its own code
        // (never busy, which would allow the one HA fallback and so bypass the cap).
        var store = busyQueue ? BusyStore : null;
        var peer = Principal(body.Principal);
        // #6061 item 4: a throw after this send claims the slot and before any key goes frees it at once, not after the 150 s record window.
        // Every other exit has already settled, held or released the record, so only one still in flight with no key is touched.
        using var unclaim = new Unclaim(store, body.Request, peer);
        if (store is not null)
        {
            var begin = store.TryBegin(body.Request, peer, id);
            unclaim.Claimed = begin == BusyQueueStore.Begin.Started;
            var process = source.ProcessOf(id)?.StartedAt;
            var transcript = source.Files(id)?.Transcript;
            // A held slot is freed when Claude restarted since (its queue is gone, D2b-2c) or took the prompt after the report (D2b-2b1, #3856).
            if (begin == BusyQueueStore.Begin.Held && (LateTaken(store, id) || Restarted(store, store.Holder(id), process))) { begin = store.TryBegin(body.Request, peer, id); }
            switch (begin)
            {
                case BusyQueueStore.Begin.Held: return Refused(LiteCodes.QueueHeld);
                case BusyQueueStore.Begin.Full: return Refused(LiteCodes.StatusFull);
            }
            unclaim.Claimed = true;
            // The store forgets a host restart; the transcript does not (D2b-2c): a relay prompt enqueued since this Claude process started and not
            // taken still holds the slot. With no known process start, rows count from the last hour.
            if (begin == BusyQueueStore.Begin.Started && transcript is not null && ClaudeQueue.Unconsumed(transcript, process ?? time.GetUtcNow() - TimeSpan.FromHours(1)))
            {
                store.Release(body.Request, peer);
                return Refused(LiteCodes.QueueHeld);
            }
            store.Track(body.Request, transcript, transcript is null ? 0 : ClaudeQueue.Mark(transcript), peer, process);
        }
        // The slot is taken before the rate token is spent, so a held or full refusal never burns the window and so never turns into busy (receipt 7110190967 P1-1).
        if (!WithinRate(id)) { store?.Release(body.Request, peer); return Refused(LiteCodes.Busy, LiteRefusalCause.TargetCap); }
        // The doorbell reason is read as the message is routed to typing, not once the keys have gone (#8562 review).
        var doorbell = DoorbellOff(id);
        // ReplyService runs StillCurrent again after waiting for the shared typing slot and once more
        // just before the injector starts. The host rechecks kill, remote, current grant, process generation and account at both fences.
        var keysWent = false;
        var reply = new ReplyRequest { Id = id, Request = body.Request, Text = safe, RequireIdle = !busyQueue, RequireEmptyBox = emptyBox, RequireSoftWrap = handoff,
            HandoffText = handoff ? () => safe : null,
            Attachments = direct ? [.. files.Select(f => new AttachmentRef { Id = f.Id, Signed = new(f.Name, f.Size, f.Sha256) })] : null,
            StillCurrent = direct || handoff || byNode || stillAllowed is not null || account is not null || InputOwnership is not null && InboxReply is not null
                ? () => Signed() && (!byNode || FromNodeId(target) == id) && (stillAllowed?.Invoke() ?? true) && !InboxNow() && !(direct && LaneHolds()) : null,
            KeysGoing = () =>
            {
                // After arming: a failure above leaves keysWent false, so an exception that follows frees the slot instead of wedging it.
                keysWent = true;
                store?.KeysWent(body.Request, peer);
            } };
        // The status record follows what the replier says: queued and unconfirmed stay held (Claude may still take the prompt); a delivered
        // send frees the slot; a result the replier marks NoKeysSent (it proves no key went: refused before typing, a stop or departure, a foreign request, an injector\r\n        // fence or an exception before any key) frees it and leaves no record; any other result that may have typed stays held. KeysGoing alone proves nothing, since it\r\n        // runs before the injector's own fence; only a thrown exception with no result falls back to it.
        void Record(ReplyResult? r)
        {
            if (store is null) { return; }
            switch (r)
            {
                case { Outcome: AnswerOutcome.Delivered, Stage: ReplyStage.Queued }: Hold(BusyQueueStore.Queued, null); break;
                case { Outcome: AnswerOutcome.Delivered }: store.Settle(body.Request, BusyQueueStore.Delivered, null, false, peer); break;
                case { Outcome: AnswerOutcome.Unconfirmed }: Hold(BusyQueueStore.Unconfirmed, "noRow"); break;
                default:
                    // KeysGoing runs before the injector's own fence, so it proves nothing by itself: a result carries the replier's word (NoKeysSent frees the slot);
                    // only a thrown exception, with no result, falls back to whether KeysGoing ran.
                    var mayHaveBeenSent = r is null ? keysWent : r.KeyDisposition != ReplyKeyDisposition.NoKeysSent;
                    if (mayHaveBeenSent) { Hold(BusyQueueStore.Unconfirmed, "noRow"); } else { store.Release(body.Request, peer); }
                    break;
            }
            // Queued and unconfirmed sends stay held: watch for the prompt Claude takes, up to the 120 s watch (D2b-2b2).
            if (store.Get(body.Request, peer) is { Held: true }) { _ = Watcher?.Start(body.Request, peer); }
            void Hold(string state, string? reason) =>
                store.SettleIf(body.Request, record => record.State != BusyQueueStore.Delivered && (record.Held || record.State == BusyQueueStore.InFlight),
                    state, reason, held: true, principal: peer);
        }
        var tooLarge = false;
        var result = await ReplyAsAgentAsync(reply, envelope, ct, store, Record, resume: handoff,
            tooLarge: handoff && session.Agent == AgentKind.Copilot ? () => tooLarge = true : null);
        if (tooLarge && result.KeyDisposition == ReplyKeyDisposition.NoKeysSent) { return Refused("tooLargeToVerify"); }
        var delivery = result.Outcome switch
        {
            // With the flag on, a reply only the agent's own queue holds is accepted, not delivered: acked queued, and the arm stays for the prompt it will record.
            // Only a send the store still holds queued (or has since seen delivered) acks queued. A restart settlement that marked it unconfirmed (its queue is
            // gone) stands, and so does one a later send's prune already removed: the late result acks unconfirmed (#6061 item 2).
            AnswerOutcome.Delivered when busyQueue && result.Stage == ReplyStage.Queued => store?.Get(body.Request, peer) is { State: BusyQueueStore.Queued or BusyQueueStore.Delivered }
                ? new LiteDelivery(false, null) { Outcome = LiteKind.Queued } : new LiteDelivery(false, null) { Outcome = LiteKind.Unconfirmed },
            AnswerOutcome.Delivered => new LiteDelivery(true, null),
            // Keys went but nothing was recorded: the sender is told unconfirmed (never delivered, never resent; docs/message-delivery.md, #3856).
            AnswerOutcome.Unconfirmed => new LiteDelivery(false, null) { Outcome = LiteKind.Unconfirmed },
            AnswerOutcome.Busy => Refused(LiteCodes.Busy, result.Refusal == ReplyRefusal.Asking ? LiteRefusalCause.Question : LiteRefusalCause.State),
            // A file the replier could not claim, stage or mention (#8437: its typed flag, never its words): refused before any key, and its copy stays for a retry.
            AnswerOutcome.Refused when direct && result.AttachmentFailed => Refused($"{LiteAttachments.Failed}: {result.Reason}"),
            AnswerOutcome.Stale => Refused(Signed() ? (byNode && source.Held is not null ? LiteCodes.SessionResolutionIncomplete : LiteCodes.NoSuchSession) : LiteReceiver.NotSameAccount),
            _ => Refused(result.Refusal switch { ReplyRefusal.Asking or ReplyRefusal.Busy => LiteCodes.Busy, ReplyRefusal.ComposerUnverified or ReplyRefusal.Occupied => LiteCodes.ComposerNotEmpty, _ => LiteCodes.NotReplyTarget },
                result.Refusal == ReplyRefusal.Asking ? LiteRefusalCause.Question : null),
        };
        // The wire code stays a refusal, but one the replier does not prove NoKeysSent may have typed, so its receipt must never say refused (#3891).
        return (delivery is { Typed: false, Outcome: null } && result.KeyDisposition != ReplyKeyDisposition.NoKeysSent ? delivery with { MayHaveTyped = true } : delivery) with { Doorbell = doorbell };

        LiteDelivery Refused(string code, LiteRefusalCause? cause = null)
        {
            LiteRefusals.Log(log, target, body.Request, cause ?? LiteRefusals.Cause(code));
            return new(false, code);
        }
    }

    // Both paths use the same presentation and host-only, exact-prompt attribution. A prefix is
    // never identity; pending offers leave no arm. Only a held busy-Claude send keeps its arm through uncertainty.
    internal async Task<ReplyResult> ReplyAsAgentAsync(ReplyRequest request, VerifiedEnvelope envelope, CancellationToken ct,
        BusyQueueStore? store = null, Action<ReplyResult?>? record = null, bool resume = false, Action? tooLarge = null)
    {
        var from = envelope.Body.Principal;
        var peer = Principal(from);
        var sent = envelope.SentAt ?? envelope.Body.IssuedAt;
        long? staleSent = IsStale(peer, request.Id, sent) ? sent : null;
        var framed = Frame(from, envelope.Body.Request, request.Text!, staleSent, envelope.SentAtIgnored);
        var driver = Drivers?.For(request.Id);
        DriverArm? armed = null;
        var handoff = request.HandoffText;
        var attributed = request with
        {
            Text = framed,
            LimitHandoff = request.LimitHandoff ?? (tooLarge is null ? null
                : fits => { var fit = fits?.Invoke(InjectableText.Collapse(framed)) != false; if (!fit) { tooLarge(); } return fit; }),
            HandoffText = handoff is null ? null : () =>
            {
                framed = Frame(from, envelope.Body.Request, handoff(), staleSent, envelope.SentAtIgnored, request.HandoffSummary?.Invoke());
                return framed;
            },
            KeysGoing = () =>
            {
                if (driver is not null)
                {
                    var (saved, generation) = driver.ArmAgent(time.GetUtcNow(), Limits.KeepStart(peer, Limits.DriverPrincipal), framed, SenderLabel(from));
                    armed = new DriverArm(saved, generation);
                }
                request.KeysGoing?.Invoke();
            },
        };
        ReplyResult result;
        // The verified sender owns its remembered outcome: another sender reusing the request ID is never told it (#5839 review).
        try
        {
            result = await replier.ReplyAsync(attributed, peer, ct);
            // Without a lane, try the handoff's one fenced recovery Enter; only a recorded prompt proves delivery. A whole paste whose Enter
            // was withheld gets that Enter only once the same box shows on two looks a settle window apart (#7261), so this caller makes the
            // second look itself. Two looks at most: one recovery Enter, never the absorbed clear, whose message no lane would offer again.
            if (resume && result is { Outcome: AnswerOutcome.Unconfirmed, ResumeHandoff: { } again })
            {
                var seen = await again();
                if (seen == ReplyResult.ResumeSettling)
                {
                    await Task.Delay(ReplyService.SettleTime + SettleMargin, time, ct);
                    seen = await again();
                }
                if (seen == ReplyResult.ResumeDelivered)
                { result = result with { Outcome = AnswerOutcome.Delivered, Stage = ReplyStage.Recorded, ResumeHandoff = null }; }
            }
        }
        catch
        {
            record?.Invoke(null);
            if (!KeepHeldArm()) { Unarm(); }
            throw;
        }
        record?.Invoke(result);
        var held = KeepHeldArm();
        if (result.Outcome != AnswerOutcome.Delivered && !held) { Unarm(); }
        else if (result.Outcome == AnswerOutcome.Delivered) { Delivered(peer, request.Id, sent); }
        return result;

        bool KeepHeldArm()
        {
            var state = store?.Get(envelope.Body.Request, peer);
            if (state?.State == BusyQueueStore.Delivered) { return true; }
            if (state is not { Held: true }) { return false; }
            if (driver is not null && armed is { } arm)
            { _ = ArmKeeper?.Start(envelope.Body.Request, () => driver.KeepArm(time.GetUtcNow(), arm.Generation), principal: peer); }
            return true;
        }
        void Unarm() { if (driver is not null && armed is { } arm) { driver.Restore(arm.Before, arm.Generation); } }
    }

    // r-l staging: mail to an inbox-owned session is one inbox append. It never enters the typed lane, its mailbox doorbell or a screen read,
    // and a stopped typed lane does not block it. Ownership decides, not whether discovery lists the session now. A node id is followed to
    // its session, rechecked after the permission await, and refused if this host's lane already bound the request elsewhere. The body stays
    // exactly as signed (inbox-contract §2: never normalized): the host's provenance header goes before it, never into it. A replay query
    // re-drives the same request key: inbox admission is idempotent and recognizes a retry by everything its sender set. The account, the
    // launch-captured target fence and ownership are rechecked after the permission await, with nothing awaited before the inbox takes it.
    async Task<LiteDelivery> InboxAsync(VerifiedEnvelope envelope, string text, IReadOnlyList<LiteFile> files, string target, string id, IInputOwnership owners,
        Func<ReplyRequest, string?, CancellationToken, Task<ReplyResult>> inbox, CancellationToken ct)
    {
        var body = envelope.Body;
        LiteDelivery Refused(string code) { LiteRefusals.Log(log, id, body.Request, LiteRefusals.Cause(code)); return new(false, code); }
        bool Signed() => account is null || account() == body.Account;
        bool Addressed() => id == target || FromNodeId(target) == id;
        if (!Signed()) { return Refused(LiteReceiver.NotSameAccount); }
        var sender = new DeliverySender(body.Principal.Kind == "script" ? body.Principal.SenderId : $"{body.Principal.Machine}/{body.Principal.SenderId}");
        if (id != target && (Lane ?? Composition?.Built)?.BoundTarget(Guid.Parse(body.Request), sender) is { } bound && bound != id) { return Refused(LiteCodes.NotReplyTarget); }
        var stillAllowed = targetFence?.Invoke(id);
        if (!await AllowedAsync(envelope, id)) { return Refused(LiteCodes.NotReplyTarget); }
        if (!Signed()) { return Refused(LiteReceiver.NotSameAccount); }
        if (targetFence is not null && stillAllowed?.Invoke() != true || !owners.InboxOwns(id) || !Addressed())
        { return Refused(LiteCodes.NotReplyTarget); }
        // Contract §2: an agent's urgent is decided as the typed lane decides it (Offer), before the append; a retry gets the first decision.
        var urgent = false;
        string? demoted = null;
        if (envelope.RequestedPriority == "urgent")
        {
            if ((Lane ?? (Composition?.Resolve() is { Status: LaneStatus.Ready, Scheduler: { } ready } ? ready : null)) is not { } lane)
            { return Refused("urgent-unavailable"); }
            PriorityDecision decision;
            try { decision = lane.DecideInboxPriority(Guid.Parse(body.Request), id, sender, text, new(envelope.RequestedPriority, envelope.PriorityReason, envelope.Topic), Receiver); }
            catch (InvalidOperationException) { return Refused(LiteCodes.Busy); }
            if (!decision.Accepted) { return Refused("priorityRefused"); }
            urgent = decision.Priority == "urgent";
            if (!urgent && decision.Reason is { } why) { demoted = $"Priority demoted to normal: {why}."; }
        }
        // Files go by reference: the inbox claims them from the store under the sender's principal, as it claims an owner's uploads.
        var mail = new ReplyRequest { Id = id, Request = body.Request, Text = Frame(body.Principal, body.Request, text), Sender = sender, Urgent = urgent,
            Attachments = files.Count == 0 ? null : [.. files.Select(f => new AttachmentRef { Id = f.Id, Signed = new(f.Name, f.Size, f.Sha256) })] };
        // When the keeper delivers it, the prompt is this agent's (no keys go, so no arm can watch for it). Expected before custody: the inbox
        // wakes the keeper before it answers, so the prompt can show before the inbox call returns. Withdrawn if the inbox takes no custody
        // (unconfirmed is the keeper already taking it), and only by the call that added it: a retry's refusal leaves the first's custody.
        var driver = Drivers?.For(id);
        var added = driver?.ExpectAgentPrompt(time.GetUtcNow(), mail.Request, mail.Text, Limits.KeepStart(Principal(body.Principal), Limits.DriverPrincipal), SenderLabel(body.Principal));
        ReplyResult result;
        try { result = await inbox(mail, Principal(body.Principal), ct); }
        catch { if (added == true) { driver!.WithdrawAgentPrompt(mail.Request); } throw; }
        if (added == true && result.Outcome is not (AnswerOutcome.Queued or AnswerOutcome.Delivered or AnswerOutcome.Unconfirmed))
        { driver!.WithdrawAgentPrompt(mail.Request); }
        // #8104 review: a demotion reports why, as the typed lane's does (beside, never instead of, the inbox's own reason), once the inbox took it.
        var delivery = FromInbox(result);
        return demoted is null || delivery.Outcome is not (LiteKind.Delivered or LiteKind.Queued or LiteKind.Unconfirmed) ? delivery
            : delivery with { Code = delivery.Code is { Length: > 0 } code ? $"{demoted} {code}" : demoted };
    }

    // An inbox that is busy refused admission and took nothing (no row, no keys), so its code says so and a sender may vouch nothingSent and
    // retry it (#10507): its reasons are the store's own and vary. #10725 (Dec 30, 2026): it was answered pending, which senders read as
    // queued (exit 6, never resend), and mail to a backpressured inbox was lost for hours. An older receiver still answers it pending.
    internal const string InboxBusy = "inbox-busy: ";
    internal static bool IsInboxBusy(string? code) => code is not null && code.StartsWith(InboxBusy, StringComparison.Ordinal);
    internal static bool NothingTaken(LiteOutcome sent) => sent.Kind is LiteKind.Refused or LiteKind.Pending && IsInboxBusy(sent.Code);

    // An inbox outcome as the sender hears it: custody is queued (durable), and only the runtime taking it is delivered; busy took nothing,
    // except an append that failed part way or a store unavailable, whose custody is unknown: unconfirmed, never inbox-busy (#10727 review).
    internal static LiteDelivery FromInbox(ReplyResult result) => new(result.Outcome == AnswerOutcome.Delivered,
        result.Outcome == AnswerOutcome.Delivered ? null : result.Outcome == AnswerOutcome.Busy && !Unknown(result) ? InboxBusy + result.Reason : result.Reason)
    {
        Outcome = result.Outcome switch
        {
            AnswerOutcome.Delivered => LiteKind.Delivered,
            AnswerOutcome.Queued => LiteKind.Queued,
            AnswerOutcome.Unconfirmed => LiteKind.Unconfirmed,
            AnswerOutcome.Busy when Unknown(result) => LiteKind.Unconfirmed,
            _ => LiteKind.Refused,
        },
        Durable = result.Outcome == AnswerOutcome.Queued,
    };
    // Eng R8: inbox:unavailable is not known to come before custody either (an older host's catch-all said it), so neither is vouched.
    static bool Unknown(ReplyResult result) => result is { Outcome: AnswerOutcome.Busy, Reason: HostInboxDelivery.AppendUnknown or HostInboxDelivery.Unavailable };

    internal static LiteDelivery FromLane(DeliveryOfferStatus status) => new(status.State == DeliveryOfferState.Delivered, status.Code ?? (status.Deferral is { } why
        ? $"{status.Reason?.TrimEnd('.')}; deferred: {why.Reason} since {why.Since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)}"
        : status.Reason))
    {
        Outcome = status.State switch
        {
            DeliveryOfferState.Pending => LiteKind.Pending,
            DeliveryOfferState.Queued => LiteKind.Queued,
            DeliveryOfferState.Unconfirmed => LiteKind.Unconfirmed,
            DeliveryOfferState.Delivered => LiteKind.Delivered,
            _ => LiteKind.Refused,
        },
        At = status.State == DeliveryOfferState.Delivered ? status.At?.ToUniversalTime() : null,
        Durable = status.State == DeliveryOfferState.Queued,
    };

    // Any gate allowing is enough; one that throws allows nothing. #9135: a refusal a later gate overrides (restrictions off) is logged once
    // per target, gate and reason, not on every send (one VM logged 232); refused by every gate, each refusal is logged.
    readonly HashSet<string> overridden = [];
    async Task<bool> AllowedAsync(VerifiedEnvelope envelope, string target)
    {
        List<(string Line, string Once)>? refused = null;
        foreach (var gate in gates)
        {
            var line = $"lite deliver: to {Clean(target)} request {Clean(envelope.Body.Request)} gate {gate.GetType().Name}: ";
            try
            {
                var decision = await gate.CheckAsync(envelope, target);
                var reason = decision.Reason is { } r ? ": " + Clean(r) : "";
                if (decision.Allowed)
                {
                    foreach (var (refusal, once) in refused ?? [])
                    {
                        bool first;
                        lock (overridden) { if (overridden.Count >= 4096) { overridden.Clear(); } first = overridden.Add(once); }
                        if (first) { log(refusal + " (overridden; logged once for this session)"); }
                    }
                    log(line + "allowed" + reason);
                    return true;
                }
                (refused ??= []).Add((line + "refused" + reason, $"{target}\n{gate.GetType().Name}\n{reason}"));
            }
            catch (Exception e) when (e is not OperationCanceledException) { (refused ??= []).Add((line + "failed: " + e.GetType().Name, $"{target}\n{gate.GetType().Name}\n{e.GetType().Name}")); }
        }
        foreach (var (line, _) in refused ?? []) { log(line); }
        return false;
    }

    // The roster and fleet.find publish only the lossy HA node id, so a fleet sender can name no
    // other target (#3399). Accept it only when exactly one live session maps to it: guessing
    // between several would type into a session the sender never chose. "Exactly one" is only
    // known while discovery is not held (ISessionSource.Held): a held pass may not list a second
    // live session with the same node id. So Held is read before the one materialised snapshot and
    // again after scanning it, as FleetPublisher does; either refuses. Exact ids never come here.
    // A node id that did not resolve while discovery is held may name a live session the pass did not list, so the
    // sender is told to retry, not that the session does not exist (#1396).
    string UnresolvedCode(string target, bool sawHold) =>
        IsNodeId(target) && (sawHold || source.Held is not null) ? LiteCodes.SessionResolutionIncomplete : LiteCodes.NoSuchSession;

    static bool IsNodeId(string target) =>
        target.Length == "agent_bridge_".Length + 16 && target.StartsWith("agent_bridge_", StringComparison.Ordinal)
        && !target.AsSpan("agent_bridge_".Length).ContainsAnyExcept("0123456789abcdef");

    static bool SameHold(DiscoveryHeld? a, DiscoveryHeld? b) =>
        a is null ? b is null : b is not null && string.Equals(a.Reason, b.Reason, StringComparison.Ordinal)
            && a.Agents.OrderBy(x => x).SequenceEqual(b.Agents.OrderBy(x => x));

    string? FromNodeId(string target) => FromNodeId(target, out _);

    // sawHold: discovery was held at either read, so a refusal is "retry", even if the hold has ended since.
    string? FromNodeId(string target, out bool sawHold) => FromNodeId(source, target, out sawHold);

    internal static string? FromNodeId(ISessionSource source, string target, out bool sawHold)
    {
        sawHold = false;
        const string prefix = "agent_bridge_";
        if (target.Length != prefix.Length + 16 || !target.StartsWith(prefix, StringComparison.Ordinal)
            || target.AsSpan(prefix.Length).ContainsAnyExcept("0123456789abcdef")) { return null; }
        // While discovery is held for some agents, a node id may still name a session of another agent (#3933 option b, owner
        // decision Nov 23): only when exactly one listed session has it, its agent is not held, and the hold is the same
        // before and after the scan. A held agent's unlisted session could share the id, so a held agent's never resolves.
        var before = source.Held;
        sawHold = before is not null;
        Session? found = null;
        foreach (var s in source.Snapshot())
        {
            if (!string.Equals(SessionNodeId.For(s.Id), target, StringComparison.Ordinal)) { continue; }
            if (found is not null && !string.Equals(found.Id, s.Id, StringComparison.Ordinal)) { return null; }
            found = s;
        }
        var after = source.Held;
        sawHold |= after is not null;
        if (!SameHold(before, after) || found is null) { return null; }
        return before is not null && before.Agents.Contains(found.Agent) ? null : found.Id;
    }

    // Claude restarted since a held send: its in-memory queue is gone (assumed, UNPROVEN until a real transcript proves it), so the old record is
    // unconfirmed with that reason and the slot frees. Only a strictly newer start counts: a snapshot cached before another admission tracked a newer process must not free that send.
    internal static bool Restarted(BusyQueueStore store, BusyQueueStore.Holding? held, DateTimeOffset? process)
    {
        if (held is null || held.ProcessStart is not { } was || process is not { } now || now <= was) { return false; }
        store.SettleIf(held.Request, r => r.State != BusyQueueStore.Delivered && (r.Held || r.State == BusyQueueStore.InFlight),
            BusyQueueStore.Unconfirmed, "claudeRestart", held: false, principal: held.Principal);
        return true;
    }
    // A relay prompt Claude took after its send was reported: the record becomes delivered and the slot frees. A held send whose transcript
    // is unknown, or whose prompt has not been taken, stays held.
    static bool LateTaken(BusyQueueStore store, string session)
    {
        var held = store.Holder(session);
        if (held?.Transcript is not { } path || !ClaudeQueue.Taken(path, held.Offset, held.Request)) { return false; }
        store.Settle(held.Request, BusyQueueStore.Delivered, null, held: false, principal: held.Principal);
        return true;
    }
    static bool Ready(Session s, bool busyQueue) => s.Question is null && (s.Status == SessionStatus.Idle ||
        busyQueue && s.Status == SessionStatus.Working || SubmitGuard.BackgroundWaitCandidate(s));

    sealed class Unclaim(BusyQueueStore? store, string request, string principal) : IDisposable
    {
        public bool Claimed;
        public void Dispose()
        {
            if (Claimed) { store?.ReleaseIf(request, r => r.State == BusyQueueStore.InFlight && !r.Held, principal); }
        }
    }

    bool BusyQueueOn()
    {
        try { return ClaudeBusyQueue?.Invoke() == true; }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    bool EmptyOnly(string id) { try { return EmptyComposerOnly?.Invoke(id) == true; } catch (Exception e) when (e is not OutOfMemoryException) { return true; } }

    bool WithinRate(string target) => (Lane?.TypingRate ?? Composition?.TypingRate ?? typingRate).Allows(target, spend: true);

    // Claude's box is found by its rules; it shows a suggested prompt in an empty box that a screen read
    // cannot tell from typed words, so it is held to what the replier checks: on screen, no command waiting.
    // Under a labeled top rule (#4791), as with strictClaude, it must be empty.
    async Task<(bool? Idle, bool? Empty)> ComposerAsync(Session session, int pid, bool busyQueue, bool strictClaude, CancellationToken ct)
    {
        try
        {
            var screen = await injector.ReadScreenAsync(pid, ct);
            if (screen.Rows is not { } rows) { return (null, null); }
            if (session.Agent == AgentKind.Claude)
            { return (Ready(session, busyQueue), ClaudeComposer.Find(rows, cursor: screen.Cursor) is { } box ? SubmitGuard.ComposerReady(session.Agent, box, strictClaude) : null); }
            var read = SubmitGuard.ReadCopilot(rows);
            return read.Readings(session);
        }
        catch (Exception e) when (e is not OperationCanceledException) { log($"lite screen read failed: {e.GetType().Name}"); return (null, null); }
    }

    // The readable composer fit as the lane's handoff sizes it (CopilotInputBoxReader.Fit); null when the box cannot be read now.
    async Task<Func<string, bool>?> ComposerFitAsync(int pid, CancellationToken ct)
    {
        try { return (await injector.ReadScreenAsync(pid, ct)).Rows is { } rows && SubmitGuard.ReadCopilot(rows).Box is { } box ? CopilotInputBoxReader.Fit(box) : null; }
        catch (Exception e) when (e is not OperationCanceledException) { log($"lite screen read failed: {e.GetType().Name}"); return null; }
    }

    // The arm this delivery made, to put back only while it is still the one waiting.
    readonly record struct DriverArm(SessionDriver.Saved Before, long Generation);

    // Both from the verified principal's own fields, one line, nothing hidden (Clean), and cut to the
    // protocol's byte limits where they are shown. The sender's title and the body are not read.
    static string Principal(AgentPrincipal from) =>
        from.Kind == "script" ? $"script:{Clean(from.Machine)}/{Clean(from.SenderId)}" : AgentPeer(from.Machine, from.Session);

    // The peer an agent's mail is from, as the inbox and the attachment store know it.
    internal static string AgentPeer(string? machine, string? session) => $"agent:{Clean(machine)}/{Clean(session)}";

    static string? SenderLabel(AgentPrincipal from) => Limits.KeepStart(
        from.Kind == "script" ? $"script {Clean(from.SenderId)}" : $"{Clean(from.Session)} on {Clean(from.Machine)}", Limits.UserMessageLabel);

    // The newest sent time typed to each session by each sender, in memory for this host run (a restart forgets it, which marks fewer
    // messages, never more). Equal times are not stale. Past the cap it starts again rather than grow.
    readonly Dictionary<(string Sender, string Session), long> newest = [];
    const int MaxNewest = 4096;

    bool IsStale(string sender, string session, long sent)
    {
        lock (newest) { return newest.TryGetValue((sender, session), out var seen) && sent < seen; }
    }

    void Delivered(string sender, string session, long sent)
    {
        lock (newest)
        {
            if (newest.Count >= MaxNewest && !newest.ContainsKey((sender, session))) { newest.Clear(); }
            newest[(sender, session)] = newest.TryGetValue((sender, session), out var seen) ? Math.Max(seen, sent) : sent;
        }
    }

    static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    // Admission and batching reserve both optional markers, even if the send only becomes stale while queued.
    internal static int FramedBytes(AgentPrincipal from, string request, string escaped) => Encoding.UTF8.GetByteCount(Framed(from, request, escaped));

    internal static string Framed(AgentPrincipal from, string request, string escaped) => Frame(from, request, escaped, staleSent: 0, sendTimeIgnored: true);

    // The provenance line: who sent it, from where, and that the user did not type it. A stale one also says when it was sent;
    // a backlog summary (#6158) says what else from whom waits, expired or was replaced.
    internal static string Frame(AgentPrincipal from, string request, string escaped, long? staleSent = null, bool sendTimeIgnored = false, string? summary = null)
    {
        var stale = staleSent is { } at
            ? $" · STALE: sent {TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(at), Pacific):HH:mm} PT, a newer message from this sender was delivered first" : "";
        if (sendTimeIgnored) { stale += " · send time not given"; }
        if (Clean(summary).Trim() is { Length: > 0 } backlog) { stale += " · " + backlog; }
        return from.Kind == "script"
            ? $"[{Brand} · from script {Clean(from.SenderId)} · request {Clean(request)}{stale} · not typed by your user] {escaped}"
            : $"[{Brand} · from an agent on {Clean(from.Machine)} · session {Clean(from.Session)} · request {Clean(request)}{stale} · not typed by your user] {escaped}";
    }

    // Nothing in the body may pass as part of the header or as a key or an attachment.
    static string Escape(string text)
    {
        var s = string.Concat(text.Normalize(NormalizationForm.FormKC).Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.Format))
            .Replace("[" + Brand, "(" + Brand, StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            // The typing path turns control characters into spaces, so they also start a token; format characters (zero-width, bidi) are dropped.
            var atTokenStart = i == 0 || char.IsWhiteSpace(s[i - 1]) || char.GetUnicodeCategory(s[i - 1]) is UnicodeCategory.Control or UnicodeCategory.OtherNotAssigned;
            sb.Append(s[i] == '@' && atTokenStart ? '\uFF20' : s[i]);
        }
        return sb.ToString();
    }

    static string Clean(string? value)
    {
        var sb = new StringBuilder();
        foreach (var c in value ?? "")
        {
            var category = char.GetUnicodeCategory(c);
            if (c is '[' or ']' or '"' or '·') { sb.Append(' '); }
            else if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) { }
            else { sb.Append(c); }
        }
        return sb.ToString().Trim();
    }

}
