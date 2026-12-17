using System.Runtime.CompilerServices;
using System.Text;
using AgentBridge.Inbox.Contract;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Adapters.Claude;

// §5/§6 Claude Code over `claude -p` with stream-json both ways (C1, INERT: nothing constructs it). One session per adapter, under the
// id we chose (--session-id). Unlike Codex the runtime queues input itself: a message written with priority "later" during a turn waits
// for that turn's end and then starts its own, so this adapter holds nothing across a turn: every append is written at once, always
// "later". Receipts need the runtime to name OUR uuid for the message in this session: command_lifecycle "queued" admits
// it, "started" ingests it, and a result listing it settles it (processed only for a success). Cancel (interrupt) and questions are
// later slices.
// Steering (§5a, C2): the keeper steers, through SteerAsync, with the turn it read; a send never steers on its own. A steer is the same
// one user line written with priority "next", which the runtime reads at the open turn's next TOOL BOUNDARY without interrupting
// anything. THE FENCE IS THIS ADAPTER'S ONLY: the wire names no turn, so the runtime checks none. The steer is written only while the
// named turn is the open one, but the turn that consumes it may be a LATER one: seen live, a "next" written while the model was only
// writing (no tool running), or behind a permission request nobody answered, stayed queued, the turn's result named only its first
// message, and the "next" message was then started in a turn of its own. So a steered message has the turn id of whichever turn its
// "started" falls in. Delivered once either way; never lost, never twice. Priority "now" (which interrupts) and the interrupt
// request are never written.
// KNOWN GAP until the questions slice: a can_use_tool control request (a permission the owner's own rules do not already allow, or an
// AskUserQuestion) is neither answered nor refused here, so the turn that asked waits on it for good and every message queued behind
// that turn waits with it. Nothing is allowed or denied on a person's behalf; only ending the runtime clears it.
public sealed class ClaudeStreamJsonAdapter(ClaudeClient client, string sessionId, int capacity = ClaudeStreamJsonAdapter.Capacity) : IInboxAdapter
{
    public const int MaxInputBytes = 256 * 1024, Capacity = 1024;
    static readonly Capability Cancel = new(Support.Unsupported, "deferred:claude-cancel"),
        Questions = new(Support.Unsupported, "deferred:claude-questions");
    static readonly Capabilities Declared = new(new Dictionary<Cap, Capability>
    {
        [Cap.Append] = Capability.Supported, [Cap.NextTurn] = Capability.Supported,
        [Cap.CancelTurn] = Cancel, [Cap.CancelScope] = Cancel,
        // "next" is read at a tool boundary of the open turn and nowhere else in it (seen: one and two messages behind a running tool
        // joined the turn; one written with no tool running did not). Otherwise it is the next turn. The runtime does not check the
        // turn, so there is no effect-time fence. No other door's input is observed, and no line tells a turn held open only by
        // background agents from a working one, so the snapshot never says Background.
        [Cap.Steer] = new(Support.Qualified, "claude:priority-next:tool-boundary-or-next-turn"), [Cap.EffectTimeFencing] = new(Support.Unsupported, "claude:no-turn-on-the-wire"),
        [Cap.NextEligibleBoundary] = new(Support.Qualified, "claude:priority-next"), [Cap.SafePoints] = new(Support.Qualified, "claude:tool-boundary-only"),
        [Cap.ConcurrentOwnerInput] = new(Support.Unsupported, "claude:not-observed"), [Cap.BackgroundPhase] = new(Support.Unsupported, "claude:no-background-signal"),
        [Cap.KeyedIdempotence] = new(Support.Unsupported, "claude:uuid-dedup-unproven"), [Cap.DurableIngestionQuery] = new(Support.Unsupported, "adapter-lifetime-only"),
        [Cap.StateEvents] = new(Support.Qualified, "claude:lifecycle-started-result"),
        [Cap.Answer] = Questions, [Cap.Questions] = Questions, [Cap.AnswerResolution] = Questions,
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
        public required string Digest { get; init; }
    }
    readonly Lock gate = new();
    readonly Dictionary<Guid, Op> ops = [];
    readonly List<Op> held = []; // not yet written: behind the write in progress, or quiesced. Never held for a turn.
    readonly List<RuntimeEvent> log = [];
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<Negotiation>? negotiation;
    Op? open; // the message whose "started" opened the turn now running. The wire has no turn id, so that message's uuid is the turn's.
    string? down; // why nothing more is written: the stream closed, or a write failed and may have left part of a line on it
    bool negotiated, writing, quiesced, unnamed; // unnamed: a turn of ours started without declaring msg_lifecycle_v1
    long cursor;
    public Guid RuntimeEpoch { get; } = Guid.NewGuid();
    public string SessionId => sessionId;
    // The handshake must be answered within this, or negotiation fails with a TimeoutException (as CopilotAcpAdapter). Null: no bound.
    // The handshake is the initialize request answered with success and nothing more: the capability the receipts depend on
    // (msg_lifecycle_v1) is not in that answer. The runtime declares it on system/init, written only once a turn starts (OnTurnInit).
    public TimeSpan? NegotiateWithin { get; init; }
    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        lock (gate) { negotiation ??= Bounded(NegotiateOnceAsync()); }
        var n = await negotiation.WaitAsync(ct);
        lock (gate) { return n with { Snapshot = new(open?.Uuid, new HashSet<Guid>()) }; }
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
        client.Lifecycle += OnLifecycle; client.Result += OnResult; client.TurnInit += OnTurnInit; client.Closed += OnClosed;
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
            if (ops.TryGetValue(f.OperationId, out var old))
            {
                return old.Key.Fingerprint == envelope.Fingerprint || (old.Into is null) == steer && old.Digest.Equals(f.PayloadDigest, StringComparison.OrdinalIgnoreCase)
                    ? old.Admission.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict);
            }
            if (down is not null || !negotiated) { return Done(Outcome.Refused, down ?? "claude:not-negotiated"); }
            if (steer && (string.IsNullOrEmpty(f.ExpectedTurnId) || open?.Uuid != f.ExpectedTurnId)) { return Stale; }
            if (ops.Count >= capacity && ops.Values.FirstOrDefault(o => o.Now.Settled) is { } settled) { ops.Remove(settled.Key.Id); }
            if (ops.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            held.Add(ops[f.OperationId] = op = new(f.OperationId, envelope.Fingerprint, f.Payload) { Into = steer ? f.ExpectedTurnId : null, Digest = f.PayloadDigest });
        }
        if (ct.CanBeCanceled) { ct.Register(() => Withdraw(op, "withdrawn-before-write")); }
        _ = PumpAsync();
        return op.Admission.Task;
    }
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct) => Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Answer));
    public Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct) =>
        Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.CancelTurn));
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
                if (stale) { ops.Remove(op.Key.Id); }
            }
            if (stale) { op.Admission.TrySetResult(Stale.Result); continue; }
            // A send waits for the turn's end ("later"); a steer is read inside the open turn ("next"). Never "now", which interrupts.
            try { await client.SendUserAsync(op.Uuid, sessionId, text, op.Into is null ? "later" : "next", default); }
            // The line may have arrived whole, in part or not at all: unknown, never written again, and nothing is written after it.
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Op[] dropped;
                lock (gate)
                {
                    (writing, down, dropped) = (false, down ?? "claude:write-failed", [.. held]);
                    if (op.Now.State == Queued) { op.Now.Reconciling = true; Emit("unknown", op, null); }
                }
                op.Admission.TrySetResult(new(Outcome.Unknown, Reason: "outcome-unknown:" + e.GetType().Name));
                foreach (var never in dropped) { Withdraw(never, "claude:write-failed"); }
                return;
            }
            lock (gate) { writing = false; }
        }
    }
    // Evidence counts only when it names this session and the uuid of a message of ours whose write has begun and that is not settled.
    Op? Named(string? session, string uuid) => session == sessionId && Guid.TryParseExact(uuid, "D", out var id) && ops.TryGetValue(id, out var op)
        && !op.Now.Settled && !held.Contains(op) ? op : null;
    static AdapterResult Admitted(Op op) => new(Outcome.Admitted, op.Uuid, State: ProviderAdmitted);
    void OnLifecycle(ClaudeLifecycle l)
    {
        Op? op;
        lock (gate)
        {
            if ((op = Named(l.SessionId, l.Uuid)) is null) { return; }
            if (l.State == "queued") { if (op.Now.State == Queued) { op.Now = op.Now with { State = ProviderAdmitted, Reconciling = false }; } }
            else if (l.State == "started")
            {
                if (op.Now.State >= RuntimeIngested) { return; }
                // With no turn open this message opens one; otherwise it was read into the open turn and shares its id.
                var opens = open is null;
                op.Now = op.Now with { State = RuntimeIngested, Reconciling = false, Turn = (open ??= op).Uuid };
                if (opens) { Emit("turn-start", op, null); }
                Emit("ingested", op, RuntimeIngested);
            }
            else if (l.State == "cancelled") { Settle(op, false, "cancelled"); }
            else { return; } // "completed" is not the evidence: the turn's result is
        }
        op.Admission.TrySetResult(Admitted(op));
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
        if (open is not null && op.Now.Turn == open.Uuid) { open = null; }
    }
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
    public Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct) { lock (gate) { return Task.FromResult(!ops.TryGetValue(operationId, out var op)
        ? new AdapterResult(Outcome.Unknown, Reason: "unknown-operation") : new(op.Now.Reconciling ? Outcome.Unknown : Outcome.Evidence, op.Uuid, op.Now.Reconciling ? "reconciling" : null, State: op.Now.State)); } }
    public Task QuiesceAsync(CancellationToken ct) { lock (gate) { quiesced = true; } return Task.CompletedTask; }
    public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => runtimeEpoch != RuntimeEpoch ? throw new InvalidOperationException("stale:runtime-epoch") : Resume();
    Task Resume() { lock (gate) { quiesced = false; } return PumpAsync(); }
    // §6: ended needs keeper-observed process exit; a closed stream alone is unknown.
    public void ProcessExited() { lock (gate) { Emit("ended", null, null); } }
    void OnClosed() => Down("transport-closed");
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
        Op[] dropped, unsettled;
        lock (gate)
        {
            (down, dropped) = (down ?? "claude:" + why, [.. held]);
            unsettled = [.. ops.Values.Where(o => !o.Now.Settled && !held.Contains(o))];
            foreach (var op in unsettled) { op.Now.Reconciling = true; }
            Emit("unknown", open, null);
        }
        foreach (var op in unsettled) { op.Admission.TrySetResult(new(Outcome.Unknown, Reason: "outcome-unknown:" + why)); }
        foreach (var op in dropped) { Withdraw(op, "claude:" + why); }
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
    static readonly Task<AdapterResult> Stale = Done(Outcome.Stale, "stale:turn", RejectedStale);
    static Task<AdapterResult> Done(Outcome outcome, string reason, ReceiptState? state = null) => Task.FromResult(new AdapterResult(outcome, Reason: reason, ProvenNoEffect: true, State: state));
}
