using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Contract;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Adapters.Codex;

// §5/§6 Codex over `codex app-server` (X1, INERT until r-t). One thread per adapter; one turn at a time: turn/start answers with the
// turn's id, and turn/completed (completed | interrupted | failed) ends it. A send during a turn waits in this adapter's FIFO, never refused
// or typed. Steer (turn/steer, expected turn) is X2 and approvals X3; until then approval requests stay unanswered.
// X3 user input, first part (#7947, INERT): the server's own item/tool/requestUserInput request, which is how Codex's
// request_user_input reaches a client however the model called it (seen live Dec 16: a TUI session wrote the call to its rollout
// only as code-mode JavaScript), is an open question bound to its turn, with its questions and options as data. It is
// answered by AnswerAsync with the request's own response.
// X6 approvals (INERT: no launch starts a Codex keeper that asks, CodexPermissions): the server's requests to approve one
// command (item/commandExecution/requestApproval) or one file change (item/fileChange/requestApproval) are open questions too, each
// with exactly two answers, Allow and Deny, and the call's input as data. Shapes read from the installed Codex's generated schema
// (cli 0.178.0, Dec 16); no approval has been seen live yet. Only a person's answer answers one (AnswerAsync): never a default, a rule or a wait.
// sandbox: thread/start's own (read-only | workspace-write | danger-full-access); null leaves the person's Codex configuration as it is.
public sealed class CodexAppServerAdapter(CodexClient rpc, string cwd, string version = "1", int capacity = CodexAppServerAdapter.Capacity, string? model = null, bool plan = false, string? approvalPolicy = null, string? sandbox = null) : IInboxAdapter
{
    public const int MaxInputBytes = 256 * 1024, Capacity = 1024;
    static readonly Capabilities Declared = new(new Dictionary<Cap, Capability>
    {
        [Cap.Append] = Capability.Supported, [Cap.NextTurn] = Capability.Supported,
        [Cap.Steer] = new(Support.Qualified, "codex:turn-steer"), [Cap.NextEligibleBoundary] = new(Support.Qualified, "codex:turn-steer"),
        [Cap.CancelTurn] = new(Support.Qualified, "cancel-unknown-only"), [Cap.CancelScope] = new(Support.Qualified, "turn"),
        [Cap.EffectTimeFencing] = new(Support.Qualified, "codex:expected-turn-checked-by-server"), [Cap.KeyedIdempotence] = new(Support.Unsupported, "codex:no-client-message-id"),
        // Steering (§5a): where in a turn Codex reads a steered message is not known yet; it sees no other door's input; and it has no phase
        // in which a turn is held open only by background agents, so it never says Background.
        [Cap.SafePoints] = new(Support.Unsupported, "codex:not-yet-observed"), [Cap.ConcurrentOwnerInput] = new(Support.Unsupported, "codex:not-observed"),
        [Cap.BackgroundPhase] = new(Support.Unsupported, "codex:no-background-phase"),
        [Cap.DurableIngestionQuery] = new(Support.Unsupported, "adapter-lifetime-only"), [Cap.StateEvents] = new(Support.Qualified, "codex:turn-started-completed"),
        [Cap.Answer] = new(Support.Qualified, "codex:request-user-input-one-string-a-question;approval-allow-or-deny-one-call"), [Cap.Questions] = new(Support.Qualified, "codex:request-user-input-and-command-or-file-change-approval"), [Cap.AnswerResolution] = new(Support.Qualified, "codex:server-request-resolved"),
    }, MaxInputBytes);
    sealed class Op(Guid id, string fingerprint, ReadOnlyMemory<byte> payload)
    {
        public readonly (Guid Id, string Fingerprint) Key = (id, fingerprint);
        public ReadOnlyMemory<byte>? Payload = payload;
        public readonly TaskCompletionSource<AdapterResult> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (ReceiptState State, bool Reconciling, bool Settled, string? Turn) Now = (Queued, false, false, null);
        public bool First { get; init; }
    }
    sealed record Turn(string Id, Op Op, TaskCompletionSource<string?> End);
    // An open item/tool/requestUserInput: the server's request id as written (to answer it by, next slice), its turn, and what it asks.
    sealed record Asked(JsonElement NativeId, string Turn, CodexQuestion Question);
    readonly Dictionary<Guid, Asked> questions = [];
    // Questions opened and since closed, so a request the server repeats never reopens one. Past the cap nothing new opens.
    readonly HashSet<Guid> retired = [];
    // Answer operations: reserved before the response is written, so a retry shares the one attempt and another fingerprint conflicts.
    readonly Dictionary<Guid, (string Fingerprint, Task<AdapterResult> Result)> answers = [];
    readonly HashSet<Guid> answerResolved = [];
    // Steers (§5a): reserved before turn/steer is written, so a retry shares the one attempt and another fingerprint conflicts. Now is
    // the steer's receipt: provider-admitted once the server accepts it, runtime-ingested on an item that names it, processed when its
    // turn completes.
    sealed class Steered(string fingerprint, string digest, string turn, TaskCompletionSource<AdapterResult> attempt)
    {
        public readonly string Fingerprint = fingerprint, Digest = digest, Turn = turn;
        public readonly TaskCompletionSource<AdapterResult> Attempt = attempt;
        public ReceiptState? Now;
    }
    readonly Dictionary<Guid, Steered> steers = [];
    // Answered requests awaiting the server's serverRequest/resolved for that request id: the correlated evidence that it took the answer.
    sealed class Resolving(Guid question, Guid op) { public readonly Guid Question = question, Op = op; public bool Written, Seen; }
    readonly Dictionary<string, Resolving> resolving = [];
    readonly List<(JsonElement Id, string Turn, CodexQuestion Question)> secrets = []; // secret-only requests read before turn/start was answered
    // X6: a file-change item's changes as the server last wrote them, by item id. Its approval request names the item and carries none.
    readonly Dictionary<string, (string Turn, JsonElement Changes)> fileChanges = [];
    // X6: answers claimed for a request that showed an input and not yet written, by the item they answer. A claimed question has
    // left the open ones, so Changed marks it here instead: an Allow that waited behind another write was written for a patch the
    // person was never shown (review of #8233). Stale: why it must not be written, once it must not: its changes moved, or its turn
    // ended or the stream closed while it waited, and the request id it answers is the runtime's to settle or use again.
    sealed class Claim(string item) { public readonly string Item = item; public string? Stale; }
    readonly List<Claim> claimed = [];
    static readonly CodexOption[] AllowOrDeny = [new("Allow", "Let this one call run as asked."), new("Deny", "Refuse this call; the turn goes on.")];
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
    // The thread's id once negotiated: what the keeper names its session by (it is the id of the session's rollout).
    public string? SessionId { get { lock (gate) { return threadId; } } }
    // A `codex app-server` that never answers initialize or thread/start fails the negotiation rather than holding the keeper for ever.
    public TimeSpan NegotiateWithin { get; init; } = Timeout.InfiniteTimeSpan;
    // Plan mode (owner-approved Dec 16 as an explicit launch choice, default off): every turn is started in Codex's Plan
    // collaboration mode, the only mode in which it has its blocking question tool (in Default it answers "request_user_input
    // is unavailable in Default mode": seen live). It changes how Codex works, planning before acting, so it is never on
    // unasked. The mode needs a model by name: the launch's, else the one thread/start said the thread runs.
    string? planModel;
    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        lock (gate) { negotiation ??= NegotiateOnceAsync(); }
        var n = await negotiation.WaitAsync(ct);
        lock (gate) { return n with { Snapshot = new(current?.Id, new HashSet<Guid>(questions.Keys)) }; }
    }
    // What an open question asks a person. Null once it is closed.
    public CodexQuestion? Question(Guid questionId) { lock (gate) { return questions.GetValueOrDefault(questionId)?.Question; } }
    // Bound to this thread and to the turn the request names; its identity includes both and the request id, so an id the server uses
    // again in a later turn is another question. Opened only when every question in it can be shown whole: an id and a text each, ids
    // distinct, an option a label. Anything else, a request outside this thread, or one past the cap, opens nothing.
    void OnRequested(JsonElement id, string method, JsonElement p)
    {
        if (Text(p, "turnId") is not { Length: > 0 } turn || Text(p, "itemId") is not { } item) { return; }
        if (method != "item/tool/requestUserInput")
        {
            if (Approval(method, p, turn, item) is var (what, input)) { Open(id, p, turn, item, [new(what, "Permission", what, false, false, AllowOrDeny)], input); }
            else if (method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval") { NotShown(id, p, turn); }
            return;
        }
        var asked = new List<CodexAsked>();
        if (Prop(p, "questions") is not { ValueKind: JsonValueKind.Array } list) { return; }
        foreach (var q in list.EnumerateArray())
        {
            if (Text(q, "id") is not { Length: > 0 } name || Text(q, "question") is not { Length: > 0 } text || asked.Any(a => a.Id == name)) { return; }
            List<CodexOption>? options = null;
            // Options that are there and are not a list cannot be shown: the request opens nothing, rather than open without them.
            if (Prop(q, "options") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array) }) { return; }
            if (Prop(q, "options") is { ValueKind: JsonValueKind.Array } offered)
            {
                options = [];
                foreach (var o in offered.EnumerateArray())
                {
                    if (Text(o, "label") is not { Length: > 0 } label) { return; }
                    options.Add(new(label, Text(o, "description") ?? ""));
                }
            }
            asked.Add(new(name, Text(q, "header") ?? "", text, Prop(q, "isOther").ValueKind == JsonValueKind.True, Prop(q, "isSecret").ValueKind == JsonValueKind.True, options));
        }
        if (asked.Count == 0) { return; }
        Open(id, p, turn, item, asked, null);
    }
    // X6: what an approval request asks, and the call's input exactly as the server wrote it, or null for a request this adapter does
    // not show, which stays unanswered. The text says only what kind of call it is, and the server's own reason when it gives one:
    // nothing of the input is rendered into it. Shown only when "accept" would mean this one call and nothing more, and the whole of
    // what would run is here to show:
    // a command: kind "command" (or none, the schema's default), its command there, and no managed-network prompt. writeStdin
    // carries no input to show, and humanCommand is sent only to a client that declared requiredHumanApproval (this one does not).
    // a file change: the item's changes read earlier in this turn (item/started, item/fileChange/patchUpdated), and no grantRoot,
    // which asks for writes under a root "for the remainder of the session": a grant for the session is never given from here.
    (string Text, string Input)? Approval(string method, JsonElement p, string turn, string item)
    {
        var why = Text(p, "reason") is { Length: > 0 } reason ? ": " + reason : "";
        if (method == "item/commandExecution/requestApproval")
        {
            var plain = Prop(p, "kind") is { ValueKind: JsonValueKind.Undefined } or { ValueKind: JsonValueKind.String } && (Text(p, "kind") ?? "command") == "command";
            return plain && Text(p, "command") is { Length: > 0 } && !More.Any(m => !None(p, m)) ? ("Run a command" + why, p.GetRawText()) : null;
        }
        if (method != "item/fileChange/requestApproval" || !None(p, "grantRoot")) { return null; }
        lock (gate)
        {
            return fileChanges.TryGetValue(item, out var seen) && seen.Turn == turn && seen.Changes.GetArrayLength() > 0
                ? ("Change files" + why, "{\"request\":" + p.GetRawText() + ",\"changes\":" + seen.Changes.GetRawText() + "}") : null;
        }
    }
    // A command request that asks for more than this one call: a managed-network prompt, a wider sandbox for the call
    // (additionalPermissions), or a rule for later calls or later requests (proposedExecpolicyAmendment,
    // proposedNetworkPolicyAmendments). "accept" for such a request means what Codex decides it means, so it is never shown as
    // "Run a command". Any value there but null, an empty one too, is asking. The request's other properties are not read here
    // and go to a person as they were written, in Input: cwd, commandActions, approvalId, environmentId, startedAtMs.
    static readonly string[] More = ["networkApprovalContext", "additionalPermissions", "proposedExecpolicyAmendment", "proposedNetworkPolicyAmendments"];
    // An approval of this thread's open turn that opens nothing stays unanswered and its turn waits: the event is what a host's
    // notice is raised from (as question-secret-skipped is), since no question will ever say so. Once for a request id in a turn,
    // and for at most MostNotShown of them: a runtime that repeats one, or sends many, cannot push real events out of the log.
    const int MostNotShown = 64;
    readonly HashSet<string> notShown = [];
    // Read while turn/start is unanswered: the turn they name is checked, and the event raised, once the answer names the turn.
    readonly List<(JsonElement Id, string Turn)> unshownEarly = [];
    void NotShown(JsonElement id, JsonElement p, string turn)
    {
        lock (gate) { if (!lost && threadId is not null && Text(p, "threadId") == threadId) { Unshown(id, turn); } }
    }
    // Caller holds the gate.
    void Unshown(JsonElement id, string turn)
    {
        if (current is null && writing is not null) { if (unshownEarly.Count < MostNotShown) { unshownEarly.Add((id, turn)); } return; }
        if (current?.Id == turn && notShown.Count < MostNotShown && notShown.Add(id.GetRawText())) { Emit("approval-not-shown", null, null, turn: turn); }
    }
    static bool None(JsonElement e, string name) => Prop(e, name).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;
    // X6: the changes of a file-change item, as written. If they are no longer the ones an open approval question shows, that question
    // is closed and its request left unanswered: an Allow would approve changes the person was never shown. Caller holds the gate.
    void Changed(string item, string turn, JsonElement changes)
    {
        if (fileChanges.TryGetValue(item, out var was) && was.Turn == turn && was.Changes.GetRawText() == changes.GetRawText()) { return; }
        foreach (var q in questions.Values.Where(q => q.Question.Input is not null && q.Question.ItemId == item).ToArray())
        {
            questions.Remove(q.Question.Id); retired.Add(q.Question.Id);
            Emit("question-closed", null, null, q.Question.Id);
        }
        foreach (var c in claimed.Where(c => c.Item == item)) { c.Stale ??= "stale:question-changed"; }
        if (fileChanges.Count >= capacity) { fileChanges.Clear(); }
        fileChanges[item] = (turn, changes);
    }
    void Open(JsonElement id, JsonElement p, string turn, string item, List<CodexAsked> asked, string? input)
    {
        lock (gate)
        {
            if (lost || threadId is null || Text(p, "threadId") != threadId) { return; }
            var qid = new Guid(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{RuntimeEpoch:N}|{threadId}|{turn}|{id.GetRawText()}")).AsSpan(0, 16));
            if (questions.ContainsKey(qid) || retired.Contains(qid)) { return; }
            // Past the cap nothing opens; an approval that would have been shown is one more that is not, and says so.
            if (questions.Count + retired.Count >= capacity) { if (input is not null) { Unshown(id, turn); } return; }
            // Only in this adapter's own turn: the one open, or the one whose turn/start is not answered yet (its id is not known
            // here until then; a question that turns out to be another turn's is closed when the answer names it). A turn this
            // adapter did not start, or one already over, would leave a question nothing here could ever close.
            if (current is not null ? current.Id != turn : writing is null) { return; }
            // Nothing but secrets: there is nothing a person could answer from here, so it is settled at once with no answers and
            // never opened; the event is what the host's notice is raised from.
            if (asked.All(a => a.Secret))
            {
                retired.Add(qid);
                // While turn/start is unanswered the turn this request names cannot be checked, and unlike an opened question an answer
                // already written cannot be taken back: it waits for the turn id, and is settled only if that is the turn it names.
                if (current is null) { secrets.Add((id, turn, new(qid, item, asked))); return; }
                SkipSecrets(id, new(qid, item, asked));
                return;
            }
            questions[qid] = new(id, turn, new(qid, item, asked, input));
            Emit("question", current?.Op ?? writing, null, qid);
        }
    }
    // Caller holds the gate.
    void SkipSecrets(JsonElement id, CodexQuestion question)
    {
        Emit("question-secret-skipped", current?.Op ?? writing, null, question.Id);
        _ = rpc.RespondAsync(id, Response("{}"u8, question)!, CancellationToken.None).ContinueWith(_ => { }, TaskScheduler.Default);
    }
    // The questions of a turn that is over, or all of them once nothing more can be read: closed for good.
    void CloseQuestions(string? turn, bool others = false)
    {
        // Secret-only requests that waited for the turn id: those of the turn now confirmed are settled; another turn's are never answered.
        if (others) { foreach (var s in secrets.Where(s => s.Turn == turn)) { SkipSecrets(s.Id, s.Question); } }
        if (others || turn is null) { secrets.Clear(); }
        // Hidden approvals that waited for the turn id: those of the turn now confirmed are raised, unless it already ended.
        if (others && !earlyEnd.ContainsKey(turn!)) { foreach (var u in unshownEarly.Where(u => u.Turn == turn)) { Unshown(u.Id, u.Turn); } }
        if (others || turn is null) { unshownEarly.Clear(); }
        foreach (var q in questions.Values.Where(q => turn is null || q.Turn == turn != others).ToArray())
        {
            questions.Remove(q.Question.Id); retired.Add(q.Question.Id);
            Emit("question-closed", null, null, q.Question.Id);
        }
    }
    // initialize, the initialized notification, then thread/start in the session's working directory.
    async Task<Negotiation> NegotiateOnceAsync()
    {
        rpc.Notified += OnNotified; rpc.Requested += OnRequested; rpc.Closed += OnClosed;
        _ = rpc.RunAsync();
        using var bound = new CancellationTokenSource(NegotiateWithin);
        await rpc.RequestAsync("initialize", new CodexInitialize(new("agent_bridge", "Agent Bridge", version), plan ? new(true) : null), CodexJson.Default.CodexInitialize, bound.Token);
        await rpc.NotifyAsync("initialized", bound.Token);
        var thread = await rpc.RequestAsync("thread/start", new CodexThreadStart(cwd, model, approvalPolicy, sandbox), CodexJson.Default.CodexThreadStart, bound.Token);
        var id = thread.GetProperty("thread").GetProperty("id").GetString();
        // Without a model to name, Plan mode cannot be asked for, and a session launched to plan must not quietly run without it.
        if (plan && (model ?? Text(thread, "model")) is not { Length: > 0 }) { throw new InvalidDataException("codex:plan-mode-needs-a-model"); }
        lock (gate) { (threadId, planModel) = (id, plan ? model ?? Text(thread, "model") : null); Emit("negotiated", null, null); }
        return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
    }
    // §5a: the keeper decides. It steers through SteerAsync with the turn it read, and it holds the rules about when (one a minute for
    // agents' mail, the owner's exemption, ordinary mail held two minutes). So a send never steers on its own: if it did, a message the
    // keeper chose to send because the limit said "not now" would be steered anyway. An urgent append that is sent (no turn open, the
    // limit, or a steer refused or stale with no effect) waits for the turn's end like any other, ahead of ordinary mail and behind
    // earlier urgent mail. A message whose steer was admitted, or whose outcome is unknown, is never written again by this door:
    // that attempt answers it.
    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct)
    {
        var f = envelope.Fields;
        lock (gate)
        {
            if (steers.TryGetValue(f.OperationId, out var known))
            { return known.Digest.Equals(f.PayloadDigest, StringComparison.OrdinalIgnoreCase) ? known.Attempt.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
        }
        return QueueAsync(envelope, ct, first: f.Verb == Verb.Append && f.Class == MessageClass.Urgent);
    }
    // Admitted only once turn/start is answered with a turn id; until it is sent a caller cancel withdraws it without effect.
    // first: ahead of what already waits (urgent and owner mail), behind any other such message.
    Task<AdapterResult> QueueAsync(Envelope envelope, CancellationToken ct, bool first)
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
            ops[f.OperationId] = op = new(f.OperationId, envelope.Fingerprint, f.Payload) { First = first };
            // Ahead of ordinary mail, in acceptance order among its own kind.
            if (first) { held.Insert(held.TakeWhile(h => h.First).Count(), op); } else { held.Add(op); }
        }
        if (ct.CanBeCanceled) { ct.Register(() => Withdraw(op, "withdrawn-before-turn-start")); }
        _ = PumpAsync();
        return op.Admission.Task;
    }
    // §5a: a message into the turn that is open, and only that turn. turn/steer names the turn it is meant for (expectedTurnId) and
    // the SERVER refuses it when that is not the active turn, so a steer can never land in another turn even if this adapter's own
    // view was a moment stale; the check here first only saves the call. It never starts a turn (no turn open is stale, and the
    // keeper sends instead) and never cancels or interrupts: turn/steer is the only thing written. The payload goes as it is.
    // The operation's id is sent as the message's client id, so the item Codex makes of it names it: that item is the evidence it
    // was taken into the turn (runtime-ingested), and the turn's completed end that it was processed.
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => SteerInto(envelope, envelope.Fields.ExpectedTurnId);

    // turn: the turn the message is meant for, as the keeper read it.
    Task<AdapterResult> SteerInto(Envelope envelope, string? turn)
    {
        var f = envelope.Fields;
        if (f.Payload.Length > MaxInputBytes) { return Done(Outcome.Unsupported, "unsupported:max-input-bytes"); }
        Steered steer; CodexTurnSteer call;
        lock (gate)
        {
            if (steers.TryGetValue(f.OperationId, out var known)) { return known.Fingerprint == envelope.Fingerprint ? known.Attempt.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (ops.ContainsKey(f.OperationId) || answers.ContainsKey(f.OperationId)) { return Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (lost || threadId is null) { return Done(Outcome.Refused, lost ? "codex:transport-closed" : "codex:not-negotiated"); }
            if (string.IsNullOrEmpty(turn) || current?.Id != turn) { return Done(Outcome.Stale, "stale:turn", RejectedStale); }
            if (steers.Count >= capacity && steers.FirstOrDefault(s => s.Value.Attempt.Task.IsCompleted) is { Value: not null } done) { steers.Remove(done.Key); }
            if (steers.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            steers[f.OperationId] = steer = new(envelope.Fingerprint, f.PayloadDigest, turn, new(TaskCreationOptions.RunContinuationsAsynchronously));
            call = new(threadId, [new("text", Encoding.UTF8.GetString(f.Payload.Span))], turn, f.OperationId.ToString("D"));
        }
        return Written();

        async Task<AdapterResult> Written()
        {
            AdapterResult result;
            try
            {
                var turn = (await rpc.RequestAsync("turn/steer", call, CodexJson.Default.CodexTurnSteer, CancellationToken.None)).GetProperty("turnId").GetString();
                // An answer naming another turn than the one asked for would be the server steering somewhere this adapter did not mean.
                result = turn == steer.Turn ? new(Outcome.Admitted, turn, State: ProviderAdmitted) : new(Outcome.Unknown, turn, "outcome-unknown:another-turn");
            }
            // The server answered with an error: the request failed, and by its own contract it fails when expectedTurnId is not the
            // active turn. Nothing was steered, so the keeper may send the message by the other door.
            catch (CodexException e) { result = new(Outcome.Refused, steer.Turn, $"codex:turn-steer-refused:{e.Code}", ProvenNoEffect: true); }
            // No answer, or one that cannot be read: it may have reached the turn. Never sent again.
            catch (Exception e) when (e is not OutOfMemoryException) { result = new(Outcome.Unknown, steer.Turn, "outcome-unknown:" + e.GetType().Name); }
            lock (gate)
            {
                if (result.Outcome == Outcome.Admitted)
                {
                    // Its item may have been read before this answer was; then it is already further on.
                    steer.Now ??= ProviderAdmitted;
                    Emit("steered", null, ProviderAdmitted, null, f.OperationId, steer.Turn);
                }
                else if (result.Outcome == Outcome.Refused) { steers.Remove(f.OperationId); }
                else { Emit("unknown", null, null, null, f.OperationId, steer.Turn); }
            }
            steer.Attempt.TrySetResult(result);
            return result;
        }
    }
    // X3 user input, second part (#7947): the answer is the request's own JSON-RPC response, { answers: { <question id>: { answers: [ <string> ] } } }.
    // No key is typed and no screen read. The payload is a JSON object naming every question of the request, and no other, each with one
    // string: a label the question offered, or words of the person's own where the question takes them (isOther, or no options at all).
    // A secret question is never answered from here (rulings Dec 16: a secret is not carried as ordinary text, and a headless session
    // has no prompt of its own to answer at, so the request must still be settled): the payload names the other questions only, the
    // secret one goes back with no answer, and a question-secret-skipped event says so, for the host's notice. Writing the
    // response is provider admission only; resolution is the server's later serverRequest/resolved for that request id. The operation and
    // its question are claimed together under the gate, so a retry shares the one attempt and no second answer reaches the same request.
    // X6: an approval is answered by the same door under the same rules, with { "<the question's text>": "Allow" | "Deny" } (Response).
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct)
    {
        var op = envelope.Fields.OperationId;
        Asked asked; string response; TaskCompletionSource<AdapterResult> attempt; Claim? claim;
        lock (gate)
        {
            if (answers.TryGetValue(op, out var known)) { return known.Fingerprint == envelope.Fingerprint ? known.Result : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (ops.ContainsKey(op)) { return Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (envelope.Origin.Kind != OriginKind.Person) { return Done(Outcome.Refused, "answer-requires-person"); }
            if (envelope.Fields.QuestionId != questionId || !questions.TryGetValue(questionId, out asked!)) { return Done(Outcome.Stale, "stale:question", RejectedStale); }
            if (lost) { return Done(Outcome.Refused, "codex:transport-closed"); }
            if (asked.Turn != current?.Id) { return Done(Outcome.Stale, "stale:turn", RejectedStale); }
            if (Response(envelope.Fields.Payload.Span, asked.Question) is not { } built) { return Done(Outcome.Refused, "answer:not-the-questions-answers"); }
            if (answers.Count >= capacity && answers.FirstOrDefault(a => a.Value.Result.IsCompleted) is { Value.Result: not null } done) { answers.Remove(done.Key); answerResolved.Remove(done.Key); }
            if (answers.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            questions.Remove(questionId); retired.Add(questionId); // claimed: no second answer can respond to the same request
            if (resolving.Count >= capacity) { resolving.Remove(resolving.Keys.First()); } // that answer stays admitted
            resolving[asked.NativeId.GetRawText()] = new(questionId, op);
            (response, attempt) = (built, new(TaskCreationOptions.RunContinuationsAsynchronously));
            answers[op] = (envelope.Fingerprint, attempt.Task);
            claim = asked.Question.Input is null ? null : new(asked.Question.ItemId);
            if (claim is not null) { claimed.Add(claim); }
        }
        return Written();

        async Task<AdapterResult> Written()
        {
            AdapterResult result;
            var key = asked.NativeId.GetRawText();
            // The server may settle the request (its turn interrupted, or answered elsewhere) while this answer waits behind another
            // write. Asked at the moment of writing: an answer to a request already settled is not written, and is not credited with a
            // resolution that was never its own (review of #8055).
            // Nor is an answer to a file change written once its changes are no longer the ones it was given for (Changed): asked at
            // the same moment, so a patch that moved while this waited is never approved, or declined, unseen.
            bool Open() { lock (gate) { return claim?.Stale is null && !(resolving.TryGetValue(key, out var waiting) && waiting.Op == op && waiting.Seen); } }
            try
            {
                result = await rpc.RespondAsync(asked.NativeId, response, CancellationToken.None, Open) ? new(Outcome.Answered, asked.Question.ItemId, State: ProviderAdmitted)
                    : new(Outcome.Stale, asked.Question.ItemId, Why() ?? "stale:question-settled", ProvenNoEffect: true, State: RejectedStale);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { result = new(Outcome.Unknown, asked.Question.ItemId, "outcome-unknown:" + e.GetType().Name); }
            lock (gate)
            {
                if (claim is not null) { claimed.Remove(claim); }
                Emit(result.Outcome switch { Outcome.Answered => "question-answered", Outcome.Stale => "question-closed", _ => "question-unknown" }, null, result.State, questionId, op);
                if (result.Outcome == Outcome.Answered && asked.Question.Questions.Any(q => q.Secret)) { Emit("question-secret-skipped", null, null, questionId, op); }
                if (resolving.TryGetValue(key, out var r) && r.Op == op)
                {
                    if (result.Outcome != Outcome.Answered) { resolving.Remove(key); }
                    else if (r.Seen) { Resolved(key, r); }
                    else { r.Written = true; }
                }
            }
            attempt.TrySetResult(result);
            return result;
            string? Why() { lock (gate) { return claim?.Stale; } }
        }
    }
    // X6: the turn is over, or the stream closed: an answer still waiting for the line is for a request the runtime has settled, and
    // is not written to its id (which a later turn may use again). Caller holds the gate.
    void Settle() { foreach (var c in claimed) { c.Stale ??= "stale:question-settled"; } }
    void Resolved(string key, Resolving r) { resolving.Remove(key); if (answers.ContainsKey(r.Op)) { answerResolved.Add(r.Op); } Emit("question-resolved", null, AnswerResolved, r.Question, r.Op); }
    // The response for a payload that answers exactly this request's questions, or null. Written by a JSON writer: nothing of the payload
    // reaches the line unescaped.
    static string? Response(ReadOnlySpan<byte> payload, CodexQuestion question)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payload.ToArray()); }
        catch (JsonException) { return null; }
        using (doc)
        {
            // X6, second part: an approval. The payload names its one question and says "Allow" or "Deny", and nothing else at all. What
            // is written is one of two fixed responses, the schema's plain decision for this one call: accept, or decline (the turn
            // goes on). Nothing of the payload reaches the line, so no payload can write acceptForSession, an execpolicy or network
            // amendment, or cancel (which interrupts the turn: cancelling is CancelAsync's door, with its own rules).
            if (question.Input is not null)
            {
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.EnumerateObject().Count() == 1
                    && doc.RootElement.TryGetProperty(question.Questions[0].Id, out var said) && said.ValueKind == JsonValueKind.String
                    ? said.GetString() switch { "Allow" => """{"decision":"accept"}""", "Deny" => """{"decision":"decline"}""", _ => null } : null;
            }
            if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.EnumerateObject().Count() != question.Questions.Count(q => !q.Secret)) { return null; }
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject(); w.WriteStartObject("answers");
                foreach (var q in question.Questions)
                {
                    // A secret question: no answer, and nothing the payload said of it (it may not name it at all, by the count above).
                    if (q.Secret) { w.WriteStartObject(q.Id); w.WriteStartArray("answers"); w.WriteEndArray(); w.WriteEndObject(); continue; }
                    if (!doc.RootElement.TryGetProperty(q.Id, out var given) || given.ValueKind != JsonValueKind.String || given.GetString() is not { Length: > 0 } answer) { return null; }
                    var offered = q.Options?.Any(o => o.Label == answer) == true;
                    // Words of the person's own only where the question takes them, and never blank.
                    if (!offered && (q.Options is { Count: > 0 } && !q.Other || string.IsNullOrWhiteSpace(answer))) { return null; }
                    w.WriteStartObject(q.Id); w.WriteStartArray("answers"); w.WriteStringValue(answer); w.WriteEndArray(); w.WriteEndObject();
                }
                w.WriteEndObject(); w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }
    async Task PumpAsync()
    {
        Op op; CodexTurnStart start;
        lock (gate)
        {
            if (writing is not null || current is not null || quiesced || lost || held.Count == 0) { return; }
            (writing, op) = (held[0], held[0]);
            held.RemoveAt(0); earlyContent.Clear(); earlyEnd.Clear(); unshownEarly.Clear();
            (start, op.Payload) = (new(threadId!, [new("text", Encoding.UTF8.GetString(op.Payload!.Value.Span))], planModel is { } planned ? new("plan", new(planned)) : null), null);
        }
        string id;
        try { id = (await rpc.RequestAsync("turn/start", start, CodexJson.Default.CodexTurnStart, default)).GetProperty("turn").GetProperty("id").GetString() ?? throw new KeyNotFoundException(); }
        // The server answered with an error, so no turn runs and dispatch goes on; the refusal is not proven no-effect, so the op reconciles.
        catch (CodexException e)
        {
            lock (gate) { (writing, op.Now) = (null, op.Now with { Reconciling = true, Settled = true }); Emit("unknown", op, null); CloseQuestions(null); }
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
            CloseQuestions(id, others: true);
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
            CloseQuestions(id); fileChanges.Clear(); notShown.Clear(); Settle();
            // A steered message was consumed by this turn: processed only if the turn completed, as for the send that started it.
            foreach (var (steered, s) in steers.Where(s => s.Value.Turn == id && s.Value.Now is not null).ToArray())
            {
                if (status == "completed") { s.Now = Processed; Emit("processed", null, Processed, null, steered, id); }
            }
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
    public Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct) { lock (gate) { return Task.FromResult(steers.TryGetValue(operationId, out var steered)
        ? !steered.Attempt.Task.IsCompleted ? new AdapterResult(Outcome.Unknown, Reason: "reconciling") : steered.Now is { } at ? new(Outcome.Evidence, steered.Turn, State: at) : steered.Attempt.Task.Result
        : answers.TryGetValue(operationId, out var answer)
        ? !answer.Result.IsCompleted ? new AdapterResult(Outcome.Unknown, Reason: "reconciling") : answer.Result.Result.Outcome != Outcome.Answered ? answer.Result.Result
            : new(Outcome.Evidence, answer.Result.Result.NativeId, State: answerResolved.Contains(operationId) ? AnswerResolved : ProviderAdmitted)
        : !ops.TryGetValue(operationId, out var op)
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
            // The server settled a request: one this adapter answered is resolved by it (read before or after the write returns); one
            // still open was settled without us (answered elsewhere, or its turn interrupted) and is closed.
            if (method == "serverRequest/resolved")
            {
                if (Prop(p, "requestId") is { ValueKind: JsonValueKind.String or JsonValueKind.Number } answered && resolving.TryGetValue(answered.GetRawText(), out var r))
                {
                    if (r.Written) { Resolved(answered.GetRawText(), r); } else { r.Seen = true; }
                    return;
                }
                if (Prop(p, "requestId") is { ValueKind: JsonValueKind.String or JsonValueKind.Number } settled
                    && questions.Values.FirstOrDefault(q => q.NativeId.GetRawText() == settled.GetRawText()) is { } done)
                {
                    questions.Remove(done.Question.Id); retired.Add(done.Question.Id);
                    Emit("question-closed", null, null, done.Question.Id);
                }
                return;
            }
            if (method == "turn/completed") { turnId = Text(Prop(p, "turn"), "id"); status = Text(Prop(p, "turn"), "status") ?? "unknown"; }
            else if (method.StartsWith("item/", StringComparison.Ordinal))
            {
                turnId = Text(p, "turnId");
                // X6: read before anything else is decided of the line, so the changes are here when their approval is asked for.
                var (file, changes) = method == "item/fileChange/patchUpdated" ? (Text(p, "itemId"), Prop(p, "changes"))
                    : method == "item/started" && Text(Prop(p, "item"), "type") == "fileChange" ? (Text(Prop(p, "item"), "id"), Prop(Prop(p, "item"), "changes")) : default;
                if (file is not null && turnId is not null && changes.ValueKind == JsonValueKind.Array) { Changed(file, turnId, changes); }
                // The item Codex makes of a steered message carries the client id it was sent with: correlated evidence, by name, that the
                // runtime took it into this turn. Nothing less moves a steer to runtime-ingested.
                if (Prop(p, "item") is { ValueKind: JsonValueKind.Object } item && Text(item, "type") == "userMessage" && Guid.TryParseExact(Text(item, "clientId"), "D", out var named)
                    && steers.TryGetValue(named, out var took) && took.Turn == turnId && took.Now is null or ProviderAdmitted)
                {
                    took.Now = RuntimeIngested;
                    Emit("ingested", null, RuntimeIngested, null, named, turnId);
                }
            }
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
            CloseQuestions(null); Settle();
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
    // answer: an answer operation's id, for a question event that is about one (it is not a send, so it has no Op).
    // turn: the turn an event is about when it has no send of its own to read it from (a steer's).
    void Emit(string kind, Op? op, ReceiptState? state, Guid? question = null, Guid? answer = null, string? turn = null)
    {
        log.Add(new(++cursor, kind, answer ?? op?.Key.Id, turn ?? op?.Now.Turn, question, state));
        if (log.Count > capacity) { log.RemoveAt(0); }
        Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
    }
    static Task<AdapterResult> Done(Outcome outcome, string reason, ReceiptState? state = null) => Task.FromResult(new AdapterResult(outcome, Reason: reason, ProvenNoEffect: true, State: state));
}
// What Codex's request_user_input asks, as the app-server sends it (ToolRequestUserInputParams; read from the installed Codex's
// generated schema, Dec 16): one or more questions, each with its own id, to be answered together. Other: free text is allowed.
// Secret: the answer is one, and must not be shown or carried as ordinary text.
// Input: for an approval (X6), the call's input exactly as the server wrote it (JSON), which is what an Allow lets run: a command's
// request params (its command and cwd among them), or { "request": <a file change's request params>, "changes": <that item's changes> }.
// The question's text never renders it, so whatever shows a permission to a person must show this before offering Allow: approving a
// call unseen is not an approval. Null for a request_user_input question.
public sealed record CodexQuestion(Guid Id, string ItemId, IReadOnlyList<CodexAsked> Questions, string? Input = null);
public sealed record CodexAsked(string Id, string Header, string Text, bool Other, bool Secret, IReadOnlyList<CodexOption>? Options);
public sealed record CodexOption(string Label, string Description);