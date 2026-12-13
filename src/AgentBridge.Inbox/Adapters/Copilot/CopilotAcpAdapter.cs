using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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
    const string OnePrompt = "acp:one-prompt-per-turn";
    static readonly Capabilities Declared = new(new Dictionary<Cap, Capability>
    {
        [Cap.Append] = Capability.Supported, [Cap.NextTurn] = Capability.Supported,
        [Cap.Steer] = new(Support.Unsupported, OnePrompt), [Cap.NextEligibleBoundary] = new(Support.Unsupported, OnePrompt),
        [Cap.CancelTurn] = new(Support.Qualified, "cancel-unknown-only"), [Cap.CancelScope] = new(Support.Qualified, "session"),
        [Cap.EffectTimeFencing] = new(Support.Unsupported, "acp:no-expected-turn"), [Cap.KeyedIdempotence] = new(Support.Unsupported, "acp:no-client-message-id"),
        [Cap.DurableIngestionQuery] = new(Support.Unsupported, "adapter-lifetime-only"), [Cap.StateEvents] = new(Support.Qualified, "acp:prompt-response-turn-end"),
        [Cap.Questions] = new(Support.Qualified, "acp:session-request-permission"), [Cap.Answer] = new(Support.Qualified, "acp:offered-options-only"),
        [Cap.AnswerResolution] = new(Support.Qualified, "acp:tool-call-update-after-response"),
    }, MaxInputBytes);
    // Turn-content session/update variants (prompt-turn#session-updates); command, mode, config, info and usage updates may come outside any turn.
    static readonly HashSet<string> TurnContent = ["user_message_chunk", "agent_message_chunk", "agent_thought_chunk", "tool_call", "tool_call_update", "plan"];
    // Only identity, progress and result outlive submission: the payload is dropped once its prompt write was attempted or it was withdrawn.
    sealed class Op(Guid id, string fingerprint, ReadOnlyMemory<byte> payload)
    {
        public readonly (Guid Id, string Fingerprint) Key = (id, fingerprint);
        public ReadOnlyMemory<byte>? Payload = payload;
        public readonly TaskCompletionSource<AdapterResult> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (ReceiptState State, bool Reconciling, bool Settled, string? Turn) Now = (Queued, false, false, null);
    }
    sealed record Turn(string Id, Op Op, TaskCompletionSource<string?> End);
    // An open session/request_permission: the agent's request id, to answer it, its tool call (for resolution evidence) and what is shown.
    sealed record Asked(JsonElement NativeId, string? ToolCall, AcpQuestion Question);
    readonly Lock gate = new();
    readonly Dictionary<Guid, Asked> questions = [];
    // Reserved before the response is written, so a retry shares the one attempt and a conflicting fingerprint never claims a question.
    readonly Dictionary<Guid, (string Fingerprint, Task<AdapterResult> Result)> answers = [];
    // Answered questions awaiting the agent's tool_call_update for their tool call: the correlated evidence that it took the answer. Only an
    // update that shows the call progressing counts (the call is blocked on the request until the response reaches the agent; a pending one
    // proves nothing). One seen while the response is still being written is kept, and counts once that write succeeds.
    sealed class Resolving(Guid question, Guid op, string? turn) { public readonly Guid Question = question, Op = op; public readonly string? Turn = turn; public bool Written, Seen; }
    readonly Dictionary<string, Resolving> resolving = [];
    readonly SemaphoreSlim responding = new(1, 1); // orders each answer's claim and write against a cancel's responses and session/cancel
    bool cancelWrite; // a cancel's responses and session/cancel are being written: no next prompt until they are
    string? cancelling; // the turn being cancelled: permission requests for it are answered "cancelled", never opened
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
    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        lock (gate) { negotiation ??= NegotiateOnceAsync(); }
        var n = await negotiation.WaitAsync(ct);
        lock (gate) { return n with { Snapshot = new(current?.Id, new HashSet<Guid>(questions.Keys)) }; }
    }
    // What an open question shows a person: the tool call's title and kind, and the options the agent offered. Null once resolved.
    public AcpQuestion? Question(Guid questionId) { lock (gate) { return questions.GetValueOrDefault(questionId)?.Question; } }
    // https://agentclientprotocol.com/protocol/v1/initialization (version 1) then /session-setup (session/new; cwd is required).
    async Task<Negotiation> NegotiateOnceAsync()
    {
        acp.Notified += OnNotified; acp.Closed += OnClosed; acp.Requested += OnRequested;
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
        if (ct.CanBeCanceled) { ct.Register(() => Withdraw(op, "withdrawn-before-prompt")); }
        _ = PumpAsync();
        return op.Admission.Task;
    }
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Steer));
    // An answer selects one option the agent offered for that open question (the payload is its optionId). Writing it is provider admission
    // only: JSON-RPC carries no acknowledgement. Resolution is the agent's later, progressing tool_call_update for that question's tool call,
    // reported as a question-resolved event (§3 answer-resolved needs correlated runtime evidence). A question no longer open is stale with no
    // effect. The operation, its capacity and its question are reserved together, so a retry shares the one attempt, another fingerprint
    // conflicts, and nothing is claimed that cannot be kept. Claim and write hold `responding`, so a cancel can never overtake a claimed answer.
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct)
    {
        var (op, choice) = (envelope.Fields.OperationId, Encoding.UTF8.GetString(envelope.Fields.Payload.Span));
        lock (gate) { if (Known(op, envelope) is { } known) { return known; } }
        return Claimed();

        async Task<AdapterResult> Claimed()
        {
            await responding.WaitAsync(ct); // nothing is claimed yet, so the caller may give up while waiting
            Asked asked = null!;
            TaskCompletionSource<AdapterResult> attempt = null!;
            try
            {
                Task<AdapterResult>? early;
                lock (gate)
                {
                    early = Known(op, envelope)
                        ?? (envelope.Origin.Kind != OriginKind.Person ? Done(Outcome.Refused, "answer-requires-person")
                        : envelope.Fields.QuestionId != questionId || !questions.TryGetValue(questionId, out asked!) ? Done(Outcome.Stale, "stale:question", RejectedStale)
                        : !asked.Question.Options.Any(o => o.Id == choice) ? Done(Outcome.Refused, "answer:not-an-offered-option")
                        : answers.Count >= capacity && !answers.Any(a => a.Value.Result.IsCompleted) ? Done(Outcome.Refused, "backpressure:adapter-capacity")
                        : null);
                    if (early is null)
                    {
                        if (answers.Count >= capacity) { answers.Remove(answers.First(a => a.Value.Result.IsCompleted).Key); }
                        questions.Remove(questionId); // claimed: no second answer or cancel can respond to the same request
                        if (asked.ToolCall is { } claimed && (current ?? writing)?.Id is { } claimTurn)
                        {
                            if (resolving.Count >= capacity) { resolving.Remove(resolving.Keys.First()); } // that answer stays admitted
                            resolving[claimed] = new(questionId, op, claimTurn);
                        }
                        attempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        answers[op] = (envelope.Fingerprint, attempt.Task);
                    }
                }
                if (early is not null) { return await early; }
                AdapterResult result;
                try
                {
                    await acp.RespondAsync(asked.NativeId, new AcpPermissionResult(new("selected", choice)), AcpJson.Default.AcpPermissionResult, CancellationToken.None);
                    result = new(Outcome.Answered, choice, State: ProviderAdmitted);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { result = new(Outcome.Unknown, choice, "outcome-unknown:" + e.GetType().Name); }
                lock (gate)
                {
                    Emit(result.Outcome == Outcome.Answered ? "question-answered" : "question-unknown", null, result.State, questionId, op);
                    if (asked.ToolCall is { } call && resolving.TryGetValue(call, out var r) && r.Op == op)
                    {
                        if (result.Outcome != Outcome.Answered) { resolving.Remove(call); }
                        else if (r.Seen) { Resolved(call, r); }
                        else { r.Written = true; }
                    }
                }
                attempt.TrySetResult(result);
                return result;
            }
            finally { responding.Release(); }
        }
    }
    // Under gate: a known answer operation replays its one attempt; another fingerprint under its id conflicts.
    Task<AdapterResult>? Known(Guid op, Envelope envelope) => !answers.TryGetValue(op, out var prior) ? null
        : prior.Fingerprint == envelope.Fingerprint ? prior.Result : Done(Outcome.Refused, "identity-conflict", IdentityConflict);
    async Task PumpAsync()
    {
        Turn turn; AcpPrompt prompt;
        lock (gate)
        {
            if (writing is not null || current is not null || cancelWrite || quiesced || lost || held.Count == 0) { return; }
            (writing, early) = (turn = new($"acp-turn-{++turns}", held[0], new(TaskCreationOptions.RunContinuationsAsynchronously)), false);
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
            // Its tool calls are done: an answer still unresolved stays admitted, never resolved later by a stray update. One whose evidence
            // came while its response was still being written keeps it, and settles when that write does.
            foreach (var call in resolving.Where(x => x.Value.Turn == turn.Id && !(x.Value.Seen && !x.Value.Written)).Select(x => x.Key).ToArray()) { resolving.Remove(call); }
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
        // prompt-turn#cancellation: the client MUST answer every pending session/request_permission with "cancelled" when it cancels. Holding
        // `responding` until session/cancel is written puts every claimed answer's response before it, and `cancelWrite` holds back the next
        // prompt meanwhile, so the session-scoped cancel can only reach this turn. The caller's token bounds only the wait: once questions
        // are claimed, their responses and the cancel are always written.
        Asked[] pending;
        await responding.WaitAsync(ct);
        try
        {
            lock (gate)
            {
                // Revalidated: while this waited, the turn may have ended and its successor started.
                if (cancels.TryGetValue(turn.Id, out var prior)) { return prior; }
                if (ended.TryGetValue(turn.Id, out var stop)) { return cancels[turn.Id] = CancelResult(turn.Id, stop); }
                if (current != turn) { return new(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true); }
                if (lost) { return cancels[turn.Id] = new(Outcome.CancelUnknown, turn.Id, "acp:transport-closed", State: CancelUnknown); }
                (cancelling, cancelWrite) = (turn.Id, true);
                pending = [.. questions.Values];
                questions.Clear();
                foreach (var a in pending) { Emit("question-closed", null, null, a.Question.Id); }
            }
            foreach (var a in pending) { await acp.RespondAsync(a.NativeId, new AcpPermissionResult(new("cancelled", null)), AcpJson.Default.AcpPermissionResult, CancellationToken.None); }
            await acp.NotifyAsync("session/cancel", new AcpCancel(sessionId!), AcpJson.Default.AcpCancel, CancellationToken.None);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            result = new(Outcome.CancelUnknown, turn.Id, "outcome-unknown:" + e.GetType().Name, State: CancelUnknown);
            lock (gate) { return cancels.TryAdd(turn.Id, result) ? result : cancels[turn.Id]; }
        }
        finally
        {
            lock (gate) { cancelWrite = false; }
            responding.Release();
            _ = PumpAsync();
        }
        try { result = CancelResult(turn.Id, await turn.End.Task.WaitAsync(ct)); }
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
            var update = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("update", out var up) ? up : default;
            if (method == "session/update" && Text(p, "sessionId") == sessionId && Text(update, "sessionUpdate") == "tool_call_update"
                && Text(update, "toolCallId") is { } call && resolving.TryGetValue(call, out var r)
                && Text(update, "status") is "in_progress" or "completed" or "failed")
            { if (r.Written) { Resolved(call, r); } else { r.Seen = true; } }
            if (method != "session/update" || (current ?? writing) is not { Op.Now.State: < RuntimeIngested } t || Text(p, "sessionId") != sessionId
                || !TurnContent.Contains(Text(p.ValueKind == JsonValueKind.Object && p.TryGetProperty("update", out var u) ? u : default, "sessionUpdate") ?? "")) { return; }
            if (t == writing) { early = true; } else { t.Op.Now.State = RuntimeIngested; Emit("ingested", t, RuntimeIngested); }
        }
    }
    static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    // session/request_permission for our session becomes one open question. Its id is derived from this incarnation and the agent's request
    // id, so a duplicate keeps its mapping and the same native id in another session or incarnation never collides (§6). A request that
    // cannot be shown whole (no options) is left unanswered, as before, rather than answered for anyone.
    void OnRequested(JsonElement id, string method, JsonElement p)
    {
        if (method != "session/request_permission" || Text(p, "sessionId") is not { } session) { return; }
        var options = p.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array
            ? o.EnumerateArray().Select(x => (Id: Text(x, "optionId"), Name: Text(x, "name"), Kind: Text(x, "kind"))).ToArray() : [];
        if (options.Length == 0 || options.Any(x => x.Id is null)) { return; }
        var call = p.TryGetProperty("toolCall", out var tc) ? tc : default;
        lock (gate)
        {
            if (session != sessionId || lost) { return; }
            // prompt-turn#cancellation: a request for a turn being cancelled is answered "cancelled", never opened to anyone. So is one past
            // the open-question cap: failing closed (the tool does not run) rather than evicting a question someone may be answering.
            var qid = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{RuntimeEpoch:N}|{session}|{id.GetRawText()}")).AsSpan(0, 16));
            if (questions.ContainsKey(qid)) { return; }
            if (cancelling is not null && cancelling == current?.Id || questions.Count >= capacity)
            {
                _ = acp.RespondAsync(id, new AcpPermissionResult(new("cancelled", null)), AcpJson.Default.AcpPermissionResult, default)
                    .ContinueWith(_ => { }, TaskScheduler.Default);
                return;
            }
            questions[qid] = new(id, Text(call, "toolCallId"), new(qid, Text(call, "title") ?? "", Text(call, "kind") ?? "", [.. options.Select(x => new AcpOption(x.Id!, x.Name ?? x.Id!, x.Kind ?? ""))]));
            Emit("question", current, null, qid);
        }
    }
    void Lose(Turn t) { lock (gate) { (t.Op.Now.Reconciling, early) = (true, false); Emit("unknown", t, null); } }
    void OnClosed()
    {
        Op[] dropped;
        lock (gate)
        {
            (lost, dropped) = (true, [.. held]);
            if (current is { } t) { t.Op.Now.Reconciling = true; }
            Emit("unknown", current, null);
            foreach (var q in questions.Keys) { Emit("question-closed", null, null, q); } // no response can reach the agent any more
            questions.Clear();
            resolving.Clear(); // nor can its evidence: answered questions stay admitted, never resolved
        }
        foreach (var op in dropped) { Withdraw(op, "acp:transport-closed"); }
    }
    void Withdraw(Op op, string reason)
    {
        lock (gate) { if (!held.Remove(op)) { return; } ops.Remove(op.Key.Id); op.Payload = null; }
        op.Admission.TrySetResult(new(Outcome.Refused, Reason: reason, ProvenNoEffect: true));
    }
    void Emit(string kind, Turn? t, ReceiptState? state, Guid? question = null, Guid? op = null)
    {
        log.Add(new(++cursor, kind, op ?? t?.Op.Key.Id, t?.Id, question, state));
        if (log.Count > capacity) { log.RemoveAt(0); }
        Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
    }
    // Under gate: the agent took the answer (its tool call moved on after the response was written).
    void Resolved(string call, Resolving r) { resolving.Remove(call); Emit("question-resolved", null, AnswerResolved, r.Question, r.Op); }
    static Task<AdapterResult> Done(Outcome outcome, string reason, ReceiptState? state = null) => Task.FromResult(new AdapterResult(outcome, Reason: reason, ProvenNoEffect: true, State: state));
}

// An open permission question as a person sees it: what the tool call would do, and the options the agent offered (allow once, always
// allow, deny, ...). Answering means choosing one optionId.
public sealed record AcpQuestion(Guid Id, string Title, string Kind, IReadOnlyList<AcpOption> Options);
public sealed record AcpOption(string Id, string Name, string Kind);