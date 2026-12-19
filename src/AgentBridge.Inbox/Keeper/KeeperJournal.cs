using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using AgentBridge.Inbox.Store;

namespace AgentBridge.Inbox.Keeper;

// f1 keeper dedup (§7.4) over one session's runtime adapter, journaling to the account store. INERT: nothing constructs it yet; the keeper
// process, its pipe to the host and launch-once (§7.6) are later f cuts. Narrowest readings, open:
// - every submit (send, steer, answer, cancel) commits `submitting` before the runtime call, only while the host's live claim stands, and
//   afterwards `admitted` or a proven no-effect `not-submitted`; an unknown outcome, a crash or a failed record leaves it `submitting`;
// - an admitted row replays its recorded result and a submitting row answers unknown, neither calling the runtime again; a not-submitted
//   row allows the next attempt on the same row and ID;
// - QueryOutcome: no row, or not-submitted, is proven no effect, since no call starts without a committed row and none commits once the claim
//   is marked or settled. Otherwise the runtime's own declared query is asked first, then the journal: admitted is provider-admitted evidence,
//   submitting stays unknown. Negotiation therefore qualifies DurableIngestionQuery for admission evidence only;
// - #7218 F1: an operation this journal's runtime admitted (this keeper's lifetime) is also asked of that runtime's adapter-lifetime query, and
//   its answer counts only as evidence for the same turn the admission named. A replacement keeper's runtime never admitted it, so it asks nothing
//   and the receipt keeps what the journal proved; no durable ingestion query is claimed for the runtime.
// - #7792: a send to a runtime that may park it (IWriteSignal) commits `held`, moved to `submitting` (one transaction, compare-and-set) by the
//   runtime's signal strictly before its first byte; `submitting` is never retried. Only one journal exists per session at a time
//   (KeeperDrain.TryOpen holds its exclusive lock), so a held row not in flight here is a dead keeper's (or a finished call's) and was never
//   written: its query is proven no effect, and the redispatch retries it on the same row and attempt, which the signal lets write once.
public sealed class KeeperJournal : IInboxAdapter
{
    public const string Submitting = "keeper:submitting", NotSubmitted = "keeper:not-submitted";
    readonly InboxStore store;
    readonly IInboxAdapter runtime;
    readonly bool signals;
    readonly Lock gate = new();
    readonly HashSet<Guid> inflight = [];
    // Operations this runtime admitted, with the turn it named. Kept until the receipt is terminal (its evidence persisted: pruned at the next
    // admission) or the runtime no longer knows the operation, so terminal evidence whose persist failed is found again on a later pass.
    readonly Dictionary<Guid, string?> admitted = [];
    volatile Capabilities? declared;

    // Test-only crash points; internal, visible only to AgentBridge.Inbox.Tests.
    internal Action<string>? Fault { get; set; }

    public KeeperJournal(InboxStore store, IInboxAdapter runtime)
    {
        (this.store, this.runtime) = (store, runtime);
        if (runtime is IWriteSignal s) { (s.WriteStarting, signals) = (WriteStarting, true); }
    }

    // The runtime is about to write this operation: only a held row moves to submitting, on its own attempt, while the claim stands.
    bool WriteStarting(Guid id) => store.Submission(id) is { State: KeeperState.Held } row && store.StartWrite(id, row.Attempt, InboxHost.Dispatching);

    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        var n = await runtime.NegotiateAsync(ct);
        declared = n.Capabilities;
        return n.Capabilities.Allows(Cap.DurableIngestionQuery) ? n : n with
        {
            Capabilities = n.Capabilities with
            {
                Declared = new Dictionary<Cap, Capability>(n.Capabilities.Declared) { [Cap.DurableIngestionQuery] = new(Support.Qualified, "keeper-journal:admission;runtime:keeper-lifetime") },
            },
        };
    }

    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct) => Submit(envelope.Fields.OperationId, () => runtime.SendAsync(envelope, ct), signals);
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => Submit(envelope.Fields.OperationId, () => runtime.SteerAsync(envelope, ct));
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct) =>
        Submit(envelope.Fields.OperationId, () => runtime.AnswerAsync(questionId, envelope, ct));
    public Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct) =>
        Submit(controlId, () => runtime.CancelAsync(controlId, runtimeEpoch, expectedTurnId, expectedOwnerRevision, scope, ct));

    // One caller per operation from its journal read to its record: a concurrent same-ID submit answers unknown at once rather than waiting,
    // and nothing is held across operations, so a control (cancel, answer) reaches the runtime while another operation's admission waits.
    async Task<AdapterResult> Submit(Guid id, Func<Task<AdapterResult>> call, bool held = false)
    {
        if (!Enter(id)) { return new(Outcome.Unknown, Reason: Submitting); }
        try
        {
            var prior = store.Submission(id);
            if (prior is { State: KeeperState.Admitted, Result: { } recorded }) { return recorded; }
            if (prior is { State: KeeperState.Submitting }) { return new(Outcome.Unknown, Reason: Submitting); }
            // A held row is retried on its own row and attempt: the runtime's signal is the one compare-and-set that lets it be written.
            var retry = prior is { State: KeeperState.Held };
            if (retry && !held) { return new(Outcome.Unknown, Reason: Submitting); }
            var attempt = retry ? prior!.Attempt : (prior?.Attempt ?? 0) + 1;
            if (!retry && store.BeginSubmit(id, attempt, InboxHost.Dispatching, held) is { } refused)
            {
                return new(Outcome.Refused, Reason: "keeper:" + refused, ProvenNoEffect: true);
            }
            Fault?.Invoke("after-submitting");
            AdapterResult result;
            try { result = await call(); }
            catch (Exception error) when (error is not OutOfMemoryException) { return new(Outcome.Unknown, Reason: "outcome-unknown:" + error.GetType().Name); }
            // Refused at the signal: not this call's row to record (the claim moved, or another write of it already won).
            if (held && result.Reason == IWriteSignal.NotHeld) { return new(Outcome.Unknown, Reason: Submitting); }
            // This runtime's admission is known here before it is recorded, so evidence still settles it if the record fails.
            if (result.Outcome is Outcome.Admitted or Outcome.Answered) { Track(id, result.NativeId); }
            Fault?.Invoke("after-call");
            // The runtime's answer is returned as is; if it cannot be recorded the row stays submitting, so a retry never resends.
            store.EndSubmit(id, attempt, result);
            return result;
        }
        finally { Leave(id); }
    }

    bool Enter(Guid id) { lock (gate) { return inflight.Add(id); } }
    void Leave(Guid id) { lock (gate) { inflight.Remove(id); } }

    public async Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct)
    {
        var none = new AdapterResult(Outcome.Evidence, Reason: NotSubmitted, ProvenNoEffect: true);
        if (store.Submission(operationId) is not { State: not KeeperState.NotSubmitted } row) { return none; }
        if (row.State == KeeperState.Held) { lock (gate) { return inflight.Contains(operationId) ? new(Outcome.Unknown, Reason: Submitting) : none; } }
        Exception? failed = null;
        if (declared?.Allows(Cap.DurableIngestionQuery) == true && await RuntimeQuery(operationId, ct, e => failed = e) is { Outcome: Outcome.Evidence } q)
        {
            if (q.State is not null) { return q; }
            if (q.ProvenNoEffect && row.State == KeeperState.Submitting && await Absent(operationId, row.Attempt, ct, e => failed = e)) { return none; }
        }
        if (row is { State: KeeperState.Admitted, Result: var r })
        {
            return await Live(operationId, r!.NativeId, ct) ?? new(Outcome.Evidence, r.NativeId, State: ReceiptState.ProviderAdmitted);
        }
        // Still submitting, but this runtime admitted it (the record failed): its own evidence for that turn settles it; nothing is resent.
        if (await Live(operationId, null, ct) is { } seen) { return seen; }
        // A runtime that could not be asked has not answered: the failure goes to the caller, which asks again, rather than a lasting unknown.
        if (failed is not null) { throw new IOException("keeper: the runtime's outcome query failed", failed); }
        return new(Outcome.Unknown, Reason: Submitting);
    }

    // The runtime's proof that an uncertain attempt never arrived clears it for a same-row retry. It is asked again holding the operation, so
    // no call of this keeper for it is in flight; if one is, there is no proof yet.
    async Task<bool> Absent(Guid operationId, long attempt, CancellationToken ct, Action<Exception> failed)
    {
        if (!Enter(operationId)) { return false; }
        try
        {
            return store.Submission(operationId) is { State: KeeperState.Submitting } row && row.Attempt == attempt
                && await RuntimeQuery(operationId, ct, failed) is { Outcome: Outcome.Evidence, State: null, ProvenNoEffect: true }
                && store.EndSubmit(operationId, attempt, new(Outcome.Refused, Reason: "runtime:no-effect", ProvenNoEffect: true)) is null;
        }
        finally { Leave(operationId); }
    }

    // What this keeper's runtime has seen since it admitted the operation, for the turn that admission named (and the journal recorded, when
    // given); null when it proves nothing more (another turn, still reconciling, a failed query, or an operation this runtime never admitted).
    async Task<AdapterResult?> Live(Guid operationId, string? recorded, CancellationToken ct)
    {
        string? turn;
        lock (gate) { if (!admitted.TryGetValue(operationId, out turn) || recorded is not null && turn != recorded) { return null; } }
        if (await RuntimeQuery(operationId, ct, _ => { }) is not { } q) { return null; }
        if (q is not { Outcome: Outcome.Evidence, State: not null } || q.NativeId != turn)
        {
            if (q.Reason == "unknown-operation") { lock (gate) { admitted.Remove(operationId); } }
            return null;
        }
        return q;
    }

    void Track(Guid id, string? turn)
    {
        Guid[] known;
        lock (gate) { known = [.. admitted.Keys]; }
        var settled = known.Where(k => store.Outcome(k) is not { Receipt.IsTerminal: false }).ToArray();
        lock (gate) { foreach (var k in settled) { admitted.Remove(k); } admitted[id] = turn; }
    }

    // A failed runtime query is no answer; the committed journal still is.
    async Task<AdapterResult?> RuntimeQuery(Guid operationId, CancellationToken ct, Action<Exception> failed)
    {
        try { return await runtime.QueryOutcomeAsync(operationId, ct); }
        catch (Exception error) when (error is not OutOfMemoryException) { failed(error); return null; }
    }

    public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => runtime.SubscribeAsync(afterCursor, ct);
    public Task QuiesceAsync(CancellationToken ct) => runtime.QuiesceAsync(ct);
    public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => runtime.ResumeAsync(runtimeEpoch, ct);
}
