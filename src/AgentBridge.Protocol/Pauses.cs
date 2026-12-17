namespace AgentBridge.Protocol;

// session.pause (ui.md §6.6.1 rule 7, Relieve): ends a session's agent process to free memory, as session.stop does
// (StopRequest, StopResult, the same confirm, refusals and audit), and keeps the session as paused on this host. A
// paused session is resumed with session.launch and resume set to its id; the host drops the paused mark once the
// session is live again. Only a person's devices pause, never an agent.
public static class Pauses
{
    public const string Op = "session.pause";
    public const string ListOp = "session.paused";
    public const string Capability = "sessions.pause";
    // A host keeps at most this many; the oldest goes first.
    public const int MaxPaused = 64;
}

// What session.paused answers: the sessions this host paused and has not seen live since, newest first.
public sealed record PausedList(IReadOnlyList<PausedSession> Sessions);

public sealed record PausedSession
{
    [Strict(Strictness.Identity)]
    public required string Id { get; init; }
    public required AgentKind Agent { get; init; }
    public string? Title { get; init; }
    public string? Cwd { get; init; }
    public required DateTimeOffset PausedAt { get; init; }
}
