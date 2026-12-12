using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Host;

public enum HostPhase { Starting, Running, Quiescing, Stopped }

// Pending is host status beside the receipt, never a receipt state: a reply carrying it with no receipt took no custody.
public sealed record HostReply(Receipt? Receipt, long Revision = 0, string? Refused = null, string? Pending = null, TimeSpan? RetryAfter = null);

// e custody/restart core (§3, §7.3, §7.5) over the a2 store and one adapter. INERT: nothing constructs it yet. Messages only: Append is the one
// dispatched verb (steer/answer need the owner-revision fence of cut g, cancel its adapters); launch-once is cut f. Narrowest readings, open:
// - the §3 dispatch intent is the a1 claim, Queued + reconciling + reason "dispatching", committed with its outbox row before the adapter call;
//   at start every such claim belongs to a previous incarnation (this one has not dispatched) and becomes reason "reconciling:host-restart";
// - only a declared DurableIngestionQuery is asked; Evidence(state) settles forward, ProvenNoEffect clears intent for one redispatch, anything
//   else (or no declaration) leaves the operation reconciling with its body, never resent;
// - "pending: host-updating" is reported, with retryAfter, outside Running (Starting, Quiescing) for the in-process phase clock only, and
//   "pending: host-updating-overdue" after MaxRestartWindow; announced-generation records and Stopped responders are f-u/e-s;
// - the load scan enumerates operations from the outbox (no outbox GC exists yet); an op held behind a sequence gap is skipped, not rewritten.
public sealed class InboxHost : IDisposable
{
    /// <summary>§7: the 120 s restart target (quiesce 15 s + updater/new host 75 s + reattach/reconcile/dispatch 30 s), measured per phase.</summary>
    public static readonly TimeSpan MaxRestartWindow = TimeSpan.FromSeconds(120);
    public const string Dispatching = "dispatching", PossibleEffect = "reconciling:host-restart";
    public const string Updating = "pending: host-updating", Overdue = "pending: host-updating-overdue";

    readonly InboxStore store;
    readonly string account;
    readonly IInboxAdapter adapter;
    readonly Func<DateTimeOffset> clock;
    readonly Lock gate = new();
    HostPhase phase = HostPhase.Starting;
    DateTimeOffset phaseAt;

    // The host owns the store and disposes it; the adapter (the keeper's runtime) outlives any host incarnation.
    public InboxHost(InboxStore store, string account, IInboxAdapter adapter, Func<DateTimeOffset> clock) =>
        (this.store, this.account, this.adapter, this.clock, phaseAt) = (store, account, adapter, clock, clock());

    // Test-only crash points; internal, visible only to AgentBridge.Inbox.Tests.
    internal Action<string>? Fault { get; set; }
    internal InboxStore Store => store;
    public HostPhase Phase { get { lock (gate) { return phase; } } }

    // §7.5 reattach: mark the previous incarnation's claims, reconcile them where the adapter can answer, then dispatch never-handed-off work.
    public async Task StartAsync(CancellationToken ct = default)
    {
        var ops = store.Outbox(0).Select(o => o.Op).Distinct().ToList();
        foreach (var id in ops)
        {
            if (store.Outcome(id) is { Receipt: { Reconciling: true, Reason: Dispatching } r } o) { store.Transition(id, o.Revision, r with { Reason = PossibleEffect }); }
        }
        if (await Negotiate(ct) is { } n)
        {
            if (n.Capabilities.Allows(Cap.DurableIngestionQuery)) { foreach (var id in ops) { await ReconcileAsync(id, ct); } }
            foreach (var id in ops) { await DispatchAsync(id, ct); }
        }
        lock (gate) { (phase, phaseAt) = (HostPhase.Running, clock()); }
    }

    // §7.3: no new custody outside Running; an existing ID still gets its retained evidence (§2.4), with the truthful pending status.
    public HostReply Admit(Envelope env)
    {
        var (id, (pending, retryAfter)) = (env.Fields.OperationId, Window());
        var known = store.Outcome(id) is not null;
        if (!known && pending is not null) { return new(null, Pending: pending, RetryAfter: retryAfter); }
        if (!known && Envelope.Validate(env, account, clock()) is { } invalid) { return new(null, Refused: invalid); }
        var (receipt, refused) = store.Admit(env);
        if (receipt is null || receipt.State == IdentityConflict) { return new(receipt, Refused: refused); }
        return Reply(id);
    }

    public HostReply Query(Guid operationId) => Reply(operationId);

    public void Quiesce() { lock (gate) { if (phase != HostPhase.Stopped) { (phase, phaseAt) = (HostPhase.Quiescing, clock()); } } }

    // §3: claim before handoff, compare-and-set completion against the claim's revision; every write carries its outbox row.
    public async Task<HostReply> DispatchAsync(Guid operationId, CancellationToken ct = default)
    {
        if (Phase is HostPhase.Quiescing or HostPhase.Stopped) { return Reply(operationId); }
        if (store.Outcome(operationId) is not { Receipt: { State: Queued, Reconciling: false } r, Revision: var revision }
            || store.Load(operationId) is not { Fields.Verb: Verb.Append } env) { return Reply(operationId); }
        var f = env.Fields;
        if (f.ExpiresAt <= clock()) { return Settle(operationId, revision, r.Move(Expired)); }
        if (f.SenderSequence - 1 > store.Watermark(f.StreamId, f.StreamEpoch) || await Negotiate(ct) is not { } n) { return Reply(operationId); }
        if (Fence.Check(env, new(n.RuntimeEpoch, n.Snapshot.TurnId, 0, n.Snapshot.OpenQuestions), null) is { } stale) { return Settle(operationId, revision, r.Move(RejectedStale, stale)); }
        if (n.Capabilities.Missing(env) is { } unsupported) { return unsupported == r.Reason ? Reply(operationId) : Settle(operationId, revision, r with { Reason = unsupported }); }
        Fault?.Invoke("before-claim");
        if (store.Transition(operationId, revision, r.Uncertain(Dispatching)) is not null) { return Reply(operationId); } // another claim or settle won
        Fault?.Invoke("after-claim");
        AdapterResult result;
        try { result = await adapter.SendAsync(env, ct); }
        catch (Exception error) when (error is not OutOfMemoryException) { result = new(Outcome.Unknown, Reason: "outcome-unknown:" + error.GetType().Name); }
        Fault?.Invoke("after-call");
        var next = result switch
        {
            { Outcome: Outcome.Admitted } => r.Move(ProviderAdmitted, result.NativeId),
            { Outcome: Outcome.Stale, ProvenNoEffect: true } => r.Move(RejectedStale, result.Reason),
            { Outcome: Outcome.Refused or Outcome.Unsupported, ProvenNoEffect: true } => r with { Reason = result.Reason ?? "refused" },
            _ => r.Uncertain(result.Reason ?? "outcome-unknown:" + result.Outcome),
        };
        return Settle(operationId, revision + 1, next, result.ProvenNoEffect);
    }

    async Task ReconcileAsync(Guid id, CancellationToken ct)
    {
        if (store.Outcome(id) is not { Receipt: { Reconciling: true, IsTerminal: false } r, Revision: var revision }) { return; }
        AdapterResult q;
        try { q = await adapter.QueryOutcomeAsync(id, ct); }
        catch (Exception error) when (error is not OutOfMemoryException) { return; }
        var next = q is { Outcome: Outcome.Evidence, State: { } state } ? Forward(r, state)
            : q.ProvenNoEffect && r.State == Queued ? new Receipt(Queued) : null;
        if (next is not null) { store.Transition(id, revision, next, q.ProvenNoEffect); }
    }

    static Receipt? Forward(Receipt r, ReceiptState state)
    {
        try { return r.Move(state); } catch (InvalidOperationException) { return null; }
    }

    HostReply Settle(Guid id, long revision, Receipt next, bool provenNoEffect = false)
    {
        store.Transition(id, revision, next, provenNoEffect);
        return Reply(id);
    }

    HostReply Reply(Guid id)
    {
        if (store.Outcome(id) is not { } o) { return new(null, Refused: "unknown-operation"); }
        var (pending, retryAfter) = o.Receipt.IsTerminal ? (null, null) : Window();
        return new(o.Receipt, o.Revision, null, pending, retryAfter);
    }

    (string? Pending, TimeSpan? RetryAfter) Window()
    {
        lock (gate)
        {
            if (phase == HostPhase.Running) { return (null, null); }
            var left = phaseAt + MaxRestartWindow - clock();
            return left > TimeSpan.Zero ? (Updating, left) : (Overdue, null);
        }
    }

    // Negotiation precedes any handoff, so its failure has no effect: work stays queued or reconciling for the next pass.
    async Task<Negotiation?> Negotiate(CancellationToken ct)
    {
        try { return await adapter.NegotiateAsync(ct); }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    public void Dispose()
    {
        lock (gate) { phase = HostPhase.Stopped; }
        store.Dispose();
    }
}
