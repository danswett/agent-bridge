using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Host;

public enum HostPhase { Starting, Running, Quiescing, Stopped }

// Pending is host status beside the receipt, never a receipt state: a reply carrying it with no receipt took no custody.
public sealed record HostReply(Receipt? Receipt, long Revision = 0, string? Refused = null, string? Pending = null, TimeSpan? RetryAfter = null);

// e custody/restart core (§3, §7.3, §7.5) over the a2 store and one adapter. INERT: nothing constructs it yet. Append and answer are the
// dispatched verbs (headless ask_user Q2: an answer goes to the adapter's AnswerAsync; steer needs the owner-revision fence of cut g, cancel its
// adapters); launch-once is cut f. Narrowest readings, open:
// - the §3 dispatch intent is the a1 claim, Queued + reconciling + reason "dispatching", committed with its outbox row before the adapter call;
//   StartAsync runs once and external dispatch waits for Running, so at start every persisted claim not in this incarnation's in-process live
//   set belongs to a previous incarnation and becomes reason "reconciling:host-restart";
// - only a declared DurableIngestionQuery is asked, for reconciling claims and retained admitted progress; Evidence(state) settles forward only,
//   ProvenNoEffect clears a queued or cancel-requested claim for one redispatch, anything else (or no declaration) leaves it reconciling with its body, never resent;
// - a proven no-effect refusal is retried at most MaxNoEffectRetries times, then held visibly ("held: ...") in custody for withdrawal, since
//   §1/§3 give no terminal for a refusal; dispatch stops early with an explicit revision-limit hold so the terminal revision always remains;
// - "pending: host-updating" is reported, with retryAfter, outside Running (Starting, Quiescing) for the in-process phase clock only, and
//   "pending: host-updating-overdue" after MaxRestartWindow; announced-generation records and Stopped responders are f-u/e-s;
// - the load scan enumerates operations from the outbox (no outbox GC exists yet); an op held behind a sequence gap is skipped, not rewritten.
public sealed class InboxHost : IDisposable
{
    /// <summary>§7: the 120 s restart target (quiesce 15 s + updater/new host 75 s + reattach/reconcile/dispatch 30 s), measured per phase.</summary>
    public static readonly TimeSpan MaxRestartWindow = TimeSpan.FromSeconds(120);
    public const string Dispatching = "dispatching", PossibleEffect = "reconciling:host-restart";
    public const string Updating = "pending: host-updating", Overdue = "pending: host-updating-overdue", Held = "held: ";
    public const int MaxNoEffectRetries = 3;
    // #8397: a prompt its dead keeper held unwritten is put back as queued with "resent:held-unwritten 1/1", once (MaxResends); after
    // that it is held visibly, as an exhausted refusal is, so keepers that keep dying on it cannot loop. One whose write had begun shows
    // "unknown:written-unconfirmed" and is never sent again.
    public const string Resent = "resent:held-unwritten", Unconfirmed = "unknown:written-unconfirmed";
    public const int MaxResends = 1;
    // Steered mail (an urgent append injected into a running turn) stays provider-admitted for good, as the runtime never shows it ingested; once
    // that turn has ended its receipt says so and is final (Receipt.IsTerminal): it holds no update or quota and is never asked about again.
    public const string SteerSettled = Receipt.SteerSettled;
    public static readonly TimeSpan CancelWait = TimeSpan.FromSeconds(60);

    readonly InboxStore store;
    readonly string account;
    readonly IInboxAdapter adapter;
    readonly Func<DateTimeOffset> clock;
    readonly string? session;
    readonly Lock gate = new();
    readonly HashSet<Guid> live = [];
    bool started;
    HostPhase phase = HostPhase.Starting;
    DateTimeOffset phaseAt;

    // The host owns the store and disposes it; the adapter (the keeper's runtime) outlives any host incarnation. With a session (L5: the keeper's own,
    // over that session's adapter), it reconciles and dispatches only operations addressed to that logical session: another session's claims belong
    // to its own keeper, live or not, and are never marked, reconciled or sent here.
    public InboxHost(InboxStore store, string account, IInboxAdapter adapter, Func<DateTimeOffset> clock, string? session = null) =>
        (this.store, this.account, this.adapter, this.clock, this.session, phaseAt) = (store, account, adapter, clock, session, clock());

    bool Mine(Guid id) => session is null || store.Load(id) is { } env && Mine(env);
    bool Mine(Envelope env) => session is null || env.Fields.Destination.LogicalSessionId == session;

    // Test-only crash points; internal, visible only to AgentBridge.Inbox.Tests.
    internal Action<string>? Fault { get; set; }
    internal InboxStore Store => store;
    public HostPhase Phase { get { lock (gate) { return phase; } } }

    // §7.5 reattach: mark the previous incarnation's claims, reconcile them where the adapter can answer, then dispatch never-handed-off work
    // (an unscoped host only; a session-scoped one leaves that to its keeper's ordered pass).
    // Runs once; external dispatch is refused until it finishes, and a claim in this incarnation's live set is never treated as foreign.
    public async Task StartAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            if (phase != HostPhase.Starting || started) { return; }
            started = true;
        }
        var ops = store.Outbox(0).Select(o => o.Op).Distinct().Where(Mine).ToList();
        foreach (var id in ops)
        {
            if (!Live(id) && store.Outcome(id) is { Receipt: { Reconciling: true, Reason: Dispatching } r } o) { store.Transition(id, o.Revision, r with { Reason = PossibleEffect }); }
        }
        if (await Negotiate(ct) is { } n)
        {
            await ReconcileAll(ops, n, ct);
            // A session-scoped host leaves the first dispatch to its keeper's ordered pass (KeeperDrain), whose retry barrier keeps later mail
            // from overtaking an operation that is still queued for a retry.
            if (session is null) { foreach (var id in ops) { await Dispatch(id, ct); } }
        }
        lock (gate) { if (phase == HostPhase.Starting) { (phase, phaseAt) = (HostPhase.Running, clock()); } }
    }

    bool Live(Guid id) { lock (gate) { return live.Contains(id); } }

    // §7.5 reattach retried, and retained progress kept moving (#7218 F1): on every keeper pass, the retained claims and admitted operations are
    // queried again, so a claim the start could not reconcile, and work the runtime has since ingested or finished, reach the durable receipt.
    // False when the runtime could not be negotiated, so the caller hands nothing off this pass either. Live claims stay excluded and the
    // evidence still moves receipts forward only; nothing is resent.
    public async Task<bool> ReconcileAsync(CancellationToken ct = default)
    {
        lock (gate) { if (phase != HostPhase.Running) { return true; } }
        if (await Negotiate(ct) is not { } n) { return false; }
        await ReconcileAll(store.Outbox(0).Select(o => o.Op).Distinct().Where(Mine).ToList(), n, ct);
        return true;
    }

    // Without a declared query nothing more can be learned, so that counts as complete; a query that threw is retried on a later attempt.
    async Task<bool> ReconcileAll(List<Guid> ops, Negotiation n, CancellationToken ct)
    {
        if (!n.Capabilities.Allows(Cap.DurableIngestionQuery)) { return true; }
        var complete = true;
        foreach (var id in ops) { complete &= await ReconcileAsync(id, ct); }
        return complete;
    }

    // §7.3: no new custody outside Running; an existing ID still gets its retained evidence (§2.4), with the truthful pending status.
    // The phase check and the custody commit share the gate, so no new operation is taken in after Quiesce returns.
    public HostReply Admit(Envelope env)
    {
        var id = env.Fields.OperationId;
        (Receipt? Receipt, string? Refused) admitted;
        lock (gate)
        {
            var (known, (pending, retryAfter)) = (store.Outcome(id) is not null, Window());
            if (!known && pending is not null) { return new(null, Pending: pending, RetryAfter: retryAfter); }
            if (!known && Envelope.Validate(env, account, clock()) is { } invalid) { return new(null, Refused: invalid); }
            Fault?.Invoke("before-admit");
            admitted = store.Admit(env);
        }
        var (receipt, refused) = admitted;
        if (receipt is null || receipt.State == IdentityConflict) { return new(receipt, Refused: refused); }
        return Reply(id);
    }

    public HostReply Query(Guid operationId) => Reply(operationId);

    public void Quiesce() { lock (gate) { if (phase != HostPhase.Stopped) { (phase, phaseAt) = (HostPhase.Quiescing, clock()); } } }

    // §3: claim before handoff, compare-and-set completion against the claim's revision; every write carries its outbox row.
    public Task<HostReply> DispatchAsync(Guid operationId, CancellationToken ct = default) =>
        Phase == HostPhase.Running ? Dispatch(operationId, ct) : Task.FromResult(Reply(operationId));

    // One in-process claimant per operation from claim to completion, so neither a second dispatcher nor reconciliation can act on a live claim.
    async Task<HostReply> Dispatch(Guid operationId, CancellationToken ct)
    {
        lock (gate) { if (!live.Add(operationId)) { return Reply(operationId); } }
        try { return await DispatchOwned(operationId, ct); }
        finally { lock (gate) { live.Remove(operationId); } }
    }

    async Task<HostReply> DispatchOwned(Guid operationId, CancellationToken ct)
    {
        if (store.Outcome(operationId) is not { Receipt: { State: Queued or CancelRequested, Reconciling: false } r, Revision: var revision }
            || store.Load(operationId) is not { Fields.Verb: Verb.Append or Verb.Answer or Verb.CancelTurn } env || !Mine(env)
            || (env.Fields.Verb == Verb.CancelTurn) != (r.State == CancelRequested)) { return Reply(operationId); }
        var f = env.Fields;
        var (answer, cancel) = (f.Verb == Verb.Answer, f.Verb == Verb.CancelTurn);
        // Only notices carry an expiry (Envelope.Validate); a cancel that somehow does is stale, since cancel-requested cannot expire.
        if (f.ExpiresAt <= clock()) { return Settle(operationId, revision, cancel ? r.Move(RejectedStale, "stale:expired") : r.Move(Expired)); }
        if (r.Reason?.StartsWith(Held, StringComparison.Ordinal) == true) { return Reply(operationId); }
        // Keep claim, completion, a restart mark and a forward reconcile below the cap, so the terminal revision always remains.
        if (revision > InboxStore.MaxRevisions - 5) { return Settle(operationId, revision, r with { Reason = Held + "revision-limit" }) with { Refused = "revision-limit" }; }
        if (f.SenderSequence - 1 > store.Watermark(f.StreamId, f.StreamEpoch) || await Negotiate(ct) is not { } n) { return Reply(operationId); }
        // Headless ask_user Q2: an answer is fenced by epoch, turn and open question here and again by the adapter under its own lock. The durable
        // owner revision is cut g's, so until then an answer's expected revision is taken as current; Envelope.Validate keeps it person-only.
        var state = new FenceState(n.RuntimeEpoch, n.Snapshot.TurnId, answer || cancel ? f.ExpectedOwnerRevision ?? 0 : 0, n.Snapshot.OpenQuestions);
        if (Fence.Check(env, state, null) is { } stale) { return Settle(operationId, revision, r.Move(RejectedStale, stale)); }
        if (n.Capabilities.Missing(env) is { } unsupported) { return unsupported == r.Reason ? Reply(operationId) : Settle(operationId, revision, r with { Reason = unsupported }); }
        Fault?.Invoke("before-claim");
        // The claim commits under the gate, so Quiesce either follows it (an in-flight handoff to finish) or precedes it (no new handoff).
        lock (gate)
        {
            // A cancel's claim keeps cancel-requested: Uncertain would read as cancel-unknown before session/cancel was even sent.
            var claim = cancel ? r with { Reconciling = true, Reason = Dispatching } : r.Uncertain(Dispatching);
            if (phase is not (HostPhase.Starting or HostPhase.Running) || store.Transition(operationId, revision, claim) is not null) { return Reply(operationId); } // quiesced, or another claim or settle won
        }
        Fault?.Invoke("after-claim");
        AdapterResult result;
        try { result = answer ? await adapter.AnswerAsync(f.QuestionId!.Value, env, ct) : cancel ? await Cancel(f, n, ct) : await adapter.SendAsync(env, ct); }
        catch (Exception error) when (error is not OutOfMemoryException) { result = new(Outcome.Unknown, Reason: "outcome-unknown:" + error.GetType().Name); }
        Fault?.Invoke("after-call");
        var next = result switch
        {
            { Outcome: Outcome.Admitted } => r.Move(ProviderAdmitted, result.NativeId),
            // Writing an answer is provider admission; answer-resolved needs the runtime's correlated evidence, reached by reconciliation.
            { Outcome: Outcome.Answered } when answer => r.Move(result.State is AnswerResolved ? AnswerResolved : ProviderAdmitted, result.NativeId),
            { Outcome: Outcome.Cancelled } when cancel => r.Move(Cancelled, result.Reason),
            { Outcome: Outcome.AlreadyCompleted } when cancel => r.Move(AlreadyCompleted, result.Reason),
            { Outcome: Outcome.Stale, ProvenNoEffect: true } => r.Move(RejectedStale, result.Reason),
            { Outcome: Outcome.Refused or Outcome.Unsupported, ProvenNoEffect: true } => NoEffect(r, result.Reason ?? "refused"),
            _ => r.Uncertain(result.Reason ?? "outcome-unknown:" + result.Outcome),
        };
        return Settle(operationId, revision + 1, next, result.ProvenNoEffect);
    }

    // FABLE step 7: the scope is the adapter's declared one (ACP's session/cancel is session-scoped). The wait for the turn's end is bounded, so
    // a runtime that never ends the turn leaves the cancel unknown rather than stalling the answers sweep it shares.
    async Task<AdapterResult> Cancel(EnvelopeFields f, Negotiation n, CancellationToken ct)
    {
        var scope = n.Capabilities.Declared.GetValueOrDefault(Cap.CancelScope)?.Reason == "session" ? CancelScope.Session : CancelScope.Turn;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(CancelWait);
        return await adapter.CancelAsync(f.OperationId, n.RuntimeEpoch, f.ExpectedTurnId!, f.ExpectedOwnerRevision ?? 0, scope, bound.Token);
    }

    // A proven no-effect refusal clears intent and counts in the durable reason; the last allowed one holds the operation visibly, still in
    // custody for sender withdrawal (§1: no terminal fabricated from a refusal), and it is not retried again.
    static Receipt NoEffect(Receipt r, string reason)
    {
        var tries = r.Reason is { } prior && prior.StartsWith("no-effect ", StringComparison.Ordinal) && int.TryParse(prior.AsSpan(10, 1), out var n) ? n + 1 : 1;
        return r with { Reason = tries >= MaxNoEffectRetries ? $"{Held}no-effect-retries-exhausted: {reason}" : $"no-effect {tries}/{MaxNoEffectRetries}: {reason}" };
    }

    // §7.5: queried evidence moves reconciling claims and retained admitted progress forward only; a live claim of this incarnation is skipped.
    // False only when the query threw, so a retrying caller asks again. #7218 F1: a keeper may reconcile while a pass dispatches, so the
    // reconciliation owns the operation as a dispatch does (the same set, under the gate) from its read through its settlement.
    async Task<bool> ReconcileAsync(Guid id, CancellationToken ct)
    {
        if (!Reconcilable(id)) { return true; }
        lock (gate) { if (!live.Add(id)) { return true; } }
        try
        {
            Fault?.Invoke("reconcile-owned");
            return await ReconcileOwned(id, ct);
        }
        finally { lock (gate) { live.Remove(id); } }
    }

    bool Reconcilable(Guid id) => !Live(id) && store.Outcome(id) is { Receipt: { IsTerminal: false } r }
        && (r.Reconciling || r.State is ProviderAdmitted or RuntimeIngested or Applied);

    async Task<bool> ReconcileOwned(Guid id, CancellationToken ct)
    {
        if (store.Outcome(id) is not { Receipt: { IsTerminal: false } r, Revision: var revision }
            || !r.Reconciling && r.State is not (ProviderAdmitted or RuntimeIngested or Applied)) { return true; }
        AdapterResult q;
        try { q = await adapter.QueryOutcomeAsync(id, ct); }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        var next = q is { Outcome: Outcome.Evidence, State: ProviderAdmitted, Reason: SteerSettled or Receipt.SteerUnconfirmed }
                && (r.State is ProviderAdmitted && !r.Reconciling || r.State is Queued && r.Reconciling) ? new Receipt(ProviderAdmitted, false, q.Reason)
            : q is { Outcome: Outcome.Evidence, State: RuntimeIngested, Reason: Receipt.IdleSettled or Receipt.TurnSettled }
                && (r.State is ProviderAdmitted or RuntimeIngested && !r.Reconciling || r.State is Queued && r.Reconciling) ? new Receipt(RuntimeIngested, false, q.Reason)
            // #10374: a turn that failed before its input was ingested.
            : q is { Outcome: Outcome.Evidence, State: ProviderAdmitted, Reason: Receipt.TurnSettled }
                && (r.State is ProviderAdmitted && !r.Reconciling || r.State is Queued && r.Reconciling) ? new Receipt(ProviderAdmitted, false, Receipt.TurnSettled)
            // #10374: the runtime that admitted it ended (KeeperJournal: a later runtime that never admitted it), and its turn with it.
            : q is { Outcome: Outcome.Evidence, Reason: Receipt.RuntimeGone } && r is { State: ProviderAdmitted or RuntimeIngested, Reconciling: false }
                ? new Receipt(r.State, false, Receipt.RuntimeGone)
            : q is { Outcome: Outcome.Evidence, State: { } state } ? Forward(r, state)
            : q.ProvenNoEffect && r.State is Queued or CancelRequested ? q.Reason == Resent ? Again(id, r) : new Receipt(r.State)
            : q is { Outcome: Outcome.Unknown, Reason: Unconfirmed } && r is { Reconciling: true } && r.Reason != Unconfirmed ? r with { Reason = Unconfirmed } : null;
        if (next is not null) { store.Transition(id, revision, next, q.ProvenNoEffect); }
        return true;
    }

    // The count is the receipt's own history, so it survives every keeper and is not one of the three no-effect tries: a keeper's death is
    // not the runtime refusing the prompt.
    Receipt Again(Guid id, Receipt r) => store.Resends(id, Resent) is var done && done >= MaxResends
        ? new(r.State, false, $"{Held}resent-exhausted: held-unwritten") : new(r.State, false, $"{Resent} {done + 1}/{MaxResends}");

    static Receipt? Forward(Receipt r, ReceiptState state)
    {
        try { return r.Move(state); } catch (InvalidOperationException) { return null; }
    }

    HostReply Settle(Guid id, long revision, Receipt next, bool provenNoEffect = false)
    {
        var refused = store.Transition(id, revision, next, provenNoEffect);
        return Reply(id) with { Refused = refused };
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
