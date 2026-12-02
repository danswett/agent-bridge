namespace AgentBridge.Protocol;

public sealed record PendingMessage(
    [property: Strict(Strictness.Identity)] string Request,
    [property: Strict(Strictness.Security)] string Sender,
    DateTimeOffset QueuedAt, long AgeSeconds, string Priority, int SizeBytes, string Preview);

public sealed record SessionQueue(bool Available, int Count, IReadOnlyList<PendingMessage> Messages, bool Truncated = false)
{
    public bool Durable => false;
    public static SessionQueue Unavailable { get; } = new(false, 0, []);
}
