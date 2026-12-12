using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Contract;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Adapters.Copilot;

// §5/§8 Copilot over ACP (`copilot --acp`). ACP v1 runs one session/prompt per session at a time: a turn ends only when the agent answers
// the prompt with a stopReason, and only then may the client prompt again (https://agentclientprotocol.com/protocol/v1/prompt-turn).
// So a send during a turn is held in this adapter's FIFO, never refused or typed, and becomes the next session/prompt.
public sealed class CopilotAcpAdapter(AcpClient acp, string cwd) : IInboxAdapter
{
    public const int MaxInputBytes = 256 * 1024;
    const string OnePrompt = "acp:one-prompt-per-turn", CutG = "deferred:cut-g";
    static readonly Capabilities Declared = new(new Dictionary<Cap, Capability>
    {
        [Cap.Append] = Capability.Supported, [Cap.NextTurn] = Capability.Supported,
        [Cap.Steer] = new(Support.Unsupported, OnePrompt), [Cap.NextEligibleBoundary] = new(Support.Unsupported, OnePrompt),
        [Cap.CancelTurn] = new(Support.Qualified, "acp:session-cancel-unfenced"), [Cap.CancelScope] = new(Support.Qualified, "session"),
        [Cap.EffectTimeFencing] = new(Support.Unsupported, "acp:no-expected-turn"), [Cap.KeyedIdempotence] = new(Support.Unsupported, "acp:no-client-message-id"),
        [Cap.DurableIngestionQuery] = new(Support.Unsupported, "adapter-lifetime-only"), [Cap.StateEvents] = new(Support.Qualified, "acp:prompt-response-turn-end"),
        [Cap.Answer] = new(Support.Unsupported, CutG), [Cap.Questions] = new(Support.Unsupported, CutG), [Cap.AnswerResolution] = new(Support.Unsupported, CutG),
    }, MaxInputBytes);
    sealed class Op(Envelope env)
    {
        public readonly Envelope Env = env;
        public readonly TaskCompletionSource<AdapterResult> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (ReceiptState State, bool Reconciling, string? Turn) Now = (Queued, false, null);
    }
    sealed record Turn(string Id, Op Op, TaskCompletionSource<string?> End);
    readonly Lock gate = new();
    readonly Dictionary<Guid, Op> ops = [];
    readonly List<Op> held = [];
    readonly Dictionary<string, string?> ended = []; // turn id -> stopReason, null when the prompt failed
    readonly List<RuntimeEvent> log = [];
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<Negotiation>? negotiation;
    string? sessionId;
    Turn? current;
    bool quiesced, lost;
    public Guid RuntimeEpoch { get; } = Guid.NewGuid();
    public bool CanLoadSession { get; private set; }
    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        lock (gate) { negotiation ??= NegotiateOnceAsync(); }
        var n = await negotiation.WaitAsync(ct);
        lock (gate) { return n with { Snapshot = new(current?.Id, new HashSet<Guid>()) }; }
    }
    // https://agentclientprotocol.com/protocol/v1/initialization (version 1) then /session-setup (session/new; cwd is required).
    async Task<Negotiation> NegotiateOnceAsync()
    {
        acp.Notified += OnNotified;
        acp.Closed += OnClosed;
        _ = acp.RunAsync();
        var init = await acp.RequestAsync("initialize", new(1, new(new(false, false), false), new("agent-bridge", "1")), AcpJson.Default.AcpInitialize, default);
        if (init.GetProperty("protocolVersion").GetInt32() != 1) { throw new NotSupportedException("acp:protocol-version"); }
        CanLoadSession = init.TryGetProperty("agentCapabilities", out var caps) && caps.TryGetProperty("loadSession", out var load) && load.ValueKind == JsonValueKind.True;
        var session = await acp.RequestAsync("session/new", new(cwd, []), AcpJson.Default.AcpNewSession, default);
        lock (gate) { sessionId = session.GetProperty("sessionId").GetString(); }
        return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
    }
    // Admitted only once session/prompt is written; until then the envelope waits in the FIFO and a caller cancel withdraws it without effect.
    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct)
    {
        if (envelope.Fields.Payload.Length > MaxInputBytes) { return Done(Outcome.Unsupported, "unsupported:max-input-bytes"); }
        Op op;
        lock (gate)
        {
            if (ops.TryGetValue(envelope.Fields.OperationId, out var old)) { return old.Env.Fingerprint == envelope.Fingerprint ? old.Admission.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (lost || sessionId is null) { return Done(Outcome.Refused, lost ? "acp:transport-closed" : "acp:not-negotiated"); }
            held.Add(ops[envelope.Fields.OperationId] = op = new(envelope));
        }
        if (ct.CanBeCanceled) { ct.Register(() => Withdraw(op, "withdrawn-before-prompt")); }
        _ = PumpAsync();
        return op.Admission.Task;
    }
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Steer));
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Answer));
    async Task PumpAsync()
    {
        Turn turn;
        lock (gate)
        {
            if (current is not null || quiesced || lost || held.Count == 0) { return; }
            current = turn = new($"acp-turn-{ended.Count + 1}", held[0], new(TaskCreationOptions.RunContinuationsAsynchronously));
            held.RemoveAt(0);
            turn.Op.Now.Turn = turn.Id;
        }
        var prompt = new AcpPrompt(sessionId!, [new("text", Encoding.UTF8.GetString(turn.Op.Env.Fields.Payload.Span))]);
        Task<JsonElement> response;
        try { response = await acp.SendRequestAsync("session/prompt", prompt, AcpJson.Default.AcpPrompt, default); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lock (gate) { turn.Op.Now.Reconciling = true; Emit("unknown", turn, null); } // a partial write may have reached the agent
            turn.Op.Admission.TrySetResult(new(Outcome.Unknown, turn.Id, "outcome-unknown:" + e.GetType().Name));
            return;
        }
        lock (gate) { turn.Op.Now.State = turn.Op.Now.State > ProviderAdmitted ? turn.Op.Now.State : ProviderAdmitted; Emit("turn-start", turn, ProviderAdmitted); }
        turn.Op.Admission.TrySetResult(new(Outcome.Admitted, turn.Id, State: ProviderAdmitted));
        string? stop;
        try { stop = (await response).GetProperty("stopReason").GetString(); }
        catch (IOException) { turn.End.TrySetResult(null); return; } // OnClosed reports unknown
        catch (Exception e) when (e is AcpException or KeyNotFoundException or InvalidOperationException) { stop = null; }
        lock (gate)
        {
            // The prompt response is correlated turn evidence; "cancelled" ends the turn without proving the input was processed.
            turn.Op.Now = stop is null ? turn.Op.Now with { Reconciling = true } : turn.Op.Now with { State = stop == "cancelled" ? RuntimeIngested : Processed };
            (ended[turn.Id], current) = (stop, null);
            Emit("turn-end:" + (stop ?? "error"), turn, stop is null or "cancelled" ? null : Processed);
        }
        turn.End.TrySetResult(stop);
        _ = PumpAsync();
    }
    // https://agentclientprotocol.com/protocol/v1/prompt-turn#cancellation: session/cancel is a session-scoped notification; the agent then
    // MUST answer the prompt with stopReason "cancelled". No expected-turn parameter exists, so the turn check is ours and pre-call only.
    public async Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct)
    {
        Turn turn;
        lock (gate)
        {
            if (scope != CancelScope.Session) { return new(Outcome.Unsupported, Reason: "unsupported:cancel-scope", ProvenNoEffect: true); }
            if (runtimeEpoch != RuntimeEpoch) { return new(Outcome.Stale, Reason: "stale:runtime-epoch", ProvenNoEffect: true); }
            if (ended.TryGetValue(expectedTurnId, out var stop)) { return Cancelled(expectedTurnId, stop is null or "cancelled" ? null : stop); }
            if (current?.Id != expectedTurnId) { return new(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true); }
            if (lost) { return new(Outcome.CancelUnknown, expectedTurnId, "acp:transport-closed", State: CancelUnknown); }
            turn = current;
        }
        try { await acp.NotifyAsync("session/cancel", new AcpCancel(sessionId!), AcpJson.Default.AcpCancel, ct); }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(Outcome.CancelUnknown, turn.Id, "outcome-unknown:" + e.GetType().Name, State: CancelUnknown); }
        return Cancelled(turn.Id, await turn.End.Task.WaitAsync(ct));
    }
    static AdapterResult Cancelled(string turn, string? stop) => stop switch
    {
        "cancelled" => new(Outcome.Cancelled, turn, State: ReceiptState.Cancelled),
        null => new(Outcome.CancelUnknown, turn, "outcome-unknown:turn-end", State: CancelUnknown),
        _ => new(Outcome.AlreadyCompleted, turn, stop, State: AlreadyCompleted),
    };
    public async IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, [EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            RuntimeEvent[] batch;
            Task wake;
            lock (gate) { (batch, wake) = ([.. log.Where(e => e.Cursor > afterCursor)], changed.Task); }
            foreach (var e in batch) { yield return e; afterCursor = e.Cursor; }
            if (batch.Length == 0) { await wake.WaitAsync(ct); }
        }
    }
    public Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct)
    {
        lock (gate) { return Task.FromResult(!ops.TryGetValue(operationId, out var op) ? new AdapterResult(Outcome.Unknown, Reason: "unknown-operation")
            : new(op.Now.Reconciling ? Outcome.Unknown : Outcome.Evidence, op.Now.Turn, op.Now.Reconciling ? "reconciling" : null, State: op.Now.State)); }
    }
    // Quiesce stops new prompts; held work keeps custody. Resume only for this runtime incarnation.
    public Task QuiesceAsync(CancellationToken ct) { lock (gate) { quiesced = true; } return Task.CompletedTask; }
    public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct)
    {
        if (runtimeEpoch != RuntimeEpoch) { throw new InvalidOperationException("stale:runtime-epoch"); }
        lock (gate) { quiesced = false; }
        return PumpAsync();
    }
    // §6: ended needs keeper-observed process exit; a closed stream alone is unknown.
    public void ProcessExited() { lock (gate) { Emit("ended", null, null); } }
    // Any session/update after the prompt is turn activity correlated to it: runtime-ingested.
    void OnNotified(string method, JsonElement p)
    {
        lock (gate)
        {
            if (method != "session/update" || current is not { Op.Now.State: < RuntimeIngested } t || !p.TryGetProperty("sessionId", out var s) || s.GetString() != sessionId) { return; }
            t.Op.Now.State = RuntimeIngested;
            Emit("ingested", t, RuntimeIngested);
        }
    }
    void OnClosed()
    {
        Op[] dropped;
        lock (gate)
        {
            lost = true;
            if (current is { } t) { t.Op.Now.Reconciling = true; }
            Emit("unknown", current, null);
            dropped = [.. held];
        }
        foreach (var op in dropped) { Withdraw(op, "acp:transport-closed"); }
    }
    void Withdraw(Op op, string reason)
    {
        lock (gate) { if (!held.Remove(op)) { return; } ops.Remove(op.Env.Fields.OperationId); }
        op.Admission.TrySetResult(new(Outcome.Refused, Reason: reason, ProvenNoEffect: true));
    }
    void Emit(string kind, Turn? t, ReceiptState? state)
    {
        log.Add(new(log.Count + 1, kind, t?.Op.Env.Fields.OperationId, t?.Id, null, state));
        Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
    }
    static Task<AdapterResult> Done(Outcome outcome, string reason, ReceiptState? state = null) => Task.FromResult(new AdapterResult(outcome, Reason: reason, ProvenNoEffect: true, State: state));
}