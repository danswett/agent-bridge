using System.Collections.Concurrent;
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
// - #8397: an adapter that holds a prompt before writing it (IWriteMarked; ACP, behind the open turn) left its row `submitting` for as long as
//   it was held, so a keeper killed meanwhile stranded a prompt no byte of which had left: its successor could only call it unknown, for ever.
//   Such a row now starts as held, and the adapter has the written mark committed before the prompt's first byte. A successor that finds the
//   row still held has proof nothing was written and releases it for one more attempt; a marked row is unknown as before, never sent again.
public sealed class KeeperJournal(InboxStore store, IInboxAdapter runtime) : IInboxAdapter
{
    public const string Submitting = "keeper:submitting", NotSubmitted = "keeper:not-submitted";
    readonly Lock gate = new();
    readonly HashSet<Guid> inflight = [];
    // Operations this runtime admitted, with the turn it named. Kept until the receipt is terminal (its evidence persisted: pruned at the next
    // admission) or the runtime no longer knows the operation, so terminal evidence whose persist failed is found again on a later pass.
    readonly Dictionary<Guid, string?> admitted = [];
    // Operations this runtime admitted and then no longer knew: never reported runtime-gone (#10374), as this runtime is not gone.
    readonly HashSet<Guid> forgotten = [];
    volatile Capabilities? declared;
    // The attempts whose prompt the adapter may still be holding unwritten; null when the adapter does not report its write.
    readonly ConcurrentDictionary<Guid, long>? holding = Mark(store, runtime);

    // The mark is committed on the adapter's own dispatch path, under no lock of the keeper or the host. Anything but a committed mark
    // (a store that cannot be written, a row no longer this attempt's) answers false, and the adapter then writes nothing.
    static ConcurrentDictionary<Guid, long>? Mark(InboxStore store, IInboxAdapter runtime)
    {
        if (runtime is not IWriteMarked marked) { return null; }
        var holding = new ConcurrentDictionary<Guid, long>();
        marked.BeforeWrite = id =>
        {
            try { return holding.TryGetValue(id, out var attempt) && store.MarkWritten(id, attempt) is null; }
            catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        };
        return holding;
    }

    // Test-only crash points; internal, visible only to AgentBridge.Inbox.Tests.
    internal Action<string>? Fault { get; set; }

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

    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct) => Submit(envelope.Fields.OperationId, () => runtime.SendAsync(envelope, ct), holding);
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => Submit(envelope.Fields.OperationId, () => runtime.SteerAsync(envelope, ct));
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct) =>
        Submit(envelope.Fields.OperationId, () => runtime.AnswerAsync(questionId, envelope, ct));
    public Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct) =>
        Submit(controlId, () => runtime.CancelAsync(controlId, runtimeEpoch, expectedTurnId, expectedOwnerRevision, scope, ct));

    // One caller per operation from its journal read to its record: a concurrent same-ID submit answers unknown at once rather than waiting,
    // and nothing is held across operations, so a control (cancel, answer) reaches the runtime while another operation's admission waits.
    async Task<AdapterResult> Submit(Guid id, Func<Task<AdapterResult>> call, ConcurrentDictionary<Guid, long>? held = null)
    {
        if (!Enter(id)) { return new(Outcome.Unknown, Reason: Submitting); }
        try
        {
            var prior = store.Submission(id);
            if (prior is { State: KeeperState.Admitted, Result: { } recorded }) { return recorded; }
            if (prior is { State: KeeperState.Submitting }) { return new(Outcome.Unknown, Reason: Submitting); }
            var attempt = (prior?.Attempt ?? 0) + 1;
            if (store.BeginSubmit(id, attempt, InboxHost.Dispatching, held is not null) is { } refused) { return new(Outcome.Refused, Reason: "keeper:" + refused, ProvenNoEffect: true); }
            held?.TryAdd(id, attempt);
            Fault?.Invoke("after-submitting");
            AdapterResult result;
            try { result = await call(); }
            catch (Exception error) when (error is not OutOfMemoryException) { return new(Outcome.Unknown, Reason: "outcome-unknown:" + error.GetType().Name); }
            // This runtime's admission is known here before it is recorded, so evidence still settles it if the record fails.
            if (result.Outcome is Outcome.Admitted or Outcome.Answered) { Track(id, result.NativeId); }
            Fault?.Invoke("after-call");
            // The runtime's answer is returned as is; if it cannot be recorded the row stays submitting, so a retry never resends.
            store.EndSubmit(id, attempt, result);
            return result;
        }
        finally { held?.TryRemove(id, out _); Leave(id); }
    }

    bool Enter(Guid id) { lock (gate) { return inflight.Add(id); } }
    void Leave(Guid id) { lock (gate) { inflight.Remove(id); } }

    public async Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct)
    {
        var none = new AdapterResult(Outcome.Evidence, Reason: NotSubmitted, ProvenNoEffect: true);
        var row = store.Submission(operationId);
        // #8397: still held with nothing written, and no call of this keeper in flight for it: the dead keeper's prompt never left. The row
        // is released, and says why, so the receipt shows a prompt put back this way (and is told again if that receipt write was lost).
        if (row is { State: KeeperState.Submitting, Written: false } && Enter(operationId))
        {
            try { if (store.Unsent(operationId, row.Attempt, InboxHost.Resent) is null) { row = store.Submission(operationId); } }
            finally { Leave(operationId); }
        }
        if (row is not { State: not KeeperState.NotSubmitted }) { return row?.Result?.Reason == InboxHost.Resent ? none with { Reason = InboxHost.Resent } : none; }
        Exception? failed = null;
        if (declared?.Allows(Cap.DurableIngestionQuery) == true && await RuntimeQuery(operationId, ct, e => failed = e) is { Outcome: Outcome.Evidence } q)
        {
            if (q.State is not null) { return q; }
            if (q.ProvenNoEffect && row.State == KeeperState.Submitting && await Absent(operationId, row.Attempt, ct, e => failed = e)) { return none; }
        }
        if (row is { State: KeeperState.Admitted, Result: var r })
        {
            // #10374: admitted by an earlier keeper's runtime, which ended with that keeper, and its turn with it. Only a prompt this keeper's
            // runtime never admitted (nor admitted and then forgot) is reported gone, so a live turn is never settled this way.
            if (!Admitted(operationId)) { return new(Outcome.Evidence, r!.NativeId, Receipt.RuntimeGone, State: ReceiptState.ProviderAdmitted); }
            return await Live(operationId, r!.NativeId, ct) ?? new(Outcome.Evidence, r.NativeId, State: ReceiptState.ProviderAdmitted);
        }
        // Still submitting, but this runtime admitted it (the record failed): its own evidence for that turn settles it; nothing is resent.
        if (await Live(operationId, null, ct) is { } seen) { return seen; }
        // A runtime that could not be asked has not answered: the failure goes to the caller, which asks again, rather than a lasting unknown.
        if (failed is not null) { throw new IOException("keeper: the runtime's outcome query failed", failed); }
        // A marked row's write had begun: whether the prompt arrived cannot be known, and it says so rather than a bare "submitting".
        return new(Outcome.Unknown, Reason: row.Written == true ? InboxHost.Unconfirmed : Submitting);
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
            if (q.Reason == "unknown-operation") { lock (gate) { admitted.Remove(operationId); forgotten.Add(operationId); } }
            return null;
        }
        return q;
    }

    bool Admitted(Guid id) { lock (gate) { return admitted.ContainsKey(id) || forgotten.Contains(id); } }

    void Track(Guid id, string? turn)
    {
        Guid[] known;
        lock (gate) { known = [.. admitted.Keys, .. forgotten]; }
        var settled = known.Where(k => store.Outcome(k) is not { Receipt.IsTerminal: false }).ToArray();
        lock (gate) { foreach (var k in settled) { admitted.Remove(k); forgotten.Remove(k); } admitted[id] = turn; }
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
