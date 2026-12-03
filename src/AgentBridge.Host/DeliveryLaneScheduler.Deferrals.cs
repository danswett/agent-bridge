using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    sealed class Deferral
    {
        public string? Reason;
        public DateTimeOffset Since;
        public long Started;
        public long? Logged;
        public QueueDeferral? Snapshot;
    }
    readonly Dictionary<string, Deferral> deferrals = new(StringComparer.Ordinal);
    internal Action<string>? LogDeferral { private get; init; }

    // Called under sync. Keep the log budget across readiness/reason changes.
    void NoteReadiness(string session, (bool? Idle, bool? Empty) box, bool ready)
    {
        if (!deferrals.TryGetValue(session, out var state))
        { if (ready) { return; } deferrals[session] = state = new(); }
        if (ready) { state.Reason = null; state.Snapshot = null; return; }
        var reason = box.Idle == false ? "busy" : box.Empty == false ? "composerNotEmpty" : "other";
        var now = time.GetUtcNow();
        var changed = state.Reason != reason;
        if (changed) { state.Reason = reason; state.Since = now; state.Started = time.GetTimestamp(); }
        var blocked = reason == "composerNotEmpty" && time.GetElapsedTime(state.Started) >= TimeSpan.FromMinutes(2);
        var log = state.Logged is not { } last || time.GetElapsedTime(last) >= TimeSpan.FromMinutes(1);
        if (log)
        {
            state.Logged = time.GetTimestamp();
            static string Reading(bool? value) => value?.ToString().ToLowerInvariant() ?? "unknown";
            LogDeferral?.Invoke($"lane deferred: target {session} reason={reason} idle={Reading(box.Idle)} composerEmpty={Reading(box.Empty)}");
        }
        if (changed || log || state.Snapshot?.DraftBlocked != blocked)
        {
            var lanes = sessions[session];
            var oldest = lanes.Urgent.Concat(lanes.Queueable).Min(i => i.Header.At);
            state.Snapshot = new(reason, state.Since, oldest, Math.Max(0, (long)(now - oldest).TotalSeconds), blocked);
        }
    }

    internal QueueDeferral? ReadDeferral(string session)
    {
        lock (sync) { return Head(session) is not null ? deferrals.GetValueOrDefault(session)?.Snapshot : null; }
    }
}
