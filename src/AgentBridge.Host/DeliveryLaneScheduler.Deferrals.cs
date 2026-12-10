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
        // Carried from a park: its error holds through the backlog drain after an empty reading (#6335 review).
        public bool Parked;
    }
    readonly Dictionary<string, Deferral> deferrals = new(StringComparer.Ordinal);

    // Called under sync; diagnostics consume the shared verdict, never infer composer contents.
    void NoteReadiness(string session, (bool? Idle, bool? Empty) box, bool ready)
    {
        if (!deferrals.TryGetValue(session, out var state))
        { if (ready) { return; } deferrals[session] = state = new(); }
        // A real ready reading saw the box empty, so a draft error goes; a synthetic one (no reading) or a parked one keeps it (#6335).
        if (ready) { state.Reason = null; state.Snapshot = state.Snapshot?.LaneError is null || box.Empty == true && !state.Parked ? null : state.Snapshot with { DraftBlocked = false }; return; }
        var reason = SubmitGuard.Cause(box.Idle, box.Empty);
        var now = time.GetUtcNow();
        var changed = state.Reason != reason || time.GetElapsedTime(state.Observed) > ObservationLifetime;
        if (changed) { state.Reason = reason; state.Since = now; state.Started = time.GetTimestamp(); }
        state.Observed = time.GetTimestamp();
        var blocked = reason == "composerNotEmpty" && time.GetElapsedTime(state.Started) >= TimeSpan.FromMinutes(2);
        var refresh = state.Updated is not { } last || time.GetElapsedTime(last) >= TimeSpan.FromMinutes(1)
            || !state.Parked && box.Empty != false && state.Snapshot?.LaneError is not null; // a box not seen holding text drops a draft error at once, even mid-turn
        if (changed || refresh || state.Snapshot?.DraftBlocked != blocked)
        {
            state.Updated = time.GetTimestamp();
            var lanes = sessions[session];
            var oldest = lanes.Urgent.Concat(lanes.Queueable).Min(i => i.Header.At);
            // Only a box seen holding text is a draft to clear; a hidden box (a busy turn's footer) or an empty one is not (#6335).
            // A parked error stays through any reading, busy and empty included; only the episode's drain clears it (#6335 review).
            state.Snapshot = new(reason, state.Since, oldest, Math.Max(0, (long)(now - oldest).TotalSeconds), blocked)
            { LaneError = state.Parked ? state.Snapshot?.LaneError ?? (box.Empty == false ? "composer-unverified" : null)
                : box.Empty != false ? null : state.Snapshot?.LaneError ?? "composer-unverified" };
        }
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
            var count = sessions.TryGetValue(session, out var lanes) ? lanes.Urgent.Count + lanes.Queueable.Count : 0;
            return Head(session) is not null && deferrals.GetValueOrDefault(session) is { Snapshot: { } snapshot } state
                && (state.Snapshot?.LaneError is not null || time.GetElapsedTime(state.Observed) <= ObservationLifetime)
                    ? snapshot with { PendingCount = count } : null;
        }
    }
}
