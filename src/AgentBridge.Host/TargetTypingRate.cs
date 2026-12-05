namespace AgentBridge.Host;

internal sealed class TargetTypingRate(TimeProvider time)
{
    public const int MaxPerMinute = 6;
    readonly Dictionary<string, Queue<long>> recent = new(StringComparer.Ordinal);

    public bool Allows(string target, bool spend = false)
    {
        lock (recent)
        {
            // Clock corrections must neither strand queued work nor release handoff slots early.
            var now = time.GetTimestamp();
            if (!recent.TryGetValue(target, out var queue)) { recent[target] = queue = new(); }
            while (queue.Count > 0 && time.GetElapsedTime(queue.Peek(), now) >= TimeSpan.FromMinutes(1)) { queue.Dequeue(); }
            if (queue.Count >= MaxPerMinute) { return false; }
            if (spend) { queue.Enqueue(now); }
            return true;
        }
    }
}
