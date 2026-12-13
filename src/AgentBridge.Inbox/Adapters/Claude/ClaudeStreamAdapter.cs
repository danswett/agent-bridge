using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Contract;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Adapters.Claude;

// §5/§6 Claude Code over stream-JSON (K1, INERT until r-t). The CLI carries no turn id, so turns are this adapter's own: one user
// message at a time, ended by the CLI's `result` message. A send during a turn waits in this adapter's FIFO, never refused or typed,
// and is provider-admitted once its line is written. Permission requests (can_use_tool) are K2; until then they stay unanswered.
public sealed class ClaudeStreamAdapter(ClaudeStreamClient cli, int capacity = ClaudeStreamAdapter.Capacity) : IInboxAdapter
{
    public const int MaxInputBytes = 256 * 1024, Capacity = 1024;
    static readonly Capabilities Declared = new(new Dictionary<Cap, Capability>
    {
        [Cap.Append] = Capability.Supported, [Cap.NextTurn] = Capability.Supported,
        [Cap.Steer] = new(Support.Unsupported, "claude:one-message-per-turn"), [Cap.NextEligibleBoundary] = new(Support.Unsupported, "claude:one-message-per-turn"),
        [Cap.CancelTurn] = new(Support.Qualified, "cancel-unknown-only"), [Cap.CancelScope] = new(Support.Qualified, "session"),
        [Cap.EffectTimeFencing] = new(Support.Unsupported, "claude:no-expected-turn"), [Cap.KeyedIdempotence] = new(Support.Unsupported, "claude:no-client-message-id"),
        [Cap.DurableIngestionQuery] = new(Support.Unsupported, "adapter-lifetime-only"), [Cap.StateEvents] = new(Support.Qualified, "claude:stream-json-result"),
        [Cap.Answer] = new(Support.Unsupported, "deferred:k2"), [Cap.Questions] = new(Support.Unsupported, "deferred:k2"), [Cap.AnswerResolution] = new(Support.Unsupported, "deferred:k2"),
    }, MaxInputBytes);
    // Turn content: the assistant's messages and partial stream events. System, user (tool result) and control lines are not evidence.
    static readonly HashSet<string> TurnContent = ["assistant", "stream_event"];
    sealed class Op(Guid id, string fingerprint, ReadOnlyMemory<byte> payload)
    {
        public readonly (Guid Id, string Fingerprint) Key = (id, fingerprint);
        public ReadOnlyMemory<byte>? Payload = payload;
        public readonly TaskCompletionSource<AdapterResult> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (ReceiptState State, bool Reconciling, bool Settled, string? Turn) Now = (Queued, false, false, null);
    }
    sealed record Turn(string Id, Op Op, TaskCompletionSource<string?> End);
    readonly Lock gate = new();
    readonly Dictionary<Guid, Op> ops = [];
    readonly List<Op> held = [];
    readonly Dictionary<string, string> ended = []; // turn id -> result subtype
    readonly Queue<string> endedOrder = [];
    readonly Dictionary<string, AdapterResult> cancels = [];
    readonly List<RuntimeEvent> log = [];
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<Negotiation>? negotiation;
    Turn? writing, current; // writing: its line is being written; current: written, awaiting its result
    bool early, negotiated, quiesced, lost; // early: turn content read for `writing` before its write completed
    string? earlyEnd;
    long cursor, turns;
    public Guid RuntimeEpoch { get; } = Guid.NewGuid();
    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        lock (gate) { negotiation ??= NegotiateOnceAsync(); }
        var n = await negotiation.WaitAsync(ct);
        lock (gate) { return n with { Snapshot = new(current?.Id, new HashSet<Guid>()) }; }
    }
    // The SDK's initialize control request: the CLI answers once it is ready for messages.
    async Task<Negotiation> NegotiateOnceAsync()
    {
        cli.Received += OnReceived; cli.Closed += OnClosed;
        _ = cli.RunAsync();
        await cli.ControlAsync("initialize", default);
        lock (gate) { negotiated = true; Emit("negotiated", null, null); }
        return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
    }
    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct)
    {
        var f = envelope.Fields;
        if (f.Payload.Length > MaxInputBytes) { return Done(Outcome.Unsupported, "unsupported:max-input-bytes"); }
        Op op;
        lock (gate)
        {
            if (ops.TryGetValue(f.OperationId, out var old)) { return old.Key.Fingerprint == envelope.Fingerprint ? old.Admission.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (lost || !negotiated) { return Done(Outcome.Refused, lost ? "claude:transport-closed" : "claude:not-negotiated"); }
            if (ops.Count >= capacity && ops.Values.FirstOrDefault(o => o.Now.Settled) is { } settled) { ops.Remove(settled.Key.Id); }
            if (ops.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            held.Add(ops[f.OperationId] = op = new(f.OperationId, envelope.Fingerprint, f.Payload));
        }
        if (ct.CanBeCanceled) { ct.Register(() => Withdraw(op, "withdrawn-before-write")); }
        _ = PumpAsync();
        return op.Admission.Task;
    }
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Steer));
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Answer));
    async Task PumpAsync()
    {
        Turn turn; string text;
        lock (gate)
        {
            if (writing is not null || current is not null || quiesced || lost || held.Count == 0) { return; }
            (writing, early, earlyEnd) = (turn = new($"claude-turn-{++turns}", held[0], new(TaskCreationOptions.RunContinuationsAsynchronously)), false, null);
            held.RemoveAt(0);
            (turn.Op.Now.Turn, text, turn.Op.Payload) = (turn.Id, Encoding.UTF8.GetString(turn.Op.Payload!.Value.Span), null);
        }
        try { await cli.SendUserAsync(text, default); }
        // A partial write may have reached the CLI: the op reconciles and `writing` stays set, so dispatch stays blocked until exit or close.
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lock (gate) { (turn.Op.Now.Reconciling, early) = (true, false); Emit("unknown", turn.Op, null); }
            turn.Op.Admission.TrySetResult(new(Outcome.Unknown, turn.Id, "outcome-unknown:" + e.GetType().Name)); return;
        }
        string? endedEarly;
        lock (gate)
        {
            (current, writing, turn.Op.Now.State, endedEarly) = (turn, null, early ? RuntimeIngested : ProviderAdmitted, earlyEnd);
            Emit("turn-start", turn.Op, ProviderAdmitted); if (early) { Emit("ingested", turn.Op, RuntimeIngested); }
        }
        turn.Op.Admission.TrySetResult(new(Outcome.Admitted, turn.Id, State: ProviderAdmitted));
        if (endedEarly is not null) { End(turn.Id, endedEarly); }
    }
    void End(string id, string subtype)
    {
        Turn t;
        lock (gate)
        {
            if (current?.Id != id) { return; }
            (t, current) = (current, null);
            // Only a "success" result proves the input processed; an error result (an interrupt among them) still started from it.
            // Either settles the outcome, even if the stream closed after the result was read.
            t.Op.Now = t.Op.Now with { State = subtype == "success" ? Processed : RuntimeIngested, Settled = true, Reconciling = false };
            ended[id] = subtype; endedOrder.Enqueue(id);
            if (endedOrder.Count > capacity && endedOrder.Dequeue() is var old) { ended.Remove(old); cancels.Remove(old); }
            Emit("turn-end:" + subtype, t.Op, subtype == "success" ? Processed : null);
        }
        t.End.TrySetResult(subtype);
        _ = PumpAsync();
    }
    // The interrupt control request is session-scoped with no expected turn, so the turn check is ours and pre-call; the CLI then ends
    // the turn with a result. Without ownership proof through the effect an aborted end stays cancel-unknown (§3). Results replay per turn.
    public async Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct)
    {
        Turn turn;
        lock (gate)
        {
            if (scope != CancelScope.Session) { return new(Outcome.Unsupported, Reason: "unsupported:cancel-scope", ProvenNoEffect: true); }
            if (runtimeEpoch != RuntimeEpoch) { return new(Outcome.Stale, Reason: "stale:runtime-epoch", ProvenNoEffect: true); }
            if (cancels.TryGetValue(expectedTurnId, out var prior)) { return prior; }
            if (ended.TryGetValue(expectedTurnId, out var subtype)) { return cancels[expectedTurnId] = CancelResult(expectedTurnId, subtype); }
            if (current?.Id != expectedTurnId) { return new(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true); }
            if (lost) { return cancels[expectedTurnId] = new(Outcome.CancelUnknown, expectedTurnId, "claude:transport-closed", State: CancelUnknown); }
            turn = current;
        }
        AdapterResult result;
        // The turn's end decides; an interrupt that fails first is cancel-unknown, and one still unanswered is dropped once this settles.
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try { var (interrupt, end) = (cli.ControlAsync("interrupt", request.Token), turn.End.Task.WaitAsync(ct));
            if (await Task.WhenAny(interrupt, end) == interrupt && !end.IsCompleted) { await interrupt; } result = CancelResult(turn.Id, await end); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = new(Outcome.CancelUnknown, turn.Id, "outcome-unknown:" + e.GetType().Name, State: CancelUnknown); }
        finally { request.Cancel(); }
        lock (gate) { return cancels.TryAdd(turn.Id, result) ? result : cancels[turn.Id]; }
    }
    static AdapterResult CancelResult(string turn, string? subtype) => subtype == "success"
        ? new(Outcome.AlreadyCompleted, turn, subtype, State: AlreadyCompleted)
        : new(Outcome.CancelUnknown, turn, subtype is null ? "outcome-unknown:turn-end" : "cancel-unknown-only:no-ownership-proof", State: CancelUnknown);
    public async IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, [EnumeratorCancellation] CancellationToken ct)
    {
        for (Task wake; ; await wake.WaitAsync(ct))
        {
            RuntimeEvent[] batch;
            lock (gate) { (batch, wake) = ([.. log.Where(e => e.Cursor > afterCursor)], changed.Task); }
            foreach (var e in batch) { yield return e; afterCursor = e.Cursor; }
        }
    }
    public Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct) { lock (gate) { return Task.FromResult(!ops.TryGetValue(operationId, out var op)
        ? new AdapterResult(Outcome.Unknown, Reason: "unknown-operation") : new(op.Now.Reconciling ? Outcome.Unknown : Outcome.Evidence, op.Now.Turn, op.Now.Reconciling ? "reconciling" : null, State: op.Now.State)); } }
    public Task QuiesceAsync(CancellationToken ct) { lock (gate) { quiesced = true; } return Task.CompletedTask; }
    public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => runtimeEpoch != RuntimeEpoch ? throw new InvalidOperationException("stale:runtime-epoch") : Resume();
    Task Resume() { lock (gate) { quiesced = false; } return PumpAsync(); }
    // §6: ended needs keeper-observed process exit; a closed stream alone is unknown.
    public void ProcessExited() { lock (gate) { Emit("ended", null, null); } }
    // Turn content or a result after the message's write started belongs to that turn; one read before the write completed is kept for it.
    void OnReceived(string type, JsonElement m)
    {
        string? subtype = null; string id;
        lock (gate)
        {
            if ((current ?? writing) is not { } t) { return; }
            if (type == "result") { subtype = m.TryGetProperty("subtype", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "unknown"; }
            else if (!TurnContent.Contains(type)) { return; }
            if (t == writing) { if (subtype is null) { early = true; } else { earlyEnd = subtype; } return; }
            if (subtype is null) { if (t.Op.Now.State < RuntimeIngested) { t.Op.Now.State = RuntimeIngested; Emit("ingested", t.Op, RuntimeIngested); } return; }
            id = t.Id;
        }
        End(id, subtype);
    }
    void OnClosed()
    {
        Op[] dropped; Turn? open;
        lock (gate)
        {
            (lost, dropped, open) = (true, [.. held], current);
            foreach (var t in new[] { writing, current }) { if (t is not null) { t.Op.Now.Reconciling = true; } }
            Emit("unknown", (current ?? writing)?.Op, null);
        }
        // No result will come: a cancel waiting on it settles cancel-unknown. `current` stays set, so nothing dispatches after it.
        open?.End.TrySetResult(null);
        foreach (var op in dropped) { Withdraw(op, "claude:transport-closed"); }
    }
    void Withdraw(Op op, string reason)
    {
        lock (gate) { if (!held.Remove(op)) { return; } ops.Remove(op.Key.Id); op.Payload = null; }
        op.Admission.TrySetResult(new(Outcome.Refused, Reason: reason, ProvenNoEffect: true));
    }
    void Emit(string kind, Op? op, ReceiptState? state)
    {
        log.Add(new(++cursor, kind, op?.Key.Id, op?.Now.Turn, null, state));
        if (log.Count > capacity) { log.RemoveAt(0); }
        Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
    }
    static Task<AdapterResult> Done(Outcome outcome, string reason, ReceiptState? state = null) => Task.FromResult(new AdapterResult(outcome, Reason: reason, ProvenNoEffect: true, State: state));
}
