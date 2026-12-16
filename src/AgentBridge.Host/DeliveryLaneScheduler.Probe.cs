using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Mailbox-default PR2 (docs/design/doorbell-mailbox-delivery.md, section 5; owner GO Dec 12, 2026): a covered, unproven Copilot
// incarnation on a healthy mailbox gets one probe line asking for an inbox read, and its agent and system mail waits up to two
// minutes from that probe. A read proves the reader, so migration files the held backlog and the doorbell rings; with no read
// it is typed as before. Owner words never wait, nor does a granted urgent item, which stays typed even for a proven reader.
internal sealed partial class DeliveryLaneScheduler
{
    static readonly TimeSpan ProbeWindow = TimeSpan.FromMinutes(2);
    // When each incarnation's probe was typed. In memory: a restarted host may probe once more.
    readonly Dictionary<DoorbellTarget, DateTimeOffset> probed = [];
    // Incarnations whose probe sits whole in the box without its Enter, to submit as the composer's own text.
    readonly HashSet<DoorbellTarget> leftover = [];
    // Chief S54 P0 (Dec 16): recoveries of a probe whose Enter went but still sits in an idle box past its window, per incarnation.
    readonly Dictionary<DoorbellTarget, int> swept = [];
    const int MaxSweeps = 2;

    // Under sync: the incarnation whose head item waits, and whether its probe is still owed.
    (DoorbellTarget Target, bool Owed)? Probing(string session)
    {
        if (Head(session) is not { Sender: not DeliveryClass.Owner, Receiver: null } || Mailbox?.Unproven(session) is not { } target) { return null; }
        if (!probed.TryGetValue(target, out var at)) { return (target, true); }
        return time.GetUtcNow() - at < ProbeWindow ? (target, false) : null;
    }

    // Under sync: a typed probe's window is not pending work; the pump looks again when it closes.
    DateTimeOffset? ProbeWake(string session) => Probing(session) is { Owed: false, Target: var target } ? probed[target] + ProbeWindow : null;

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
                // A leftover is a recovery, owed or not: it pastes nothing new, and only its own words get a key.
                (DoorbellTarget Target, bool Fresh)? probe = Probing(session) is { Owed: true, Target: var owed } ? (owed, !leftover.Contains(owed))
                    : Mailbox?.Current?.Invoke(session) is { } live && (leftover.Contains(live) || Unsubmitted(session, live)) ? (live, false) : null;
                if (probe is not { } p || p.Fresh && !ItemCurrent(session, Head(session)!) ||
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
        probed.TryGetValue(live, out var at) && at != DateTimeOffset.MinValue && time.GetUtcNow() - at >= ProbeWindow &&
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
                // A cleared probe failed: probing ends for the incarnation, as an unfit one does, so its mail is typed and no probe loops.
                if (keys is MailboxDelivery.ProbeKeys.Landed or MailboxDelivery.ProbeKeys.Cleared || fresh && keys == MailboxDelivery.ProbeKeys.Unfit)
                {
                    foreach (var old in probed.Keys.Where(k => k.Session == session).ToArray()) { probed.Remove(old); }
                    probed[target] = keys == MailboxDelivery.ProbeKeys.Landed ? time.GetUtcNow() : DateTimeOffset.MinValue;
                }
                LatchJournalUncertainty();
            }
        }
        return keys == MailboxDelivery.ProbeKeys.Landed ? LaneResult.HandedOff : fresh && keys != MailboxDelivery.ProbeKeys.Unfit ? LaneResult.Waiting : null;
    }
}