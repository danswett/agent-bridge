using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    sealed record Parked(Func<Task<string?>> Resume, Action Release, DateTimeOffset Since)
    {
        public string Reason = "composer-unverified";
    }
    readonly Dictionary<string, Parked> parked = new(StringComparer.Ordinal);
    internal bool CanResume(string session) { lock (sync) { return parked.ContainsKey(session); } }

    async Task<LaneResult> ResumeParkedAsync(string session)
    {
        using var admission = gate.TryEnterDelivery();
        Parked entry;
        lock (sync)
        {
            if (admission is null || uncertain || dispatching.Contains(session) || !parked.TryGetValue(session, out entry!))
                return LaneResult.Waiting;
            dispatching.Add(session);
        }
        try
        {
            var reason = TargetFailure?.Invoke(session) is not null ? null : await entry.Resume();
            lock (sync)
            {
                if (reason is null) { entry.Release(); parked.Remove(session); return LaneResult.HandedOff; }
                entry.Reason = reason;
                return LaneResult.Waiting;
            }
        }
        finally { lock (sync) { dispatching.Remove(session); } }
    }

    QueueDeferral ParkedDeferral(Parked entry) =>
        new(entry.Reason, entry.Since, entry.Since, Math.Max(0, (long)(time.GetUtcNow() - entry.Since).TotalSeconds), false)
        { LaneError = entry.Reason };
}
