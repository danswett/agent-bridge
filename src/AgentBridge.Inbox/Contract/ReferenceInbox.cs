using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Contract;

// The a1 conformance model (§2, §3, §5): in memory, single-threaded, one adapter runtime; not the store.
// Readings: sequences start at 1 per (stream, epoch); qualified capabilities are selectable; owner revisions count only accepted
// person append/steer/answer (runtime-UI input: cut g); launch routing is unsupported here (cut f); CloseGap and QueryOutcome
// reconciliation follow in a later cut, so a gap holds later work until the missing sequence is accepted or the target ends.
public sealed class ReferenceInbox(string account, IInboxAdapter adapter, Func<DateTimeOffset> clock)
{
    sealed class Op(Envelope env, Receipt receipt) { public Envelope Env = env; public Receipt Receipt = receipt; }
    readonly Dictionary<Guid, Op> ops = [];
    readonly Dictionary<Guid, (Origin Owner, long Epoch)> streams = [];
    readonly Dictionary<(Guid, long), HashSet<long>> settled = [];
    readonly List<Origin> revisions = []; // revisions[i] is the person whose accepted input produced owner revision i + 1

    public long OwnerRevision => revisions.Count;

    public async Task<(Receipt? Receipt, string? Refused)> AdmitAsync(EnvelopeFields body, Origin authenticatedOrigin)
    {
        var env = Envelope.Create(body, authenticatedOrigin);
        if (Existing(env) is { } existing) { return existing; }
        var refused = Envelope.Validate(env, account, clock()) ?? Sequence(env) ?? Fence.Check(env, State(await Negotiate()), Effective(env));
        if (refused is not null) { return (null, refused); }
        if (env.Origin.Kind == OriginKind.Person && env.Fields.Verb is Verb.Append or Verb.Steer or Verb.Answer) { revisions.Add(env.Origin); }
        return Accept(env with { AcceptedAt = clock() }, new(env.Fields.Verb == Verb.CancelTurn ? CancelRequested : Queued));
    }

    public async Task<Receipt> DispatchAsync(Guid operationId)
    {
        var op = ops[operationId];
        var (f, r) = (op.Env.Fields, op.Receipt);
        if (r.Reconciling || r.State is not (Queued or CancelRequested)) { return r; }
        if (Enumerable.Range(1, (int)f.SenderSequence - 1).Any(i => !Settled(f).Contains(i))) { return op.Receipt = r with { Reason = "held:sequence-gap" }; }
        if (f.ExpiresAt <= clock()) { return op.Receipt = r.Move(Expired); }
        var n = await Negotiate();
        if (n.Capabilities.Missing(op.Env) is { } unsupported) { return op.Receipt = r with { Reason = unsupported }; }
        if (Fence.Check(op.Env, State(n), Effective(op.Env)) is { } stale) { return op.Receipt = r.Move(RejectedStale, stale); }
        AdapterResult result;
        try { result = await Call(op.Env); }
        catch (Exception error) when (error is not OutOfMemoryException) { return op.Receipt = r.Uncertain("outcome-unknown:" + error.GetType().Name); }
        // An unfenced abort settles only with complete owner-input observation and an unchanged epoch and revision afterwards.
        var cancelled = result.Outcome == Outcome.Cancelled && (n.Capabilities.Allows(Cap.EffectTimeFencing) || n.Capabilities.Allows(Cap.ConcurrentOwnerInput)
            && (await Negotiate()).RuntimeEpoch == f.Destination.RuntimeEpoch && OwnerRevision == f.ExpectedOwnerRevision);
        return op.Receipt = result switch
        {
            { Outcome: Outcome.Admitted or Outcome.Answered } => r.Move(ProviderAdmitted, result.NativeId),
            { Outcome: Outcome.Stale, ProvenNoEffect: true } => r.Move(RejectedStale, result.Reason),
            { Outcome: Outcome.Refused or Outcome.Unsupported, ProvenNoEffect: true } => r with { Reason = result.Reason },
            { Outcome: Outcome.AlreadyCompleted } => r.Move(AlreadyCompleted),
            _ when cancelled => r.Move(Cancelled),
            _ => r.Uncertain(result.Reason ?? "outcome-unknown:" + result.Outcome),
        };
    }

    // Proven runtime end settles never-dispatched work despite sequence gaps; effect gaps stay reconciling.
    public void EndTarget()
    {
        foreach (var op in ops.Values.Where(o => o.Receipt is { Reconciling: false, State: Queued or CancelRequested })) { op.Receipt = op.Receipt.Move(TargetEnded); }
    }

    (Receipt? Receipt, string? Refused)? Existing(Envelope env) => ops.TryGetValue(env.Fields.OperationId, out var old)
        ? (old.Env.Fingerprint == env.Fingerprint ? old.Receipt : new Receipt(IdentityConflict), null) : null;

    (Receipt? Receipt, string? Refused) Accept(Envelope env, Receipt receipt)
    {
        streams[env.Fields.StreamId] = (env.Origin, env.Fields.StreamEpoch);
        Settled(env.Fields).Add(env.Fields.SenderSequence);
        ops[env.Fields.OperationId] = new(env, receipt);
        return (receipt, null);
    }

    string? Sequence(Envelope e) => streams.TryGetValue(e.Fields.StreamId, out var s) && (s.Owner != e.Origin || s.Epoch > e.Fields.StreamEpoch)
        ? "foreign-or-stale-stream" : Settled(e.Fields).Contains(e.Fields.SenderSequence) ? "sequence-closed" : null;

    HashSet<long> Settled(EnvelopeFields f) => settled.TryGetValue((f.StreamId, f.StreamEpoch), out var set) ? set : settled[(f.StreamId, f.StreamEpoch)] = [];

    // §2 person rule: a person's input may pass revisions produced only by that same person's accepted input; cancel never rebases.
    long? Effective(Envelope e) => e.Origin.Kind == OriginKind.Person && e.Fields.Verb != Verb.CancelTurn && e.Fields.ExpectedOwnerRevision is { } x
        && x <= OwnerRevision && revisions.Skip((int)x).All(o => o == e.Origin) ? OwnerRevision : e.Fields.ExpectedOwnerRevision;

    Task<AdapterResult> Call(Envelope e) => e.Fields switch
    {
        { Verb: Verb.Append } => adapter.SendAsync(e, default),
        { Verb: Verb.Steer } => adapter.SteerAsync(e, default),
        { Verb: Verb.Answer, QuestionId: { } question } => adapter.AnswerAsync(question, e, default),
        { Verb: Verb.CancelTurn, Destination.RuntimeEpoch: { } epoch, ExpectedTurnId: { } turn, ExpectedOwnerRevision: { } revision } =>
            adapter.CancelAsync(e.Fields.OperationId, epoch, turn, revision, CancelScope.Turn, default),
        _ => Task.FromResult(new AdapterResult(Outcome.Unsupported, Reason: "unsupported:launch-routing", ProvenNoEffect: true)),
    };

    Task<Negotiation> Negotiate() => adapter.NegotiateAsync(default);
    FenceState State(Negotiation n) => new(n.RuntimeEpoch, n.Snapshot.TurnId, OwnerRevision, n.Snapshot.OpenQuestions);
}
