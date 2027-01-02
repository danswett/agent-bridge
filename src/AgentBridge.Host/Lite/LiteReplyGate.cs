using System.Collections.Concurrent;
using System.Diagnostics;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

public static class LiteCodes
{
    public const string NotReplyTarget = "notReplyTarget";
    public const string Busy = "busy";
    public const string LaneStopped = "laneStopped";
    public const string ComposerNotEmpty = "composerNotEmpty";
    public const string NoSuchSession = "noSuchSession";
    // A node id could not be resolved because session discovery is held (docs/design/reply-deduplication.md): the
    // session may be live but not listed yet. Nothing was typed; a retry may deliver.
    public const string SessionResolutionIncomplete = "sessionResolutionIncomplete";
    // Busy-Claude queue (docs/message-delivery.md): a relay message to this session is still held, or the status store is full. Nothing was typed.
    // Neither is busy: busy triggers the one HA fallback, which would bypass the depth cap.
    public const string QueueHeld = "queueHeld";
    public const string StatusFull = "statusFull";
}

public sealed record GateDecision(bool Allowed, string? Code, string? Reason)
{
    public static GateDecision Allow() => new(true, null, null);
    public static GateDecision Refuse(string reason) => new(false, LiteCodes.NotReplyTarget, reason);
}

// Decides whether a session may be typed into by a verified lite message. The host composes
// every registered gate as OR (any Allowed wins). Receipt never depends on permission mode: a live launch here
// in any mode receives under the all-launched switch or the master-switch-plus-exact-id grant.
public interface IReplyTargetGate
{
    Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession);
}

// What this host knows of a session: the permission mode it launched it with, if it launched it.
public interface ILiteLaunches
{
    string? PermissionsOf(string session);
    string? LaunchSessionOf(string session) => null;
    // Permission text is not proof: only a live, verified isolation implementation may opt in.
    bool HasForcedAskProof(string session) => false;
}

// Registers the delivery routine's launched-session grant gate;
// the routine never names a gate itself.
public static class LiteComposition
{
    public static LiteDeliver Create(ISessionSource source, ISessionReplier replier, IConsoleInjector injector, Func<AgentMessagingSettings> currentSettings, Func<bool> modeOn, Func<string?> account, LaunchService launcher, string folder, P256KeyPair key, Action<string> log, SessionDrivers? drivers = null, DeliveryGate? gate = null, Func<string?>? readOnly = null, string? copilotHome = null, ITargetGuard? guard = null, IProcessInspector? processes = null, IInputOwnership? ownership = null,
        Func<ReplyRequest, string?, CancellationToken, Task<ReplyResult>>? inboxReply = null, AgentBridge.Host.Core.Diagnostics.IDiagnosticsJournal? diagnostics = null,
        Func<string, string, string?>? senderNames = null)
    {
        var launches = new LiteLaunchLog(id => LiveProcess(source, id), folder, key, log, ProcessEnded);
        launcher.SessionStarted += launches.Launched;
        launcher.SessionResumed += launches.Launched;
        source.Changed += (_, _) => launches.Prune();
        IReplyTargetGate[] gates = [new AllowlistedAllTargetsGate(launches, currentSettings)];
        // The lane (S4) exists only when the host supplies its delivery gate. It stays off until laneDelivery is on; the one pump
        // wakes on the composition's Offered event, and S6 owns stopping it.
        LaneComposition? lane = null; DeliveryDispatchPump? pump = null; LaneNoticeSink? notices = null; SystemNotices? system = null;
        Func<AgentMessagingSettings> fenceSettings = () => lane is null ? currentSettings() : lane.ReadSettings();
        // #6392: restrictions come from the fence's one settings snapshot, not a config.json read per member.
        Func<bool> open = () => fenceSettings().RestrictionsOff;
        gates = [.. gates, new RestrictionsOffGate(open, currentSettings)];
        var targetFence = TargetFence(launches, fenceSettings, modeOn, open);
        InboxReadOps? inbox = null;
        if (gate is not null)
        {
            // O1 (amendment a): a relay item also needs its sender host still pinned in this account's own-peer record.
            var trusted = RelayTrust(modeOn, () => fenceSettings().RemoteEnabled, new OwnLitePeers(new OwnPeers(folder, modeOn, account)));
            var recovery = RecoveryFence(source, targetFence, account, trusted);
            var mailRecovery = MailRecovery(recovery, () => lane?.OwnerRecovery, () => lane?.Enabled() == true);
            var adverts = new InboxReaderAdverts(source, folder); // a CLI read's proof outlives a host restart or update
            MailboxReader? reader = null;
            Func<string, string?>? typedRefusal = guard is null ? null : session => source.ProcessOf(session) is { } p ? guard.Refuse(p.Id) : null;
            inbox = new InboxReadOps(() => reader, adverts);
            lane = new LaneComposition(currentSettings, modeOn, gate, replier, LaneScreens.Create(source, injector, TimeProvider.System, log, ProcessEnded,
                new ComposerSamples(Path.Combine(folder, "logs", "composer-samples"), TimeProvider.System, copilotHome, log)), folder, log,
                recovery: recovery) { Diagnostics = diagnostics, TargetRefusal = typedRefusal, RelayAdmission = RecoveryFence(source, targetFence, account, trusted, admission: true), ReceivingAccount = account, MailboxOff = () => MailboxDelivery.IsOff(MailboxMode(folder, () => HostSettings.Load(folder).Settings.MessageDelivery, readOnly)), OpenMailbox = Mailbox(source, injector, folder, () => HostSettings.Load(folder).Settings.MessageDelivery, mailRecovery, account, gate, adverts,
                    opened => { opened.TypedRefusal = typedRefusal; reader = opened; inbox!.Signal(); }, TimeProvider.System, log, KeyFence(copilotHome, guard, processes, launcher.HeldForReply), readOnly,
                    id => launcher.IsFleetWorker(id, source.ProcessOf(id)), drivers, ownership, senderNames),
                // Owner (Dec 13): a stuck box is flagged to the Chief; until role send ships only this host's own Chief session is reached
                // (Chief S53, plan A), as ordinary agent-class mail from the host, so it is filed or typed like any other.
                Flag = (stuck, text) =>
                {
                    if (HostSettings.Load(folder).Settings.Agents.ChiefRole is not { } role ||
                        source.Snapshot().FirstOrDefault(s => launcher.LaunchRole(s.Id) == role)?.Id is not { } chief || chief == stuck ||
                        source.ProcessOf(chief) is not { } process) { log($"mailbox stuck: no Chief session on this host; logged only ({stuck})"); return; }
                    var request = Guid.NewGuid();
                    var item = new DeliveryQueueItem(request, chief, chief, new DeliverySender("agent-bridge-host"), text, account() ?? "", process, DateTimeOffset.UtcNow);
                    lane!.Offer(request, chief, item.Sender, text, () => true, durable: item);
                } };
            pump = new DeliveryDispatchPump(lane, source, log, startHeld: true);
            notices = new LaneNoticeSink(lane);
            system = new SystemNotices(lane, source, account, TimeProvider.System);
        }
        var busyStore = new BusyQueueStore(TimeProvider.System);
        return new LiteDeliver(gates, source, replier, injector, log, targetFence: targetFence, account: account) { Receiver = new(Wire.DeviceId(key.Public), Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))), Drivers = drivers, ClaudeBusyQueue = () => modeOn() && currentSettings().ClaudeBusyQueue, EmptyComposerOnly = StrictComposer(launches), BusyStore = busyStore, Watcher = new BusyQueueWatcher(busyStore, TimeProvider.System), ArmKeeper = new BusyQueueArmKeeper(busyStore, TimeProvider.System), Composition = lane, Pump = pump, Inbox = inbox,
            // L5 activation cut 2: mail to an inbox-owned session is an inbox append (HostInboxDelivery), never typed or put in the lane.
            InputOwnership = inboxReply is null ? null : ownership, InboxReply = inboxReply, Notices = notices, SystemNotices = system };
    }

    // #6215: owner mail (a queued owner reply filed because the composer could not show it) recovers on the owner queue's fence
    // behind the lane's switch, as its typed restore does; with no owner queue wired it is held, never judged by a Lite grant.
    internal static Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)> MailRecovery(
        Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)> lite, Func<Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)>?> owner,
        Func<bool> enabled) =>
        item => item.Owner is null ? lite(item) : owner() is { } fence && fence(item) is var (current, revoked) ? (() => enabled() && current(), revoked) : (() => false, () => false);

    // The doorbell label's senders (AttributedDoorbellComposer): each unread entry in the pointer's range, newest first, by the
    // fleet name of the agent that sent it ("{machine}/{session}"). Owner, system and script mail have no such name.
    internal static Func<string, long, long, IReadOnlyList<string?>>? Senders(DeliveryJournal journal, Func<string, string, string?>? names) =>
        names is null ? null : (session, first, last) => [.. journal.Mailbox(session).Where(e => e.State == "mailboxed" && e.M >= first && e.M <= last)
            .OrderByDescending(e => e.M).Select(e => e.Class == "agent" && e.Accepted.Mailbox!.SenderId is { } id && id.IndexOf('/') is > 0 and var at && at < id.Length - 1
                ? names(id[..at], id[(at + 1)..]) : null)];

    // The mailbox setting the lane runs: only the default profile on a writable host uses it; any other host is off.
    static string MailboxMode(string folder, Func<MessageDeliverySettings> settings, Func<string?>? readOnly) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) == "default" && readOnly?.Invoke() is null ? settings().Mailbox : MessageDeliverySettings.Off;

    // The lane's mailbox uses CLI-read and live MCP evidence; reads before the journal opens are unavailable.
    // A read-only host (settings or G5) mailboxes, serves and types nothing; a mailbox that fails to open leaves the lane typed.
    internal static Func<DeliveryJournal, Func<bool>, MailboxDelivery?> Mailbox(ISessionSource source, IConsoleInjector injector, string folder, Func<MessageDeliverySettings> settings,
        Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)> recovery, Func<string?> account, DeliveryGate gate,
        InboxReaderAdverts adverts, Action<MailboxReader> opened, TimeProvider time, Action<string> log, Func<string, SessionProcess, bool, bool> keys, Func<string?>? readOnly = null,
        Func<string, bool>? fleetLaunched = null, SessionDrivers? drivers = null, IInputOwnership? ownership = null, Func<string, string, string?>? senderNames = null) => (journal, on) =>
    {
        bool Writable() => readOnly?.Invoke() is null;
        var defaultProfile = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) == "default";
        var fleetDoubt = 0;
        bool Fleet(string session)
        {
            try { return fleetLaunched?.Invoke(session) == true; }
            catch (InvalidOperationException)
            {
                if (Interlocked.Exchange(ref fleetDoubt, 1) == 0) { log("mailbox fleet provenance unavailable; delivery stays typed"); }
                return false;
            }
        }
        try
        {
            var queue = new DeliveryQueueStore(folder);
            var store = new MailboxStore(folder, journal, queue, log, time, MailboxCaps.For(settings())) { Doubted = gate.MarkJournalUncertain };
            var readers = new ProvenReaderGate(adverts); // subscribed before any read can prove a reader
            var turns = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            // Chief S54: Claude Code rings too, under the composer's agents rules (CopilotDoorbellComposer.Agents.cs); Codex is never bound here.
            var composer = new CopilotDoorbellComposer(s => Writable() && source.GetForDelivery(s) is { ProcessId: not null } live && MailboxRouting.Rings(live.Agent) ? live : null, source.ProcessOf, new GateTrackedInjector(injector, gate), () => defaultProfile && Writable() && on(), keys, agents: true); // #6191: and the lane's switch
            // Owner, Dec 13: the doorbell's own lines are drawn as the mailbox's, never the person's (AttributedDoorbellComposer).
            var ringer = new DoorbellRinger(store, journal, drivers is null ? composer : new AttributedDoorbellComposer(composer, drivers, time, Senders(journal, senderNames)), time, log, gate, readers.Version, ownership);
            var delivery = new MailboxDelivery(() => on() ? MailboxMode(folder, settings, readOnly) : MessageDeliverySettings.Off, s => source.GetForDelivery(s)?.Agent ?? AgentKind.Unknown, Fleet, readers,
                store, ringer, journal, s => { var now = source.Get(s); if (now?.Activity?.Turn is { } turn) { turns[s] = turn; } else { turns.TryRemove(s, out _); } return now is null ? 0 : Consumed(now); },
                e => queue.TryLoad(e.Id) is { } item ? recovery(item) : null, s => store.Served?.Invoke(s) ?? new HashSet<Guid>())
            {
                // #6191: one capture whose transcript is read (a cold skim still parses the latest turns) and whose process is the ring's (#8927: within StartSlack).
                Seen = t => source.CaptureStopSafety()?.Sessions.FirstOrDefault(e => e.Session.Id == t.Session) is { TranscriptRead: true, Process: { StartedAt: { } } p, Session: { Activity: { } a } s }
                    && p.Is(t.Pid, t.StartedAt) ? (a.UserMessage, Consumed(s, a.Turn is { } turn && turns.TryGetValue(t.Session, out var before) && turn != before)) : null,
                Time = time, Current = adverts.Incarnation, Log = log, Ownership = ownership,
                Inherit = (e, retained) => queue.TryLoad(e.Id) is { } item && item.Process.StartedAt is { } was && source.ProcessOf(item.Target) is { Id: > 0, StartedAt: { } at } live &&
                    live != item.Process && was <= at
                    // #8824 review: the reader's same-offer rule, so a replaced queue payload never inherits the journal's authority.
                    && item.Request == e.Id && journal.SameOffer(item, e.Class) == true && MailboxStore.OwnerMatches(e.Class, item.Sender)
                    // #8824: a person reply filed this run keeps its session authority (PersonReplyMailbox), never a Lite grant.
                    && (retained && item.Sender.Owner && item.Owner is null && item.Relay != true ? RecoveryFence(source, _ => () => true, account) : recovery)(item with { Process = live }) is var r
                    // #8824: the rebuilt fence's revocations latch, except a later relaunch, which Current judges anew. Q19 P1: behind the lane's live switch, as the offer was.
                    ? (() => on() && r.Current(), () => r.Revoked() && (source.ProcessOf(item.Target) is not { Id: > 0, StartedAt: not null } now || now == live)) : null,
            };
            var self = new Lazy<AgentBridge.Local.PeerProcess?>(() => AgentBridge.Local.ProcessChain.Read(Environment.ProcessId).Processes.FirstOrDefault());
            opened(new MailboxReader(store, journal, queue, item => Writable() && delivery.Readable(item, () => recovery(item).Current()), () => source.Snapshot()
                .Select(s => source.ProcessOf(s.Id) is { } p ? new InboxSession(s.Id, p, account() ?? "") : null).OfType<InboxSession>().ToArray(), log) { Self = () => self.Value });
            delivery.Sweep = store.StartSweep(); // the lane drains it before it closes the journal
            return delivery;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            log($"mailbox unavailable; delivery stays typed ({e.GetType().Name})");
            return null;
        }
    };

    // A changed prompt identity proves a working user turn even when Activity retains an older notice.
    static long Consumed(Session s, bool prompted = false) => (s.Activity?.TurnCount ?? 0) + (s.Status == SessionStatus.Working && (s.Activity is { Notice: null } || prompted) ? 1 : 0);

    // #6191: ReplyService.FinalEffect per doorbell key: guard passes, the OS runs that incarnation, its transcript (the file read all along) is readable
    // with nothing asking. Later keys also need no person's prompt since the paste and, as ReplyService.Unchanged, the paste's file still ending exactly
    // at its complete boundary. One refusal spends the paste for good and reads the file afresh. Without a home, guard or process list nothing is keyed.
    internal static Func<string, SessionProcess, bool, bool> KeyFence(string? copilotHome, ITargetGuard? guard, IProcessInspector? processes, Func<string, string?>? launchHeld = null)
    {
        var keyed = new ConcurrentDictionary<string, Keyed>(StringComparer.Ordinal);
        return (session, p, paste) =>
        {
            if (guard is null || processes is null || p.StartedAt is not { } at || !Guid.TryParseExact(session, "D", out _)) { return false; }
            // Chief S54: a Claude Code incarnation's keys take its reply handoff's fence (ReplyService.AgentAsync): no launch holding it, the guard
            // passes and the OS runs that Claude process; the composer's own AgentHeld adds idle with no question on the same process.
            if (processes.GetAgentProcesses(AgentKind.Claude).Any(x => x.Id == p.Id && x.StartedAt == at))
            { return launchHeld?.Invoke(session) is null && guard.Refuse(p.Id) is null; }
            if (copilotHome is null) { return false; }
            var ok = launchHeld?.Invoke(session) is null && guard.Refuse(p.Id) is null && processes.GetAgentProcesses(AgentKind.Copilot).Any(x => x.Id == p.Id && x.StartedAt == at);
            var path = Path.Combine(copilotHome, "session-state", session, "events.jsonl");
            var k = keyed.AddOrUpdate(session, _ => new(p, path), (_, old) => old.Process == p ? old : new(p, path));
            lock (k)
            {
                try
                {
                    if (ok && Ends(path, k.Seen, null) && k.Input.Read() is { Readable: true, Asking: false, Resumed: false } state
                        && JsonlMark.Of(path, state.ScannedTo) is var mark && Ends(path, k.Seen, null))
                    {
                        k.Seen = mark;
                        if (paste && Ends(path, mark, state.ScannedTo)) { (k.Pasted, k.Mark) = (state.ScannedTo, mark); return true; }
                        if (!paste && k is { Pasted: { } from, Mark: { } held } && state.ScannedTo == from && CopilotPrompts.Since(path, from) is { Readable: true, Prompts.Count: 0 } since
                            && since.ScannedTo == from && Ends(path, held, from)) { return true; }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                (k.Pasted, k.Mark, k.Input, k.Seen) = (null, null, new(path), JsonlMark.Of(path, 0));
                return false;
            }
        };
    }

    static bool Ends(string path, JsonlMark mark, long? at) { using var stream = Jsonl.Open(path); return stream is not null && mark.Holds(stream) && stream.Length == (at ?? stream.Length); }

    // #6191: an incarnation's transcript, read on from where the last key left it as the reply path's, and the file and boundary of its paste.
    sealed class Keyed(SessionProcess process, string path)
    {
        public readonly SessionProcess Process = process;
        public CopilotInput Input = new(path); public JsonlMark Seen = JsonlMark.Of(path, 0);
        public long? Pasted; public JsonlMark? Mark;
    }

    // The relay trust a held relay item needs at drain and after a restart (RecoveryFence's relayTrusted): messaging on, remote
    // messaging enabled, and its sender host still pinned in this account's own-peer record (O1 amendment a). The saved item names
    // only the sender principal, so after a restart the host must still be pinned; the exact verified key is checked at drain.
    internal static Func<DeliveryQueueItem, bool> RelayTrust(Func<bool> modeOn, Func<bool> remoteEnabled, ILitePeers? pinned) =>
        item => modeOn() && remoteEnabled() && RelayMessageEvidence.SenderPinned(pinned, item.Sender.Id);

    internal static Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)> RecoveryFence(
        ISessionSource source, Func<string, Func<bool>> targetFence, Func<string?> account, Func<DeliveryQueueItem, bool>? relayTrusted = null, bool admission = false) => saved =>
    {
        bool Revoked() => account() is { Length: > 0 } signedIn && signedIn != saved.Account ||
            source.ProcessOf(saved.Target) is { Id: > 0, StartedAt: not null } process && process.Id != saved.Process.Id;
        // #8939 design note: the same pid with a start outside StartSlack is held (Current refuses it), not revoked.
        // #8927: the saved process is the live one within SessionProcess.StartSlack, so a restarted host's re-estimated start keeps it.
        bool Same(SessionProcess? now) => now is not null && now.Is(saved.Process.Id, saved.Process.StartedAt?.UtcTicks);
        // #5672: a relay item needs the kill and messaging trust switches, not launch records, and stays Copilot-only until the
        // Claude/Codex adapter owners land; without relayTrusted it never types. Its admission takes a question (and the Waiting
        // status a question sets), which defers typing.
        var asking = admission && saved.Relay == true;
        bool Trusted() => saved.Relay == true ? relayTrusted?.Invoke(saved) == true : targetFence(saved.Target)();
        bool Current() => account() == saved.Account && Trusted() &&
            Same(source.ProcessOf(saved.Target)) &&
            source.GetForDelivery(saved.Target) is { } live && (asking || live.Question is null) &&
            SubmitGuard.Supports(live.Agent) && (saved.Relay != true || live.Agent == AgentKind.Copilot) && live.ProcessId == saved.Process.Id &&
            (live.Status is SessionStatus.Idle or SessionStatus.Working || asking && live.Status == SessionStatus.Waiting) &&
            (saved.Address == saved.Target || LiteDeliver.FromNodeId(source, saved.Address, out _) == saved.Target);
        return (Current, Revoked);
    };

    // #6176: only a positive allow-all launch keeps the legacy screen rule; Ask or unknown needs an empty box. Tests wire this same rule.
    internal static Func<string, bool> StrictComposer(ILiteLaunches launches) => id => launches.PermissionsOf(id) != LaunchProtocol.AllowAll;

    internal static Func<string, Func<bool>> TargetFence(LiteLaunchLog launches, Func<AgentMessagingSettings> settings, Func<bool> modeOn, Func<bool>? open = null)
    {
        var all = new AllowlistedAllTargetsGate(launches, settings);
        return id =>
        {
            var admitted = launches.Capture(id);
            // Phase 1 (#6382): with agents.restrictions off any session is a target; the kill switch and the messaging switch still hold.
            return () => modeOn() && settings().RemoteEnabled && (open?.Invoke() == true
                || admitted is not null && launches.Capture(id) == admitted && all.Allows(id));
        };
    }

    internal static bool ProcessEnded(SessionProcess bound) => ProcessGone(bound) ?? false;

    // Null when the probe cannot tell (access denied, say): neither the exact process running nor a proven exit.
    internal static bool? ProcessGone(SessionProcess bound)
    {
        try
        {
            using var process = Process.GetProcessById(bound.Id);
            // #8939 design note: only a verified exit (or an absent pid, below) ends the record; a start mismatch is held, not pruned.
            // #8628: a live pid whose start is outside StartSlack (reuse) is unproved, so a seat neither runs on it nor ends.
            return process.HasExited ? true
                : bound.StartedAt is { } at && !SessionProcess.SameStart(at.UtcTicks, new DateTimeOffset(process.StartTime.ToUniversalTime()).UtcTicks) ? null : false;
        }
        catch (ArgumentException) { return true; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    internal static SessionProcess? LiveProcess(ISessionSource source, string id)
    {
        if (source.Get(id) is not { ProcessId: { } pid } || source.ProcessOf(id) is not { StartedAt: { } at } bound || bound.Id != pid) { return null; }
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && new DateTimeOffset(process.StartTime.ToUniversalTime()) == at ? bound : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }
}

// Governs only answering protected prompts in forced-ask sessions (no proof provider yet), never message receipt.
// The launch log alone cannot prove isolation, including after a restart.
public sealed class ForcedAskGate(ILiteLaunches launches) : IReplyTargetGate
{
    public Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession) =>
        Task.FromResult(Allows(targetSession) ? GateDecision.Allow() : GateDecision.Refuse("forcedAskUnproven"));

    internal bool Allows(string targetSession) =>
        launches.PermissionsOf(targetSession) == LaunchProtocol.Ask && launches.HasForcedAskProof(targetSession);
}

// Either the all-launched switch or the existing master-plus-list grant, for live launches here in any permission mode.
public sealed class AllowlistedAllTargetsGate(ILiteLaunches launches, Func<AgentMessagingSettings> currentSettings) : IReplyTargetGate
{
    public Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession)
        => Task.FromResult(Allows(targetSession) ? GateDecision.Allow() : GateDecision.Refuse("the session is not a live launch here with an enabled grant"));

    internal bool Allows(string targetSession)
    {
        var settings = currentSettings();
        return launches.PermissionsOf(targetSession) is LaunchProtocol.Ask or LaunchProtocol.AllowAll
            && settings.RemoteEnabled
            && (settings.AllowAllLaunchedTargets || (settings.AllowAllTargets
                && (settings.AllowAllTargetSessions.Contains(targetSession, StringComparer.Ordinal)
                    || launches.LaunchSessionOf(targetSession) is { } original && settings.AllowAllTargetSessions.Contains(original, StringComparer.Ordinal))));
    }
}

// Phase 1 (#6382): agents.restrictions off makes every session a target while messaging is on; the account check stays in LiteDeliver.
public sealed class RestrictionsOffGate(Func<bool> open, Func<AgentMessagingSettings> currentSettings) : IReplyTargetGate
{
    public Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession)
        => Task.FromResult(open() && currentSettings().RemoteEnabled ? GateDecision.Allow() : GateDecision.Refuse("agents.restrictions is on"));
}
