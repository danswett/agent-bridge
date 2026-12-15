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
// resume: a session to load (ACP session/load) rather than one to start; see ResumeFailure.
public sealed class CopilotAcpAdapter(AcpClient acp, string cwd, int capacity = CopilotAcpAdapter.Capacity, string? resume = null,
    Func<TimeSpan, CancellationToken, Task>? wait = null) : IInboxAdapter
{
    public const int MaxInputBytes = 256 * 1024, Capacity = 1024;
    // Prompt errors in a row that fault the session, and how long a written prompt may show no turn content before it is stalled.
    public const int FaultAfter = 3;
    public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(2);
    // 2 s, doubling, at most 5 min between attempts.
    internal static TimeSpan Backoff(int failures) => TimeSpan.FromSeconds(Math.Min(300, 2 << Math.Min(failures - 1, 8)));
    readonly Func<TimeSpan, CancellationToken, Task> after = wait ?? Task.Delay;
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
    sealed class Op(Guid id, string fingerprint, InboxPromptBody prompt)
    {
        public readonly (Guid Id, string Fingerprint) Key = (id, fingerprint);
        public InboxPromptBody? Prompt = prompt;
        // The caller's withdrawal while held; released (never waited on, as its callback takes the gate) once the op leaves the FIFO.
        public CancellationTokenRegistration Withdrawal;
        public readonly TaskCompletionSource<AdapterResult> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (ReceiptState State, bool Reconciling, bool Settled, string? Turn) Now = (Queued, false, false, null);
    }
    sealed record Turn(string Id, Op Op, TaskCompletionSource<string?> End) { public readonly CancellationTokenSource Stall = new(); public bool Acted; }
    // An open session/request_permission: the agent's request id, to answer it, its tool call (for resolution evidence), the turn it was
    // asked in (closed at that turn's end) and what is shown.
    sealed record Asked(JsonElement NativeId, string? ToolCall, string Turn, AcpQuestion Question);
    // What the turn's tool calls said of themselves (title, kind), so an id-only permission request still shows what it would allow.
    readonly Dictionary<string, (string? Title, string? Kind, string? Turn)> tools = [];
    // Questions answered or closed in the live turn: a replayed request never reopens one. Scoped to the turn (cleared at its end, so a
    // later turn asking again is a new question a person must answer) and never evicted: past the cap, new requests fail closed.
    readonly Dictionary<Guid, string> retired = [];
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
    int holdPrompts; // responses that must reach the agent before any next prompt (a claimed answer's, a cancel's, a finished turn's) are being written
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
    bool early, quiesced, lost, retrying; // early: turn content arrived for `writing` before its write completed
    int failures; // prompt errors since the last turn that ended normally
    object? backoff; // the backoff holding `retrying`, so only it, or a withdraw of its prompt, releases it
    string? fault; // "prompt-failed" or "prompt-stalled" until a turn ends normally
    long cursor, turns;
    // Why this session is not taking its prompts, for the keeper to raise; null when it is.
    public string? Fault { get { lock (gate) { return fault; } } }
    public Guid RuntimeEpoch { get; } = Guid.NewGuid();
    public bool CanLoadSession { get; private set; }
    // promptCapabilities.image from initialize: whether an attached image may go inline rather than as a link to its staged copy.
    public bool TakesImages { get; private set; }
    // The agent's session id from session/new (or the loaded one); null until negotiated, and after a failed load. The keeper reports it to
    // the host (keeper.session) before any prompt.
    public string? SessionId { get { lock (gate) { return sessionId; } } }
    // Why the session to resume was not loaded: "acp:load-unsupported" (the agent declared no loadSession) or the load's error. Negotiation
    // still completes, with no session, so the keeper sends nothing and ends.
    public string? ResumeFailure { get { lock (gate) { return resumeFailure; } } }
    string? resumeFailure;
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
        TakesImages = caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("promptCapabilities", out var prompts) && prompts.ValueKind == JsonValueKind.Object
            && prompts.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.True;
        if (resume is not null)
        {
            // The load replays the session's history as session/update before it answers; sessionId is set only after, so none of it is
            // read as a turn's content.
            string? failure = !CanLoadSession ? "acp:load-unsupported" : null;
            if (failure is null)
            {
                try { await acp.RequestAsync("session/load", new(resume, cwd, []), AcpJson.Default.AcpLoadSession, default); }
                catch (Exception e) when (e is not OutOfMemoryException) { failure = $"acp:load-failed: {e.GetType().Name}: {e.Message}"; }
            }
            lock (gate) { if (failure is null) { sessionId = resume; } else { resumeFailure = failure; } Emit("negotiated", null, null); }
            return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
        }
        var session = await acp.RequestAsync("session/new", new(cwd, []), AcpJson.Default.AcpNewSession, default);
        lock (gate) { sessionId = session.GetProperty("sessionId").GetString(); Emit("negotiated", null, null); }
        return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
    }
    // Admitted only once session/prompt is written; until then the envelope waits in the FIFO and a caller cancel withdraws it without effect.
    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct)
    {
        var f = envelope.Fields;
        if (f.Payload.Length > MaxInputBytes) { return Done(Outcome.Unsupported, "unsupported:max-input-bytes"); }
        // A reply with attachments (InboxPrompt) names the host's staged files; any other payload is the prompt's text.
        var body = f.ContentType != InboxPrompt.ContentType ? new InboxPromptBody(Encoding.UTF8.GetString(f.Payload.Span), [])
            : InboxPrompt.Decode(f.Payload.Span);
        if (body is null) { return Done(Outcome.Unsupported, "unsupported:prompt-body"); }
        Op op;
        lock (gate)
        {
            if (ops.TryGetValue(f.OperationId, out var old)) { return old.Key.Fingerprint == envelope.Fingerprint ? old.Admission.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (lost || sessionId is null) { return Done(Outcome.Refused, lost ? "acp:transport-closed" : "acp:not-negotiated"); }
            // At the cap a settled identity makes room; unsettled work is never evicted, so new work is refused without effect instead.
            if (ops.Count >= capacity && ops.Values.FirstOrDefault(o => o.Now.Settled) is { } settled) { ops.Remove(settled.Key.Id); }
            if (ops.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            held.Add(ops[f.OperationId] = op = new(f.OperationId, envelope.Fingerprint, body));
        }
        if (ct.CanBeCanceled)
        {
            var withdrawal = ct.Register(() => Withdraw(op, "withdrawn-before-prompt"));
            lock (gate) { if (held.Contains(op)) { op.Withdrawal = withdrawal; } else { withdrawal.Unregister(); } }
        }
        _ = PumpAsync();
        return op.Admission.Task;
    }
    // At most this much of a prompt's images goes inline, each at most InlineImageBytes (under common model image limits); the rest are linked.
    internal const long InlineImageBytes = 3 * 1024 * 1024, InlineBytes = 15 * 1024 * 1024;
    static readonly HashSet<string> InlineTypes = ["image/png", "image/jpeg", "image/gif", "image/webp"];
    // A prompt's ContentBlocks: its words, then each file in order. An image the agent can take inline goes as an image (its uri naming the
    // staged copy); anything else, or an image that cannot be read now, is a resource_link to the staged copy, which the agent, running as
    // the same user on this machine, reads itself.
    internal static List<AcpContent> Content(InboxPromptBody body, bool images)
    {
        var blocks = new List<AcpContent>();
        if (body.Text.Length > 0 || body.Files.Count == 0) { blocks.Add(new("text", Text: body.Text)); }
        var budget = InlineBytes;
        foreach (var file in body.Files)
        {
            var uri = new Uri(file.Path).AbsoluteUri;
            if (images && InlineTypes.Contains(file.MimeType) && Inline(file.Path, ref budget) is { } data)
            { blocks.Add(new("image", Data: data, MimeType: file.MimeType, Uri: uri)); }
            else { blocks.Add(new("resource_link", Uri: uri, Name: file.Name, MimeType: file.MimeType, Size: file.Size)); }
        }
        return blocks;
    }
    static string? Inline(string path, ref long budget)
    {
        try
        {
            if (new FileInfo(path) is not { Exists: true, Length: var length } || length > InlineImageBytes || length > budget) { return null; }
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > budget) { return null; }
            budget -= bytes.Length;
            return Convert.ToBase64String(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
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
                        : asked.Turn != (current ?? writing)?.Id ? Done(Outcome.Stale, "stale:turn", RejectedStale)
                        : !asked.Question.Options.Any(o => o.Id == choice) ? Done(Outcome.Refused, "answer:not-an-offered-option")
                        : answers.Count >= capacity && !answers.Any(a => a.Value.Result.IsCompleted) ? Done(Outcome.Refused, "backpressure:adapter-capacity")
                        : null);
                    if (early is null)
                    {
                        if (answers.Count >= capacity) { answers.Remove(answers.First(a => a.Value.Result.IsCompleted).Key); }
                        questions.Remove(questionId); // claimed: no second answer or cancel can respond to the same request
                        holdPrompts++; // and no next prompt (which may reuse its native id) is written before its response
                        Retire(questionId, asked.Turn);
                        if (asked.ToolCall is { } claimed)
                        {
                            if (resolving.Count >= capacity) { resolving.Remove(resolving.Keys.First()); } // that answer stays admitted
                            resolving[claimed] = new(questionId, op, asked.Turn);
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
                    holdPrompts--;
                    Emit(result.Outcome == Outcome.Answered ? "question-answered" : "question-unknown", null, result.State, questionId, op);
                    if (asked.ToolCall is { } call && resolving.TryGetValue(call, out var r) && r.Op == op)
                    {
                        if (result.Outcome != Outcome.Answered) { resolving.Remove(call); }
                        else if (r.Seen) { Resolved(call, r); }
                        else { r.Written = true; }
                    }
                }
                _ = PumpAsync();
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
        Turn turn; InboxPromptBody body; string session;
        lock (gate)
        {
            if (writing is not null || current is not null || holdPrompts > 0 || quiesced || lost || retrying || held.Count == 0) { return; }
            // A prompt going again after an error answer keeps its turn id: its admission, receipt and any cancel all name that one.
            (writing, early) = (turn = new(held[0].Now.Turn ?? $"acp-turn-{++turns}", held[0], new(TaskCreationOptions.RunContinuationsAsynchronously)), false);
            held[0].Withdrawal.Unregister();
            held.RemoveAt(0);
            (turn.Op.Now.Turn, body, session, turn.Op.Prompt) = (turn.Id, turn.Op.Prompt!, sessionId!, null);
            var old = $"acp-turn-{turns - capacity}"; // bounded per-turn history
            ended.Remove(old); cancels.Remove(old);
        }
        Task<JsonElement> response;
        // Built outside the gate (it may read images); `writing` holds dispatch meanwhile.
        try { response = await acp.SendRequestAsync("session/prompt", new AcpPrompt(session, Content(body, TakesImages)), AcpJson.Default.AcpPrompt, default); }
        // A partial write may have reached the agent: the op reconciles, `writing` stays set so dispatch stays blocked, and early content is discarded.
        catch (Exception e) when (e is not OutOfMemoryException) { Lose(turn); turn.Op.Admission.TrySetResult(new(Outcome.Unknown, turn.Id, "outcome-unknown:" + e.GetType().Name)); return; }
        // Turn content counts only from the start of this prompt's write, and only once the write succeeded.
        lock (gate)
        {
            (current, writing, turn.Op.Now.State) = (turn, null, early ? RuntimeIngested : ProviderAdmitted);
            Emit("turn-start", turn, ProviderAdmitted); if (early) { Emit("ingested", turn, RuntimeIngested); Recovered(); }
        }
        turn.Op.Admission.TrySetResult(new(Outcome.Admitted, turn.Id, State: ProviderAdmitted));
        _ = Watch(turn);
        string stop;
        try { stop = (await response).GetProperty("stopReason").GetString() ?? throw new KeyNotFoundException(); }
        catch (AcpException e) when (e.Message != AcpClient.MalformedResponse) { await Failed(turn, body, e.Code); return; }
        // No definitive turn end: the op reconciles and `current` stays set, so one-prompt-per-turn keeps dispatch blocked until exit or close.
        catch (Exception e) when (e is IOException or AcpException or KeyNotFoundException or InvalidOperationException) { Lose(turn); turn.End.TrySetResult(null); return; }
        await End(turn, stop);
        _ = PumpAsync();
    }
    // A JSON-RPC error answering session/prompt ends that request, so the turn is over and the next prompt may go (prompt-turn): the session
    // is never left blocked on it. A prompt the agent answered with an error before any turn content or permission request (a managed
    // policy it could not apply, CLI 1.0.126) goes again first, after a backoff, so neither it nor the work behind it is lost; one the agent
    // had begun ends there, and so does a turn being cancelled or a request the agent could not take (JSON-RPC parse, request, method or
    // params). FaultAfter errors in a row fault the session for the keeper to raise; turn content or a normal turn end recovers it.
    async Task Failed(Turn turn, InboxPromptBody body, int code)
    {
        bool retry;
        TimeSpan delay;
        var mine = new object();
        lock (gate)
        {
            retry = turn.Op.Now.State < RuntimeIngested && !turn.Acted && cancelling != turn.Id && code is not (-32700 or -32600 or -32601 or -32602);
            delay = Backoff(++failures);
            if (retry) { (turn.Op.Prompt, retrying, backoff) = (body, true, mine); held.Insert(0, turn.Op); }
            if (failures >= FaultAfter) { Faulted("prompt-failed", turn); }
        }
        await End(turn, retry ? null : "error");
        // A withdraw between those locks found `current` still set: pump now, and `retrying` holds back any backoff still live.
        if (retry) { _ = PumpAsync(); await after(delay, CancellationToken.None); lock (gate) { if (backoff == mine) { (retrying, backoff) = (false, null); } } }
        _ = PumpAsync();
    }
    // A written prompt with no turn content for StallAfter (the CLI holding its queued turns while a managed policy is not applied) faults the
    // session; its first turn content or any normal turn end recovers it. Nothing is cancelled or sent again: the prompt may still run.
    async Task Watch(Turn turn)
    {
        try { await after(StallAfter, turn.Stall.Token); } catch (OperationCanceledException) { return; }
        lock (gate) { if (current == turn && turn.Op.Now.State < RuntimeIngested && !turn.Acted && fault is null) { Faulted("prompt-stalled", turn); } }
    }
    // Under gate: a prompt waiting to go again after an error answer is withdrawn by its cancel, never sent again. The agent saw it once, so
    // nothing is proven.
    AdapterResult? Withdrawn(string turn)
    {
        // One being written again cannot be withdrawn nor yet cancelled: unknown, and not kept, so a later cancel can still reach its turn.
        if (writing?.Id == turn) { return new(Outcome.CancelUnknown, turn, "outcome-unknown:prompt-resending", State: CancelUnknown); }
        if (held.FirstOrDefault(o => o.Now.Turn == turn) is not { } op) { return null; }
        (op.Prompt, op.Now.Settled, ended[turn]) = (null, true, "error");
        held.Remove(op);
        (retrying, backoff) = (false, null); // the only held op with a turn is the one backing off: the work behind it goes now
        _ = Task.Run(PumpAsync);
        Emit("turn-end:error", new(turn, op, new()), null);
        return cancels[turn] = CancelResult(turn, "error");
    }
    // Under gate.
    void Faulted(string why, Turn turn) { if (fault != why) { fault = why; Emit("fault:" + why, turn, null); } }
    void Recovered() { failures = 0; if (fault is not null) { fault = null; Emit("recovered", null, null); } }
    // The turn's end: stop is its stopReason, "error" for an error answer that settles it, or null for one whose prompt goes again.
    async Task End(Turn turn, string? stop)
    {
        Asked[] orphaned;
        lock (gate)
        {
            // The prompt response is correlated turn evidence; "cancelled" ends the turn without proving the input was processed, and an
            // error proves nothing beyond what was seen.
            if (stop is "error") { turn.Op.Now.Settled = true; }
            else if (stop is not null) { turn.Op.Now = turn.Op.Now with { State = stop == "cancelled" ? RuntimeIngested : Processed, Settled = true }; }
            if (stop is not null) { ended[turn.Id] = stop; }
            current = null;
            turn.Stall.Cancel();
            // Its tool calls are done: an answer still unresolved stays admitted, never resolved later by a stray update. One whose evidence
            // came while its response was still being written keeps it, and settles when that write does.
            foreach (var call in resolving.Where(x => x.Value.Turn == turn.Id && !(x.Value.Seen && !x.Value.Written)).Select(x => x.Key).ToArray()) { resolving.Remove(call); }
            foreach (var tool in tools.Where(x => x.Value.Turn == turn.Id).Select(x => x.Key).ToArray()) { tools.Remove(tool); }
            // A question its turn outlived is closed for good: it can no longer be answered, and the agent is told "cancelled".
            orphaned = [.. questions.Values.Where(q => q.Turn == turn.Id)];
            foreach (var q in orphaned) { questions.Remove(q.Question.Id); Retire(q.Question.Id, q.Turn); Emit("question-closed", null, null, q.Question.Id); }
            foreach (var gone in retired.Where(x => x.Value == turn.Id).Select(x => x.Key).ToArray()) { retired.Remove(gone); }
            // Their "cancelled" must reach the agent before any next prompt: a later turn may reuse a native request id.
            if (orphaned.Length > 0) { holdPrompts++; }
            Emit(stop is null ? "prompt-error" : "turn-end:" + stop, turn, stop is null or "cancelled" or "error" ? null : Processed);
            if (stop is not (null or "error")) { Recovered(); }
        }
        if (orphaned.Length > 0)
        {
            try
            {
                foreach (var q in orphaned)
                { await acp.RespondAsync(q.NativeId, new AcpPermissionResult(new("cancelled", null)), AcpJson.Default.AcpPermissionResult, CancellationToken.None); }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { } // the transport is gone: no next prompt can reach the agent either
            finally { lock (gate) { holdPrompts--; } }
        }
        turn.End.TrySetResult(stop);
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
            if (Withdrawn(expectedTurnId) is { } withdrawn) { return withdrawn; }
            if (current?.Id != expectedTurnId) { return new(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true); }
            if (lost) { return cancels[expectedTurnId] = new(Outcome.CancelUnknown, expectedTurnId, "acp:transport-closed", State: CancelUnknown); }
            turn = current;
        }
        AdapterResult result;
        // prompt-turn#cancellation: the client MUST answer every pending session/request_permission with "cancelled" when it cancels. Holding
        // `responding` until session/cancel is written puts every claimed answer's response before it, and `holdPrompts` holds back the next
        // prompt meanwhile, so the session-scoped cancel can only reach this turn. The caller's token bounds only the wait: once questions
        // are claimed, their responses and the cancel are always written.
        Asked[] pending;
        var holding = false;
        await responding.WaitAsync(ct);
        try
        {
            lock (gate)
            {
                // Revalidated: while this waited, the turn may have ended and its successor started.
                if (cancels.TryGetValue(turn.Id, out var prior)) { return prior; }
                if (ended.TryGetValue(turn.Id, out var stop)) { return cancels[turn.Id] = CancelResult(turn.Id, stop); }
                if (Withdrawn(turn.Id) is { } withdrawn) { return withdrawn; }
                if (current?.Id != turn.Id) { return new(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true); }
                turn = current; // the same prompt, gone again after an error answer
                if (lost) { return cancels[turn.Id] = new(Outcome.CancelUnknown, turn.Id, "acp:transport-closed", State: CancelUnknown); }
                (cancelling, holdPrompts, holding) = (turn.Id, holdPrompts + 1, true);
                pending = [.. questions.Values];
                questions.Clear();
                foreach (var a in pending) { Retire(a.Question.Id, a.Turn); Emit("question-closed", null, null, a.Question.Id); }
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
            if (holding) { lock (gate) { holdPrompts--; } }
            responding.Release();
            _ = PumpAsync();
        }
        try { result = CancelResult(turn.Id, await turn.End.Task.WaitAsync(ct)); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = new(Outcome.CancelUnknown, turn.Id, "outcome-unknown:" + e.GetType().Name, State: CancelUnknown); }
        lock (gate) { return cancels.TryAdd(turn.Id, result) ? result : cancels[turn.Id]; }
    }
    // §3: an aborted end proves cancelled only with ownership proof through the effect. ACP observes no ownership, so it stays cancel-unknown.
    // An error answer proves neither.
    static AdapterResult CancelResult(string turn, string? stop) => stop is null or "cancelled" or "error"
        ? new(Outcome.CancelUnknown, turn, stop switch { null => "outcome-unknown:turn-end", "error" => "outcome-unknown:prompt-error", _ => "cancel-unknown-only:no-ownership-proof" }, State: CancelUnknown)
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
            if (method == "session/update" && Text(p, "sessionId") == sessionId && Text(update, "sessionUpdate") is "tool_call" or "tool_call_update"
                && Text(update, "toolCallId") is { } tool && (current ?? writing)?.Id is { } toolTurn)
            {
                var known = tools.GetValueOrDefault(tool);
                if (!tools.ContainsKey(tool) && tools.Count >= capacity) { tools.Remove(tools.Keys.First()); }
                tools[tool] = (Text(update, "title") ?? known.Title, Text(update, "kind") ?? known.Kind, toolTurn);
            }
            if (method == "session/update" && Text(p, "sessionId") == sessionId && Text(update, "sessionUpdate") == "tool_call_update"
                && Text(update, "toolCallId") is { } call && resolving.TryGetValue(call, out var r)
                && Text(update, "status") is "in_progress" or "completed" or "failed")
            { if (r.Written) { Resolved(call, r); } else { r.Seen = true; } }
            if (method != "session/update" || (current ?? writing) is not { Op.Now.State: < RuntimeIngested } t || Text(p, "sessionId") != sessionId
                || !TurnContent.Contains(Text(p.ValueKind == JsonValueKind.Object && p.TryGetProperty("update", out var u) ? u : default, "sessionUpdate") ?? "")) { return; }
            if (t == writing) { early = true; } else { t.Op.Now.State = RuntimeIngested; Emit("ingested", t, RuntimeIngested); Recovered(); }
        }
    }
    static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    // session/request_permission for our session becomes one open question, bound to the turn it was asked in. Its id is derived from this
    // incarnation and the agent's request id, so a duplicate keeps its mapping, a replay after it was answered or closed never reopens it,
    // and the same native id in another session or incarnation never collides (§6). The request's toolCall may carry only its id
    // (ToolCallUpdate): what the turn's tool calls said of themselves fills in the rest. A request that still cannot say what it would allow,
    // or comes outside any turn, fails closed ("cancelled": the tool does not run), as does one offering no usable option, so no request is left unanswered.
    void OnRequested(JsonElement id, string method, JsonElement p)
    {
        if (method != "session/request_permission" || Text(p, "sessionId") is not { } session) { return; }
        var options = p.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array
            ? o.EnumerateArray().Select(x => (Id: Text(x, "optionId"), Name: Text(x, "name"), Kind: Text(x, "kind"))).ToArray() : [];
        var call = p.TryGetProperty("toolCall", out var tc) ? tc : default;
        lock (gate)
        {
            if (session != sessionId || lost) { return; }
            // prompt-turn#cancellation: a request for a turn being cancelled is answered "cancelled", never opened to anyone. So is one past
            // the open-question cap: failing closed (the tool does not run) rather than evicting a question someone may be answering.
            // The question's identity includes its turn: a native id reused in a later turn is a different question, which no answer meant
            // for an earlier one can ever claim. A prompt that asked one is never sent again, so no attempt of it shares those ids.
            var at = current ?? writing;
            // A permission request shows the agent running the prompt: a tool may have run, so an error answering it never sends it again.
            if (at is not null) { at.Acted = true; }
            var turn = at?.Id;
            var qid = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{RuntimeEpoch:N}|{session}|{turn}|{id.GetRawText()}")).AsSpan(0, 16));
            if (questions.ContainsKey(qid) || retired.ContainsKey(qid)) { return; }
            var toolCall = Text(call, "toolCallId");
            var known = toolCall is null ? default : tools.GetValueOrDefault(toolCall);
            var (title, kind) = (Text(call, "title") ?? known.Title, Text(call, "kind") ?? known.Kind);
            // Refused requests never opened, so they retire nothing: a duplicate of one is simply refused again.
            if (cancelling is not null && cancelling == current?.Id || questions.Count >= capacity || retired.Count >= capacity
                || string.IsNullOrWhiteSpace(title) || turn is null || options.Length == 0 || options.Any(x => x.Id is null))
            {
                _ = acp.RespondAsync(id, new AcpPermissionResult(new("cancelled", null)), AcpJson.Default.AcpPermissionResult, default)
                    .ContinueWith(_ => { }, TaskScheduler.Default);
                return;
            }
            questions[qid] = new(id, toolCall, turn, new(qid, title, kind ?? "", [.. options.Select(x => new AcpOption(x.Id!, x.Name ?? x.Id!, x.Kind ?? ""))]));
            Emit("question", current, null, qid);
        }
    }
    // Under gate: an opened question leaves for good within its turn.
    void Retire(Guid question, string turn) => retired[question] = turn;
    void Lose(Turn t) { lock (gate) { (t.Op.Now.Reconciling, early) = (true, false); t.Stall.Cancel(); Emit("unknown", t, null); } }
    void OnClosed()
    {
        Op[] dropped;
        lock (gate)
        {
            (lost, dropped) = (true, [.. held]);
            if (current is { } t) { t.Op.Now.Reconciling = true; t.Stall.Cancel(); }
            // As is a prompt waiting to go again (Withdraw), before "unknown" is seen.
            foreach (var op in held.Where(o => o.Admission.Task.IsCompleted)) { op.Now.Reconciling = true; }
            Emit("unknown", current, null);
            foreach (var q in questions.Values) { Retire(q.Question.Id, q.Turn); Emit("question-closed", null, null, q.Question.Id); } // no response can reach the agent any more
            questions.Clear();
            resolving.Clear(); // nor can its evidence: answered questions stay admitted, never resolved
        }
        foreach (var op in dropped) { Withdraw(op, "acp:transport-closed"); }
    }
    void Withdraw(Op op, string reason)
    {
        lock (gate)
        {
            if (!held.Remove(op)) { return; }
            op.Withdrawal.Unregister(); op.Prompt = null;
            // An admitted prompt waiting to go again was written once: it reconciles, never forgotten as if it had no effect.
            if (op.Admission.Task.IsCompleted) { op.Now.Reconciling = true; return; }
            ops.Remove(op.Key.Id);
        }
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