namespace AgentBridge.Inbox.Contract;

public enum Support { Unsupported, Qualified, Supported }
public sealed record Capability(Support Level, string? Reason = null) { public static readonly Capability Supported = new(Support.Supported); }

// §5 declaration names; the first five mirror Verb and the next two Schedule.
public enum Cap
{
    Append, Steer, CancelTurn, Answer, LaunchInstruction, NextEligibleBoundary, NextTurn, SafePoints, SourceAttribution, KeyedIdempotence,
    DurableIngestionQuery, AppliedReceipt, EffectTimeFencing, CancelScope, ConcurrentOwnerInput, ResumeCursor, CrashDomain, Questions,
    AnswerResolution, StateEvents, NoEffectRefusal,
}

public sealed record Capabilities(IReadOnlyDictionary<Cap, Capability> Declared, int MaxInputBytes)
{
    public bool Allows(Cap name) => Declared.GetValueOrDefault(name) is { Level: not Support.Unsupported };
    // The first capability this work needs but the adapter did not declare; the core never falls back. Answers also need resolution evidence (§3);
    // a schedule picks a prompt boundary, so it binds appends and steers, never an answer to a question already open (headless ask_user Q2).
    public string? Missing(Envelope e)
    {
        var verb = (Cap)(int)e.Fields.Verb;
        var schedule = verb == Cap.Answer ? verb : Cap.NextEligibleBoundary + (int)e.Fields.Schedule;
        var cap = new[] { verb, verb == Cap.Answer ? Cap.AnswerResolution : verb, schedule }.FirstOrDefault(c => !Allows(c), (Cap)(-1));
        return cap >= 0 ? Unsupported(cap) : e.Fields.Payload.Length > MaxInputBytes ? "unsupported:max-input-bytes" : null;
    }
    public static string Unsupported(Cap cap) => "unsupported:" + string.Concat(cap.ToString().Select((c, i) => (i > 0 && char.IsUpper(c) ? "-" : "") + char.ToLowerInvariant(c)));
}

public enum Outcome { Admitted, Refused, Stale, Unsupported, Answered, Cancelled, AlreadyCompleted, CancelUnknown, Evidence, Unknown }
public enum CancelScope { Turn, Session }
// ProvenNoEffect qualifies Refused/Stale/Unsupported; without it the attempt may have had an effect.
public sealed record AdapterResult(Outcome Outcome, string? NativeId = null, string? Reason = null, bool ProvenNoEffect = false, ReceiptState? State = null);
public sealed record RuntimeSnapshot(string? TurnId, IReadOnlySet<Guid> OpenQuestions);
public sealed record Negotiation(Capabilities Capabilities, Guid RuntimeEpoch, RuntimeSnapshot Snapshot);
public sealed record RuntimeEvent(long Cursor, string Kind, Guid? OperationId, string? TurnId, Guid? QuestionId, ReceiptState? State);

public interface IInboxAdapter
{
    Task<Negotiation> NegotiateAsync(CancellationToken ct);
    Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct);
    Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct);
    Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct);
    Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct);
    IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct);
    Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct);
    Task QuiesceAsync(CancellationToken ct);
    Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct);
}

public sealed record FenceState(Guid RuntimeEpoch, string? TurnId, long OwnerRevision, IReadOnlySet<Guid> OpenQuestions);
public static class Fence
{
    // §5. The caller supplies the effective owner revision (§2 person rule); null means the envelope's expected revision.
    public static string? Check(Envelope e, FenceState state, long? effectiveOwnerRevision)
    {
        var f = e.Fields;
        return f.Destination.RuntimeEpoch is { } epoch && (e.IsTargeted || f.Destination.Mode == AddressMode.Exact) && epoch != state.RuntimeEpoch
                ? "stale:runtime-epoch"
            : !e.IsTargeted ? null
            : f.ExpectedTurnId != state.TurnId ? "stale:turn"
            : (effectiveOwnerRevision ?? f.ExpectedOwnerRevision) != state.OwnerRevision ? "stale:owner-revision"
            : f.Verb == Verb.Answer && !state.OpenQuestions.Contains(f.QuestionId!.Value) ? "stale:question" : null;
    }
}
