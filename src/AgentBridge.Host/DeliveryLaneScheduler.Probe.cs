using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Mailbox-default PR2 (docs/design/doorbell-mailbox-delivery.md, section 5; owner GO Dec 12, 2026): a covered, unproven Copilot
// incarnation on a healthy mailbox gets a probe line asking for an inbox read. A read proves the reader, so migration files the held
// backlog and the doorbell rings. Owner HOLD (Dec 13 12:50 PT): a full message is never typed as a fallback. Until the read, the
// incarnation's agent and system mail stays in custody and the probe is repeated every Reprobe, also when it did not fit the console.
// A proven reader's mail the mailbox could not file (full, below its disk floor) stays held too, and migration tries again every Refile.
// (Damaged mailbox history already holds its mail, and an uncertain journal stops the lane.) A hold still standing after StuckAfter is
// flagged once in the host log (session, reason, held count); owner words going first do not restart its clock. The setting turned off
// is the person's choice of the typed route, not a fallback, so it releases the hold. Owner words never wait, nor does a
// granted urgent item, which stays typed even for a proven reader.
internal sealed partial class DeliveryLaneScheduler
{
    internal static readonly TimeSpan Reprobe = TimeSpan.FromMinutes(10), StuckAfter = TimeSpan.FromMinutes(10), Refile = TimeSpan.FromMinutes(1);
    // Chief S54 P0: how long a probe whose Enter went may sit in an idle box before a bounded recovery submits or clears it.
    internal static readonly TimeSpan ProbeWindow = TimeSpan.FromMinutes(2);
    // #7838: how long unread mailbox mail of a live incarnation may sit unproven, with nothing held in the typed lane, before it is
    // probed: a reader that closes for a moment (its registration restarting) proves itself again first.
    internal static readonly TimeSpan StrandedAfter = TimeSpan.FromMinutes(2);
    readonly Dictionary<string, (DoorbellTarget Target, DateTimeOffset Since)> stranding = new(StringComparer.Ordinal);
    // When each incarnation's probe was typed (or found not to fit). In memory: a restarted host may probe once more.
    readonly Dictionary<DoorbellTarget, DateTimeOffset> probed = [];
    readonly HashSet<DoorbellTarget> unfit = [];
    // Each held session's current hold, for its once-only log lines.
    readonly Dictionary<string, (DoorbellTarget Target, string Reason, DateTimeOffset Since, bool Flagged)> holds = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateTimeOffset> refile = new(StringComparer.Ordinal);
    // Owner (Dec 13): a stuck box is flagged to the Chief. Until role send ships, only a host running the Chief's session sends it, one
    // system message per stuck session per FlagEvery (Chief S53, plan A); other hosts log only.
    internal static readonly TimeSpan FlagEvery = TimeSpan.FromHours(1);
    // (stuck session, text): offered to this host's Chief, outside the scheduler lock, by the composition (LiteComposition).
    internal Action<string, string>? Flag { get; init; }
    readonly Dictionary<string, DateTimeOffset> flagged = new(StringComparer.Ordinal);
    readonly List<(string Session, string Text)> flags = [];
    // Incarnations whose probe sits whole in the box without its Enter, to submit as the composer's own text.
    readonly HashSet<DoorbellTarget> leftover = [];
    // Chief S54 P0 (Dec 16): recoveries of a probe whose Enter went but still sits in an idle box past its window, per incarnation.
    readonly Dictionary<DoorbellTarget, int> swept = [];
    const int MaxSweeps = 2;
    // #7243 review P1: incarnations whose closed window a pass has already looked at with a fresh screen.
    readonly HashSet<DoorbellTarget> looked = [];

    // Under sync: the incarnation whose head item is held, whether a probe is owed now, and when the lane looks again. Null: not held.
    (DoorbellTarget Target, bool Owed, DateTimeOffset? Wake)? Probing(string session)
    {
        var held = Mailbox is not null && sessions.TryGetValue(session, out var lanes) && lanes.Urgent.Concat(lanes.Queueable).Any(i => i.Sender != DeliveryClass.Owner);
        // #7838: unread mailbox mail whose reader closed, with nothing in the typed lane, is held and probed the same way.
        var stranded = !held && Head(session) is null && Mailbox?.Stranded(session) is not null;
        if (Mailbox is not { } mail || !held && !stranded) { holds.Remove(session); refile.Remove(session); stranding.Remove(session); return null; }
        // Owner words (or a granted urgent item) at the head go first; the hold behind them keeps its clock and flag.
        if (held && Head(session) is not { Sender: not DeliveryClass.Owner, Receiver: null }) { return null; }
        var now = time.GetUtcNow();
        if (mail.Unproven(session) is { } target)
        {
            refile.Remove(session); // an unfiled hold whose reader closed is now the probe's
            if (!stranded) { stranding.Remove(session); }
            else if (!stranding.TryGetValue(session, out var since) || since.Target != target) { stranding[session] = (target, now); }
            if (stranded && now - stranding[session].Since < StrandedAfter) { return (target, false, stranding[session].Since + StrandedAfter); }
            Hold(session, target, unfit.Contains(target) ? "probe-unfit" : "reader-unproven", now);
            // #7243 review P1: the probe's recovery window wakes the lane before the next Reprobe, so a probe left in an idle box is
            // submitted or cleared after ProbeWindow and never shadowed by the owed fresh probe, which cannot paste into it.
            return probed.TryGetValue(target, out var at) && now - at < Reprobe
                ? (target, false, Recoverable(target) && now < at + ProbeWindow ? at + ProbeWindow : at + Reprobe) : (target, true, null);
        }
        stranding.Remove(session);
        if (!refile.ContainsKey(session)) { holds.Remove(session); }
        return null;
    }

    // Under sync, after this pass's migration: a proven reader's agent or system mail still in the lane is mail the mailbox could not
    // file (full, below its disk floor). It is held, never typed, and the lane looks again (and migrates again) every Refile.
    bool Unfiled(string session)
    {
        // Owner words (or a granted urgent item) at the head go first; the hold behind them keeps its clock (#7243 review).
        if (Head(session) is not { Sender: not DeliveryClass.Owner, Receiver: null }) { return false; }
        if (Mailbox?.Filing(session) is not { } target) { refile.Remove(session); return false; }
        var now = time.GetUtcNow();
        Hold(session, target, "mailbox-unfiled", now);
        if (!refile.TryGetValue(session, out var at) || at <= now) { refile[session] = now + Refile; }
        return true;
    }

    // Under sync: an unfiled hold is not pending work until its next look.
    bool Refiling(string session) => HeldUnfiled(session) && time.GetUtcNow() < refile[session];
    // Under sync: the head is held mail the mailbox could not file (owner words or a granted urgent item at the head are not).
    bool HeldUnfiled(string session) => refile.ContainsKey(session) && Head(session) is { Sender: not DeliveryClass.Owner, Receiver: null };

    // Under sync: logs a hold once when it starts (or its reason changes), and once more if it still stands after StuckAfter.
    void Hold(string session, DoorbellTarget target, string reason, DateTimeOffset now)
    {
        var count = sessions.TryGetValue(session, out var lanes) ? lanes.Urgent.Concat(lanes.Queueable).Count(i => i.Sender != DeliveryClass.Owner) : 0;
        if (count == 0 && Mailbox is { } mail) { count = mail.Unread(session); } // #7838: a stranded hold counts its unread mail
        if (!holds.TryGetValue(session, out var hold) || hold.Target != target || hold.Reason != reason)
        {
            holds[session] = hold = (target, reason, now, false);
            Mailbox?.Log?.Invoke($"mailbox hold: session={session} reason={reason} held={count}");
        }
        if (!hold.Flagged && now - hold.Since >= StuckAfter)
        {
            holds[session] = hold with { Flagged = true };
            Mailbox?.Log?.Invoke($"mailbox stuck: session={session} reason={reason} held={count} since={hold.Since:O}");
            FlagChief(session, reason, count, hold.Since, now);
        }
    }

    // Under sync: queues one flag per stuck session per FlagEvery; the next dispatch pass hands it to Flag outside the lock.
    void FlagChief(string session, string reason, int count, DateTimeOffset since, DateTimeOffset now)
    {
        if (Flag is null || flagged.TryGetValue(session, out var last) && now - last < FlagEvery) { return; }
        flagged[session] = now;
        flags.Add((session, $"agent-bridge-host: mailbox stuck: session {session} reason {reason}, {count} held since {since:O}. " +
            $"Nothing is typed; it is probed again every {Reprobe.TotalMinutes:0} minutes."));
    }

    // Outside the scheduler lock, at the start of a dispatch pass. A flag that cannot be offered is logged, never thrown into the pass.
    void SendFlags()
    {
        (string Session, string Text)[] due;
        lock (sync) { due = [.. flags]; flags.Clear(); }
        foreach (var (session, text) in due)
        {
            try { Flag!(session, text); }
            catch (Exception e) when (e is not OutOfMemoryException) { Mailbox?.Log?.Invoke($"mailbox stuck: flag to the Chief not offered ({e.GetType().Name})"); }
        }
    }

    // Under sync: a held head is not pending work; the pump looks again at the next probe.
    DateTimeOffset? ProbeWake(string session) => Probing(session) is { Owed: false, Wake: var wake } ? wake : null;

    // Under sync: a held head whose probe's window has closed is pending work while a recovery may be owed: once, for a fresh look
    // at the box, and then while the box last read holds words.
    bool RecoveryDue(string session) => Probing(session) is { Owed: false, Target: var target } && Recoverable(target) &&
        time.GetUtcNow() - probed[target] >= ProbeWindow && (!looked.Contains(target) || screen(session) is not { Idle: true, Empty: true });

    bool Recoverable(DoorbellTarget target) => probed.ContainsKey(target) && !unfit.Contains(target) && swept.GetValueOrDefault(target) < MaxSweeps;

    // A probe's answer wakes the lane for the mail it held, though nothing is mailboxed yet.
    internal bool Probed(string session)
    {
        lock (sync) { return Head(session) is not null && probed.Keys.Any(k => k.Session == session); }
    }

    // The probe's safe point, under a typed handoff's fences: admitted, no pending ring and an idle prompt of the same live Copilot
    // target (the composer pastes only into an empty box). A fresh probe needs the head to be deliverable as typed now (current,
    // unrevoked authority, no lapsed grant: an untrusted relay sender gets no probe either); recovery of a probe left
    // in the box without its Enter needs none, as it runs whatever the head (an owner item must not strand it). Claims the dispatch slot.
    (DoorbellTarget Target, bool Fresh)? ProbeReady(string session, bool admitted)
    {
        lock (sync)
        {
            using var snapshot = BeginFence?.Invoke();
            try
            {
                if (!admitted || uncertain || gate.HasUncertainWorker || dispatching.Contains(session) || parked.ContainsKey(session) ||
                    journal.Rings(session).Any(r => r.Pending) || TargetFailure?.Invoke(session) is not null || Adapter(session) != AgentKind.Copilot) { return null; }
                // A leftover is a recovery, owed or not: it pastes nothing new, and only its own words get a key. A recovery goes before an
                // owed fresh probe (#7243 review P1): the fresh one pastes only into an empty box, so it would shadow the recovery forever.
                var held = Probing(session);
                if (held is { Target: var seen } && probed.TryGetValue(seen, out var at) && time.GetUtcNow() - at >= ProbeWindow) { looked.Add(seen); }
                (DoorbellTarget Target, bool Fresh)? probe = Mailbox?.Current?.Invoke(session) is { } live && (leftover.Contains(live) || Unsubmitted(session, live)) ? (live, false)
                    : held is { Owed: true, Target: var owed } ? (owed, !leftover.Contains(owed)) : null;
                // #7838: a stranded hold has no typed head, so its unread mail's own authority decides, as the doorbell's does.
                if (probe is not { } p || p.Fresh && !(Head(session) is { } head ? ItemCurrent(session, head) : Mailbox!.Authorized(session)) ||
                    screen(session) is not { Idle: true }) { return null; }
                dispatching.Add(session);
                return p;
            }
            finally { LatchJournalUncertainty(); }
        }
    }

    // Under sync: this incarnation's probe went with its Enter, its window closed, and an idle box still holds words: the CLI may not
    // have taken it, so a bounded recovery submits or clears only the composer's own probe words (anything else gets no key).
    bool Unsubmitted(string session, DoorbellTarget live) =>
        probed.TryGetValue(live, out var at) && !unfit.Contains(live) && time.GetUtcNow() - at >= ProbeWindow &&
        swept.GetValueOrDefault(live) < MaxSweeps && screen(session) is { Idle: true, Empty: false };

    // Typed outside the scheduler lock, as a doorbell is. The window starts once the probe's Enter may have landed; a probe that
    // cannot fit this console ends probing for the incarnation. Null: nothing held, so this pass goes on to typed delivery.
    LaneResult? ProbeNow(string session, DoorbellTarget target, bool fresh, Func<Func<bool>, bool> fenced)
    {
        var keys = MailboxDelivery.ProbeKeys.None;
        bool landed; lock (sync) { landed = !fresh && !leftover.Contains(target); }
        try { keys = Mailbox!.Probe(target, () => fenced(() => screen(session) is { Idle: true, Empty: true }), () => fenced(() => true), fresh); }
        finally
        {
            lock (sync)
            {
                dispatching.Remove(session);
                leftover.RemoveWhere(k => k.Session == session && (k != target || keys is MailboxDelivery.ProbeKeys.Landed or MailboxDelivery.ProbeKeys.Unfit or MailboxDelivery.ProbeKeys.Cleared));
                if (keys == MailboxDelivery.ProbeKeys.Left) { leftover.Add(target); }
                // A leftover whose words have left an idle box (the person cleared it) is no longer one: an owed probe goes fresh next pass.
                else if (!fresh && !landed && keys == MailboxDelivery.ProbeKeys.None && screen(session) is { Idle: true, Empty: true }) { leftover.Remove(target); }
                foreach (var old in swept.Keys.Where(k => k.Session == session && k != target).ToArray()) { swept.Remove(old); }
                if (landed && keys != MailboxDelivery.ProbeKeys.None) { swept[target] = swept.GetValueOrDefault(target) + 1; }
                // A probe that does not fit this console, or one a recovery cleared, is tried again at the next Reprobe (the console may
                // widen); its mail stays held, never typed.
                if (keys is MailboxDelivery.ProbeKeys.Landed or MailboxDelivery.ProbeKeys.Cleared || fresh && keys == MailboxDelivery.ProbeKeys.Unfit)
                {
                    foreach (var old in probed.Keys.Where(k => k.Session == session).ToArray()) { probed.Remove(old); unfit.Remove(old); looked.Remove(old); }
                    probed[target] = time.GetUtcNow();
                    if (keys == MailboxDelivery.ProbeKeys.Unfit) { unfit.Add(target); }
                }
                LatchJournalUncertainty();
            }
        }
        return keys == MailboxDelivery.ProbeKeys.Landed ? LaneResult.HandedOff : fresh && keys != MailboxDelivery.ProbeKeys.Unfit ? LaneResult.Waiting : null;
    }
}