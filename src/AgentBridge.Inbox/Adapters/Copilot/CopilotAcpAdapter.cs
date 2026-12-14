using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Contract;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Adapters.Copilot;

// §5/§8 Copilot over ACP (`copilot --acp`). ACP v1 runs one session/prompt per session at a time: a turn ends only when the agent answers
// the prompt with a stopReason, and only then may the client prompt again (https://agentclientprotocol.com/protocol/v1/prompt-turn).
// So a send during a turn is held in this adapter's FIFO, never refused or typed, and becomes the next session/prompt.
public sealed class CopilotAcpAdapter(AcpClient acp, string cwd, int capacity = CopilotAcpAdapter.Capacity) : IInboxAdapter
{
    public const int MaxInputBytes = 256 * 1024, Capacity = 1024;
    const string OnePrompt = "acp:one-prompt-per-turn", CutG = "deferred:cut-g";
    static readonly Capabilities Declared = new(new Dictionary<Cap, Capability>
    {
        [Cap.Append] = Capability.Supported, [Cap.NextTurn] = Capability.Supported,
        [Cap.Steer] = new(Support.Unsupported, OnePrompt), [Cap.NextEligibleBoundary] = new(Support.Unsupported, OnePrompt),
        [Cap.CancelTurn] = new(Support.Qualified, "cancel-unknown-only"), [Cap.CancelScope] = new(Support.Qualified, "session"),
        [Cap.EffectTimeFencing] = new(Support.Unsupported, "acp:no-expected-turn"), [Cap.KeyedIdempotence] = new(Support.Unsupported, "acp:no-client-message-id"),
        [Cap.DurableIngestionQuery] = new(Support.Unsupported, "adapter-lifetime-only"), [Cap.StateEvents] = new(Support.Qualified, "acp:prompt-response-turn-end"),
        [Cap.Answer] = new(Support.Unsupported, CutG), [Cap.Questions] = new(Support.Unsupported, CutG), [Cap.AnswerResolution] = new(Support.Unsupported, CutG),
    }, MaxInputBytes);
    // Turn-content session/update variants (prompt-turn#session-updates); command, mode, config, info and usage updates may come outside any turn.
    static readonly HashSet<string> TurnContent = ["user_message_chunk", "agent_message_chunk", "agent_thought_chunk", "tool_call", "tool_call_update", "plan"];
    // Only identity, progress and result outlive submission: the payload is dropped once its prompt write was attempted or it was withdrawn.
    sealed class Op(Guid id, string fingerprint, ReadOnlyMemory<byte> payload)
    {
        public readonly (Guid Id, string Fingerprint) Key = (id, fingerprint);
        public ReadOnlyMemory<byte>? Payload = payload;
        // The caller's withdrawal while held; released (never waited on, as its callback takes the gate) once the op leaves the FIFO.
        public CancellationTokenRegistration Withdrawal;
        public readonly TaskCompletionSource<AdapterResult> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (ReceiptState State, bool Reconciling, bool Settled, string? Turn) Now = (Queued, false, false, null);
    }
    sealed record Turn(string Id, Op Op, TaskCompletionSource<string?> End);
    readonly Lock gate = new();
    readonly Dictionary<Guid, Op> ops = [];
    readonly List<Op> held = [];
    readonly Dictionary<string, string> ended = []; // turn id -> stopReason
    readonly Dictionary<string, AdapterResult> cancels = [];
    readonly List<RuntimeEvent> log = [];
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<Negotiation>? negotiation;
    string? sessionId;
    Turn? current, writing; // writing: its prompt write has started; current: written, awaiting its stopReason
    bool early, quiesced, lost; // early: turn content arrived for `writing` before its write completed
    long cursor, turns;
    public Guid RuntimeEpoch { get; } = Guid.NewGuid();
    public bool CanLoadSession { get; private set; }
    // The agent's session id from session/new; null until negotiated. The keeper reports it to the host (keeper.session) before any prompt.
    public string? SessionId { get { lock (gate) { return sessionId; } } }
    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        lock (gate) { negotiation ??= NegotiateOnceAsync(); }
        var n = await negotiation.WaitAsync(ct);
        lock (gate) { return n with { Snapshot = new(current?.Id, new HashSet<Guid>()) }; }
    }
    // https://agentclientprotocol.com/protocol/v1/initialization (version 1) then /session-setup (session/new; cwd is required).
    async Task<Negotiation> NegotiateOnceAsync()
    {
        acp.Notified += OnNotified; acp.Closed += OnClosed;
        _ = acp.RunAsync();
        var init = await acp.RequestAsync("initialize", new(1, new(new(false, false), false), new("agent-bridge", "1")), AcpJson.Default.AcpInitialize, default);
        if (init.GetProperty("protocolVersion").GetInt32() != 1) { throw new NotSupportedException("acp:protocol-version"); }
        CanLoadSession = init.TryGetProperty("agentCapabilities", out var caps) && caps.TryGetProperty("loadSession", out var load) && load.ValueKind == JsonValueKind.True;
        var session = await acp.RequestAsync("session/new", new(cwd, []), AcpJson.Default.AcpNewSession, default);
        lock (gate) { sessionId = session.GetProperty("sessionId").GetString(); Emit("negotiated", null, null); }
        return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
    }
    // Admitted only once session/prompt is written; until then the envelope waits in the FIFO and a caller cancel withdraws it without effect.
    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct)
    {
        var f = envelope.Fields;
        if (f.Payload.Length > MaxInputBytes) { return Done(Outcome.Unsupported, "unsupported:max-input-bytes"); }
        Op op;
        lock (gate)
        {
            if (ops.TryGetValue(f.OperationId, out var old)) { return old.Key.Fingerprint == envelope.Fingerprint ? old.Admission.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (lost || sessionId is null) { return Done(Outcome.Refused, lost ? "acp:transport-closed" : "acp:not-negotiated"); }
            // At the cap a settled identity makes room; unsettled work is never evicted, so new work is refused without effect instead.
            if (ops.Count >= capacity && ops.Values.FirstOrDefault(o => o.Now.Settled) is { } settled) { ops.Remove(settled.Key.Id); }
            if (ops.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            held.Add(ops[f.OperationId] = op = new(f.OperationId, envelope.Fingerprint, f.Payload));
        }
        if (ct.CanBeCanceled)
        {
            var withdrawal = ct.Register(() => Withdraw(op, "withdrawn-before-prompt"));
            lock (gate) { if (held.Contains(op)) { op.Withdrawal = withdrawal; } else { withdrawal.Unregister(); } }
        }
        _ = PumpAsync();
        return op.Admission.Task;
    }
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Steer));
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Answer));
    async Task PumpAsync()
    {
        Turn turn; AcpPrompt prompt;
        lock (gate)
        {
            if (writing is not null || current is not null || quiesced || lost || held.Count == 0) { return; }
            (writing, early) = (turn = new($"acp-turn-{++turns}", held[0], new(TaskCreationOptions.RunContinuationsAsynchronously)), false);
            held[0].Withdrawal.Unregister();
            held.RemoveAt(0);
            (turn.Op.Now.Turn, prompt, turn.Op.Payload) = (turn.Id, new(sessionId!, [new("text", Encoding.UTF8.GetString(turn.Op.Payload!.Value.Span))]), null);
            var old = $"acp-turn-{turns - capacity}"; // bounded per-turn history
            ended.Remove(old); cancels.Remove(old);
        }
        Task<JsonElement> response;
        try { response = await acp.SendRequestAsync("session/prompt", prompt, AcpJson.Default.AcpPrompt, default); }
        // A partial write may have reached the agent: the op reconciles, `writing` stays set so dispatch stays blocked, and early content is discarded.
        catch (Exception e) when (e is not OutOfMemoryException) { Lose(turn); turn.Op.Admission.TrySetResult(new(Outcome.Unknown, turn.Id, "outcome-unknown:" + e.GetType().Name)); return; }
        // Turn content counts only from the start of this prompt's write, and only once the write succeeded.
        lock (gate)
        {
            (current, writing, turn.Op.Now.State) = (turn, null, early ? RuntimeIngested : ProviderAdmitted);
            Emit("turn-start", turn, ProviderAdmitted); if (early) { Emit("ingested", turn, RuntimeIngested); }
        }
        turn.Op.Admission.TrySetResult(new(Outcome.Admitted, turn.Id, State: ProviderAdmitted));
        string stop;
        try { stop = (await response).GetProperty("stopReason").GetString() ?? throw new KeyNotFoundException(); }
        // No definitive turn end: the op reconciles and `current` stays set, so one-prompt-per-turn keeps dispatch blocked until exit or close.
        catch (Exception e) when (e is IOException or AcpException or KeyNotFoundException or InvalidOperationException) { Lose(turn); turn.End.TrySetResult(null); return; }
        lock (gate)
        {
            // The prompt response is correlated turn evidence; "cancelled" ends the turn without proving the input was processed.
            turn.Op.Now = turn.Op.Now with { State = stop == "cancelled" ? RuntimeIngested : Processed, Settled = true };
            (ended[turn.Id], current) = (stop, null);
            Emit("turn-end:" + stop, turn, stop == "cancelled" ? null : Processed);
        }
        turn.End.TrySetResult(stop);
        _ = PumpAsync();
    }
    // https://agentclientprotocol.com/protocol/v1/prompt-turn#cancellation: session/cancel is a session-scoped notification; the agent then
    // MUST answer the prompt with stopReason "cancelled". No expected-turn parameter exists, so the turn check is ours and pre-call only; results replay per turn.
    public async Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct)
    {
        Turn turn;
        lock (gate)
        {
            if (scope != CancelScope.Session) { return new(Outcome.Unsupported, Reason: "unsupported:cancel-scope", ProvenNoEffect: true); }
            if (runtimeEpoch != RuntimeEpoch) { return new(Outcome.Stale, Reason: "stale:runtime-epoch", ProvenNoEffect: true); }
            if (cancels.TryGetValue(expectedTurnId, out var prior)) { return prior; }
            if (ended.TryGetValue(expectedTurnId, out var stop)) { return cancels[expectedTurnId] = CancelResult(expectedTurnId, stop); }
            if (current?.Id != expectedTurnId) { return new(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true); }
            if (lost) { return cancels[expectedTurnId] = new(Outcome.CancelUnknown, expectedTurnId, "acp:transport-closed", State: CancelUnknown); }
            turn = current;
        }
        AdapterResult result;
        try { await acp.NotifyAsync("session/cancel", new AcpCancel(sessionId!), AcpJson.Default.AcpCancel, ct); result = CancelResult(turn.Id, await turn.End.Task.WaitAsync(ct)); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = new(Outcome.CancelUnknown, turn.Id, "outcome-unknown:" + e.GetType().Name, State: CancelUnknown); }
        lock (gate) { return cancels.TryAdd(turn.Id, result) ? result : cancels[turn.Id]; }
    }
    // §3: an aborted end proves cancelled only with ownership proof through the effect. ACP observes no ownership, so it stays cancel-unknown.
    static AdapterResult CancelResult(string turn, string? stop) => stop is null or "cancelled"
        ? new(Outcome.CancelUnknown, turn, stop is null ? "outcome-unknown:turn-end" : "cancel-unknown-only:no-ownership-proof", State: CancelUnknown)
        : new(Outcome.AlreadyCompleted, turn, stop, State: AlreadyCompleted);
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
    // Quiesce stops new prompts; held work keeps custody. Resume only for this runtime incarnation.
    public Task QuiesceAsync(CancellationToken ct) { lock (gate) { quiesced = true; } return Task.CompletedTask; }
    public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => runtimeEpoch != RuntimeEpoch ? throw new InvalidOperationException("stale:runtime-epoch") : Resume();
    Task Resume() { lock (gate) { quiesced = false; } return PumpAsync(); }
    // §6: ended needs keeper-observed process exit; a closed stream alone is unknown.
    public void ProcessExited() { lock (gate) { Emit("ended", null, null); } }
    // Turn content for our session after the prompt was written is turn activity correlated to it: runtime-ingested.
    void OnNotified(string method, JsonElement p)
    {
        lock (gate)
        {
            if (method != "session/update" || (current ?? writing) is not { Op.Now.State: < RuntimeIngested } t || Text(p, "sessionId") != sessionId
                || !TurnContent.Contains(Text(p.ValueKind == JsonValueKind.Object && p.TryGetProperty("update", out var u) ? u : default, "sessionUpdate") ?? "")) { return; }
            if (t == writing) { early = true; } else { t.Op.Now.State = RuntimeIngested; Emit("ingested", t, RuntimeIngested); }
        }
    }
    static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    void Lose(Turn t) { lock (gate) { (t.Op.Now.Reconciling, early) = (true, false); Emit("unknown", t, null); } }
    void OnClosed()
    {
        Op[] dropped;
        lock (gate) { (lost, dropped) = (true, [.. held]); if (current is { } t) { t.Op.Now.Reconciling = true; } Emit("unknown", current, null); }
        foreach (var op in dropped) { Withdraw(op, "acp:transport-closed"); }
    }
    void Withdraw(Op op, string reason)
    {
        lock (gate) { if (!held.Remove(op)) { return; } op.Withdrawal.Unregister(); ops.Remove(op.Key.Id); op.Payload = null; }
        op.Admission.TrySetResult(new(Outcome.Refused, Reason: reason, ProvenNoEffect: true));
    }
    void Emit(string kind, Turn? t, ReceiptState? state)
    {
        log.Add(new(++cursor, kind, t?.Op.Key.Id, t?.Id, null, state));
        if (log.Count > capacity) { log.RemoveAt(0); }
        Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
    }
    static Task<AdapterResult> Done(Outcome outcome, string reason, ReceiptState? state = null) => Task.FromResult(new AdapterResult(outcome, Reason: reason, ProvenNoEffect: true, State: state));
}