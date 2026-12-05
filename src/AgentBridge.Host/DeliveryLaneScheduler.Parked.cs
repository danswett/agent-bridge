using AgentBridge.Protocol;
namespace AgentBridge.Host;
internal sealed partial class DeliveryLaneScheduler
{
    sealed record Parked(Func<Task<string?>> Resume, string[] Headers, QueueDeferral Deferral);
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
                if (reason is not null) { parked[session] = entry with { Deferral = entry.Deferral with { Reason = reason, LaneError = reason } }; return LaneResult.Waiting; }
                if (Head(session) is not null) { deferrals[session] = new() { Snapshot = entry.Deferral }; }
                foreach (var id in entry.Headers) { fences.Remove((session, id)); }
                parked.Remove(session); return LaneResult.HandedOff;
            }
        }
        finally { lock (sync) { dispatching.Remove(session); } }
    }
}
