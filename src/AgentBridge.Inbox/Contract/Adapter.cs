namespace AgentBridge.Inbox.Contract;

public enum Support { Unsupported, Qualified, Supported }
public sealed record Capability(Support Level, string? Reason = null) { public static readonly Capability Supported = new(Support.Supported); }

// §5 declaration names; the first five mirror Verb and the next two Schedule.
public enum Cap
{
    Append, Steer, CancelTurn, Answer, LaunchInstruction, NextEligibleBoundary, NextTurn, SafePoints, SourceAttribution, KeyedIdempotence,
    DurableIngestionQuery, AppliedReceipt, EffectTimeFencing, CancelScope, ConcurrentOwnerInput, ResumeCursor, CrashDomain, Questions,
    AnswerResolution, StateEvents, NoEffectRefusal,
    // Steering (§5a): the adapter can say a turn is open only because background agents run, and can start a turn then. Last, so the
    // values above keep their numbers (Capabilities.Missing counts from them).
    BackgroundPhase,
}

// §5a, steering: where a session is, read at the moment of dispatch. Working: the main agent is in a turn. Background: a turn is still
// open only because background agents (sub-agents, delegates) run, and the main agent has finished; a person at a console would simply
// type now. An adapter that cannot tell Working from Background says Working, never Background: a message delivered "as a new turn"
// into a main agent still at work is the harm to avoid.
public enum TurnPhase { Idle, Working, Background }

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
// Stated: the adapter's own word for the phase. Left unsaid (every adapter before steering), an open turn is Working and none is Idle,
// so nothing reads as Background unless an adapter that can tell says so.
// Unshown: requests of the open turn that the adapter could not open as questions (it raised a request-unopened event for each), so
// nothing can answer them: the turn waits on them until it is cancelled or the runtime withdraws them. Zero for every adapter that
// has no such request.
public sealed record RuntimeSnapshot(string? TurnId, IReadOnlySet<Guid> OpenQuestions, TurnPhase? Stated = null, int Unshown = 0)
{
    public TurnPhase Phase => Stated ?? (TurnId is null ? TurnPhase.Idle : TurnPhase.Working);
}
public sealed record Negotiation(Capabilities Capabilities, Guid RuntimeEpoch, RuntimeSnapshot Snapshot);
public sealed record RuntimeEvent(long Cursor, string Kind, Guid? OperationId, string? TurnId, Guid? QuestionId, ReceiptState? State);

// §6: what an open question asks, said in one shape by any adapter, for a host that cannot read it from a transcript and has to
// show it to a person. A headless session's question exists only here: no console shows it. NativeId is the runtime's own id for
// what is asked (a tool call, an item), for a host to name it by. Kind is Form (the agent asks) or Approval (the agent wants to
// run something). An answer is one JSON object { "<field Name>": "<string>" | ["<strings>"] } naming every field; an approval has
// the one field Decision, whose answers are Allow and Deny.
// Input: for an approval, the call exactly as the runtime wrote it (a command line, a file's changes), which is what an Allow lets
// run. Message never renders it, so whatever shows an approval to a person must show Input before it offers Allow, and must not
// offer Allow when it cannot show all of it: approving a call unseen is not an approval.
public sealed record AskedQuestion(string NativeId, AskedKind Kind, string Message, IReadOnlyList<AskedField> Fields, string? Input = null)
{
    public const string Decision = "decision", Allow = "Allow", Deny = "Deny";
    // Why this cannot be shown whole, or null. A question that cannot be shown whole must not be shown in part.
    public string? Invalid() =>
        string.IsNullOrWhiteSpace(NativeId) ? "asked:no-native-id"
        : Fields.Count == 0 ? "asked:no-fields"
        : Fields.Any(f => string.IsNullOrEmpty(f.Name)) ? "asked:field-without-a-name"
        : Fields.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Count ? "asked:field-names-repeat"
        : Fields.Any(f => f.Options.Any(o => string.IsNullOrEmpty(o.Value))) ? "asked:option-without-a-value"
        : Fields.Any(f => f.Type == AskedType.Multi && f.Options.Count == 0) ? "asked:multi-without-options"
        : Kind != AskedKind.Approval ? (Input is null ? null : "asked:input-on-a-form")
        : Input is not { Length: > 0 } ? "asked:approval-without-input"
        : Fields is [{ Name: Decision, Type: AskedType.Choice, AllowOther: false, Options: [{ Value: Allow }, { Value: Deny }] }] ? null : "asked:approval-is-allow-or-deny";
}
public enum AskedKind { Form, Approval }
public enum AskedType { Choice, Multi, Text }
// Name: the key this field's answer is given under. Choice: one of Options, or the person's own words when AllowOther. Multi: one or
// more of Options. Text: the person's own words (Options empty).
public sealed record AskedField(string Name, string? Title, string? Description, AskedType Type, IReadOnlyList<AskedOption> Options, bool AllowOther = false);
public sealed record AskedOption(string Value, string? Description = null);
// An adapter that can say what its open questions ask. Null: not open (closed, answered, or never opened).
public interface IQuestionSource { AskedQuestion? Asked(Guid questionId); }
// #8397: an adapter that can hold a prompt before writing it (ACP, behind the open turn). It calls BeforeWrite, when set, immediately
// before the first byte of an operation's prompt goes to the runtime, under none of its locks, and writes nothing unless the answer is
// true. The keeper journal commits its written mark there, so a journal row without the mark proves no byte left. BeforeWrite never throws.
// An adapter without this is treated as before: a submitting row of its may have been written.
public interface IWriteMarked { Func<Guid, bool>? BeforeWrite { get; set; } }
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
