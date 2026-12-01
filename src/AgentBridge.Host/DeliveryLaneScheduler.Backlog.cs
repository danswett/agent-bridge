using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed partial class DeliveryLaneScheduler
{
    internal DeliveryBacklog Backlog(string target, LaneBacklogThresholds? thresholds = null)
    {
        lock (sync)
        {
            if (!sessions.TryGetValue(target, out var lanes)) { return DeliveryBacklog.Empty; }
            var depth = lanes.Urgent.Count + lanes.Queueable.Count;
            if (depth == 0) { return DeliveryBacklog.Empty; }
            var at = DateTimeOffset.MaxValue; HashSet<string> senders = new(StringComparer.Ordinal);
            foreach (var item in lanes.Urgent.Concat(lanes.Queueable))
            {
                if (item.Header.At < at) { at = item.Header.At; }
                senders.Add(item.Header.From.Split(" (", StringSplitOptions.None)[0]);
            }
            var oldest = Math.Max(0, (time.GetUtcNow() - at).TotalSeconds);
            return new(depth, oldest, senders.Count, (thresholds ?? new()).Classify(depth, oldest));
        }
    }
}
