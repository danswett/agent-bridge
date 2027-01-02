using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal enum DeliveryOfferState { Pending, Queued, Unconfirmed, Delivered, Dropped, Refused }
internal sealed record DeliveryOfferStatus(DeliveryOfferState State, string? Reason = null, string? Code = null, DateTimeOffset? At = null)
{
    // Audit item 6: a typed item still waiting more than 30 s after its offer; Deferral is the lane's reason, if one is known.
    public bool Overdue { get; init; }
    public DeliveryDeferral? Deferral { get; init; }
    // #6850: the lane the item was journaled in ("urgent", "normal" or "fyi"), so a retry or replay reports the original.
    public string? Priority { get; init; }
}
internal sealed record DeliveryDeferral(string Reason, DateTimeOffset Since);

internal sealed partial class DeliveryLaneScheduler
{
    readonly record struct Authority(DeliverySender Sender, Func<bool> Current, Func<bool> Revoked,
        Func<ReplyRequest, CancellationToken, Task<ReplyResult>>? Dispatch, AgentPrincipal? Principal, Func<bool>? Trust = null);
    // Sticky revocation shared by the lane and mailbox readers on other threads: once any probe sees revoked it stays
    // revoked, so a racing probe that saw none cannot clear it (a plain `x |= f()` reads x before f() and can).
    sealed class RevocationLatch(Func<bool>? probe)
    {
        int seen;
        public bool Seen => Volatile.Read(ref seen) == 1;
        public bool Probe()
        {
            if (Seen) { return true; }
            if (probe?.Invoke() == true) { Volatile.Write(ref seen, 1); return true; }
            return Seen;
        }
    }
    readonly Dictionary<(string, string), Authority> fences = [];
    readonly HashSet<string> dispatching = [];
    // Items an in-progress dispatch admitted; a topic supersede never replaces one of them.
    readonly HashSet<(string, string)> inFlight = [];
    readonly HashSet<Guid> recoverable = [];
    readonly HashSet<Guid> damageRefused = [];
    // Refused payloads whose delete failed (say, a sharing violation): every dispatch pass retries them.
    readonly HashSet<Guid> unremovedPayloads = [];
    sealed class TargetRateHeldException : Exception;
    public Func<ReplyRequest, CancellationToken, Task<ReplyResult>>? Dispatch { private get; init; }
    public Func<IDisposable>? BeginFence { private get; init; }
    public Func<string, string?>? TargetFailure { private get; init; }
    // #9085: why the host cannot type into this session now (it runs as administrator, or its privilege cannot be read); null when it can.
    public Func<string, string?>? TargetRefusal { private get; init; }
    // Re-reads the screen the `screen` snapshot answers from; awaited by the dispatcher once its typing turn has come.
    public Func<string, Task>? RefreshScreen { private get; init; }
    internal DeliveryQueueStore? QueueStore { private get; init; }
    internal Func<string, AgentKind> Adapter { private get; init; } = _ => AgentKind.Copilot;
    // #5865: null, or messageDelivery.mailbox off, leaves every offer on the typed route exactly as before.
    internal MailboxDelivery? Mailbox { private get; init; }
    // Owner P0, messages never time out: whether Offer would skip the composer read for this offer, asked before it so a sender's ack
    // never waits on a read filed mail never uses. The route alone (no store check): a full store refuses before sizing, and one that
    // trims files it. A route flip in between leaves Offer's own decision, unsized (an unreadable read, which never refuses).
    internal bool Files(DeliveryQueueItem? durable, DeliverySender sender, DeliveryPriorityRequest? priority) =>
        durable is { Owner: null } && (sender.Owner || priority?.Priority != "urgent") && Mailbox?.Route(durable) == MessageRoute.Mailbox;

    // r-l: an agent's urgent mail to an inbox-owned session is decided exactly as Offer decides an agent's priority (reason, the receiver's
    // capability and its hourly quota), before the inbox append, and a retry gets the first decision again. Not accepted is refused; a
    // demotion is normal mail. A retry's urgent grant must still be current (GrantLapsed): one revoked or expired since is a recorded demotion.
    internal PriorityDecision DecideInboxPriority(Guid request, string target, DeliverySender sender, string body, DeliveryPriorityRequest priority, GrantAudience? receiver)
    {
        lock (sync)
        {
            LatchJournalUncertainty();
            if (uncertain) { throw new InvalidOperationException($"Target {target}: delivery journal uncertain."); }
            try
            {
                var now = time.GetUtcNow();
                var decision = Decide();
                if (decision.Accepted) { priorities.RecordInboxCustody(request, target, sender, now); }
                return decision;

                PriorityDecision Decide()
                {
                    if (priorities.PriorityDecided(request, target, sender, body, receiver) is not { } decided)
                    { return priorities.DecidePriority(request, target, sender, body, priority, receiver, now, _ => true); }
                    if (decided.Priority != "urgent" || priorities.PriorityCurrent(request, target, sender, receiver, now)) { return decided; }
                    priorities.RecordDemotion(request, target, sender, "grant-lapsed", now);
                    return new(true, "normal", "grant-lapsed");
                }
            }
            finally { LatchJournalUncertainty(); }
        }
    }

    public DeliveryOfferStatus Offer(Guid request, string target, DeliverySender sender, string body, Func<bool> current,
        Func<bool>? revoked = null, DeliveryPriorityRequest? priority = null, GrantAudience? receiver = null, string? preview = null,
        DeliveryQueueItem? durable = null, Func<ReplyRequest, CancellationToken, Task<ReplyResult>>? dispatch = null,
        AgentPrincipal? verifiedPrincipal = null, Func<bool>? admitting = null, Func<string, bool>? composerFit = null, bool recoverTyped = true, Action? mailing = null,
        Func<bool>? admissionCurrent = null, Func<bool>? trust = null)
    {
        if (request == Guid.Empty || string.IsNullOrWhiteSpace(target) ||
            string.IsNullOrWhiteSpace(sender.Id) || body is null)
        { return new(DeliveryOfferState.Refused, $"Target {target}: invalid offer.", "invalidOffer"); }
        var id = request.ToString("D");
        bool MatchesDurableOffer() => durable is not null && durable.Request == request && durable.Target == target &&
            durable.Sender == sender && durable.Body == DeliveryEnvelope.NormalizeBody(body);
        List<LaneNotice> notices = [];
        try { lock (sync)
        {
            if (journal.Find(request, target) is { } prior)
            {
                if (!SameSender(prior, target, sender) || !journal.MatchesOffer(prior, body))
                { return new(DeliveryOfferState.Refused, $"Target {target}: UUID belongs to another sender, target or body.", "requestReused"); }
                if (!journal.MailboxDamaged && !journal.MailboxOwns(request) && journal.Terminal(request, target, sender) is null &&
                    journal.State(target, id) == DeliveryState.Dropped && prior.State != "dropped")
                { Record(target, prior.Header, body, DeliveryState.Dropped, "restart: pending payload unavailable"); }
                return Query(request, target, sender);
            }
            // #5865: a retry of mail filed with no typed record is answered from the mailbox, never typed.
            if (journal.MailboxOwns(request))
            {
                return journal.MailboxBody(request, body) && (durable is null || durable.Request == request &&
                    journal.SameOffer(durable, MailboxSenderClass.Name(MailboxSenderClass.Of(sender)), evenHeld: true, live: true) == true) ? Query(request, target, sender)
                    : new(DeliveryOfferState.Refused, $"Target {target}: UUID belongs to another sender, target or body.", "requestReused");
            }
            // A readable payload with no journal record is an admitted request whose host died before its Enqueued record.
            // A colliding offer is refused unrecorded, as a journaled collision is, before any exit that records a refusal
            // (authority, admission, size, priority, mailbox, save): a Refused record bound to the collision would answer the
            // original's own reoffer as another offer, so it could never recover. An offer with no durable binding, or a payload
            // unreadable for now, cannot be matched, so that offer is refused unrecorded too and the original can still recover.
            if (QueueStore is { } payloads && payloads.Exists(request))
            {
                if (durable is null || !MatchesDurableOffer() || payloads.TryLoad(request) is not { } saved)
                { return new(DeliveryOfferState.Refused, $"Target {target}: a saved offer with this UUID cannot be matched yet."); }
                if (saved with { At = durable.At } != durable)
                { return new(DeliveryOfferState.Refused, $"Target {target}: UUID belongs to another sender, target or body."); }
            }
            // Converting to headless: refused before any record, so a retry with this UUID is admitted afresh once it has finished.
            if (Converting(target))
            { return new(DeliveryOfferState.Refused, $"Target {target}: the session is converting to headless; try again shortly.", "busy"); }
            // #5979 F5 and #5895: damage quarantine (a held UUID, or an agent or system offer to an unrepaired session) refuses here by
            // name, before any typed admission or refusal record: its own Refused record would be refused too. Owner words pass.
            var header = new DeliveryHeader(sender.From, id, null, time.GetUtcNow(), "normal", 0);
            if (journal.Refuses(target, header))
            { return new(DeliveryOfferState.Refused, $"Target {target}: damaged mailbox history refuses this route.", "mailbox-damaged"); }
            var first = Invisible.First(DeliveryEnvelope.NormalizeBody(body));
            if (first is null) { return new(DeliveryOfferState.Refused, $"Target {target}: the reply is empty.", "emptyReply"); }
            if (first is '/' or '!')
            { return new(DeliveryOfferState.Refused, $"Target {target}: a reply cannot start with / or !; type commands at the machine.", "commandText"); }
            var revokedProof = new RevocationLatch(revoked);
            bool Revoked() => revokedProof.Probe();
            DeliveryOfferStatus Refuse(string reason, string code, bool mailbox = false)
            {
                LatchJournalUncertainty();
                if (uncertain) { throw new InvalidOperationException("The delivery journal is uncertain; no refusal can be saved."); }
                try { journal.Write(target, header, body, DeliveryState.Refused, null, null, code,
                    mailbox ? Core.Diagnostics.DeliveryLaneCode.Mailbox : null); }
                finally { LatchJournalUncertainty(); }
                return new(DeliveryOfferState.Refused, $"Target {target}: {reason}.", code);
            }
            // Admission may queue behind a question; only the full current fence is retained for reads and drain.
            var admission = admissionCurrent ?? current;
            if (Dispatch is null || Revoked() || !admission())
            { return Refuse("no dispatcher or revoked authority", Dispatch is null ? "noDispatcher" : revokedProof.Seen ? "revokedAuthority" : "authorityChanged"); }
            if (admitting?.Invoke() == false)
            { return Refuse("not accepting new offers", Lite.LiteCodes.LaneStopped); }
            if (durable is not null && !MatchesDurableOffer())
            { return Refuse("invalid durable binding", "invalidDurableBinding"); }
            // composerFit is the caller's fresh read of the composer for this offer, sized as the handoff sizes it; null is unreadable and never refuses.
            // Sized with the shortest priority tag, so a refusal here never precedes one the handoff would not also make.
            // #5865: filed mail is never typed; only an agent's urgent request, which a grant may keep typed, stays bounded.
            // The one route decision: sizing and filing never see different proof.
            string Sized(string text) => verifiedPrincipal is null
                ? Framed(new(header with { Priority = "fyi" }, text, DeliveryClass.Agent))
                : Lite.LiteDeliver.Framed(verifiedPrincipal, id, DeliveryEnvelope.NormalizeBody(text));
            bool? unfit = null;
            bool Unfit() => unfit ??= composerFit is { } fits && !fits(Sized(body));
            // #6215: a queued owner reply the composer cannot show is filed as owner mail where the mailbox covers its session,
            // so it is never queued only to be refused at handoff; its restart authority is the owner queue's fence (OwnerRecovery).
            var ownerUnfit = durable is { Owner: not null } && sender.Owner && Mailbox is not null && Unfit();
            var choice = durable is { Owner: null } || ownerUnfit ? Mailbox?.Choose(durable!) : null;
            var filed = (sender.Owner || priority?.Priority != "urgent") && choice?.Route == MessageRoute.Mailbox;
            if (choice is { Code: { } full }) { return Refuse("the shared store refuses this offer", full, mailbox: true); }
            if (!filed && (ownerUnfit || Unfit()))
            {
                return Refuse($"the message is too large to verify in the target's visible composer (about {Room(composerFit!, Sized, DeliveryEnvelope.NormalizeBody(body))} " +
                    "characters fit now); send a shorter message or widen the window", "tooLargeToVerify");
            }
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
                    decision = priorities.DecidePriority(request, target, sender, body, priority, receiver, header.At,
                        _ => true);
                }
                finally { LatchJournalUncertainty(); }
                if (!decision.Accepted) { return Refuse($"priority {decision.Reason}", "priorityRefused"); }
                header = header with { Priority = decision.Priority };
                if (decision.Priority == "urgent") { granted = receiver; }
            }
            LatchJournalUncertainty();
            if (uncertain) { throw new InvalidOperationException("The delivery journal is uncertain; no offer can be saved."); }
            // #5865: decided once, before the typed route saves anything. A granted urgent agent item stays typed (as in migration).
            if (Mailbox is { } mail && choice is { } chosen && granted is null)
            {
                if (chosen.Route == MessageRoute.Mailbox) { mailing?.Invoke(); }
                var sent = MailboxSenderClass.Of(sender);
                MessageRoute route;
                try { route = mail.Route(durable!, chosen, sent, sent == DeliveryClass.Owner ? "urgent" : header.Priority, current, Revoked, out var code, admissionCurrent: admission, trusted: trust);
                    if (route == MessageRoute.Refused) { return Refuse("the mailbox store refuses this offer", code!, mailbox: true); } }
                finally { LatchJournalUncertainty(); }
                if (route == MessageRoute.Mailbox) { return Query(request, target, sender); }
            }
            if (recoverTyped && QueueStore is not null && durable is not null)
            {
                if (!QueueStore.Save(durable)) { return Refuse("queued UUID is unavailable or bound to another offer", "queueUnavailable"); }
                recoverable.Add(request);
            }
            fences[(target, id)] = new(sender, current, Revoked, dispatch, verifiedPrincipal, trust);
            Enqueue(target, header, body, MailboxSenderClass.Of(sender), granted, preview, priority?.Topic,
                ownerNormal: sender.Owner && priority is { Priority: "normal" });
            if (granted is null && !sender.Owner && priority?.Topic is { } topic) { Supersede(target, id, topic, sender, verifiedPrincipal, notices); }
            return Query(request, target, sender);
        } }
        finally { foreach (var n in notices) { notice(n); } }
    }

    // #6215: about how much of the body the composer can show now, so a refusal names the real limit, not the documented one.
    // Cut only between Unicode scalars: half a surrogate pair cannot be normalized.
    static int Room(Func<string, bool> fits, Func<string, string> sized, string body)
    {
        var cuts = Enumerable.Range(1, body.Length).Where(i => i == body.Length || !char.IsLowSurrogate(body[i])).ToArray();
        int low = 0, high = cuts.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (fits(sized(body[..cuts[mid - 1]]))) { low = mid; } else { high = mid - 1; }
        }
        return low == 0 ? 0 : cuts[low - 1];
    }

    public string? BoundTarget(Guid request, DeliverySender sender)
    {
        lock (sync)
        {
            return (journal.Find(request) ?? journal.Mailbox().FirstOrDefault(e => e.Id == request)?.Accepted) is { } r && SameSender(r, r.Session, sender) ? r.Session : null;
        }
    }

    public DeliveryOfferStatus Query(Guid request, string target, DeliverySender sender)
    {
        lock (sync)
        {
            DeliveryOfferStatus Mailed(MailboxSenderOutcome mail)
            {
                var mailed = mail.Outcome switch { "queued" => DeliveryOfferState.Queued, "read" => DeliveryOfferState.Delivered, _ => DeliveryOfferState.Dropped };
                // #5968: queued mail behind a parked doorbell says so, whether filed directly or migrated; #9085 S3c: so does one never rung (its target
                // refuses a doorbell). A ring still in flight is neither: queued mail names no width refusal until it is sighted or closes unsighted (Q12,
                // #8822); expired mail keeps it. A refusal seen after a ring was submitted names no "no doorbell" either: not while it is pending, nor once sighted.
                var why = mailed == DeliveryOfferState.Queued && RingParked(target) is not null ? "; doorbell parked"
                    : mailed == DeliveryOfferState.Queued && !mail.Rung && !journal.Rings(target).Any(r => r.Pending) && TargetRefusal?.Invoke(target) is { } refuses ? "; no doorbell: " + refuses
                    : mail.Unrung && (mailed != DeliveryOfferState.Queued || !journal.Rings(target).Any(r => r.Pending)) ? "; not rung, console too narrow"
                    : mailed == DeliveryOfferState.Queued ? UnrungReceipt(target) : "";
                return new(mailed, $"Mailbox: {mail.Outcome}{why}.", mailed == DeliveryOfferState.Dropped ? mail.Older : null, mailed == DeliveryOfferState.Queued ? null : mail.At);
            }
            var found = journal.Find(request, target);
            // #5865: a message routed straight to the mailbox has no typed record; its mailbox entry binds target and sender.
            // #5979 F3: an authentic acceptance whose outcome is held or unproven waits, never refuses.
            if (found is null && journal.MailboxOwns(request))
            {
                if (journal.MailboxOutcome(request, target, sender) is { } direct) { return Mailed(direct); }
                if (journal.MailboxAccepted(request, target, sender)) { return new(DeliveryOfferState.Pending, "Mailbox outcome unavailable."); }
            }
            if (found is not { } record || !SameSender(record, target, sender))
            { return new(DeliveryOfferState.Refused, $"Target {target}: unknown UUID or different sender/target.", found is null ? "unknownRequest" : "requestReused"); }
            // A migrated UUID's typed history is left behind; held or unproven mailbox state waits, never a restart drop.
            if (journal.MailboxOwns(request))
            {
                return journal.MailboxOutcome(request, target, sender) is { } mail ? Mailed(mail) : new(DeliveryOfferState.Pending, "Mailbox outcome unavailable.");
            }
            if (damageRefused.Contains(request)) { return new(DeliveryOfferState.Refused, $"Target {target}: damaged mailbox history refused this route.", "mailbox-damaged"); }
            var terminal = journal.Terminal(request, target, sender);
            var state = terminal?.Outcome switch
            {
                "delivered" => DeliveryOfferState.Delivered,
                "targetEnded" => DeliveryOfferState.Dropped,
                "refused" => record.State == "refused" ? DeliveryOfferState.Refused : DeliveryOfferState.Dropped,
                // Handed to the adopted session's inbox (InboxAdoption): in its custody, also after a replay that leaves the record unverified.
                _ when journal.HandedToInbox(request) => DeliveryOfferState.Queued,
                _ => journal.State(target, record.Header.Id) switch
                {
                    DeliveryState.Delivered or DeliveryState.Acked => DeliveryOfferState.Delivered,
                    DeliveryState.Handoff or DeliveryState.Typed or DeliveryState.Unconfirmed => DeliveryOfferState.Unconfirmed,
                    DeliveryState.Dropped => DeliveryOfferState.Dropped,
                    _ => recoverable.Contains(request) ? DeliveryOfferState.Queued : DeliveryOfferState.Pending,
                },
            };
            var demoted = priorities.PriorityOutcome(request) is { } outcome ? $"Priority demoted to normal: {outcome}. " : "";
            // The demotion reason sits beside, never instead of, the delivery reason; a demoted record's own reason repeats it.
            // Audit item 3: a typed-unconfirmed send says since when, beside the transport's own reason.
            var latest = demoted.Length > 0 && record.State == "demoted" || record.State == "promoted" ? null :
                state == DeliveryOfferState.Unconfirmed && record.Reason is { } typed && (typed == TypedUnconfirmed || typed.StartsWith(TypedUnconfirmed + "; ", StringComparison.Ordinal))
                    ? $"unconfirmed: {TypedUnconfirmed} since {record.RecordedAt:O}{typed[TypedUnconfirmed.Length..]}" : record.Reason;
            if (journal.HandedToInbox(request)) { latest = "Handed to the session's inbox."; }
            var refusal = state == DeliveryOfferState.Queued ? TargetRefusal?.Invoke(target) : null;
            // A query may see the refusal before dispatch does: the first sighting starts it, and a queued query that sees input accepted ends it.
            if (refusal is not null) { refusedSince.TryAdd(target, time.GetUtcNow()); }
            else if (state == DeliveryOfferState.Queued && TargetRefusal is not null) { refusedSince.Remove(target); }
            var text = (demoted + (latest ?? (state == DeliveryOfferState.Pending ? "Memory only; not durable acceptance." :
                refusal is not null ? "held: " + refusal :
                state == DeliveryOfferState.Queued ? DraftHeld(target) ? HeldText : QueuedText :
                state == DeliveryOfferState.Dropped ? "Restart: pending payload unavailable." : null))).Trim();
            var overdue = state is DeliveryOfferState.Queued or DeliveryOfferState.Pending && time.GetUtcNow() - record.Header.At > OverdueAfter;
            return new(state, text.Length > 0 ? text : null,
                terminal?.Code ?? (terminal?.Outcome == "targetEnded" ||
                    state == DeliveryOfferState.Dropped && record.Reason == "targetEnded" ? "targetEnded" : null), terminal?.At)
            {
                Overdue = overdue,
                Deferral = !overdue ? null : refusal is not null ? new("targetRefusesInput", refusedSince[target]) : LaneDeferral(target),
                Priority = record.Header.Priority,
            };
        }
    }

    internal const string QueuedText = "accepted; typing at next safe point";
    // #9085: when dispatch first found the target refusing input (elevated); cleared once it accepts. Guarded by sync.
    readonly Dictionary<string, DateTimeOffset> refusedSince = new(StringComparer.Ordinal);
    // R7: a lane held two minutes by text in the target's input box says so, not "accepted", so the sender sees the real state.
    internal const string HeldText = "held: input box not empty";
    static readonly TimeSpan OverdueAfter = TimeSpan.FromSeconds(30);

    // Called under sync: the draft-blocked verdict (NoteReadiness) still observed, with no park, which names its own state.
    bool DraftHeld(string session) => !parked.ContainsKey(session) && deferrals.GetValueOrDefault(session) is
        { Reason: "composerNotEmpty", Snapshot.DraftBlocked: true } held && time.GetElapsedTime(held.Observed) <= ObservationLifetime;

    // Called under sync. A parked lane or doorbell names its park; otherwise only a readiness verdict observed within its lifetime counts.
    // Dispatch stops at a ringing doorbell before any readiness verdict, so without the ring park typed work behind it read as plain "accepted".
    DeliveryDeferral? LaneDeferral(string session) =>
        parked.TryGetValue(session, out var entry) ? new("lane-parked", entry.Deferral.Since) :
        RingDeferral(session) is { } ring ? new("lane-parked", ring.Since) :
        deferrals.GetValueOrDefault(session) is { Reason: { } why } seen && time.GetElapsedTime(seen.Observed) <= ObservationLifetime
            ? new(why == "other" ? "screenUnreadable" : why, seen.Since) : null;

    // A grant that lapsed (revoked, expired, journal doubt) fails closed: the item may only wait as normal.
    bool GrantLapsed(string session, Item item, DeliverySender sender)
    {
        if (item.PersonUrgent || item.Sender != DeliveryClass.Agent || item.Header.Priority != "urgent") { return false; }
        try { return !priorities.PriorityCurrent(Guid.Parse(item.Header.Id), session, sender, item.Receiver, time.GetUtcNow()); }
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
        oversize.Remove(id);
        if (lanes.Urgent.Count + lanes.Queueable.Count == 0) { deferrals.Remove(session); refusedSince.Remove(session); if (!Parks(session)) { boxHeld.Remove(session); } }
    }

    // Damage or a held UUID refuses admission: the item leaves the lane unwritten, nothing latches, and Query (even after a repair) says mailbox-damaged.
    // Its saved payload goes too, since the journal cannot record the refusal: without it Restore never re-queues the UUID after a repair and restart.
    void DropRefused(string session, string? only = null)
    {
        foreach (var unremoved in unremovedPayloads.ToArray()) { RemovePayload(unremoved); }
        if (!sessions.TryGetValue(session, out var lanes)) { return; }
        foreach (var id in lanes.Urgent.Concat(lanes.Queueable).Where(m => only is null ? journal.Refuses(session, m.Header) : m.Header.Id == only).Select(m => m.Header.Id).ToArray())
        {
            RemoveItem(session, id); fences.Remove((session, id));
            if (!Guid.TryParse(id, out var uuid)) { continue; }
            recoverable.Remove(uuid); damageRefused.Add(uuid); RemovePayload(uuid);
        }
    }

    void RemovePayload(Guid id)
    {
        try { QueueStore?.Remove(id); unremovedPayloads.Remove(id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { unremovedPayloads.Add(id); journal.PayloadRemovalFailed(e); }
    }

    // #6428: once Delivered is durable the journal answers Query and retries, so the protected body is no longer needed.
    void Collect(string id)
    {
        if (!journal.Uncertain && Guid.TryParse(id, out var uuid)) { recoverable.Remove(uuid); RemovePayload(uuid); }
    }

    async Task<LaneResult> DispatchNextAsync(string session, CancellationToken cancellation)
    {
        await ObserveAsync(session);
        if (MigrateMailbox(session, cancellation)) { return LaneResult.Waiting; }
        // The doorbell below may take every pass while the mail it filed waits for its reminder: a held head's hold still ages toward
        // its stuck flag (#7243 review).
        lock (sync) { using var held = BeginFence?.Invoke(); if (HeldUnfiled(session)) { Unfiled(session); } }
        // Before the parked and doorbell paths, so a held lane's stale backlog still expires.
        List<LaneNotice> expired = [];
        try { lock (sync) { using var fence = BeginFence?.Invoke(); if (!uncertain) { DropRefused(session); Expire(session, expired); } } }
        finally { foreach (var n in expired) { notice(n); } }
        bool Live() => !cancellation.IsCancellationRequested && !uncertain && !journal.Uncertain && !gate.HasUncertainWorker &&
            TargetFailure?.Invoke(session) is null && MailboxRouting.Rings(Adapter(session));
        // #5979: each call opens its own settings fence, as the typed path's Current() does.
        bool Fenced(Func<bool> check) { using var fence = BeginFence?.Invoke(); return Live() && check(); }
        // #5865: a pending ring settles or retires here, outside the lock, before its fence is judged; a recovery Enter holds the doorbell's fence.
        if (Mailbox is { } ringing && ringing.Ringing(session) && !cancellation.IsCancellationRequested)
        {
            (bool? Idle, bool? Empty) seen;
            using (BeginFence?.Invoke()) { seen = screen(session); }
            try { ringing.Settle(session, TargetFailure?.Invoke(session) is not null, seen.Idle, seen.Empty, () => Fenced(() => true)); }
            finally { lock (sync) { LatchJournalUncertainty(); } }
        }
        // #6415: an ended target's unread mail is dropped as target-ended, as its typed queue is below; never retargeted.
        // Under sync, so no offer files mail between the end proof and the drop.
        if (Mailbox is { } ended && !cancellation.IsCancellationRequested)
        {
            try { lock (sync) { using (BeginFence?.Invoke()) { if (TargetFailure?.Invoke(session) is not null) { ended.End(session); } } } }
            catch (Exception x) when (x is InvalidOperationException or IOException) { }
            finally { lock (sync) { LatchJournalUncertainty(); } }
        }
        if (CanResume(session)) { return await ResumeParkedAsync(session); }
        using var admission = gate.TryEnterDelivery();
        if (Mailbox is { } mail && RingReady(session, mail, admission is not null && !cancellation.IsCancellationRequested) is { } doorbell)
        {
            // The doorbell is this round's one handoff, typed outside the scheduler lock (Offer files mail holding it). Neither fence
            // takes the scheduler lock. `paste` runs under the mailbox lock before the ring record and again right before paste; #5968:
            // before Enter the composer itself proves a fresh read holds exactly its own text, so `enter` never screens Empty or authority.
            // A parked result stays visible through RingParked.
            var rang = "";
            try
            {
                rang = mail.Ring(doorbell, () => Fenced(() => screen(session) is { Idle: true, Empty: true } && mail.Authorized(session) &&
                    mail.Owed(session, rung: true) == doorbell), () => Fenced(() => mail.Owed(session, rung: true) == doorbell));
                return rang == "rung" ? LaneResult.HandedOff : LaneResult.Waiting;
            }
            finally
            {
                lock (sync)
                {
                    dispatching.Remove(session);
                    // #10113: a pointer too wide for the box is said and flagged like any other unrung mail; a ring ends it.
                    if (rang == "doorbell-width") { NoteUnrung(session, mail, rang, busy: false); } else if (rang == "rung") { unrung.Remove(session); }
                    LatchJournalUncertainty();
                }
            }
        }
        if (Mailbox is not null && ProbeReady(session, admission is not null && !cancellation.IsCancellationRequested) is { } probe &&
            ProbeNow(session, probe.Target, probe.Fresh, Fenced) is { } probed) { return probed; }
        var attempt = Guid.NewGuid();
        Item item; Item[] batch; SubmitKey submit; Authority authority; AgentKind agent; (string, string)[] admitted;
        List<LaneNotice> notices = [];
        try
        {
            lock (sync)
            {
                using var snapshot = BeginFence?.Invoke();
                if (!uncertain) { DropRefused(session); }
                // #6191: a journaled pending ring fences typing even when the mailbox did not open to settle it.
                if (admission is null || uncertain || dispatching.Contains(session) || journal.Rings(session).Any(r => r.Pending) || Head(session) is not { } head ||
                    !fences.TryGetValue((session, head.Header.Id), out authority))
                {
                    if (journal.Rings(session).Any(r => r.Pending)) { WatchBox(session, screen(session), "doorbell-parked"); }
                    return LaneResult.Waiting;
                }
                if (authority.Revoked())
                {
                    Record(session, head.Header, head.Body, DeliveryState.Dropped, "revoked authority");
                    RemoveItem(session, head.Header.Id); fences.Remove((session, head.Header.Id));
                    notices.Add(new(session, head.Header, $"Target {session}: dropped id={head.Header.Id} reason=revoked authority.", DeliveryNoticeCause.RevokedAuthority));
                    return LaneResult.Waiting;
                }
                if (TargetFailure?.Invoke(session) is { } failure)
                {
                    var lanes = sessions[session];
                    HashSet<string> settled = new(StringComparer.Ordinal);
                    try
                    {
                        foreach (var pending in lanes.Urgent.Concat(lanes.Queueable))
                        {
                            Record(session, pending.Header, pending.Body, DeliveryState.Dropped, "targetEnded");
                            settled.Add(pending.Header.Id); fences.Remove((session, pending.Header.Id));
                            notices.Add(new(session, pending.Header, $"Target {session}: dropped id={pending.Header.Id} outcome=targetEnded reason={failure}.", DeliveryNoticeCause.TargetEnded));
                        }
                    }
                    finally
                    {
                        lanes.Urgent.RemoveAll(pending => settled.Contains(pending.Header.Id));
                        lanes.Queueable.RemoveAll(pending => settled.Contains(pending.Header.Id));
                        // A drained lane ends any parked episode, as RemoveItem does (#6335 review).
                        if (lanes.Urgent.Count + lanes.Queueable.Count == 0) { deferrals.Remove(session); refusedSince.Remove(session); if (!Parks(session)) { boxHeld.Remove(session); } }
                    }
                    NoteReadiness(session, (null, null), ready: true);
                    return LaneResult.Waiting;
                }
                if (GrantLapsed(session, head, authority.Sender))
                {
                    Demote(session, sessions[session], head, "priority no longer current", "lapsed priority", notices);
                    return LaneResult.Waiting;
                }
                // Mailbox-default PR2: agent and system mail waits for its probe (ProbeReady types it) and through the probe's window.
                if (Probing(session) is not null || Unfiled(session)) { return LaneResult.Waiting; }
                // #9085: the host never types into a session it may not (elevated); the queue waits, and status says why.
                if (TargetRefusal?.Invoke(session) is not null) { refusedSince.TryAdd(session, time.GetUtcNow()); return LaneResult.Waiting; }
                refusedSince.Remove(session);
                var box = screen(session);
                agent = Adapter(session);
                var selected = QueueSubmitPolicy.Select(agent, DeliveryTerminalKind.Unknown, box.Idle, box.Empty, head.Header.Priority == "urgent", head.Sender == DeliveryClass.Owner);
                NoteReadiness(session, box, selected is not null);
                if (selected is not { } key)
                { return LaneResult.Waiting; }
                batch = BatchFor(session, head);
                if (batch.Length == 0) { return LaneResult.Waiting; }
                item = head; submit = key; dispatching.Add(session);
                admitted = batch.Select(member => (session, member.Header.Id)).ToArray(); inFlight.UnionWith(admitted);
            }
        }
        finally { foreach (var n in notices) { notice(n); } }
        List<(Item Item, DeliveryHeader Header)> handedOff = [];
        var typedMarked = 0;
        // #6414: a durable Typed record precedes any key, so a crash before it proves no key went (the keys-marked handoff
        // returns to pending on replay) and a crash after it stays unconfirmed. A marker that is not durable stops all keys.
        void KeysGoing()
        {
            lock (sync)
            {
                for (; typedMarked < handedOff.Count; typedMarked++)
                {
                    var member = handedOff[typedMarked];
                    DeliveryState state;
                    try { state = journal.Write(session, member.Header, member.Item.Body, DeliveryState.Typed); }
                    catch (InvalidOperationException) { state = DeliveryState.Unconfirmed; }
                    if (state != DeliveryState.Typed || journal.Uncertain)
                    {
                        uncertain = true; gate.MarkJournalUncertain();
                        throw new InvalidOperationException($"Target {session}: the typed marker is not durable; no key may go.");
                    }
                }
            }
        }
        var tooLarge = false;
        string? summary = null;
        KeyValuePair<(string Session, string From), (int Ttl, int Replaced)>[]? counted = null;
        Func<string, bool>? geometry = null;
        bool Current()
        {
            lock (sync)
            {
                using var snapshot = BeginFence?.Invoke();
                LatchJournalUncertainty();
                var box = screen(session);
                return !uncertain && !gate.HasUncertainWorker && !cancellation.IsCancellationRequested && batch.All(member => ItemCurrent(session, member)) &&
                    (handedOff.Count > 0 || PrefixCurrent(session, batch)) &&
                    (handedOff.Count > 0 || !batch.Any(member => member.Sender == DeliveryClass.Agent) || TypingRate.Allows(session)) &&
                    // After handoff ReplyService owns the fresh, complete composer and Enter fence.
                    Adapter(session) == agent &&
                    (handedOff.Count > 0 ||
                     QueueSubmitPolicy.Select(agent, DeliveryTerminalKind.Unknown, box.Idle, box.Empty, item.Header.Priority == "urgent", item.Sender == DeliveryClass.Owner) == submit);
            }
        }
        bool OwnerWaiting()
        {
            lock (sync)
            {
                using var snapshot = BeginFence?.Invoke();
                return !uncertain && !cancellation.IsCancellationRequested && Head(session) is { Sender: DeliveryClass.Owner } owner
                    && ItemCurrent(session, owner);
            }
        }
        string Handoff()
        {
            lock (sync)
            {
                if (handedOff.Count > 0 || !Current()) { throw new InvalidOperationException($"Target {session}: handoff is no longer current."); }
                if (batch.Any(member => member.Sender == DeliveryClass.Agent) && !TypingRate.Allows(session, spend: true))
                { throw new TargetRateHeldException(); }
                // Probe first so a refusal leaves no member reserved; the refused item leaves the lane, never latching it.
                if (batch.Any(member => journal.Refuses(session, member.Header)))
                { DropRefused(session); throw new MailboxDamagedException(); }
                try
                {
                    foreach (var member in batch)
                    {
                        var header = journal.ReserveHandoff(session, member.Header, member.Body, member.Header.Priority == "urgent" ? 'u' : 'q', marked: true);
                        handedOff.Add((member, header));
                    }
                }
                catch (Exception x) when (x is not MailboxDamagedException) { uncertain = true; gate.MarkJournalUncertain(); throw; }
                finally
                {
                    foreach (var member in handedOff) { RemoveItem(session, member.Header.Id); }
                }
                if (authority.Principal is { } principal && Summary(session, principal, item, handedOff.Select(m => m.Item), geometry) is { } built)
                { (summary, counted) = built; }
                return string.Join("  ", handedOff.Select(member => authority.Principal is null
                    ? Text(member.Header, member.Item) : member.Item.Body));
            }
        }
        try
        {
            var result = await (authority.Dispatch ?? Dispatch!)(new ReplyRequest { Id = session, Request = attempt.ToString("D"), Sender = authority.Sender,
                Text = authority.Principal is null ? item.Body : string.Join("  ", batch.Select(member => member.Body)),
                // #6805: an owner on an agent that can enqueue has its key chosen after the paste (Enter idle, Ctrl+Q if a turn started).
                RequireIdle = item.Header.Priority != "urgent" && submit is not (SubmitKey.Queue or SubmitKey.Tab) &&
                    !(item.Sender == DeliveryClass.Owner && QueueSubmitPolicy.CanEnqueue(agent, DeliveryTerminalKind.Unknown, owner: true)),
                RequireEmptyBox = true, QueueSubmit = submit is SubmitKey.Queue or SubmitKey.Tab,
                Urgent = item.Header.Priority == "urgent",
                StillCurrent = Current, RefreshStillCurrent = RefreshScreen is { } refresh ? () => refresh(session) : null, OwnerWaiting = OwnerWaiting, HandoffText = Handoff, HandoffSummary = () => summary, KeysGoing = KeysGoing,
                LimitHandoff = fits => { lock (sync) { geometry = fits; batch = BatchFor(session, item, batch, fits, checkAuthority: false);
                    // #6158: trimmed members may be superseded again; Claude's and Codex's fit is advisory, never too large.
                    inFlight.ExceptWith(admitted.Where(a => !batch.Any(member => member.Header.Id == a.Item2)));
                    var fit = fits?.Invoke(Typed(authority.Principal, item, [item])) ?? false;
                    // Unreadable geometry is not proof the text is too large: keep waiting.
                    tooLarge = !fit && fits is not null && agent == AgentKind.Copilot;
                    return fit; } } }, cancellation);
            if (handedOff.Count == 0) { if (tooLarge) { RefuseTooLarge(session, item); } return LaneResult.Waiting; }
            List<DeliveryHeader> unconfirmed = [];
            // Audit item 3: keys may have gone and the agent did not take the send, so the host's own text may sit in the box.
            var typedUnconfirmed = result.Outcome != AnswerOutcome.Delivered && result.KeyDisposition != ReplyKeyDisposition.NoKeysSent;
            // #7798: the replier proves no key went (a fence or the injector stopped before typing), so nothing of ours is in the
            // box. The journal keeps each reserved id unconfirmed (a handoff never returns to enqueued) and each member is offered
            // again under a fresh id, as a cleared park is, a bounded number of times in a row.
            List<(Authority Authority, DeliveryHeader Header, string Body, bool Durable)> redeliver = [];
            List<string> outcomes = [];
            var generation = 0;
            lock (sync)
            {
                if (counted is not null && result.KeyDisposition != ReplyKeyDisposition.NoKeysSent) { Retire(counted); }
                foreach (var member in handedOff)
                {
                    if (Guid.TryParse(member.Header.Id, out var was) && reoffers.Remove(was, out var n)) { generation = Math.Max(generation, n); }
                }
                var again = result.Outcome != AnswerOutcome.Delivered && result.KeyDisposition == ReplyKeyDisposition.NoKeysSent &&
                    result.ResumeHandoff is null && !uncertain && !journal.Uncertain && generation < MaxReoffers;
                foreach (var member in handedOff)
                {
                    var state = result.Outcome == AnswerOutcome.Delivered && result.Stage != ReplyStage.Queued && !journal.Uncertain ? DeliveryState.Delivered : DeliveryState.Unconfirmed;
                    var reason = again ? result.Reason is { Length: > 0 } nothing ? $"{NothingTyped}; {nothing}" : NothingTyped
                        : !typedUnconfirmed ? result.Reason : result.Reason is { Length: > 0 } why ? $"{TypedUnconfirmed}; {why}" : TypedUnconfirmed;
                    var written = journal.Write(session, member.Header, member.Item.Body, state, reason: reason);
                    outcomes.Add(Outcome(session, member.Header, written, reason));
                    if (written != DeliveryState.Delivered)
                    {
                        unconfirmed.Add(member.Header);
                        if (again && fences.TryGetValue((session, member.Header.Id), out var fence))
                        { redeliver.Add((fence, member.Header, member.Item.Body, recoverable.Contains(Guid.Parse(member.Header.Id)))); }
                    }
                    else { Collect(member.Header.Id); }
                }
                if (journal.Uncertain) { uncertain = true; gate.MarkJournalUncertain(); redeliver.Clear(); }
            }
            foreach (var line in outcomes) { Log?.Invoke(line); }
            if (unconfirmed.Count == 0) { return LaneResult.HandedOff; }
            if (redeliver.Count > 0)
            {
                var offered = Reoffer(session, redeliver, generation + 1);
                unconfirmed.RemoveAll(header => offered.ContainsKey(header.Id));
                if (unconfirmed.Count == 0) { return LaneResult.HandedOff; }
            }
            var pending = false;
            if ((result.ResumeHandoff ?? (typedUnconfirmed ? Settled(session, time.GetTimestamp(), result.Recorded) : null)) is { } resume && !journal.Uncertain)
                lock (sync)
                {
                    var since = time.GetUtcNow();
                    // The fleet wire admits only LaneErrors' closed reasons; the local Reason keeps the precise cause.
                    parked[session] = new(resume, handedOff.Select(member => (member.Header, member.Item.Body)).ToArray(),
                        new(result.ResumeHandoff is null ? TypedUnconfirmed : "composer-unverified", since, since, 0, false) { LaneError = "composer-unverified" })
                    { Why = result.Reason, Pending = result.ResumeHandoff is null ? [] : unconfirmed.Select(h => h.Id).ToArray() };
                    pending = result.ResumeHandoff is not null;
                }
            // #6258: a send the agent queued natively is accepted, not taken. Its own read-only probe watches, keyless and with no hold
            // on the lane, for the take of the same request id; only that take upgrades it to delivered (no take: it stays unconfirmed).
            if (result.ResumeHandoff is null && !typedUnconfirmed && result.Outcome == AnswerOutcome.Delivered && result.Stage == ReplyStage.Queued
                && result.Recorded is { } taken && !journal.Uncertain)
                lock (sync)
                {
                    var since = time.GetUtcNow();
                    var sent = handedOff.Where(member => unconfirmed.Contains(member.Header)).Select(member => (member.Header, member.Item.Body)).ToArray();
                    watched.Add((session, new(Taking(taken), sent, new(QueuedUntaken, since, since, 0, false)), since + WatchFor));
                    if (watched.Count > MaxLingering) { watched.RemoveAt(0); }
                }
            // #8537 review: a send the host may still take back out and offer again is not "not retried" yet.
            foreach (var header in unconfirmed)
            {
                if (pending) { notice(new(session, header, $"Target {session}: cut off; recovery pending.", DeliveryNoticeCause.RecoveryPending)); }
                else { Unconfirmed(header); }
            }
            return LaneResult.Unconfirmed;
        }
        catch (Exception x) when (x is TargetRateHeldException or MailboxDamagedException && handedOff.Count == 0) { return LaneResult.Waiting; }
        catch
        {
            if (handedOff.Count > 0)
            {
                lock (sync)
                {
                    uncertain = true; gate.MarkWorkerUncertain(null);
                    foreach (var member in handedOff) { journal.Write(session, member.Header, member.Item.Body, DeliveryState.Unconfirmed); }
                }
                foreach (var member in handedOff) { Unconfirmed(member.Header); }
            }
            throw;
        }
        finally
        {
            List<LaneNotice> merged = [];
            lock (sync)
            {
                dispatching.Remove(session); inFlight.ExceptWith(admitted);
                if (!parked.ContainsKey(session)) foreach (var member in handedOff) { fences.Remove((session, member.Header.Id)); }
                // Members still queued (trimmed, or no handoff) yield to a newer offer; a failed drop write never masks the result.
                try { if (!uncertain) foreach (var (_, id) in admitted) { Reconcile(session, id, merged); } }
                catch (Exception x) when (uncertain || x is MailboxDamagedException) { }
            }
            foreach (var n in merged) { notice(n); }
        }

        // Raised after this method has left the scheduler lock; the sink keeps it for a later re-offer (S5).
        void Unconfirmed(DeliveryHeader header) =>
            notice(new(session, header, $"Target {session}: handoff unconfirmed; no retry.", DeliveryNoticeCause.Unconfirmed));
    }

    // #6258: the Offer's "accepted" line is not delivery; each typed request gets one line naming its journal outcome.
    static string Outcome(string session, DeliveryHeader header, DeliveryState? state, string? reason) =>
        $"lane deliver: to {session} request {header.Id}: {(state ?? DeliveryState.Unconfirmed).ToString().ToLowerInvariant()}"
        + (state != DeliveryState.Delivered && reason is { Length: > 0 } ? $" ({reason})" : "");

    // #5875: a head that alone exceeds the visible composer was retried every 2 s and held the lane forever.
    // Nothing was typed, so it is refused once, terminally, with a named code; later items drain.
    void RefuseTooLarge(string session, Item item)
    {
        lock (sync)
        {
            if (Head(session)?.Header.Id != item.Header.Id || !fences.TryGetValue((session, item.Header.Id), out var authority)) { return; }
            // A revocation since sizing keeps its own code: the next round drops it as revokedAuthority.
            if (authority.Revoked()) { return; }
            // Owner P0: a proven reader's mailbox takes it instead, owner words too; the next pass files it (MigrateToMailbox) and
            // the doorbell rings. Once only: if it is still typed and too large then, it is refused.
            if (item.Receiver is null && Mailbox?.Files(session) == true && oversize.Add(item.Header.Id)) { return; }
            var head = Head(session)!;
            Record(session, head.Header, head.Body, DeliveryState.Refused, "tooLargeToVerify");
            RemoveItem(session, head.Header.Id); fences.Remove((session, head.Header.Id));
        }
        notice(new(session, item.Header, $"Target {session}: refused id={item.Header.Id} reason=tooLargeToVerify.", DeliveryNoticeCause.TooLargeToVerify));
    }
}
