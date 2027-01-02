using System.Collections.Concurrent;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using AgentBridge.Host.Fleet.Grants;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Host.Lite;

internal enum LaneStatus { Off, Refused, Ready, Stopped }

internal readonly record struct LaneResolution(LaneStatus Status, DeliveryLaneScheduler? Scheduler = null, string? Reason = null);

// #6335: the production mailbox submit seam the person paths (slices 3-5) ask before they type: Mailbox to offer the reply to
// the lane, Typed to keep today's path, Refused to send neither. A look only; the lane's Offer decides again under its lock.
internal interface IPersonMailbox { MessageRoute PersonRoute(DeliveryQueueItem item); }

// A scheduler notice with what the journal showed when it was raised. State is the journal's memory, not proof
// of durable acceptance: a refusal can have no record, and a failed append after a handoff reads Unconfirmed.
// Durable evidence is State not null with JournalUncertain false.
internal sealed record LaneNoticeEvent(LaneNotice Notice, DeliveryState? State, bool JournalUncertain);

// Composes the lane delivery path (docs/message-delivery.md, Phase 1) behind agentMessaging.laneDelivery AND
// liteKill.On. With either off, nothing here is built: no journal, no key, no scheduler. Only Resolve builds them.
// The journal cannot open: the lane refuses for the rest of this host run (a restart is the retry); there is no
// legacy idle-only fallback. Restart recovery rechecks the saved account/process against current host authority.
internal sealed class LaneComposition : IDisposable, IPersonMailbox
{
    readonly Func<AgentMessagingSettings> settings;
    readonly AsyncLocal<Lazy<AgentMessagingSettings>?> fenceSettings = new();
    readonly Func<bool> modeOn;
    readonly DeliveryGate gate;
    readonly ISessionReplier replier;
    readonly Func<DeliveryJournal> open;
    readonly Func<DeliveryJournal> openPriority;
    readonly Action<string> log;
    readonly Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)>? recovery;
    readonly Func<DeliveryQueueStore> openQueue;
    readonly string folder;
    readonly object sync = new();
    readonly object stopSync = new();
    readonly ConcurrentQueue<LaneNoticeEvent> pending = new();
    DeliveryJournal? journal;
    DeliveryJournal? priorityJournal;
    PriorityRun? priorityRun;
    MailboxDelivery? mailbox;
    ITimer? orphanSweep; // #8315
    long? recoveryProbe;
    ITimer? recoveryWake;
    bool disposed;
    DeliveryLaneScheduler? scheduler;
    Func<bool>? pumpAccepting;
    Func<(string Reason, DateTimeOffset Since)?>? pumpStopped;
    (string Reason, DateTimeOffset Since)? laneStopped;
    string? refusal;
    int draining;

    public LaneComposition(Func<AgentMessagingSettings> settings, Func<bool> modeOn, DeliveryGate gate, ISessionReplier replier,
        LaneScreens screens, string folder, Action<string> log, TimeProvider? time = null,
        Func<DeliveryJournal>? open = null, Func<DeliveryJournal>? openPriority = null,
        Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)>? recovery = null,
        Func<DeliveryQueueStore>? openQueue = null)
    {
        this.settings = settings;
        this.modeOn = modeOn;
        this.gate = gate;
        this.replier = replier;
        Screens = screens;
        this.log = log;
        this.recovery = recovery;
        this.folder = folder;
        this.openQueue = openQueue ?? (() => new DeliveryQueueStore(folder));
        Time = time ?? TimeProvider.System;
        TypingRate = new(Time);
        this.open = open ?? (() => new DeliveryJournal(Path.Combine(folder, "diagnostics-journal.jsonl"), log, Time));
        this.open = Attached(this.open);
        // Fresh authority per run; only settled, authenticated predecessor evidence can be retired.
        this.openPriority = openPriority ?? (() => (priorityRun = new(folder, journal!, log, Time)).Journal);
    }

    public TimeProvider Time { get; }
    // #737 S3: where the delivery journal's live transitions leave content-free records, repeat-capped; null records nothing.
    // Only this run's main journal records: the priority journal's authority evidence is not delivery.
    internal IDiagnosticsJournal? Diagnostics { get; init; }
    RepeatCappedJournal? capped;

    Func<DeliveryJournal> Attached(Func<DeliveryJournal> opener) => () =>
    {
        var journal = opener();
        if (Diagnostics is { } sink) { journal.Diagnostics = capped ??= new RepeatCappedJournal(sink, Time); }
        return journal;
    };

    internal Func<string?>? ReceivingAccount { get; init; }
    internal Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)>? OwnerRecovery { get; set; }
    // Test seam: runs as a recovery's open returns, before its targets are read.
    internal Action<LaneResolution>? RecoveryResolved { get; set; }
    // #5672: the same fence a restored item gets, so a relay offer is held to it at admission and drain too.
    internal Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)>? Recovery => recovery;
    // The same fence for the admission check only, where a displayed question queues the message; unset, it refuses.
    internal Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)>? RelayAdmission { get; init; }
    // #7468: the verified body digests of relay messages this lane took, for the sender's later direct probe.
    internal RelayBodyDigests RelayDigests { get; } = new();
    // #5865: the mailbox route over this run's journal; unset, nothing is mailboxed.
    internal Func<DeliveryJournal, Func<bool>, MailboxDelivery?>? OpenMailbox { get; init; }
    // The mailbox setting read without opening the lane, for a person route asked before the mailbox was ever opened.
    internal Func<bool>? MailboxOff { get; init; }
    // A stuck mailbox hold's flag (stuck session, text), offered to this host's Chief session if it runs one (LiteComposition).
    internal Action<string, string>? Flag { get; init; }
    // #9085: the target guard's refusal for a session (elevated, or unreadable), so its queue waits and says why.
    internal Func<string, string?>? TargetRefusal { get; init; }
    internal TargetTypingRate TypingRate { get; }

    // The screen snapshots the scheduler admits from; a pump awaits Screens.RefreshAsync(target) before it asks for a delivery.
    public LaneScreens Screens { get; }

    // Typed notices, in order, delivered by a drainer outside every scheduler and journal lock; subscribe once, for the host run.
    public event Action<LaneNoticeEvent>? Notices;

    // Accepted or recovered pending work wakes the pump outside the composition lock.
    public event Action<string>? Offered;

    public bool Enabled()
    {
        try { return modeOn() && ReadSettings().LaneDelivery; }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }

    internal AgentMessagingSettings ReadSettings() => fenceSettings.Value?.Value ?? settings();

    IDisposable BeginSettingsFence()
    {
        var before = fenceSettings.Value;
        fenceSettings.Value = new(settings);
        return new SettingsFence(() => fenceSettings.Value = before);
    }

    sealed class SettingsFence(Action restore) : IDisposable { public void Dispose() => restore(); }

    // agentMessaging.copilotBusyQueue (#6154) holds for every key choice and send under a fence; a setting that cannot be read is off.
    bool CopilotBusyQueue() { try { return ReadSettings().CopilotBusyQueue; } catch (Exception e) when (e is not OutOfMemoryException) { return false; } }

    IDisposable BeginFence()
    { var settings = BeginSettingsFence(); var busy = QueueSubmitPolicy.UseBusyQueue(CopilotBusyQueue()); return new SettingsFence(() => { busy.Dispose(); settings.Dispose(); }); }

    Func<ReplyRequest, CancellationToken, Task<ReplyResult>> WithBusyQueue(Func<ReplyRequest, CancellationToken, Task<ReplyResult>> dispatch) =>
        async (r, c) => { using var busy = QueueSubmitPolicy.UseBusyQueue(CopilotBusyQueue()); return await dispatch(r, c); };

    internal void ObservePump(Func<bool> accepting, Func<(string Reason, DateTimeOffset Since)?>? stopped = null)
    { lock (sync) { pumpAccepting = accepting; pumpStopped = stopped; } }
    internal bool Accepting { get { lock (sync) { return pumpAccepting?.Invoke() != false; } } }

    // Audit item 5: why and since when this host stopped lane delivery, or null while it delivers (or the lane is off).
    // The pump's stop is sticky for the host run; without a pump the lane's own doubt clears when it clears.
    internal (string Reason, DateTimeOffset Since)? DeliveryStopped
    {
        get
        {
            if (!Enabled()) { return null; }
            Func<(string, DateTimeOffset)?>? pump;
            lock (sync) { pump = pumpStopped; }
            // A journal failure after a worker stop is the stickier cause; keep the first stop time.
            if (pump?.Invoke() is { } stop) { return stop.Item1 == "worker" && JournalUncertain ? ("journal", stop.Item2) : stop; }
            NoteStop();
            lock (sync) { return laneStopped; }
        }
    }

    // #8536: the doorbell-off code for a session's receipt (LiteDoorbell), or null while it rings, the lane is off or its mailbox is not open.
    internal string? DoorbellOff(string session)
    {
        if (!Enabled()) { return null; }
        MailboxDelivery? mail;
        lock (sync) { mail = disposed ? null : mailbox; }
        return mail?.DoorbellOff(session);
    }

    internal DateTimeOffset? StoppedSince { get { lock (sync) { return laneStopped?.Since; } } }

    // Stamps the stop when an admission or journal write raises the doubt, not when health is next read; the first time is kept.
    // stopSync is outermost (never taken under sync, a scheduler or the gate) so concurrent notes cannot write a stale read.
    void NoteStop()
    {
        lock (stopSync) { var reason = Uncertain ? UncertainReason : null; lock (sync) { laneStopped = reason is null ? null : (reason, laneStopped?.Since ?? Time.GetUtcNow()); } }
    }

    // A scheduler's own doubt is raised with the gate's journal or worker doubt, so these two name every cause.
    internal string UncertainReason => gate.HasUncertainWorker && !JournalUncertain ? "worker" : "journal";

    public LaneResolution Resolve() => Resolve(null);

    // probe: the recovery stamp this open was asked under. A stop that lands after it is stamped did not probe, so the stamp is
    // rolled back under the same hold of the lock that saw the stop: a wake from calling the stop off must not see it (#7358).
    LaneResolution Resolve((long Stamp, long? Previous)? probe)
    {
        if (!Enabled()) { return new(LaneStatus.Off); }
        DeliveryLaneScheduler ready;
        lock (sync)
        {
            if (disposed) { return new(LaneStatus.Refused, null, "lane delivery is disposed"); }
            if (scheduler is not null) { return new(LaneStatus.Ready, scheduler); }
            if (!Accepting)
            {
                if (probe is { } p && recoveryProbe == p.Stamp) { recoveryProbe = p.Previous; }
                return new(LaneStatus.Stopped, null, "the lane pump is stopped");
            }
            if (refusal is not null) { return new(LaneStatus.Refused, null, refusal); }
            try
            {
                journal ??= open();
                priorityJournal = openPriority();
                priorityJournal.ReceivingAccount = ReceivingAccount;
                var queue = recovery is null && OwnerRecovery is null ? null : openQueue();
                queue?.CollectScratch(journal, log);
                scheduler = new(journal, gate, Screens.Get, (_, _, _) => Task.FromException(new InvalidOperationException("The lane sends only through its dispatcher.")),
                    Capture, Time, TypingRate, priorityJournal)
                { Dispatch = WithBusyQueue((r, c) => replier.ReplyAsync(r, null, c)), BeginFence = BeginFence, RefreshScreen = session => Screens.RefreshAsync(session), QueueStore = queue, Log = log, BatchDispatch = true, Adapter = Screens.Adapter, TargetFailure = Screens.TargetFailure, TargetRefusal = TargetRefusal, Mailbox = mailbox = OpenMailbox?.Invoke(journal, Enabled), Flag = Flag };
                if (mailbox is not null) { mailbox.ReaderChanged += ReaderChanged; }
                if (queue is not null)
                { scheduler.Restore(queue.ReadAll(log, journal.PayloadUnavailable), item => { var fence = item.Owner is not null ? OwnerRecovery?.Invoke(item) : recovery?.Invoke(item); return (() => Enabled() && fence?.Current() == true, () => fence?.Revoked() != false); }); orphanSweep = scheduler.StartOrphanSweep(); }
                RestoreResidues(scheduler);
                ready = scheduler;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                StopSweep();
                journal?.Dispose();
                priorityJournal?.Dispose();
                priorityRun?.Dispose();
                priorityJournal = null;
                journal = null;
                scheduler = null;
                refusal = "the delivery journal or queue could not be opened, so lane delivery is refused";
                log($"lane delivery refused for this run: the delivery journal or queue could not be opened ({e.GetType().Name}); there is no fallback");
                return new(LaneStatus.Refused, null, refusal);
            }
        }
        foreach (var target in ready.PendingTargets()) { Raise(Offered, target); }
        return new(LaneStatus.Ready, ready);
    }

    public DeliveryOfferStatus Offer(Guid request, string target, DeliverySender sender, string body, Func<bool> current,
        Func<bool>? revoked = null, DeliveryPriorityRequest? priority = null, GrantAudience? receiver = null,
        string? preview = null, DeliveryQueueItem? durable = null,
        Func<ReplyRequest, CancellationToken, Task<ReplyResult>>? dispatch = null, AgentPrincipal? verifiedPrincipal = null, Func<string, bool>? composerFit = null, bool recoverTyped = true, Action? mailing = null,
        Func<bool>? admissionCurrent = null, Func<bool>? trust = null)
    {
        var resolved = Resolve();
        if (resolved is not { Status: LaneStatus.Ready, Scheduler: { } lane })
        {
            var reason = resolved.Status == LaneStatus.Stopped ? "the lane pump is stopped" : "lane delivery is not available";
            return new(DeliveryOfferState.Refused, $"Target {target}: {reason}.",
                resolved.Status == LaneStatus.Stopped ? LiteCodes.LaneStopped : null);
        }
        var stopped = false;
        bool Admit()
        {
            stopped = !Accepting;
            return !stopped;
        }
        // Check the pump after the live authority fence, only for new admission: history and later typing fences ignore it.
        // #6154: a per-offer dispatch types outside the lane's own dispatch, so it carries the busy-queue setting too.
        var gated = dispatch is null ? null : WithBusyQueue(dispatch);
        DeliveryOfferStatus status;
        try
        {
            status = lane.Offer(request, target, sender, body, () => Enabled() && current(), revoked, priority, receiver,
                preview: preview, durable: durable, dispatch: gated, verifiedPrincipal: verifiedPrincipal, admitting: Admit, composerFit: composerFit, recoverTyped: recoverTyped, mailing: mailing,
                admissionCurrent: admissionCurrent is null ? null : () => Enabled() && admissionCurrent(), trust: trust);
        }
        finally { NoteStop(); }
        if (stopped && status.State == DeliveryOfferState.Refused)
        { return new(DeliveryOfferState.Refused, $"Target {target}: the lane pump is stopped; no new offer was accepted.", LiteCodes.LaneStopped); }
        if (status.State is DeliveryOfferState.Pending or DeliveryOfferState.Queued) { Raise(Offered, target); }
        return status;
    }

    // NoteStop reads the scheduler, whose admission takes sync; call it only after sync is released.
    internal object ChangePriority(string op, JsonElement data, Func<string?> account, GrantAudience receiver, Func<bool> person)
    {
        try { return ChangePriorityLocked(op, data, account, receiver, person); }
        finally { NoteStop(); }
    }

    object ChangePriorityLocked(string op, JsonElement data, Func<string?> account, GrantAudience receiver, Func<bool> person)
    {
        lock (sync)
        {
            var accepted = account();
            if (!person() || string.IsNullOrEmpty(accepted) || priorityJournal is null && Resolve().Status != LaneStatus.Ready)
            { throw new InvalidOperationException("refused: current person, account and available journal required"); }
            var now = Time.GetUtcNow();
            var sender = new DeliverySender(accepted, Owner: true);
            bool Current() => person() && account() == accepted;
            if (op == "priority.revoke")
            {
                var id = data.GetProperty("id").GetGuid();
                try { priorityJournal!.RevokePriority(id, sender, receiver, Current, now); }
                finally { if (priorityJournal!.Uncertain) { gate.MarkJournalUncertain(); } }
                return new { id, state = "revoked" };
            }
            var principal = data.GetProperty("principal").GetString() ?? "";
            var hourly = data.GetProperty("hourly").GetInt32();
            var minutes = data.GetProperty("minutes").GetInt32();
            if (op != "priority.issue" || minutes is < 1 or > 1440) { throw new ArgumentException("invalid priority capability"); }
            var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { principal, hourly, minutes }, ProtocolJson.Options)));
            var cap = new PriorityCapability(Guid.NewGuid(), principal, new(accepted, receiver.Device, "person:host-cli", now, digest),
                receiver, now, now.AddMinutes(minutes), hourly);
            try { priorityJournal!.IssuePriority(cap, sender, receiver, () => Enabled() && Current(), now); }
            finally { if (priorityJournal!.Uncertain) { gate.MarkJournalUncertain(); } }
            return cap;
        }
    }

    // Built observes only (it never opens a journal; r-l reads its request bindings); recovery probes can initialize a newly enabled lane.
    internal DeliveryLaneScheduler? Built { get { lock (sync) { return scheduler; } } }

    // #6401: the host's own interrupted pastes an earlier run left in a still-running process's box park that lane again, clear-only.
    // A record whose session is not seen yet waits in `unseenResidues` and is tried again when that session next changes (HasPending).
    // An unreadable store only loses that recovery; it never stops the lane opening.
    readonly Dictionary<string, PasteResidue> unseenResidues = new(StringComparer.Ordinal);
    void RestoreResidues(DeliveryLaneScheduler lane)
    {
        if (replier is not ReplyService { Residues: { } residues }) { return; }
        IReadOnlyList<PasteResidue> kept;
        try { kept = residues.All(); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"lane resume: kept proof could not be read ({e.GetType().Name}); none restored"); return; }
        foreach (var residue in kept) { TryResidue(lane, residue); }
    }

    void TryResidue(DeliveryLaneScheduler lane, PasteResidue residue)
    {
        if (replier is not ReplyService typist) { return; }
        var (resume, unseen) = typist.ResumeResidue(residue);
        if (unseen) { lock (sync) { unseenResidues[residue.Request] = residue; } }
        if (resume is not null) { lane.ParkResidue(residue.Session, resume); }
    }

    void RetryResidues(string session)
    {
        DeliveryLaneScheduler? lane; PasteResidue[] waiting;
        lock (sync)
        {
            if (unseenResidues.Count == 0 || scheduler is not { } built) { return; }
            // Claimed here, so concurrent callers never restore the same record twice; one still unseen is put back by TryResidue.
            (lane, waiting) = (built, [.. unseenResidues.Values.Where(r => r.Session == session)]);
            foreach (var residue in waiting) { unseenResidues.Remove(residue.Request); }
        }
        foreach (var residue in waiting) { TryResidue(lane, residue); }
    }
    internal string[] RecoverTargets()
    {
        if (recovery is null) { return []; }
        long now;
        long? previous;
        lock (sync)
        {
            if (disposed || !Accepting) { return []; }
            now = Time.GetTimestamp();
            previous = recoveryProbe;
            if (scheduler is null && recoveryProbe is { } at && Time.GetElapsedTime(at, now) < TimeSpan.FromSeconds(30))
            {
                recoveryWake ??= Time.CreateTimer(_ => RecoverLater(), null,
                    TimeSpan.FromSeconds(30) - Time.GetElapsedTime(at, now), Timeout.InfiniteTimeSpan);
                return [];
            }
            recoveryWake?.Dispose(); recoveryWake = null;
            recoveryProbe = now;
        }
        void RecoverLater()
        {
            lock (sync) { recoveryWake?.Dispose(); recoveryWake = null; }
            foreach (var target in RecoverTargets()) { Raise(Offered, target); }
        }
        var resolved = Resolve((now, previous));
        RecoveryResolved?.Invoke(resolved);
        return resolved.Scheduler?.PendingTargets() ?? [];
    }
    internal bool Initialized { get { lock (sync) { return recovery is null || scheduler is not null || refusal is not null; } } }

    // Warms the queue's payload files before the first open takes the lock; a failure only loses the warm.
    internal void Prefetch(Func<bool> stop)
    {
        if (Initialized || !Enabled()) { return; }
        try { DeliveryQueueStore.Prefetch(folder, stop); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"lane start: queued payloads not prefetched ({e.GetType().Name})"); }
    }

    public bool HasPending(string session) { RetryResidues(session); return Built?.HasPending(session) == true; }
    // Convert to headless: turning the lane off does not deliver what a built lane already accepted, so a built lane is counted and fenced
    // either way; with the lane off and never built nothing was accepted. Settings that cannot be read, or a lane that cannot be resolved,
    // cannot be counted, so it refuses.
    internal (string? Refusal, IDisposable? Hold) HoldForHeadless(string session)
    {
        const string unreadable = "the session's waiting console mail could not be read; try again later";
        bool on;
        try { on = modeOn() && ReadSettings().LaneDelivery; }
        catch (Exception e) when (e is not OutOfMemoryException) { return (unreadable, null); }
        if (!on) { return Built is { } built ? built.HoldForHeadless(session) : (null, null); }
        return Resolve() is { Status: LaneStatus.Ready, Scheduler: { } lane } ? lane.HoldForHeadless(session) : (unreadable, null);
    }
    internal string[] PendingTargets() => Built?.PendingTargets() ?? [];
    internal DateTimeOffset? WakeAt(string session) => Built?.WakeAt(session);
    internal bool Lingering(string session) => Built?.Lingering(session) == true;
    internal bool Sighting(string session) => Built?.Sighting(session) == true;

    internal QueueDeferral? ReadDeferral(string session)
    {
        var deferral = Built?.ReadDeferral(session);
        return deferral is not null && Enabled() ? deferral : null;
    }

    internal MailboxStuck? ReadStuck(string session) => Enabled() ? Built?.ReadStuck(session) : null;

    public SessionQueue ReadQueue(string session, string? cursor = null, string? request = null) =>
        Enabled() ? Built?.ReadQueue(session, cursor, request) ?? SessionQueue.Unavailable : SessionQueue.Unavailable;

    public QueueActionResult ActOnQueue(string session, string request, string action) =>
        !Enabled() || Built is not { } built ? new(QueueActionOutcome.Refused, "the delivery lane is not running") :
        action switch
        {
            SessionQueueActions.Promote => built.Promote(session, request),
            SessionQueueActions.Deliver => built.Promote(session, request, through: true),
            _ => built.Discard(session, request),
        };

    public bool JournalUncertain { get { lock (sync) { return journal?.Uncertain == true || priorityJournal?.Uncertain == true; } } }

    public bool Uncertain => gate.HasUncertainWorker || JournalUncertain || Built?.Uncertain == true;
    internal IDisposable? TryEnterDelivery() => gate.TryEnterDelivery();

    public DeliveryOfferStatus? Status(Guid request, string target, DeliverySender sender) => Built?.Query(request, target, sender);
    internal DeliveryOfferStatus? Replay(Guid request, string target, DeliverySender sender, string body) =>
        Built is { } lane && lane.BoundTarget(request, sender) is not null ? lane.Offer(request, target, sender, body, () => false) : null;

    // Read-only even with the lane switched off; never resend an accepted UUID through the legacy path after a restart.
    internal bool Saved(Guid request)
    {
        try { _ = File.GetAttributes(Path.Combine(folder, "delivery-queue", request.ToString("N") + ".bin")); return true; }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        // Delivery collects the payload, leaving only the journal's record (#6679 review): any mention of the UUID there
        // means the lane took it, and a journal that cannot be read fails closed rather than risk a second send.
        try
        {
            using var reader = new StreamReader(new FileStream(Path.Combine(folder, "delivery.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            var id = request.ToString("D");
            for (var line = reader.ReadLine(); line is not null; line = reader.ReadLine())
            { if (line.Contains(id, StringComparison.OrdinalIgnoreCase)) { return true; } }
            return false;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    // Typed while the mailbox is unwired, failed to open, or lane delivery or the mailbox setting is off (6191's behavior, unchanged),
    // or the lane would type it; Mailbox when it is chosen or the shared store refuses (the lane records that refusal, so the cap
    // holds on both routes); Refused, never offered or typed, when a wired lane with a live mailbox is refused, stopped or in doubt.
    public MessageRoute PersonRoute(DeliveryQueueItem item)
    {
        if (OpenMailbox is null) { return MessageRoute.Typed; }
        var status = Resolve().Status;
        if (status == LaneStatus.Off) { return MessageRoute.Typed; }
        MailboxDelivery? mail; bool gone;
        lock (sync) { (mail, gone) = (mailbox, disposed); }
        // A lane stopped before it first resolved never opened its mailbox, so the setting decides: off types, on refuses.
        if (status != LaneStatus.Ready || gone) { return mail is null && !gone && MailboxOff?.Invoke() == true ? MessageRoute.Typed : MessageRoute.Refused; }
        // A mailbox that failed to open leaves the lane typed (LiteReplyGate.Mailbox), as the setting off does.
        if (mail is null || mail.Off) { return MessageRoute.Typed; }
        // Resolve says Ready once the scheduler is built, even after the pump stops, so the pump and journal are asked again.
        if (!Accepting || Uncertain) { return MessageRoute.Refused; }
        // A lookup probes the store; only an admitted offer may trim retained bodies (#6335 review).
        return mail.Choose(item, probe: true) switch
        {
            { Route: MessageRoute.Refused, Code: null } => MessageRoute.Refused,
            { Route: MessageRoute.Mailbox or MessageRoute.Refused } => MessageRoute.Mailbox,
            _ => MessageRoute.Typed,
        };
    }

    // A host system notice (SystemNotices) files under the restart fence, so live and recovered reads judge it the same way.
    internal SystemNotice Notify(DeliveryQueueItem item, string key)
    {
        var resolved = Resolve();
        if (resolved is not { Status: LaneStatus.Ready, Scheduler: { } lane })
        { return SystemNotice.Unavailable(resolved.Status == LaneStatus.Stopped ? LiteCodes.LaneStopped : "laneUnavailable"); }
        if (recovery?.Invoke(item) is not { } fence) { return SystemNotice.Unavailable("noAuthority"); }
        using var admission = gate.TryEnterDelivery();
        if (admission is null) { return SystemNotice.Unavailable("deliveryHeld"); }
        if (!Accepting) { return SystemNotice.Unavailable(LiteCodes.LaneStopped); }
        SystemNotice filed;
        try { filed = lane.FileNotice(item, key, () => Enabled() && fence.Current(), fence.Revoked); }
        finally { NoteStop(); }
        if (filed.Outcome == SystemNoticeOutcome.Filed) { Raise(Offered, item.Target); }
        return filed;
    }

    DeliveryJournal? Known() { lock (sync) { return journal; } }

    // Loads this run's lane journal even with lane delivery off, so a person reply's history outlives a restart into an off lane.
    internal bool Recall()
    { lock (sync) { try { return !disposed && refusal is null && (journal ??= open()) is not null; } catch (Exception e) when (e is not OutOfMemoryException) { return false; } } }

    internal DeliveryTerminalOutcome? Terminal(Guid request, string target, DeliverySender sender) =>
        Recall() && Known() is { Uncertain: false } known ? known.Terminal(request, target, sender) : null;

    // Whether this run's lane journal knows the UUID, under any sender or route.
    internal bool Holds(Guid request) => Known() is { } known && (known.MailboxOwns(request) || known.Find(request) is not null);

    // Whether the UUID's record in this run's lane journal carries this normalized body: a repeat with other words is not it.
    internal bool SameBody(Guid request, string body) => Known() is { } known &&
        (known.Find(request) is { } record ? known.MatchesOffer(record, body) : known.MailboxOwns(request) && known.MailboxBody(request, body));

    internal bool SameMail(DeliveryQueueItem item) => Known()?.SameOffer(item, "owner", evenHeld: true, live: true) == true;

    // Whether the UUID was filed as mail, rather than queued to type.
    internal bool Mailed(Guid request) => Known()?.MailboxOwns(request) == true;
    internal Func<bool> MailedProbe(Guid request) { var known = Known(); return () => known?.MailboxOwns(request) == true; }

    // The scheduler can raise a notice while it holds its own lock, so subscribers are never called here.
    void Capture(LaneNotice notice)
    {
        DeliveryState? state = null;
        try { state = journal?.State(notice.Target, notice.Item.Id); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        pending.Enqueue(new(notice, state, journal?.Uncertain == true));
        if (Interlocked.CompareExchange(ref draining, 1, 0) == 0) { _ = Task.Run(Drain); }
    }

    void Drain()
    {
        do
        {
            while (pending.TryDequeue(out var notice))
            {
                log($"lane notice: target {notice.Notice.Target} id {notice.Notice.Item.Id} state {notice.State?.ToString() ?? "none"}: {notice.Notice.Reason}");
                if (Notices is { } handlers)
                {
                    foreach (var handler in handlers.GetInvocationList().Cast<Action<LaneNoticeEvent>>()) { Call(() => handler(notice)); }
                }
            }
            Volatile.Write(ref draining, 0);
        }
        while (!pending.IsEmpty && Interlocked.CompareExchange(ref draining, 1, 0) == 0);
    }

    void Raise(Action<string>? handlers, string target)
    {
        if (handlers is null) { return; }
        foreach (var handler in handlers.GetInvocationList().Cast<Action<string>>()) { Call(() => handler(target)); }
    }

    void Call(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"lane subscriber failed ({e.GetType().Name}); delivery is unaffected"); }
    }

    public void Dispose() { lock (sync) { disposed = true; recoveryWake?.Dispose(); recoveryWake = null; StopSweep(); journal?.Dispose(); priorityJournal?.Dispose(); priorityRun?.Dispose(); } }
    void ReaderChanged(string session)
    {
        bool owed; DeliveryLaneScheduler? lane;
        lock (sync) { if (disposed || mailbox is null) { return; } (owed, lane) = (mailbox.Owed(session) is not null, scheduler); }
        if (!owed && lane?.Probed(session) != true) { return; }
        Raise(Offered, session);
    }
    void StopSweep()
    {
        if (mailbox is not null) { mailbox.ReaderChanged -= ReaderChanged; }
        mailbox?.Sweep?.DisposeAsync().AsTask().GetAwaiter().GetResult(); mailbox = null;
        orphanSweep?.Dispose(); orphanSweep = null;
    } // waits out a running sweep
}
