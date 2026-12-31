using AgentBridge.Protocol;
using AgentBridge.Host.Delivery;

namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    static readonly TimeSpan ObservationLifetime = TimeSpan.FromSeconds(10);
    sealed class Deferral
    {
        public string? Reason;
        public DateTimeOffset Since;
        public long Started;
        public long Observed;
        public long? Updated;
        public QueueDeferral? Snapshot;
        // Carried from a park: its error holds while the box cannot be read, and a positive empty reading ends it (#6806;
        // narrows the #6335 review, 47c26d49, which held it through the whole backlog drain).
        public bool Parked;
    }
    readonly Dictionary<string, Deferral> deferrals = new(StringComparer.Ordinal);

    // Called under sync; diagnostics consume the shared verdict, never infer composer contents.
    void NoteReadiness(string session, (bool? Idle, bool? Empty) box, bool ready)
    {
        // A synthetic ready (no reading) ends a stuck stretch only when no parked send waits behind the box (#7294 review).
        if (ready && (box != (null, null) || !Parks(session))) { boxHeld.Remove(session); }
        if (!deferrals.TryGetValue(session, out var state))
        { if (ready) { return; } deferrals[session] = state = new(); }
        // A real ready reading saw the box empty, so a draft error goes, parked or not; a synthetic one (no reading) keeps it (#6806).
        if (ready) { state.Reason = null; state.Snapshot = state.Snapshot?.LaneError is null || box.Empty == true ? null : state.Snapshot with { DraftBlocked = false }; return; }
        var reason = SubmitGuard.Cause(box.Idle, box.Empty);
        var now = time.GetUtcNow();
        var changed = state.Reason != reason || time.GetElapsedTime(state.Observed) > ObservationLifetime;
        if (changed) { state.Reason = reason; state.Since = now; state.Started = time.GetTimestamp(); }
        state.Observed = time.GetTimestamp();
        var blocked = reason == "composerNotEmpty" && time.GetElapsedTime(state.Started) >= TimeSpan.FromMinutes(2);
        WatchBox(session, box, reason);
        var refresh = state.Updated is not { } last || time.GetElapsedTime(last) >= TimeSpan.FromMinutes(1)
            || (state.Parked ? box.Empty == true : box.Empty != false) && state.Snapshot?.LaneError is not null; // a box not seen holding text drops a draft error at once, even mid-turn; a parked one needs a positive empty reading
        if (changed || refresh || state.Snapshot?.DraftBlocked != blocked)
        {
            state.Updated = time.GetTimestamp();
            var lanes = sessions[session];
            var oldest = lanes.Urgent.Concat(lanes.Queueable).Min(i => i.Header.At);
            // Only a box seen holding text is a draft to clear; a hidden box (a busy turn's footer) or an empty one is not (#6335).
            // A parked error stays while the box cannot be read (a busy footer hides it); a positive empty reading ends it (#6806).
            state.Snapshot = new(reason, state.Since, oldest, Math.Max(0, (long)(now - oldest).TotalSeconds), blocked)
            { LaneError = state.Parked ? box.Empty == true ? null : state.Snapshot?.LaneError ?? (box.Empty == false ? "composer-unverified" : null)
                : box.Empty != false ? null : state.Snapshot?.LaneError ?? "composer-unverified" };
        }
    }

    // Owner (Dec 14, three boxes stuck overnight: Chief, CI, Quality): typed words waiting (queued, or a parked send) behind a box every
    // look has seen holding text at a prompt since StuckAfter ago, however far apart the looks, are logged once and flagged to the Chief
    // (retried until the per-session FlagEvery throttle takes it). A busy turn or an empty box ends the stretch. Under sync.
    readonly Dictionary<string, (DateTimeOffset Since, bool Logged, bool Flagged)> boxHeld = new(StringComparer.Ordinal);
    bool Parks(string session) => parked.TryGetValue(session, out var park) && park.Sent.Length > 0;
    void WatchBox(string session, (bool? Idle, bool? Empty) box, string why)
    {
        var count = (sessions.TryGetValue(session, out var lanes) ? lanes.Urgent.Count + lanes.Queueable.Count : 0)
            + (parked.TryGetValue(session, out var park) ? park.Sent.Length : 0);
        if (count == 0 || box.Idle == false || box.Empty != false) { boxHeld.Remove(session); return; }
        var now = time.GetUtcNow();
        var held = boxHeld.TryGetValue(session, out var seen) ? seen : (Since: now, Logged: false, Flagged: false);
        if (now - held.Since >= StuckAfter)
        {
            if (!held.Logged) { (Log ?? Mailbox?.Log)?.Invoke($"typed stuck: session={session} reason={why} pending={count} since={held.Since:O}"); held.Logged = true; }
            held.Flagged = held.Flagged || QueueFlag(session, now, $"agent-bridge-host: input box stuck: session {session} has held text at its prompt " +
                $"since {held.Since:O}, so {count} message(s) wait to be typed. Clear the box at the machine.");
        }
        boxHeld[session] = held;
    }

    // Called under sync. A parked deferral was created at the interruption; its oldest item is the remaining queue's.
    // Age is whole minutes so repeated reads stay equal and do not republish the session every refresh.
    QueueDeferral Pending(string session, QueueDeferral deferral)
    {
        var pending = sessions.TryGetValue(session, out var lanes) ? lanes.Urgent.Concat(lanes.Queueable).Select(i => i.Header.At).ToArray() : [];
        var oldest = pending.Length > 0 ? pending.Min() : deferral.OldestPendingAt;
        return deferral with { PendingCount = pending.Length, OldestPendingAt = oldest, OldestAgeSeconds = Math.Max(0, (long)(time.GetUtcNow() - oldest).TotalMinutes * 60) };
    }

    internal QueueDeferral? ReadDeferral(string session)
    {
        lock (sync)
        {
            if (parked.TryGetValue(session, out var entry)) { return Pending(session, entry.Deferral); }
            if (RingDeferral(session) is { } ring) { return Pending(session, ring); }
            if (Head(session) is null && UnrungDeferral(session) is { } mail) { return mail; }
            var count = sessions.TryGetValue(session, out var lanes) ? lanes.Urgent.Count + lanes.Queueable.Count : 0;
            return Head(session) is not null && deferrals.GetValueOrDefault(session) is { Snapshot: { } snapshot } state
                && (state.Snapshot?.LaneError is not null || time.GetElapsedTime(state.Observed) <= ObservationLifetime)
                    ? snapshot with { PendingCount = count } : null;
        }
    }
}
