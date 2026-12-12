using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Contract;

// a1 conformance model (§2, §3, §5), in memory, not the store. Readings: sequences start at 1 per (stream, epoch); qualified capabilities are
// selectable; only accepted person append/steer/answer advance the owner revision; EndTarget ends one (session, epoch). Deferred, so unsupported
// here: answers (binding, resolution: cut g), cancel dispatch (adapter cuts), launches (cut f), CloseGap and QueryOutcome.
public sealed class ReferenceInbox(string account, IInboxAdapter adapter, Func<DateTimeOffset> clock)
{
    sealed class Op(Envelope env, Receipt receipt) { public Envelope Env = env; public Receipt Receipt = receipt; }
    sealed class Window { public long Mark; public readonly HashSet<long> Ahead = []; } // contiguous watermark, accepted sequences above it
    readonly Dictionary<Guid, Op> ops = [];
    readonly Dictionary<Guid, (Origin Owner, long Epoch)> streams = [];
    readonly Dictionary<(Guid, long), Window> windows = [];
    readonly HashSet<(string, Guid?)> ended = [];
    readonly List<Origin?> revisions = []; // revisions[i] is the person whose accepted input produced owner revision i + 1
    readonly Lock gate = new(); // every state check and change; never held across an await

    public long OwnerRevision { get { lock (gate) { return revisions.Count; } } }
    // A runtime-UI or otherwise unattributed owner input (§2) advances the revision; no envelope can rebase over it.
    public void ObserveOwnerInput() { lock (gate) { revisions.Add(null); } }
    public async Task<(Receipt? Receipt, string? Refused)> AdmitAsync(EnvelopeFields body, Origin authenticatedOrigin)
    {
        var env = Envelope.Create(body, authenticatedOrigin);
        lock (gate)
        {
            if (Existing(env) is { } retained) { return retained; } // §2 recovery never depends on the runtime
        }
        var n = await Negotiate();
        lock (gate)
        {
            if (Existing(env) is { } existing) { return existing; }
            if (n is null) { return (null, "runtime-unreachable"); } // before custody; the sender keeps the operation and retries
            var refused = Envelope.Validate(env, account, clock()) ?? Sequence(env) ?? Fence.Check(env, State(n), Effective(env));
            if (refused is not null || Ended(env)) { return (refused is null ? new Receipt(TargetEnded) : null, refused); }
            if (env.Origin.Kind == OriginKind.Person && env.Fields.Verb is Verb.Append or Verb.Steer or Verb.Answer) { revisions.Add(env.Origin); }
            return Accept(env with { AcceptedAt = clock() }, new(env.Fields.Verb == Verb.CancelTurn ? CancelRequested : Queued));
        }
    }

    public async Task<Receipt> DispatchAsync(Guid operationId)
    {
        Op op;
        Receipt r, claim;
        lock (gate)
        {
            if (!ops.TryGetValue(operationId, out op!)) { throw new ArgumentException($"unknown operation {operationId}", nameof(operationId)); }
            r = op.Receipt;
            if (r.Reconciling || r.State is not (Queued or CancelRequested)) { return r; }
            if (op.Env.Fields.ExpiresAt <= clock()) { return op.Receipt = r.Move(Expired); }
            if (op.Env.Fields.SenderSequence - 1 > WindowOf(op.Env.Fields).Mark) { return op.Receipt = r with { Reason = "held:sequence-gap" }; }
        }
        var (f, n) = (op.Env.Fields, await Negotiate());
        lock (gate)
        {
            if (!ReferenceEquals(op.Receipt, r)) { return op.Receipt; }
            if (n is null) { return op.Receipt = r with { Reason = "held:runtime-unreachable" }; }
            if (f.ExpiresAt <= clock()) { return op.Receipt = r.Move(Expired); } // recheck: negotiation took time
            if (Fence.Check(op.Env, State(n), Effective(op.Env)) is { } stale) { return op.Receipt = r.Move(RejectedStale, stale); }
            if (ended.Contains((f.Destination.LogicalSessionId, n.RuntimeEpoch))) { return op.Receipt = r with { Reason = "held:target-ended" }; }
            var unsupported = f.Verb is Verb.Append or Verb.Steer ? n.Capabilities.Missing(op.Env) : Capabilities.Unsupported((Cap)(int)f.Verb);
            if (unsupported is not null) { return op.Receipt = r with { Reason = unsupported }; }
            // §3 dispatch intent: the claim is a possible effect, so duplicates, expiry and EndTarget leave it alone.
            claim = op.Receipt = r.Uncertain("dispatching");
        }
        AdapterResult result;
        try { result = await Call(op.Env); }
        catch (Exception error) when (error is not OutOfMemoryException) { return Complete(op, claim, r.Uncertain("outcome-unknown:" + error.GetType().Name)); }
        return Complete(op, claim, result switch
        {
            { Outcome: Outcome.Admitted } => r.Move(ProviderAdmitted, result.NativeId),
            { Outcome: Outcome.Stale, ProvenNoEffect: true } => r.Move(RejectedStale, result.Reason),
            { Outcome: Outcome.Refused or Outcome.Unsupported, ProvenNoEffect: true } => r with { Reason = result.Reason },
            _ => r.Uncertain(result.Reason ?? "outcome-unknown:" + result.Outcome),
        });
    }

    // Compare-and-set: only the claim that made the call may settle it.
    Receipt Complete(Op op, Receipt claim, Receipt next)
    {
        lock (gate) { return ReferenceEquals(op.Receipt, claim) ? op.Receipt = next : op.Receipt; }
    }

    // Proven runtime end settles never-dispatched work despite sequence gaps; effect gaps stay reconciling.
    public void EndTarget(string logicalSessionId, Guid runtimeEpoch)
    {
        lock (gate)
        {
            ended.Add((logicalSessionId, runtimeEpoch));
            foreach (var op in ops.Values.Where(o => o.Receipt is { Reconciling: false, State: Queued or CancelRequested } && Ended(o.Env))) { op.Receipt = op.Receipt.Move(TargetEnded); }
        }
    }

    bool Ended(Envelope e) => ended.Contains((e.Fields.Destination.LogicalSessionId, e.Fields.Destination.RuntimeEpoch));

    (Receipt? Receipt, string? Refused)? Existing(Envelope env) => ops.TryGetValue(env.Fields.OperationId, out var old)
        ? (old.Env.Fingerprint == env.Fingerprint ? old.Receipt : new Receipt(IdentityConflict), null) : null;

    (Receipt? Receipt, string? Refused) Accept(Envelope env, Receipt receipt)
    {
        (streams[env.Fields.StreamId], ops[env.Fields.OperationId]) = ((env.Origin, env.Fields.StreamEpoch), new Op(env, receipt));
        var w = WindowOf(env.Fields);
        for (w.Ahead.Add(env.Fields.SenderSequence); w.Ahead.Remove(w.Mark + 1); w.Mark++) { }
        return (receipt, null);
    }

    string? Sequence(Envelope e) => !streams.TryGetValue(e.Fields.StreamId, out var s) ? null // §2: rollover needs a closed, gap-free epoch
        : s.Owner != e.Origin || s.Epoch > e.Fields.StreamEpoch ? "foreign-or-stale-stream"
        : s.Epoch < e.Fields.StreamEpoch && (windows[(e.Fields.StreamId, s.Epoch)].Ahead.Count > 0
            || ops.Values.Any(o => o.Env.Fields.StreamId == e.Fields.StreamId && !o.Receipt.IsTerminal)) ? "stream-epoch-open"
        : e.Fields.SenderSequence <= WindowOf(e.Fields).Mark || WindowOf(e.Fields).Ahead.Contains(e.Fields.SenderSequence) ? "sequence-closed" : null;

    Window WindowOf(EnvelopeFields f) => windows.TryGetValue((f.StreamId, f.StreamEpoch), out var w) ? w : windows[(f.StreamId, f.StreamEpoch)] = new();

    // §2 person rule: a person's input may pass revisions produced only by that same person's accepted input; cancel never rebases.
    long? Effective(Envelope e) => e.Origin.Kind == OriginKind.Person && e.Fields.Verb != Verb.CancelTurn && e.Fields.ExpectedOwnerRevision is { } x
        && x <= OwnerRevision && revisions.Skip((int)x).All(o => o == e.Origin) ? OwnerRevision : e.Fields.ExpectedOwnerRevision;

    Task<AdapterResult> Call(Envelope e) => e.Fields.Verb == Verb.Steer ? adapter.SteerAsync(e, default) : adapter.SendAsync(e, default);

    // Negotiation precedes custody and any handoff, so a failure there has no effect and is reported, not thrown.
    async Task<Negotiation?> Negotiate()
    {
        try { return await adapter.NegotiateAsync(default); }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }
    FenceState State(Negotiation n) => new(n.RuntimeEpoch, n.Snapshot.TurnId, OwnerRevision, n.Snapshot.OpenQuestions);
}
