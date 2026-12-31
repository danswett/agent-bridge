namespace AgentBridge.Protocol;

public sealed record PendingMessage(
    [property: Strict(Strictness.Identity)] string Request,
    [property: Strict(Strictness.Security)] string Sender,
    DateTimeOffset QueuedAt, long AgeSeconds, string Priority, int SizeBytes, string Preview)
{
    public string? Text { get; init; }
    // Host-verified, unlike `Sender`: true only for an entry the lane accepted as the owner's own message; absent otherwise.
    public bool? Owner { get; init; }
}

public sealed record SessionQueue(bool Available, int Count, IReadOnlyList<PendingMessage> Messages, bool Truncated = false)
{
    public bool Durable { get; init; }
    public string? Next { get; init; }
    public static SessionQueue Unavailable { get; } = new(false, 0, []);
}

// #4891: a person acts on one message waiting in a session's host lane. Each action has its own capability.
public static class SessionQueueActions
{
    public const string Op = "session.queue.action";
    public const string Discard = "discard";
    public const string DiscardCapability = "sessions.queue.discard";
    public const string Promote = "promote";
    public const string PromoteCapability = "sessions.queue.promote";
    // Deliver now: the named message and every one queued before it, as one batch the person saw.
    public const string Deliver = "deliver";
    public const string DeliverCapability = "sessions.queue.deliver";
}

public sealed record QueueActionRequest(string Id, string Request, string Action, string? Reason = null);
public sealed record QueueActionResult(QueueActionOutcome Outcome, string? Reason = null);

[UnknownAs(Failed)]
public enum QueueActionOutcome { Done, Gone, Refused, Failed }
