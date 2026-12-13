using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Contract;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Adapters.Codex;

// §5/§6 Codex over `codex app-server` (X1, INERT until r-t). One thread per adapter; one turn at a time: turn/start answers with the
// turn's id, and turn/completed (completed | interrupted | failed) ends it. A send during a turn waits in this adapter's FIFO, never refused
// or typed. Steer (turn/steer, expected turn) is X2 and approvals/questions X3; until then approval requests stay unanswered.
public sealed class CodexAppServerAdapter(CodexClient rpc, string cwd, string version = "1", int capacity = CodexAppServerAdapter.Capacity) : IInboxAdapter
{
    public const int MaxInputBytes = 256 * 1024, Capacity = 1024;
    static readonly Capabilities Declared = new(new Dictionary<Cap, Capability>
    {
        [Cap.Append] = Capability.Supported, [Cap.NextTurn] = Capability.Supported,
        [Cap.Steer] = new(Support.Unsupported, "deferred:x2"), [Cap.NextEligibleBoundary] = new(Support.Unsupported, "deferred:x2"),
        [Cap.CancelTurn] = new(Support.Qualified, "cancel-unknown-only"), [Cap.CancelScope] = new(Support.Qualified, "turn"),
        [Cap.EffectTimeFencing] = new(Support.Unsupported, "deferred:x2"), [Cap.KeyedIdempotence] = new(Support.Unsupported, "codex:no-client-message-id"),
        [Cap.DurableIngestionQuery] = new(Support.Unsupported, "adapter-lifetime-only"), [Cap.StateEvents] = new(Support.Qualified, "codex:turn-started-completed"),
        [Cap.Answer] = new(Support.Unsupported, "deferred:x3"), [Cap.Questions] = new(Support.Unsupported, "deferred:x3"), [Cap.AnswerResolution] = new(Support.Unsupported, "deferred:x3"),
    }, MaxInputBytes);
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
    readonly Dictionary<string, string> ended = []; // turn id -> final status
    readonly Queue<string> endedOrder = [];
    readonly Dictionary<string, AdapterResult> cancels = [];
    readonly List<RuntimeEvent> log = [];
    // While turn/start is in flight its notifications can be read before its answer: they are kept by turn id until the answer names it.
    readonly HashSet<string> earlyContent = [];
    readonly Dictionary<string, string> earlyEnd = [];
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<Negotiation>? negotiation;
    string? threadId;
    Op? writing; // turn/start sent, not yet answered
    Turn? current; // answered, awaiting turn/completed
    bool quiesced, lost;
    long cursor;
    public Guid RuntimeEpoch { get; } = Guid.NewGuid();
    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        lock (gate) { negotiation ??= NegotiateOnceAsync(); }
        var n = await negotiation.WaitAsync(ct);
        lock (gate) { return n with { Snapshot = new(current?.Id, new HashSet<Guid>()) }; }
    }
    // initialize, the initialized notification, then thread/start in the session's working directory.
    async Task<Negotiation> NegotiateOnceAsync()
    {
        rpc.Notified += OnNotified; rpc.Closed += OnClosed;
        _ = rpc.RunAsync();
        await rpc.RequestAsync("initialize", new CodexInitialize(new("agent_bridge", "Agent Bridge", version)), CodexJson.Default.CodexInitialize, default);
        await rpc.NotifyAsync("initialized", default);
        var thread = await rpc.RequestAsync("thread/start", new CodexThreadStart(cwd), CodexJson.Default.CodexThreadStart, default);
        lock (gate) { threadId = thread.GetProperty("thread").GetProperty("id").GetString(); Emit("negotiated", null, null); }
        return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
    }
    // Admitted only once turn/start is answered with a turn id; until it is sent a caller cancel withdraws it without effect.
    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct)
    {
        var f = envelope.Fields;
        if (f.Payload.Length > MaxInputBytes) { return Done(Outcome.Unsupported, "unsupported:max-input-bytes"); }
        Op op;
        lock (gate)
        {
            if (ops.TryGetValue(f.OperationId, out var old)) { return old.Key.Fingerprint == envelope.Fingerprint ? old.Admission.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (lost || threadId is null) { return Done(Outcome.Refused, lost ? "codex:transport-closed" : "codex:not-negotiated"); }
            if (ops.Count >= capacity && ops.Values.FirstOrDefault(o => o.Now.Settled) is { } settled) { ops.Remove(settled.Key.Id); }
            if (ops.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            held.Add(ops[f.OperationId] = op = new(f.OperationId, envelope.Fingerprint, f.Payload));
        }
        if (ct.CanBeCanceled) { ct.Register(() => Withdraw(op, "withdrawn-before-turn-start")); }
        _ = PumpAsync();
        return op.Admission.Task;
    }
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Steer));
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Answer));
    async Task PumpAsync()
    {
        Op op; CodexTurnStart start;
        lock (gate)
        {
            if (writing is not null || current is not null || quiesced || lost || held.Count == 0) { return; }
            (writing, op) = (held[0], held[0]);
            held.RemoveAt(0); earlyContent.Clear(); earlyEnd.Clear();
            (start, op.Payload) = (new(threadId!, [new("text", Encoding.UTF8.GetString(op.Payload!.Value.Span))]), null);
        }
        string id;
        try { id = (await rpc.RequestAsync("turn/start", start, CodexJson.Default.CodexTurnStart, default)).GetProperty("turn").GetProperty("id").GetString() ?? throw new KeyNotFoundException(); }
        // The server answered with an error, so no turn runs and dispatch goes on; the refusal is not proven no-effect, so the op reconciles.
        catch (CodexException e)
        {
            lock (gate) { (writing, op.Now) = (null, op.Now with { Reconciling = true, Settled = true }); Emit("unknown", op, null); }
            op.Admission.TrySetResult(new(Outcome.Refused, Reason: $"codex:turn-start-error:{e.Code}")); _ = PumpAsync(); return;
        }
        // No answer, or one without a turn id: a turn may run, so `writing` stays set and dispatch stays blocked until exit or close.
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lock (gate) { op.Now.Reconciling = true; Emit("unknown", op, null); }
            op.Admission.TrySetResult(new(Outcome.Unknown, Reason: "outcome-unknown:" + e.GetType().Name)); return;
        }
        string? endedEarly;
        lock (gate)
        {
            var seen = earlyContent.Contains(id);
            (current, writing, op.Now.Turn, op.Now.State) = (new(id, op, new(TaskCreationOptions.RunContinuationsAsynchronously)), null, id, seen ? RuntimeIngested : ProviderAdmitted);
            Emit("turn-start", op, ProviderAdmitted); if (seen) { Emit("ingested", op, RuntimeIngested); }
            endedEarly = earlyEnd.GetValueOrDefault(id);
        }
        op.Admission.TrySetResult(new(Outcome.Admitted, id, State: ProviderAdmitted));
        if (endedEarly is not null) { End(id, endedEarly); }
    }
    void End(string id, string status)
    {
        Turn t;
        lock (gate)
        {
            if (current?.Id != id) { return; }
            (t, current) = (current, null);
            // Only "completed" proves the input processed; an interrupted or failed turn still started from it. Either settles the
            // outcome, even if the stream closed after turn/completed was read.
            t.Op.Now = t.Op.Now with { State = status == "completed" ? Processed : RuntimeIngested, Settled = true, Reconciling = false };
            ended[id] = status; endedOrder.Enqueue(id);
            if (endedOrder.Count > capacity && endedOrder.Dequeue() is var old) { ended.Remove(old); cancels.Remove(old); }
            Emit("turn-end:" + status, t.Op, status == "completed" ? Processed : null);
        }
        t.End.TrySetResult(status);
        _ = PumpAsync();
    }
    // turn/interrupt names the turn, then the server ends it with turn/completed "interrupted". The turn check is ours and pre-call;
    // without ownership proof through the effect an interrupted end stays cancel-unknown (§3). Results replay per turn.
    public async Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct)
    {
        Turn turn;
        lock (gate)
        {
            if (scope != CancelScope.Turn) { return new(Outcome.Unsupported, Reason: "unsupported:cancel-scope", ProvenNoEffect: true); }
            if (runtimeEpoch != RuntimeEpoch) { return new(Outcome.Stale, Reason: "stale:runtime-epoch", ProvenNoEffect: true); }
            if (cancels.TryGetValue(expectedTurnId, out var prior)) { return prior; }
            if (ended.TryGetValue(expectedTurnId, out var status)) { return cancels[expectedTurnId] = CancelResult(expectedTurnId, status); }
            if (current?.Id != expectedTurnId) { return new(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true); }
            if (lost) { return cancels[expectedTurnId] = new(Outcome.CancelUnknown, expectedTurnId, "codex:transport-closed", State: CancelUnknown); }
            turn = current;
        }
        AdapterResult result;
        // The turn's end decides; an interrupt that fails first is cancel-unknown, and one still unanswered is dropped once this settles.
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try { var (interrupt, end) = (rpc.RequestAsync("turn/interrupt", new CodexInterrupt(threadId!, turn.Id), CodexJson.Default.CodexInterrupt, request.Token), turn.End.Task.WaitAsync(ct));
            if (await Task.WhenAny(interrupt, end) == interrupt && !end.IsCompleted) { await interrupt; } result = CancelResult(turn.Id, await end); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = new(Outcome.CancelUnknown, turn.Id, "outcome-unknown:" + e.GetType().Name, State: CancelUnknown); }
        finally { request.Cancel(); }
        lock (gate) { return cancels.TryAdd(turn.Id, result) ? result : cancels[turn.Id]; }
    }
    static AdapterResult CancelResult(string turn, string? status) => status == "completed"
        ? new(Outcome.AlreadyCompleted, turn, status, State: AlreadyCompleted)
        : new(Outcome.CancelUnknown, turn, status is null ? "outcome-unknown:turn-end" : "cancel-unknown-only:no-ownership-proof", State: CancelUnknown);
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
    // Notifications for this thread only: item/* with a turn id is turn content (ingestion); turn/completed carries turn.id and turn.status.
    void OnNotified(string method, JsonElement p)
    {
        string? turnId, status = null;
        lock (gate)
        {
            if (threadId is null || Text(p, "threadId") != threadId) { return; }
            if (method == "turn/completed") { turnId = Text(Prop(p, "turn"), "id"); status = Text(Prop(p, "turn"), "status") ?? "unknown"; }
            else if (method.StartsWith("item/", StringComparison.Ordinal)) { turnId = Text(p, "turnId"); }
            else { return; }
            if (turnId is null) { return; }
            if (writing is not null) { if (status is not null) { earlyEnd[turnId] = status; } else { earlyContent.Add(turnId); } return; }
            if (status is null) { if (current is { Op.Now.State: < RuntimeIngested } t && t.Id == turnId) { t.Op.Now.State = RuntimeIngested; Emit("ingested", t.Op, RuntimeIngested); } return; }
        }
        End(turnId, status);
    }
    static JsonElement Prop(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
    static string? Text(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    void OnClosed()
    {
        Op[] dropped; Turn? open;
        lock (gate)
        {
            (lost, dropped, open) = (true, [.. held], current);
            foreach (var op in new[] { writing, current?.Op }) { if (op is not null) { op.Now.Reconciling = true; } }
            Emit("unknown", current?.Op ?? writing, null);
        }
        // No turn end will come: a cancel waiting on it settles cancel-unknown. `current` stays set, so nothing dispatches after it.
        open?.End.TrySetResult(null);
        foreach (var op in dropped) { Withdraw(op, "codex:transport-closed"); }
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
