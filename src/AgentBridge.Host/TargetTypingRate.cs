namespace AgentBridge.Host;

internal sealed class TargetTypingRate(TimeProvider time)
{
    public const int MaxPerMinute = 6;
    readonly Dictionary<string, Queue<DateTimeOffset>> recent = new(StringComparer.Ordinal);

    public bool Allows(string target, bool spend = false)
    {
        lock (recent)
        {
            var now = time.GetUtcNow();
            if (!recent.TryGetValue(target, out var queue)) { recent[target] = queue = new(); }
            while (queue.Count > 0 && now - queue.Peek() >= TimeSpan.FromMinutes(1)) { queue.Dequeue(); }
            if (queue.Count >= MaxPerMinute) { return false; }
            if (spend) { queue.Enqueue(now); }
            return true;
        }
    }
}
