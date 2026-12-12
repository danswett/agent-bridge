using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Contract;

// The a1 conformance model (§2, §3, §5): in memory, single-threaded, one adapter runtime; not the store. Readings: sequences start
// at 1 per (stream, epoch); qualified capabilities are selectable; owner revisions count accepted person append/steer/answer only.
// Deferred, so unsupported here: answers (binding, resolution: cut g), cancel dispatch (adapter cuts), launches (cut f), CloseGap and
// QueryOutcome. EndTarget ends one (session, epoch); epoch-less successor-allowed work waits for a successor.
public sealed class ReferenceInbox(string account, IInboxAdapter adapter, Func<DateTimeOffset> clock)
{
    sealed class Op(Envelope env, Receipt receipt) { public Envelope Env = env; public Receipt Receipt = receipt; }
    readonly Dictionary<Guid, Op> ops = [];
    readonly Dictionary<Guid, (Origin Owner, long Epoch)> streams = [];
    readonly Dictionary<(Guid, long), HashSet<long>> settled = [];
    readonly HashSet<(string, Guid?)> ended = [];
    readonly List<Origin> revisions = []; // revisions[i] is the person whose accepted input produced owner revision i + 1

    public long OwnerRevision => revisions.Count;

    public async Task<(Receipt? Receipt, string? Refused)> AdmitAsync(EnvelopeFields body, Origin authenticatedOrigin)
    {
        var env = Envelope.Create(body, authenticatedOrigin);
        if (Existing(env) is { } existing) { return existing; }
        var refused = Envelope.Validate(env, account, clock()) ?? Sequence(env) ?? Fence.Check(env, State(await Negotiate()), Effective(env));
        if (refused is not null || Ended(env)) { return (refused is null ? new Receipt(TargetEnded) : null, refused); }
        if (env.Origin.Kind == OriginKind.Person && env.Fields.Verb is Verb.Append or Verb.Steer or Verb.Answer) { revisions.Add(env.Origin); }
        return Accept(env with { AcceptedAt = clock() }, new(env.Fields.Verb == Verb.CancelTurn ? CancelRequested : Queued));
    }

    public async Task<Receipt> DispatchAsync(Guid operationId)
    {
        var op = ops[operationId];
        var (f, r) = (op.Env.Fields, op.Receipt);
        if (r.Reconciling || r.State is not (Queued or CancelRequested)) { return r; }
        if (f.ExpiresAt <= clock()) { return op.Receipt = r.Move(Expired); }
        if (Enumerable.Range(1, (int)f.SenderSequence - 1).Any(i => !Settled(f).Contains(i))) { return op.Receipt = r with { Reason = "held:sequence-gap" }; }
        var n = await Negotiate();
        if (Fence.Check(op.Env, State(n), Effective(op.Env)) is { } stale) { return op.Receipt = r.Move(RejectedStale, stale); }
        var unsupported = f.Verb is Verb.Append or Verb.Steer ? n.Capabilities.Missing(op.Env) : Capabilities.Unsupported((Cap)(int)f.Verb);
        if (unsupported is not null) { return op.Receipt = r with { Reason = unsupported }; }
        AdapterResult result;
        try { result = await Call(op.Env); }
        catch (Exception error) when (error is not OutOfMemoryException) { return op.Receipt = r.Uncertain("outcome-unknown:" + error.GetType().Name); }
        return op.Receipt = result switch
        {
            { Outcome: Outcome.Admitted } => r.Move(ProviderAdmitted, result.NativeId),
            { Outcome: Outcome.Stale, ProvenNoEffect: true } => r.Move(RejectedStale, result.Reason),
            { Outcome: Outcome.Refused or Outcome.Unsupported, ProvenNoEffect: true } => r with { Reason = result.Reason },
            _ => r.Uncertain(result.Reason ?? "outcome-unknown:" + result.Outcome),
        };
    }

    // Proven runtime end settles never-dispatched work despite sequence gaps; effect gaps stay reconciling.
    public void EndTarget(string logicalSessionId, Guid runtimeEpoch)
    {
        ended.Add((logicalSessionId, runtimeEpoch));
        foreach (var op in ops.Values.Where(o => o.Receipt is { Reconciling: false, State: Queued or CancelRequested } && Ended(o.Env))) { op.Receipt = op.Receipt.Move(TargetEnded); }
    }

    bool Ended(Envelope e) => ended.Contains((e.Fields.Destination.LogicalSessionId, e.Fields.Destination.RuntimeEpoch));

    (Receipt? Receipt, string? Refused)? Existing(Envelope env) => ops.TryGetValue(env.Fields.OperationId, out var old)
        ? (old.Env.Fingerprint == env.Fingerprint ? old.Receipt : new Receipt(IdentityConflict), null) : null;

    (Receipt? Receipt, string? Refused) Accept(Envelope env, Receipt receipt)
    {
        (streams[env.Fields.StreamId], ops[env.Fields.OperationId]) = ((env.Origin, env.Fields.StreamEpoch), new Op(env, receipt));
        Settled(env.Fields).Add(env.Fields.SenderSequence);
        return (receipt, null);
    }

    // §2: a new stream epoch needs the previous one gap-free with no non-terminal work.
    string? Sequence(Envelope e) => !streams.TryGetValue(e.Fields.StreamId, out var s) ? null
        : s.Owner != e.Origin || s.Epoch > e.Fields.StreamEpoch ? "foreign-or-stale-stream"
        : s.Epoch < e.Fields.StreamEpoch && (settled[(e.Fields.StreamId, s.Epoch)] is var old && old.Count != old.Max()
            || ops.Values.Any(o => o.Env.Fields.StreamId == e.Fields.StreamId && !o.Receipt.IsTerminal)) ? "stream-epoch-open"
        : Settled(e.Fields).Contains(e.Fields.SenderSequence) ? "sequence-closed" : null;

    HashSet<long> Settled(EnvelopeFields f) => settled.TryGetValue((f.StreamId, f.StreamEpoch), out var set) ? set : settled[(f.StreamId, f.StreamEpoch)] = [];

    // §2 person rule: a person's input may pass revisions produced only by that same person's accepted input; cancel never rebases.
    long? Effective(Envelope e) => e.Origin.Kind == OriginKind.Person && e.Fields.Verb != Verb.CancelTurn && e.Fields.ExpectedOwnerRevision is { } x
        && x <= OwnerRevision && revisions.Skip((int)x).All(o => o == e.Origin) ? OwnerRevision : e.Fields.ExpectedOwnerRevision;

    Task<AdapterResult> Call(Envelope e) => e.Fields.Verb == Verb.Steer ? adapter.SteerAsync(e, default) : adapter.SendAsync(e, default);

    Task<Negotiation> Negotiate() => adapter.NegotiateAsync(default);
    FenceState State(Negotiation n) => new(n.RuntimeEpoch, n.Snapshot.TurnId, OwnerRevision, n.Snapshot.OpenQuestions);
}
