namespace AgentBridge.Protocol;

public static class QueueRecovery
{
    public const string Op = "session.queue.resume";
}

public sealed record QueueResumeResult(string? Text = null, string? Refused = null);

public sealed record PendingMessage(
    [property: Strict(Strictness.Identity)] string Request,
    [property: Strict(Strictness.Security)] string Sender,
    DateTimeOffset QueuedAt, long AgeSeconds, string Priority, int SizeBytes, string Preview)
{
    public string? Text { get; init; }
}

public sealed record SessionQueue(bool Available, int Count, IReadOnlyList<PendingMessage> Messages, bool Truncated = false)
{
    public bool Durable { get; init; }
    public string? Next { get; init; }
    public static SessionQueue Unavailable { get; } = new(false, 0, []);
}
