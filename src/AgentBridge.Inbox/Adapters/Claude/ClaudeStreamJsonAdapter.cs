using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Contract;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Adapters.Claude;

// §5/§6 Claude Code over `claude -p` with stream-json both ways (C1, INERT: nothing constructs it). One session per adapter, under the
// id we chose (--session-id). Unlike Codex the runtime queues input itself: a message written with priority "later" during a turn waits
// for that turn's end and then starts its own, so this adapter holds nothing across a turn: every append is written at once, always
// "later". Receipts need the runtime to name OUR uuid for the message in this session: command_lifecycle "queued" admits
// it, "started" ingests it, and a result listing it settles it (processed only for a success).
// Steering (§5a, C2): the keeper steers, through SteerAsync, with the turn it read; a send never steers on its own. A steer is the same
// one user line written with priority "next", which the runtime reads at the open turn's next TOOL BOUNDARY without interrupting
// anything. THE FENCE IS THIS ADAPTER'S ONLY: the wire names no turn, so the runtime checks none. The steer is written only while the
// named turn is the open one, but the turn that consumes it may be a LATER one: seen live, a "next" written while the model was only
// writing (no tool running), or behind a permission request nobody answered, stayed queued, the turn's result named only its first
// message, and the "next" message was then started in a turn of its own. So a steered message has the turn id of whichever turn its
// "started" falls in. Delivered once either way; never lost, never twice. Priority "now" (which interrupts) and the interrupt
// request are never written.
// Questions and permissions (C3): every can_use_tool request is an open question bound to its turn, closed when its turn ends, the
// runtime withdraws it (control_cancel_request) or the adapter goes down. An AskUserQuestion carries what it asks as data. Any other
// tool's request is a permission question with exactly two answers, Allow and Deny. Both are answered only by a person, through
// AnswerAsync, with the request's own control_response. NOTHING IS EVER ANSWERED WITHOUT A PERSON: no allow or deny by default, by
// rule or after a wait, so a turn that asks waits until someone answers, and every message queued behind it waits with it. The
// runtime's permission_suggestions (such as switching the session to accept edits) are never offered and never applied.
// #8493: a turn whose result line is lost would stay open for ever; one the runtime writes nothing for faults turn-silent (TurnSettle), report-only.
public sealed class ClaudeStreamJsonAdapter(ClaudeClient client, string sessionId, int capacity = ClaudeStreamJsonAdapter.Capacity,
    Func<TimeSpan, CancellationToken, Task>? wait = null) : IInboxAdapter, IQuestionSource
{
    readonly Func<TimeSpan, CancellationToken, Task> after = wait ?? Task.Delay;
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
    public const int MaxInputBytes = 256 * 1024, Capacity = 1024;
    // What a request may hold and still be shown whole (C6). Past any of these it is not opened and not cut down: request-unopened.
    public const int MaxQuestions = 16, MaxOptions = 32, MaxTextChars = 4096, MaxRequestInputChars = MaxInputBytes;
    // Why a can_use_tool request was not opened as a question: the closed list a request-unopened event's kind ends with.
    public const string NotShownWhole = "not-shown-whole", NoTurn = "no-turn", AtCapacity = "at-capacity", NoToolUseId = "no-tool-use-id", Repeat = "repeat";
    static readonly Capability ByResponse = new(Support.Qualified, "claude:can-use-tool-response");
    static readonly Capabilities Declared = new(new Dictionary<Cap, Capability>
    {
        [Cap.Append] = Capability.Supported, [Cap.NextTurn] = Capability.Supported,
        // An interrupt ends the turn only, fenced by this adapter alone, and an aborted end carries no ownership proof (§3).
        [Cap.CancelTurn] = new(Support.Qualified, "claude:interrupt:adapter-fenced:cancel-unknown-only"), [Cap.CancelScope] = new(Support.Qualified, "turn"),
        // "next" is read at a tool boundary of the open turn and nowhere else in it (seen: one and two messages behind a running tool
        // joined the turn; one written with no tool running did not). Otherwise it is the next turn. The runtime does not check the
        // turn, so there is no effect-time fence. No other door's input is observed, and no line tells a turn held open only by
        // background agents from a working one, so the snapshot never says Background.
        [Cap.Steer] = new(Support.Qualified, "claude:priority-next:tool-boundary-or-next-turn"), [Cap.EffectTimeFencing] = new(Support.Unsupported, "claude:no-turn-on-the-wire"),
        [Cap.NextEligibleBoundary] = new(Support.Qualified, "claude:priority-next"), [Cap.SafePoints] = new(Support.Qualified, "claude:tool-boundary-only"),
        [Cap.ConcurrentOwnerInput] = new(Support.Unsupported, "claude:not-observed"), [Cap.BackgroundPhase] = new(Support.Unsupported, "claude:no-background-signal"),
        [Cap.KeyedIdempotence] = new(Support.Unsupported, "claude:uuid-dedup-unproven"), [Cap.DurableIngestionQuery] = new(Support.Unsupported, "adapter-lifetime-only"),
        [Cap.StateEvents] = new(Support.Qualified, "claude:lifecycle-started-result"),
        // Resolution is the tool result the runtime writes for the same tool call, saying what was decided about it.
        [Cap.Answer] = ByResponse, [Cap.Questions] = ByResponse, [Cap.AnswerResolution] = new(Support.Qualified, "claude:tool-result-permission-decision"),
    }, MaxInputBytes);
    sealed class Op(Guid id, string fingerprint, ReadOnlyMemory<byte> payload)
    {
        public readonly (Guid Id, string Fingerprint) Key = (id, fingerprint);
        // An operation id is already a UUID, so it is the message's uuid as it is: nothing to map back, and a receipt names the operation.
        public readonly string Uuid = id.ToString("D");
        public ReadOnlyMemory<byte>? Payload = payload;
        public readonly TaskCompletionSource<AdapterResult> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (ReceiptState State, bool Reconciling, bool Settled, string? Turn) Now = (Queued, false, false, null);
        // Into: for a steer, the turn it was meant for (it is written "next"); null for a send. Digest: the payload's, which is what the
        // two doors compare, since a steer envelope and an append envelope for one message never share a fingerprint.
        public string? Into { get; init; }
        // Begun: its write holds the line and has started (set under the gate); from then it may be on the wire, whole or in part.
        public bool Begun;
        public required string Digest { get; init; }
        public bool Urgent { get; init; }
    }
    readonly Lock gate = new();
    readonly Dictionary<Guid, Op> ops = [];
    readonly List<Op> held = []; // not yet written: behind the write in progress, or quiesced. Never held for a turn.
    // An open AskUserQuestion request: the runtime's request id (to answer it by, next slice), its turn, and what it asks.
    // Input: the request's input as written, to go back unchanged in an allow. It is never rendered into the question here.
    sealed record Pending(string Turn, ClaudeQuestion Question, JsonElement Input);
    // Answer operations: reserved before the response is written, so a retry shares the one attempt and another fingerprint conflicts.
    readonly Dictionary<Guid, (string Fingerprint, Task<AdapterResult> Result)> answers = [];
    readonly HashSet<Guid> answerResolved = [];
    // An answered request, by request id, awaiting the tool result that names its tool call with the decision this answer gave. Gone: its
    // request was withdrawn or its turn ended before the answer was written, so it must not be. Seen: that tool result was read.
    sealed class Answered(Guid question, Guid op, string turn, string tool, string decision)
    {
        public readonly Guid Question = question, Op = op;
        public readonly string Turn = turn, Tool = tool, Decision = decision;
        public bool Written, Seen, Gone;
    }
    readonly Dictionary<string, Answered> resolving = [];
    public const string Denied = "The owner of this session did not allow this.";
    static readonly ClaudeOption[] AllowOrDeny = [new("Allow", "Let this tool call run as asked."), new("Deny", "Refuse this tool call.")];
    readonly Dictionary<Guid, Pending> questions = [];
    // Questions of the OPEN turn opened and since closed, so a request the runtime repeats in that turn never reopens one. A question's
    // id names its turn, so nothing of an ended turn can come back: these are forgotten when the turn ends (review, Dec 18: kept for
    // the adapter's life, the 1,025th question never opened and its turn waited for good, unseen).
    readonly HashSet<Guid> retired = [];
    // Requests of the open turn that opened nothing, by request id: each raised one request-unopened event, and the snapshot counts
    // them, so a turn waiting on a request nobody can answer is seen and can be cancelled. Forgotten with the turn.
    readonly Dictionary<string, Guid> unopened = [];
    readonly HashSet<string> outside = []; // request ids already said as arriving with no turn of ours open
    // Turns that ended, by id, with how: "completed" (a success result) or the result's subtype, "cancelled" or "error".
    readonly Dictionary<string, string> ended = [];
    readonly Queue<string> endedOrder = [];
    // One cancel a turn, from the moment it is asked: every later cancel of that turn shares it, so no second interrupt is written.
    readonly Dictionary<string, Task<AdapterResult>> cancels = [];
    TaskCompletionSource<string?> turnEnd = new(TaskCreationOptions.RunContinuationsAsynchronously); // the open turn's end; null: none will come
    readonly List<RuntimeEvent> log = [];
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<Negotiation>? negotiation;
    Op? open; // the message whose "started" opened the turn now running. The wire has no turn id, so that message's uuid is the turn's.
    // #8493: the open turn's silence watch. Running: tool calls started and not yet finished (a long tool writes nothing while it runs).
    // Quiet: the silence summed over checks (TurnSettle.Step); Silent: turn-silent was said and no line has been heard since.
    sealed class Watch(Op opener, DateTimeOffset now)
    {
        public readonly Op Opener = opener;
        public readonly CancellationTokenSource Done = new();
        public readonly HashSet<string> Running = [];
        public DateTimeOffset Checked = now;
        public TimeSpan Quiet;
        public bool Silent;
    }
    Watch? watch;
    string? down; // why nothing more is written: the stream closed, or a write failed and may have left part of a line on it
    bool negotiated, writing, quiesced, unnamed, wentDown; // unnamed: a turn of ours started without declaring msg_lifecycle_v1
    Op? sending; // the pump's send, out of held and not yet known written: its own outcome is the pump's, not the adapter going down
    long cursor;
    public Guid RuntimeEpoch { get; } = Guid.NewGuid();
    public string SessionId => sessionId;
    DateTimeOffset since; // when the open turn's first message started
    // R3 (F2): the open turn, as CopilotAcpAdapter's Running and TurnReport, so the keeper watches it (KeeperWatch) and reports it to its
    // host (KeeperTurnReport), which is what lets turn.cancel reach it (CancelAsync, fenced on this epoch and this turn id). Since: when
    // the message that opened it started. Held: our sends not yet started, written or not: the runtime queues each "later" and starts it
    // only after this turn, so they wait on it as Copilot's held prompts do; a steer is meant for this turn and is not counted. Null
    // between turns and once the adapter is down (no turn of it can then be watched or cancelled).
    public (string Turn, DateTimeOffset Since, int Held)? Running { get { lock (gate) { return open is { } o && down is null ? (o.Uuid, since, Waiting().Count()) : null; } } }
    public AgentBridge.Inbox.Keeper.KeeperTurn? TurnReport { get { lock (gate) { return open is { } o && down is null
        ? new(o.Uuid, since, Waiting().Count(), Waiting().Count(w => w.Urgent), RuntimeEpoch) : null; } } }
    IEnumerable<Op> Waiting() => ops.Values.Where(o => !o.Now.Settled && o.Now.Turn is null && o.Into is null);
    // The handshake must be answered within this, or negotiation fails with a TimeoutException (as CopilotAcpAdapter). Null: no bound.
    // The handshake is the initialize request answered with success and nothing more: the capability the receipts depend on
    // (msg_lifecycle_v1) is not in that answer. The runtime declares it on system/init, written only once a turn starts (OnTurnInit).
    public TimeSpan? NegotiateWithin { get; init; }
    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        lock (gate) { negotiation ??= Bounded(NegotiateOnceAsync()); }
        var n = await negotiation.WaitAsync(ct);
        lock (gate) { return n with { Snapshot = new(down is null ? open?.Uuid : null, new HashSet<Guid>(questions.Keys), Unshown: unopened.Count) }; }
    }
    // What an open question asks; null once it is closed.
    public ClaudeQuestion? Question(Guid questionId) { lock (gate) { return questions.GetValueOrDefault(questionId)?.Question; } }
    // C5: the same open question in the contract's one shape (§6), or null once it is closed or claimed by an answer. NativeId is the
    // tool call's id. An AskUserQuestion is a form: one field a question, named by the question's TEXT, which is the key the runtime
    // takes its answer under and so the key AnswerAsync takes; a single answer may be the person's own words (the runtime takes free
    // text for any such question), several may only be offered labels. Any other tool's request is an approval: the one field
    // "decision", Allow or Deny, with the call's input as the runtime wrote it. One that would not be valid there is not shown at all.
    public AskedQuestion? Asked(Guid questionId)
    {
        if (Question(questionId) is not { } q) { return null; }
        var asked = q.Tool != "AskUserQuestion"
            ? new AskedQuestion(q.ToolUseId, AskedKind.Approval, q.Questions[0].Text,
                [new(AskedQuestion.Decision, null, null, AskedType.Choice, [new(AskedQuestion.Allow, AllowOrDeny[0].Description), new(AskedQuestion.Deny, AllowOrDeny[1].Description)])], q.Input)
            : new(q.ToolUseId, AskedKind.Form, string.Join("\n\n", q.Questions.Select(a => a.Text)), [.. q.Questions.Select(a =>
            {
                var type = a.MultiSelect ? AskedType.Multi : a.Options.Count > 0 ? AskedType.Choice : AskedType.Text;
                return new AskedField(a.Text, a.Header is { Length: > 0 } header ? header : null, null, type, [.. a.Options.Select(o => new AskedOption(o.Label, o.Description))], type == AskedType.Choice);
            })]);
        return asked.Invalid() is null ? asked : null;
    }
    async Task<Negotiation> Bounded(Task<Negotiation> work)
    {
        if (NegotiateWithin is not { } within) { return await work; }
        try { return await work.WaitAsync(within); }
        catch (TimeoutException)
        {
            _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new TimeoutException($"claude:negotiation-timeout: the runtime did not answer within {within.TotalSeconds:0} s");
        }
    }
    async Task<Negotiation> NegotiateOnceAsync()
    {
        client.Lifecycle += OnLifecycle; client.Result += OnResult; client.TurnInit += OnTurnInit; client.Closed += OnClosed; client.WriteFailed += OnWriteFailed;
        client.Requested += OnRequested; client.Withdrawn += OnWithdrawn; client.ToolResult += OnToolResult; client.Activity += OnActivity;
        _ = client.RunAsync();
        await client.InitializeAsync(default);
        lock (gate) { negotiated = true; Emit("negotiated", null, null); }
        return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
    }
    // §5a: the keeper decides when to steer (one a minute for agents' mail, the owner's exemption, ordinary mail held two minutes), so a
    // send never steers on its own: it is "later" whatever its class or schedule. The runtime takes "later" messages in the order
    // written, so an urgent message that is SENT keeps its place behind ordinary mail already written: this adapter holds nothing and
    // cannot reorder what the runtime already has. That is a stated limit, not a bug.
    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct) => Accept(envelope, ct, steer: false);
    // §5a: a message into the turn that is open, and only when the keeper names that turn. Any other turn, or none open, is stale with
    // nothing written, so this never starts a turn by its own choice (see the fence, above, for what the runtime may still do).
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => Accept(envelope, ct, steer: true);
    // One operation, two doors, delivered once. Admitted only once the runtime names the message "queued" (or later evidence names
    // it); until its write begins a caller cancel withdraws it without effect.
    Task<AdapterResult> Accept(Envelope envelope, CancellationToken ct, bool steer)
    {
        var f = envelope.Fields;
        if (f.Payload.Length > MaxInputBytes) { return Done(Outcome.Unsupported, "unsupported:max-input-bytes"); }
        Op op;
        lock (gate)
        {
            // The same envelope shares its attempt. So does the same payload by the other door: a message whose steer was written
            // (admitted, or unknown) is answered by that attempt when sent, and the reverse, and is never written again. A steer that was
            // stale or withdrawn is not here, so the keeper may then send that message.
            if (answers.ContainsKey(f.OperationId)) { return Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (ops.TryGetValue(f.OperationId, out var old))
            {
                return old.Key.Fingerprint == envelope.Fingerprint || (old.Into is null) == steer && old.Digest.Equals(f.PayloadDigest, StringComparison.OrdinalIgnoreCase)
                    ? old.Admission.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict);
            }
            if (down is not null || !negotiated) { return Done(Outcome.Refused, down ?? "claude:not-negotiated"); }
            if (steer && (string.IsNullOrEmpty(f.ExpectedTurnId) || open?.Uuid != f.ExpectedTurnId)) { return Stale; }
            if (ops.Count >= capacity && ops.Values.FirstOrDefault(o => o.Now.Settled) is { } settled) { ops.Remove(settled.Key.Id); }
            if (ops.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            held.Add(ops[f.OperationId] = op = new(f.OperationId, envelope.Fingerprint, f.Payload)
                { Into = steer ? f.ExpectedTurnId : null, Digest = f.PayloadDigest, Urgent = f.Class == MessageClass.Urgent });
        }
        if (ct.CanBeCanceled) { ct.Register(() => Withdraw(op, "withdrawn-before-write")); }
        _ = PumpAsync();
        return op.Admission.Task;
    }
    // The answer is the request's own control_response; no key is typed and no screen read. Only a person answers, and only an open
    // question (one whose turn ended or that was withdrawn is closed, so it is stale). The payload is a JSON object naming every question
    // of the request and no other, by its text. Writing the response is provider admission only; resolution is the runtime's tool result
    // for that tool call. The operation and its question are claimed together under the gate, so a retry shares the one attempt and no
    // second answer reaches the same request.
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct)
    {
        var op = envelope.Fields.OperationId;
        Pending asked; Answered claim; string response; TaskCompletionSource<AdapterResult> attempt;
        lock (gate)
        {
            if (answers.TryGetValue(op, out var known)) { return known.Fingerprint == envelope.Fingerprint ? known.Result : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (ops.ContainsKey(op)) { return Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (envelope.Origin.Kind != OriginKind.Person) { return Done(Outcome.Refused, "answer-requires-person"); }
            if (envelope.Fields.QuestionId != questionId || !questions.TryGetValue(questionId, out asked!)) { return Done(Outcome.Stale, "stale:question", RejectedStale); }
            if (Response(envelope.Fields.Payload.Span, asked) is not var (built, decision)) { return Done(Outcome.Refused, "answer:not-the-questions-answers"); }
            if (answers.Count >= capacity && answers.FirstOrDefault(a => a.Value.Result.IsCompleted) is { Value.Result: not null } done) { answers.Remove(done.Key); answerResolved.Remove(done.Key); }
            if (answers.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            questions.Remove(questionId); retired.Add(questionId); // claimed: no second answer can respond to the same request
            resolving[asked.Question.RequestId] = claim = new(questionId, op, asked.Turn, asked.Question.ToolUseId, decision);
            (response, attempt) = (built, new(TaskCreationOptions.RunContinuationsAsynchronously));
            answers[op] = (envelope.Fingerprint, attempt.Task);
        }
        return Written();

        async Task<AdapterResult> Written()
        {
            AdapterResult result; (Op[], Op[]) fell = ([], []);
            var tool = asked.Question.ToolUseId;
            // The request may be withdrawn, or its turn end, while this answer waits behind another write. Asked at the moment of
            // writing: an answer to a request already settled is not written.
            bool Still() { lock (gate) { return !claim.Gone && !claim.Seen; } }
            try
            {
                result = await client.RespondAsync(asked.Question.RequestId, response, CancellationToken.None, Still) ? new(Outcome.Answered, tool, State: ProviderAdmitted)
                    : new(Outcome.Stale, tool, "stale:question-settled", ProvenNoEffect: true, State: RejectedStale);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { result = new(Outcome.Unknown, tool, "outcome-unknown:" + e.GetType().Name); }
            lock (gate)
            {
                Emit(result.Outcome switch { Outcome.Answered => "question-answered", Outcome.Stale => "question-closed", _ => "question-unknown" }, null, result.State, questionId, op, asked.Turn);
                // Part of a line may be on the stream: nothing more is written, as after a failed send.
                if (result.Outcome == Outcome.Unknown) { fell = Broken(); }
                if (result.Outcome != Outcome.Answered) { resolving.Remove(asked.Question.RequestId); }
                else if (claim.Seen) { Resolved(claim); }
                else { claim.Written = true; }
            }
            Land(fell, "write-failed");
            attempt.TrySetResult(result);
            return result;
        }
    }
    // Caller holds the gate.
    void Resolved(Answered a)
    {
        resolving.Remove(resolving.First(r => r.Value == a).Key);
        if (answers.ContainsKey(a.Op)) { answerResolved.Add(a.Op); }
        Emit("question-resolved", null, AnswerResolved, a.Question, a.Op, a.Turn);
    }
    // The runtime's tool result for a tool call we answered, deciding what that answer said (accept for an allow, reject for a deny),
    // in this session: the correlated evidence that the runtime took the answer. Any other tool call's, or another decision, is nothing.
    void OnToolResult(ClaudeToolResult t)
    {
        lock (gate)
        {
            if (t.SessionId != sessionId || resolving.Values.FirstOrDefault(a => a.Tool == t.ToolUseId && a.Decision == t.Decision) is not { } a) { return; }
            if (a.Written) { Resolved(a); } else { a.Seen = true; }
        }
    }
    // A write failed and may have left part of a line: nothing more is written, and the adapter goes down as for a closed stream
    // (#8377 review: only the questions closed, so mail already written waited for evidence that would never come). Caller holds the gate.
    // The read side is not broken, so the turn's end may still come and is not decided here.
    (Op[] Dropped, Op[] Unsettled) Broken() => Fall("write-failed", ends: false);
    void WriteFailed()
    {
        (Op[], Op[]) fell;
        lock (gate) { fell = Broken(); }
        Land(fell, "write-failed");
    }
    // The response for a payload that answers exactly this request, with the decision it gives the runtime; or null. Written by a JSON
    // writer: nothing of the payload reaches the line unescaped, and what the runtime sent goes back as it was written.
    // A permission: the one member "decision", "Allow" (the input back unchanged) or "Deny" (a fixed message); nothing else. The
    // branch is on the tool, never on the key: an AskUserQuestion whose question reads "decision" is still answered as a form.
    // AskUserQuestion: the input back as written, plus answers keyed by question text. One answer: a non-blank string, an offered label
    // or the person's own words (the runtime takes free text for any question; it has no flag for it, unlike Codex's isOther).
    // Several: a list of one or more offered labels, none twice.
    static (string Json, string Decision)? Response(ReadOnlySpan<byte> payload, Pending asked)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payload.ToArray()); }
        catch (JsonException) { return null; }
        // A string that is not valid text (a lone surrogate escape) throws as it is read: a refusal, not a fault. And the response is
        // one line or it is not written: what the runtime wrote goes back as written, and JSON may hold a raw line break.
        try { using (doc) { return Built(doc.RootElement, asked) is var (json, decision) && json.AsSpan().IndexOfAny('\r', '\n') < 0 ? (json, decision) : null; } }
        catch (InvalidOperationException) { return null; }
    }
    static (string Json, string Decision)? Built(JsonElement root, Pending asked)
    {
        {
            var (given, q, deny) = (root, asked.Question, false);
            if (given.ValueKind != JsonValueKind.Object || given.EnumerateObject().Count() != q.Questions.Count) { return null; }
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                if (q.Tool != "AskUserQuestion")
                {
                    if (Text(given, AskedQuestion.Decision) is not { } choice || choice is not (AskedQuestion.Allow or AskedQuestion.Deny)) { return null; }
                    deny = choice == AskedQuestion.Deny;
                    w.WriteString("behavior", deny ? "deny" : "allow");
                    if (deny) { w.WriteString("message", Denied); } else { w.WritePropertyName("updatedInput"); w.WriteRawValue(asked.Input.GetRawText()); }
                }
                else
                {
                    w.WriteString("behavior", "allow");
                    w.WriteStartObject("updatedInput");
                    foreach (var member in asked.Input.EnumerateObject().Where(m => m.Name != "answers")) { w.WritePropertyName(member.Name); w.WriteRawValue(member.Value.GetRawText()); }
                    w.WriteStartObject("answers");
                    foreach (var a in q.Questions)
                    {
                        if (a.MultiSelect)
                        {
                            if (Prop(given, a.Text) is not { ValueKind: JsonValueKind.Array } chosen || chosen.GetArrayLength() == 0) { return null; }
                            var labels = chosen.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String ? c.GetString()! : "").ToList();
                            if (labels.Distinct().Count() != labels.Count || labels.Any(l => a.Options.All(o => o.Label != l))) { return null; }
                            w.WriteStartArray(a.Text);
                            foreach (var label in labels) { w.WriteStringValue(label); }
                            w.WriteEndArray();
                        }
                        else if (Text(given, a.Text) is { } answer && !string.IsNullOrWhiteSpace(answer)) { w.WriteString(a.Text, answer); }
                        else { return null; }
                    }
                    w.WriteEndObject(); w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            return (Encoding.UTF8.GetString(buffer.ToArray()), deny ? "reject" : "accept");
        }
    }
    // Cancel (C4): the interrupt control request, which ends the turn that is running and nothing else (seen live: answered in 20 ms,
    // the messages still queued are named and then run, a pending permission request is withdrawn). It is written only for this
    // adapter's epoch and only while the expected turn is the open one, checked inside the client's write lock. THE FENCE IS THIS
    // ADAPTER'S ONLY: the wire names no turn. If the turn ends and the runtime starts a queued message's turn after that check and
    // before it reads the line (or the end is written but not yet read here), the interrupt lands on that other turn; the runtime
    // starts a queued turn within a few milliseconds of a result, and this adapter cannot hold it back as Copilot's holds its next
    // prompt. So, as for the other adapters (§3), an aborted end is cancel-unknown, never cancelled: there is no ownership proof. A
    // success end is already-completed. Nothing here cancels on its own: not a steer, not urgent mail, not a wait.
    public Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct)
    {
        TaskCompletionSource<AdapterResult> attempt; Op opener; Task<string?> end;
        lock (gate)
        {
            if (scope != CancelScope.Turn) { return Task.FromResult(new AdapterResult(Outcome.Unsupported, Reason: "unsupported:cancel-scope", ProvenNoEffect: true)); }
            if (runtimeEpoch != RuntimeEpoch) { return Task.FromResult(new AdapterResult(Outcome.Stale, Reason: "stale:runtime-epoch", ProvenNoEffect: true)); }
            if (string.IsNullOrEmpty(expectedTurnId)) { return Task.FromResult(new AdapterResult(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true)); }
            if (cancels.TryGetValue(expectedTurnId, out var prior)) { return prior; }
            if (ended.TryGetValue(expectedTurnId, out var how)) { return cancels[expectedTurnId] = Task.FromResult(CancelResult(expectedTurnId, how)); }
            if (open?.Uuid != expectedTurnId) { return Task.FromResult(new AdapterResult(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true)); }
            if (down is not null) { return cancels[expectedTurnId] = Task.FromResult(new AdapterResult(Outcome.CancelUnknown, expectedTurnId, down, State: CancelUnknown)); }
            (attempt, opener, end) = (new(TaskCreationOptions.RunContinuationsAsynchronously), open, turnEnd.Task);
            cancels[expectedTurnId] = attempt.Task;
        }
        return Interrupted();

        async Task<AdapterResult> Interrupted()
        {
            var turn = opener.Uuid; AdapterResult result; (Op[], Op[]) fell = ([], []);
            // began: the interrupt's write holds the line and is going out, so the cancel is spent. given: it was given up before
            // that, and is never written afterwards (both set under the gate, so exactly one of them happens).
            var (began, given) = (false, false);
            // The fence, at the moment of writing. The turn's questions close with it: the runtime withdraws its own requests when
            // interrupted, and none may be answered after this line.
            // cancel-requested is recorded here, before the line is handed to the writer, so it precedes whatever the runtime says in
            // answer (CI, Dec 18: recorded after the answer was awaited, off the read, the turn's end overtook it).
            bool Still() { lock (gate) { if (given || open != opener || down is not null || ct.IsCancellationRequested) { return false; } CloseQuestions(turn); Emit("cancel-requested", opener, CancelRequested); return began = true; } }
            async Task Accepted()
            {
                var answer = await client.RequestAsync(new("interrupt"), ClaudeJson.Default.ClaudeInterrupt, ct, Still);
                lock (gate)
                {
                    // Evidence only: the runtime keeps these and runs them after the turn. Nothing queued is ever dropped from here.
                    foreach (var left in Prop(answer, "still_queued") is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().ToArray() : [])
                    {
                        if (left.ValueKind == JsonValueKind.String && Guid.TryParseExact(left.GetString(), "D", out var id) && ops.ContainsKey(id)) { Emit("still-queued", opener, null, null, id); }
                    }
                }
            }
            // An interrupt still going out when the turn's end decided is not awaited by the cancel: if its write then fails as a write,
            // not by the caller stopping, the adapter goes down here as after any failed write (#8377 review: the fault was swallowed).
            Task interrupt = Task.CompletedTask;
            async Task Watch()
            {
                try { await interrupt; }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    bool wrote; lock (gate) { wrote = began; }
                    var callers = e is OperationCanceledException oce && ct.IsCancellationRequested && oce.CancellationToken == ct;
                    if (wrote && !callers && e is not ClaudeException) { WriteFailed(); }
                }
            }
            try
            {
                // The turn's end decides; an interrupt that fails first is cancel-unknown. One that is not written because its turn was
                // no longer the open one fails only after that turn's end was recorded, so the end has already decided.
                interrupt = Accepted();
                _ = Watch();
                if (await Task.WhenAny(interrupt, end) == interrupt && !end.IsCompleted) { await interrupt; }
                result = CancelResult(turn, await end.WaitAsync(ct));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                lock (gate)
                {
                    // Nothing was written (the caller stopped waiting for the line, or the wait failed): the turn's one cancel is not
                    // spent, so it may be asked again (review, Dec 18: a token cancelled in the queue used it up for good).
                    // The caller's own stop wins over the adapter going down meanwhile: nothing was written either way (#8377 review).
                    var stopped = e is OperationCanceledException && ct.IsCancellationRequested;
                    if (!began && down is not null && !stopped) { given = true; result = new(Outcome.CancelUnknown, turn, down, State: CancelUnknown); } // as a cancel asked once down
                    else if (!began)
                    {
                        given = true;
                        if (cancels.GetValueOrDefault(turn) == attempt.Task) { cancels.Remove(turn); }
                        result = new(Outcome.Refused, turn, "cancel:not-written", ProvenNoEffect: true);
                    }
                    else
                    {
                        result = new(Outcome.CancelUnknown, turn, "outcome-unknown:" + e.GetType().Name, State: CancelUnknown);
                        // The line was going out. A caller that stops waiting, or an answer other than success, leaves a whole line
                        // behind; anything else is the write failing, whatever it threw, and may have left part of one: nothing more
                        // is written, as after any failed write (review, Dec 18: only an IOException took the adapter down, so the
                        // questions were closed while it stayed up). A cancellation is the caller's only when it is this cancel's own
                        // token (review, Dec 21: one the writer threw passed for the caller's and left the adapter up).
                        var callers = e is OperationCanceledException oce && ct.IsCancellationRequested && oce.CancellationToken == ct;
                        if (!callers && e is not ClaudeException) { fell = Broken(); }
                    }
                }
            }
            Land(fell, "write-failed");
            attempt.TrySetResult(result);
            return result;
        }
    }
    static AdapterResult CancelResult(string turn, string? how) => how == "completed"
        ? new(Outcome.AlreadyCompleted, turn, how, State: AlreadyCompleted)
        : new(Outcome.CancelUnknown, turn, how is null ? "outcome-unknown:turn-end" : "cancel-unknown-only:no-ownership-proof", State: CancelUnknown);
    // One write at a time, in the order sent. The caller's token is not passed on: a write that has begun is never abandoned part-way.
    // Among messages already written the RUNTIME orders them (a steer's "next" ahead of a "later", and "later" in the order written).
    async Task PumpAsync()
    {
        while (true)
        {
            Op op; string text; bool stale;
            lock (gate)
            {
                if (writing || quiesced || down is not null || held.Count == 0) { return; }
                op = held[0];
                held.RemoveAt(0);
                // The steer's fence, at the moment of writing: its turn must still be the open one, or it is forgotten with no effect.
                stale = op.Into is not null && open?.Uuid != op.Into;
                (text, op.Payload, writing) = (stale ? "" : Encoding.UTF8.GetString(op.Payload!.Value.Span), null, !stale);
                if (stale) { ops.Remove(op.Key.Id); } else { sending = op; }
            }
            if (stale) { op.Admission.TrySetResult(Stale.Result); continue; }
            // A send waits for the turn's end ("later"); a steer is read inside the open turn ("next"). Never "now", which interrupts.
            try
            {
                // Begun only while the adapter is up: one that went down while this waited for the line was never written.
                if (!await client.SendUserAsync(op.Uuid, sessionId, text, op.Into is null ? "later" : "next", default, () => { lock (gate) { return op.Begun = down is null; } }))
                {
                    string why;
                    // Going down already landed everything else: this one alone is refused with no effect.
                    lock (gate) { ops.Remove(op.Key.Id); (writing, sending, why) = (false, null, down!); }
                    op.Admission.TrySetResult(new(Outcome.Refused, Reason: why, ProvenNoEffect: true));
                    return;
                }
            }
            // Refused before any of it was written: the transport was already down, so nothing more is written and this one had no effect.
            catch (ClaudeClosedException)
            {
                (Op[], Op[]) fell; string why;
                // This one is no longer held and had no effect: removed first, so going down does not count it as written.
                lock (gate) { ops.Remove(op.Key.Id); (writing, sending, fell) = (false, null, Broken()); why = down!; }
                op.Admission.TrySetResult(new(Outcome.Refused, Reason: why, ProvenNoEffect: true));
                Land(fell, why["claude:".Length..]);
                return;
            }
            // The line may have arrived whole, in part or not at all: unknown, never written again, and nothing is written after it.
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                (Op[], Op[]) fell;
                lock (gate)
                {
                    // This one's "unknown" is the adapter's: said once, for it.
                    // Not again when going down already said it (#8377 review: a begun send that failed after the stream closed said it twice).
                    if (op.Now.State == Queued) { op.Now.Reconciling = true; if (!wentDown) { Emit("unknown", op, null); wentDown = true; } }
                    (writing, sending, fell) = (false, null, Broken());
                }
                op.Admission.TrySetResult(new(Outcome.Unknown, Reason: "outcome-unknown:" + e.GetType().Name)); // before Land: its own reason wins
                Land(fell, "write-failed");
                return;
            }
            // Written whole, but the adapter went down while it was going out: no evidence for it will be waited on.
            string? late;
            lock (gate)
            {
                (writing, sending, late) = (false, null, down is not null && !op.Now.Settled ? down : null);
                if (late is not null) { op.Now.Reconciling = true; }
            }
            if (late is not null) { op.Admission.TrySetResult(new(Outcome.Unknown, Reason: "outcome-unknown:" + late["claude:".Length..])); return; }
        }
    }
    // Evidence counts only when it names this session and the uuid of a message of ours whose write has begun and that is not settled.
    Op? Named(string? session, string uuid) => session == sessionId && Guid.TryParseExact(uuid, "D", out var id) && ops.TryGetValue(id, out var op)
        && !op.Now.Settled && !held.Contains(op) ? op : null;
    static AdapterResult Admitted(Op op) => new(Outcome.Admitted, op.Uuid, State: ProviderAdmitted);
    void OnLifecycle(ClaudeLifecycle l)
    {
        Op? op;
        Watch? started = null;
        lock (gate)
        {
            if ((op = Named(l.SessionId, l.Uuid)) is null) { return; }
            if (l.State == "queued") { if (op.Now.State == Queued) { op.Now = op.Now with { State = ProviderAdmitted, Reconciling = false }; } }
            else if (l.State == "started")
            {
                if (op.Now.State >= RuntimeIngested) { return; }
                // With no turn open this message opens one; otherwise it was read into the open turn and shares its id.
                var opens = open is null;
                if (opens) { (turnEnd, since) = (new(TaskCreationOptions.RunContinuationsAsynchronously), Clock()); }
                op.Now = op.Now with { State = RuntimeIngested, Reconciling = false, Turn = (open ??= op).Uuid };
                if (opens) { Emit("turn-start", op, null); watch?.Done.Cancel(); watch = started = new(op, Clock()); }
                Emit("ingested", op, RuntimeIngested);
            }
            else if (l.State == "cancelled") { Settle(op, false, "cancelled"); }
            else { return; } // "completed" is not the evidence: the turn's result is
        }
        if (started is not null) { _ = SilentAsync(started); }
        op.Admission.TrySetResult(Admitted(op));
    }
    // #8493: any line of this session's (or naming none) is activity for the open turn: its silence starts again, and a turn said silent is heard.
    void OnActivity(ClaudeActivity a)
    {
        lock (gate)
        {
            if (watch is not { } w || a.SessionId is { } named && named != sessionId) { return; }
            w.Quiet = TimeSpan.Zero;
            if (w.Silent) { w.Silent = false; Emit("turn-heard", w.Opener, null); }
            foreach (var tool in a.Finished) { w.Running.Remove(tool); }
            foreach (var tool in a.Started) { if (w.Running.Count < capacity) { w.Running.Add(tool); } }
        }
    }
    // One check every TurnSettle.SilentCheck while the turn is open. A running tool call, a question waiting on a person or a request
    // nobody can answer is not silence. Report-only: turn-silent is said once a silence and nothing is ended, cancelled or written.
    async Task SilentAsync(Watch w)
    {
        while (true)
        {
            try { await after(TurnSettle.SilentCheck, w.Done.Token); }
            catch (OperationCanceledException) { return; }
            lock (gate)
            {
                if (watch != w || down is not null) { return; }
                var now = Clock();
                w.Quiet += TurnSettle.Step(w.Checked, now);
                w.Checked = now;
                if (w.Running.Count > 0 || unopened.Count > 0 || questions.Values.Any(q => q.Turn == w.Opener.Uuid)) { w.Quiet = TimeSpan.Zero; }
                var behind = ops.Values.Count(o => !o.Now.Settled && o.Now.Turn is null);
                if (!w.Silent && TurnSettle.Silent(w.Quiet, behind)) { w.Silent = true; Emit("fault:" + TurnSettle.TurnSilent, w.Opener, null); }
            }
        }
    }
    void OnResult(ClaudeResult r)
    {
        List<Op> named = [];
        lock (gate)
        {
            foreach (var uuid in r.UserMessageUuids)
            {
                if (Named(r.SessionId, uuid) is { } op) { Settle(op, r is { Subtype: "success", IsError: false }, r.Subtype ?? "unknown"); named.Add(op); }
            }
        }
        foreach (var op in named) { op.Admission.TrySetResult(Admitted(op)); }
    }
    // The first of a result or a cancelled lifecycle settles the message, and one for a message of the open turn ends that turn. Only a
    // success result proves the input processed. Anything else proves no more than was proven before it: that the runtime had the
    // message, and ingestion only if its "started" was seen (where Codex's failed turn, which has an id, is known to have started from it).
    void Settle(Op op, bool processed, string status)
    {
        op.Now = op.Now with { State = processed ? Processed : op.Now.State == Queued ? ProviderAdmitted : op.Now.State, Reconciling = false, Settled = true };
        Emit("turn-end:" + status, op, processed ? Processed : null);
        if (open is null || op.Now.Turn != open.Uuid) { return; }
        var how = processed ? "completed" : status == "success" ? "error" : status;
        ended[open.Uuid] = how; endedOrder.Enqueue(open.Uuid);
        if (endedOrder.Count > capacity && endedOrder.Dequeue() is var old) { ended.Remove(old); cancels.Remove(old); }
        CloseQuestions(open.Uuid); open = null;
        watch?.Done.Cancel(); watch = null;
        // A question's id names its turn, so none of this turn's can be asked again, and its unshown requests ended with it.
        retired.Clear(); unopened.Clear();
        turnEnd.TrySetResult(how);
    }
    // A can_use_tool request is one question, bound to the turn that is open (ours: with none open it is not opened, since nothing
    // here could ever close it). The request line names no session, so it is taken as this one's. Its identity includes the turn and
    // the request id. An AskUserQuestion is opened only when it can be shown whole: one or more questions, each a text, the texts
    // distinct (the text is the key its answer is given under), options a list, each option a label, and for a question taking several
    // answers at least one option. Any other tool's request is a permission: one question, Allow or Deny, whose text is the tool's
    // display name and the runtime's own description of the call; what the call would do is its input, kept as written and handed on
    // by Asked (C5) for whoever shows the question to show before offering Allow.
    // A request that is NOT opened is never answered here either (nothing is allowed or denied without a person), so its turn waits on
    // it. That must be seen (review, Dec 18: it left no trace, and the snapshot said Working): each such request raises one
    // request-unopened:<why> event naming its turn and the id it would have had, never its content, and counts in the snapshot's
    // Unshown until its turn ends or the runtime withdraws it. Why: it cannot be shown whole (malformed, or past a bound: it is not cut
    // down to fit), it names no tool call, no turn of ours is open, the turn is at its cap, or it repeats one already closed.
    void OnRequested(ClaudeControlRequest r)
    {
        if (r.Subtype != "can_use_tool") { return; }
        var (p, asked, why) = (r.Request, new List<ClaudeAsked>(), (string?)null);
        string name = "", tool = ""; JsonElement input = default;
        // Text that is not valid (a lone surrogate escape) throws as it is read: not shown whole, and the read of the stream goes on.
        try { why = Shown(); }
        catch (InvalidOperationException) { why = NotShownWhole; }
        lock (gate)
        {
            if (down is not null) { return; }
            var qid = new Guid(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{RuntimeEpoch:N}|{sessionId}|{open?.Uuid}|{r.RequestId}")).AsSpan(0, 16));
            // Said once a request id, for as many ids as are remembered; past that a repeat is said again.
            if (open is null) { if (outside.Count < capacity ? outside.Add(r.RequestId) : !outside.Contains(r.RequestId)) { Emit("request-unopened:" + NoTurn, null, null, qid); } return; }
            if (questions.ContainsKey(qid)) { return; } // already open
            why ??= retired.Contains(qid) ? Repeat : questions.Count + retired.Count >= capacity ? AtCapacity : null;
            if (why is not null)
            {
                if (unopened.ContainsKey(r.RequestId)) { return; } // already said
                // Every one is kept until its turn ends or it is withdrawn, past the cap too, so each is counted, said once and closed
                // (#8377 review: past the cap they went uncounted). They are the runtime's own pending requests, which it bounds.
                unopened[r.RequestId] = qid;
                Emit("request-unopened:" + why, null, null, qid, turn: open.Uuid);
                return;
            }
            unopened.Remove(r.RequestId);
            questions[qid] = new(open.Uuid, new(qid, r.RequestId, tool, name, asked, name != "AskUserQuestion" ? input.GetRawText() : null), input);
            Emit("question", open, null, qid);
        }

        // Why this request cannot be shown whole, or null with name, tool, input and asked filled in.
        string? Shown()
        {
            if (Text(p, "tool_use_id") is not { } id || string.IsNullOrWhiteSpace(id)) { return NoToolUseId; }
            if (Text(p, "tool_name") is not { Length: > 0 } tooled || Prop(p, "input") is not { ValueKind: JsonValueKind.Object } given) { return NotShownWhole; }
            (name, tool, input) = (tooled, id, given);
            // The input goes back in the answer as written, on one line, so one holding a raw line break cannot be answered.
            if (given.GetRawText() is var raw && (raw.Length > MaxRequestInputChars || raw.AsSpan().IndexOfAny('\r', '\n') >= 0)) { return NotShownWhole; }
            if (name != "AskUserQuestion")
            {
                var shown = Text(p, "display_name") is { Length: > 0 } display ? display : name;
                asked.Add(new(Text(p, "description") is { Length: > 0 } what ? $"{shown}: {what}" : shown, "Permission", AllowOrDeny, false));
                return asked[0].Text.Length > MaxTextChars ? NotShownWhole : null;
            }
            // The answer copies the input's members by name: a name that is not valid text throws here, so the request is never opened
            // only to be unanswerable.
            foreach (var member in given.EnumerateObject()) { _ = member.Name; }
            if (Prop(given, "questions") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is 0 or > MaxQuestions) { return NotShownWhole; }
            foreach (var q in list.EnumerateArray())
            {
                if (Text(q, "question") is not { Length: > 0 and <= MaxTextChars } text || asked.Any(a => a.Text == text)) { return NotShownWhole; }
                if (Prop(q, "options") is not { ValueKind: JsonValueKind.Array } offered || offered.GetArrayLength() > MaxOptions) { return NotShownWhole; }
                if (Prop(q, "multiSelect") is not { ValueKind: JsonValueKind.True or JsonValueKind.False or JsonValueKind.Undefined } several) { return NotShownWhole; }
                var options = new List<ClaudeOption>();
                foreach (var o in offered.EnumerateArray())
                {
                    if (Text(o, "label") is not { Length: > 0 and <= MaxTextChars } label || (Text(o, "description") ?? "") is not { Length: <= MaxTextChars } says) { return NotShownWhole; }
                    options.Add(new(label, says));
                }
                if (several.ValueKind == JsonValueKind.True && options.Count == 0 || (Text(q, "header") ?? "") is not { Length: <= MaxTextChars } header) { return NotShownWhole; }
                asked.Add(new(text, header, options, several.ValueKind == JsonValueKind.True));
            }
            return null;
        }
    }
    // The runtime withdrew its request: that question is closed for good, and a request that was never opened is no longer waited on
    // (request-closed). A request id that is neither is ignored.
    void OnWithdrawn(string requestId)
    {
        lock (gate)
        {
            if (unopened.Remove(requestId, out var never)) { Emit("request-closed", null, null, never, turn: open?.Uuid); }
            if (questions.Values.FirstOrDefault(q => q.Question.RequestId == requestId) is { } gone) { Close(gone); }
            if (resolving.TryGetValue(requestId, out var claimed)) { claimed.Gone = true; if (claimed.Written) { resolving.Remove(requestId); } }
        }
    }
    // The questions of a turn that is over, or all of them once the adapter is down: closed for good. Caller holds the gate.
    void CloseQuestions(string? turn)
    {
        foreach (var q in questions.Values.Where(q => turn is null || q.Turn == turn).ToArray()) { Close(q); }
        if (turn is null) { unopened.Clear(); } // down or gone: nothing waits on the runtime any more
        // An answer not yet written must not be now; one written and still unresolved will see no tool result after its turn.
        foreach (var (request, a) in resolving.Where(r => turn is null || r.Value.Turn == turn).ToArray()) { a.Gone = true; if (a.Written) { resolving.Remove(request); } }
    }
    void Close(Pending q)
    {
        questions.Remove(q.Question.Id); retired.Add(q.Question.Id);
        Emit("question-closed", null, null, q.Question.Id, turn: q.Turn);
    }
    static JsonElement Prop(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
    static string? Text(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    public async IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, [EnumeratorCancellation] CancellationToken ct)
    {
        for (Task wake; ; await wake.WaitAsync(ct))
        {
            RuntimeEvent[] batch;
            lock (gate) { (batch, wake) = ([.. log.Where(e => e.Cursor > afterCursor)], changed.Task); }
            foreach (var e in batch) { yield return e; afterCursor = e.Cursor; }
        }
    }
    // The native id is the message's uuid from admission on, so the keeper journal's check of evidence against its admission holds.
    public Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct) { lock (gate) { return Task.FromResult(answers.TryGetValue(operationId, out var answer)
        ? !answer.Result.IsCompleted ? new AdapterResult(Outcome.Unknown, Reason: "reconciling") : answer.Result.Result.Outcome != Outcome.Answered ? answer.Result.Result
            : new(Outcome.Evidence, answer.Result.Result.NativeId, State: answerResolved.Contains(operationId) ? AnswerResolved : ProviderAdmitted)
        : !ops.TryGetValue(operationId, out var op)
        ? new AdapterResult(Outcome.Unknown, Reason: "unknown-operation") : new(op.Now.Reconciling ? Outcome.Unknown : Outcome.Evidence, op.Uuid, op.Now.Reconciling ? "reconciling" : null, State: op.Now.State)); } }
    public Task QuiesceAsync(CancellationToken ct) { lock (gate) { quiesced = true; } return Task.CompletedTask; }
    public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => runtimeEpoch != RuntimeEpoch ? throw new InvalidOperationException("stale:runtime-epoch") : Resume();
    Task Resume() { lock (gate) { quiesced = false; } return PumpAsync(); }
    // §6: ended needs keeper-observed process exit; a closed stream alone is unknown.
    // Nothing can answer a question of a process that is gone, so they close here as for a closed stream (once: a closed one is gone).
    // The process is gone for good (#8377 review: down was never set, so a request read after it opened a question and the turn was
    // still reported): down as for a closed stream, with "ended" in place of "unknown".
    public void ProcessExited()
    {
        (Op[], Op[]) fell;
        lock (gate) { Emit("ended", null, null); wentDown = true; fell = Fall("process-exited"); }
        Land(fell, "process-exited");
    }
    void OnClosed() => Down("transport-closed");
    // A write whose caller had stopped waiting (a cancel's interrupt) failed: down as after any failed write, and nothing held is written.
    void OnWriteFailed() => WriteFailed();
    // A runtime that starts a turn of this session without declaring msg_lifecycle_v1 will never name our messages, so nothing could be
    // admitted or settled: the adapter goes down as for a closed stream, once. The check is here, not at the handshake, because this
    // line is the only place the runtime declares it, and it is first written after the first message.
    void OnTurnInit(ClaudeTurnInit init)
    {
        lock (gate) { if (unnamed || init.SessionId != sessionId || init.Capabilities.Contains("msg_lifecycle_v1")) { return; } unnamed = true; }
        Down("no-msg-lifecycle");
    }
    // No more evidence will come: everything written and not settled is reconciling, and what was never written is refused without effect.
    void Down(string why)
    {
        (Op[], Op[]) fell;
        lock (gate) { fell = Fall(why); }
        Land(fell, why);
    }
    // Caller holds the gate. Returns what was never written and what was written and not settled, for Land once the gate is left.
    (Op[] Dropped, Op[] Unsettled) Fall(string why, bool ends = true)
    {
        down ??= "claude:" + why;
        // The pump's send still waiting for the line can no longer begin (down is set): never written, so refused with the held ones,
        // or its admission waits on a line that may never come (#8377 review: behind an interrupt write that never finishes).
        Op[] dropped = [.. held, .. sending is { Begun: false } waiting ? [waiting] : Array.Empty<Op>()], unsettled = [.. ops.Values.Where(o => !o.Now.Settled && !held.Contains(o) && (o != sending || o.Begun))];
        foreach (var op in unsettled) { op.Now.Reconciling = true; }
        // Once: the stream closing after the adapter already went down this way (no msg_lifecycle_v1) says nothing new.
        if (!wentDown) { wentDown = true; Emit("unknown", open, null); }
        if (ends) { turnEnd.TrySetResult(null); } // no turn end will come: a cancel waiting on it settles cancel-unknown
        if (ends) { watch?.Done.Cancel(); } // nor any more lines: the turn's checks stop
        CloseQuestions(null);
        return (dropped, unsettled);
    }
    void Land((Op[] Dropped, Op[] Unsettled) fell, string why)
    {
        foreach (var op in fell.Unsettled) { op.Admission.TrySetResult(new(Outcome.Unknown, Reason: "outcome-unknown:" + why)); }
        foreach (var op in fell.Dropped) { Withdraw(op, "claude:" + why); }
    }
    // Not the pump's send while the adapter is up: a caller's stop then cannot keep it from being written.
    void Withdraw(Op op, string reason)
    {
        lock (gate) { if (!held.Remove(op) && (op != sending || op.Begun || down is null)) { return; } ops.Remove(op.Key.Id); op.Payload = null; }
        op.Admission.TrySetResult(new(Outcome.Refused, Reason: reason, ProvenNoEffect: true));
    }
    // turn: for an event about a question, whose turn is not an operation's: every question event names the turn it was asked in.
    void Emit(string kind, Op? op, ReceiptState? state, Guid? question = null, Guid? answer = null, string? turn = null)
    {
        log.Add(new(++cursor, kind, answer ?? op?.Key.Id, op?.Now.Turn ?? turn, question, state));
        if (log.Count > capacity) { log.RemoveAt(0); }
        Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
    }
    static readonly Task<AdapterResult> Stale = Done(Outcome.Stale, "stale:turn", RejectedStale);
    static Task<AdapterResult> Done(Outcome outcome, string reason, ReceiptState? state = null) => Task.FromResult(new AdapterResult(outcome, Reason: reason, ProvenNoEffect: true, State: state));
}
// One can_use_tool request shown as a question (the capture's AskUserQuestion: one or more questions to be answered together). RequestId
// is the runtime's, ToolUseId the tool call it is for, Tool the tool's name. A question's Text is also the key its answer is given under.
// Input: for a permission, the tool call's input exactly as the runtime wrote it (JSON), which is what an Allow lets run. The question's
// text names only the tool and the runtime's short description, so whatever shows this question to a person must show this too
// before it offers Allow: approving a call unseen is not an approval. Null for an AskUserQuestion, which asks nothing of the kind.
public sealed record ClaudeQuestion(Guid Id, string RequestId, string ToolUseId, string Tool, IReadOnlyList<ClaudeAsked> Questions, string? Input = null);
public sealed record ClaudeAsked(string Text, string Header, IReadOnlyList<ClaudeOption> Options, bool MultiSelect);
public sealed record ClaudeOption(string Label, string Description);
