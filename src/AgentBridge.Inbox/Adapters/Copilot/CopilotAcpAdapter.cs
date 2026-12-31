using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Keeper;
using TurnKind = AgentBridge.Protocol.TurnKind;
using UserMessageFrom = AgentBridge.Protocol.UserMessageFrom;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Adapters.Copilot;

// §5/§8 Copilot over ACP (`copilot --acp`). ACP v1 runs one session/prompt per session at a time: a turn ends only when the agent answers
// the prompt with a stopReason, and only then may the client prompt again (https://agentclientprotocol.com/protocol/v1/prompt-turn).
// So a send during a turn is held in this adapter's FIFO, never refused or typed, and becomes the next session/prompt. The exception is when the
// agent's initialize advertised _meta.steering: urgent mail at once, and normal mail held HoldBound, go into the running turn with _session/steering (SteerUrgent).
// resume: a session to load (ACP session/load) rather than one to start; see ResumeFailure.
// forms: offer elicitation forms (clientCapabilities.elicitation.form), which is what makes Copilot give its model ask_user; each
// elicitation/create is then an open question, answered with its fields. Off, the agent has no ask_user and never sends one.
public sealed class CopilotAcpAdapter(AcpClient acp, string cwd, int capacity = CopilotAcpAdapter.Capacity, string? resume = null, bool forms = false,
    Func<TimeSpan, CancellationToken, Task>? wait = null, TimeProvider? time = null) : IInboxAdapter, IWriteMarked
{
    public Func<Guid, bool>? BeforeWrite { get; set; }
    public const int MaxInputBytes = 256 * 1024, Capacity = 1024;
    // Prompt errors in a row that fault the session, and how long a written prompt may show no turn content before it is stalled.
    public const int FaultAfter = 3;
    public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(2);
    // How long after our prompt's top-level assistant.idle its response may still come before the idle alone settles the turn (SettleAsync).
    public static readonly TimeSpan IdleSettleAfter = TimeSpan.FromSeconds(60);
    // A turn its own idle settled without the prompt response (#8353): settled, never proof the input was processed.
    const string IdleUnanswered = "idle-unanswered";
    // 2 s, doubling, at most 5 min between attempts.
    internal static TimeSpan Backoff(int failures) => TimeSpan.FromSeconds(Math.Min(300, 2 << Math.Min(failures - 1, 8)));
    readonly Func<TimeSpan, CancellationToken, Task> after = wait ?? Task.Delay;
    // Where an idle's settle runs (a test holds it to start only after a later model turn's start).
    internal Action<Func<Task>> SettleRuns { get; set; } = run => _ = Task.Run(run);
    internal Func<Task>? Settled { get; set; } // tests: runs once an idle has settled its turn, before the next prompt is pumped
    internal Action<string?>? Paused { get; set; } // tests: runs between a session event's first gate hold and its next
    readonly TimeProvider clock = time ?? TimeProvider.System;
    // At most one urgent steer a minute per session, as the typed path limits urgent steers: an injected message lands mid-work.
    public static readonly TimeSpan SteerEvery = TimeSpan.FromMinutes(1);
    // Normal mail held this long behind a running turn is steered into it too, so nothing waits on a turn held open by background agents.
    public static readonly TimeSpan HoldBound = TimeSpan.FromSeconds(90);
    // A steer's answer is awaited this long; unanswered, it is left reconciling (never sent again) and the next steer may go.
    public static readonly TimeSpan SteerAnswerWithin = TimeSpan.FromSeconds(30);
    long? steeredAt, steerWake;
    const string OnePrompt = "acp:one-prompt-per-turn";
    static readonly Capabilities Declared = new(new Dictionary<Cap, Capability>
    {
        [Cap.Append] = Capability.Supported, [Cap.NextTurn] = Capability.Supported,
        [Cap.Steer] = new(Support.Unsupported, OnePrompt), [Cap.NextEligibleBoundary] = new(Support.Unsupported, OnePrompt),
        [Cap.CancelTurn] = new(Support.Qualified, "cancel-unknown-only"), [Cap.CancelScope] = new(Support.Qualified, "session"),
        [Cap.EffectTimeFencing] = new(Support.Unsupported, "acp:no-expected-turn"), [Cap.KeyedIdempotence] = new(Support.Unsupported, "acp:no-client-message-id"),
        [Cap.DurableIngestionQuery] = new(Support.Unsupported, "adapter-lifetime-only"), [Cap.StateEvents] = new(Support.Qualified, "acp:prompt-response-turn-end"),
        [Cap.Questions] = new(Support.Qualified, "acp:request-permission-and-elicitation-form"), [Cap.Answer] = new(Support.Qualified, "acp:offered-options-or-form-fields"),
        [Cap.AnswerResolution] = new(Support.Qualified, "acp:tool-call-update-after-response"),
    }, MaxInputBytes);
    // Turn-content session/update variants (prompt-turn#session-updates); command, mode, config, info and usage updates may come outside any turn.
    static readonly HashSet<string> TurnContent = ["user_message_chunk", "agent_message_chunk", "agent_thought_chunk", "tool_call", "tool_call_update", "plan"];
    // The session events a runtime turn is read from: assistant.turn_start opens one (a run has several model turns) and assistant.idle settles it.
    // session.idle and the subagent events are its background work (#8288 row 9); session.schedule_created and a scheduled prompt's
    // user.message feed the schedule ledger (Scheduled); assistant.usage is each model call's usage (Usage).
    static readonly AcpClientMeta Subscribed = new(new(["assistant.turn_start", "assistant.idle", "session.idle", "subagent.started", "subagent.completed",
        "subagent.failed", "session.schedule_created", "user.message", "assistant.usage"], Interactive: false));
    // Only identity, progress and result outlive submission: the payload is dropped once its prompt write was attempted or it was withdrawn.
    sealed class Op(Guid id, string fingerprint, InboxPromptBody prompt)
    {
        public readonly (Guid Id, string Fingerprint) Key = (id, fingerprint);
        public InboxPromptBody? Prompt = prompt;
        // The caller's withdrawal while held; released (never waited on, as its callback takes the gate) once the op leaves the FIFO.
        public CancellationTokenRegistration Withdrawal;
        // #8288 row 2: its first token is one of the session's listed slash commands. It goes only as its own session/prompt once the
        // session is idle, never as steering (a steer always skips it) and never counted as urgent mail a steer could take.
        public bool Command;
        // Marked: the keeper's written mark was taken before a steer, so its prompt fallback is not asked again. Steered: injected into a turn.
        // IdleSettled: its turn was ended by its own idle (SettleAsync), not by the prompt response, so its runtime-ingested receipt is final.
        // SteerConfirmed (#10374): the turn it was steered into ran on to its own end, so it reads steer-settled; else steer-unconfirmed.
        public bool Marked, Steered, IdleSettled, SteerConfirmed;
        public bool Keeper; // the keeper's own prompt (a schedule re-armed), never a receipt's: never steered, marked or withdrawn
        public Func<string>? Late; // a keeper prompt's text, made when it is sent (#9337)
        public readonly TaskCompletionSource<AdapterResult> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (ReceiptState State, bool Reconciling, bool Settled, string? Turn) Now = (Queued, false, false, null);
        // For steering held mail: its class and sender, when it was held, and whether a steer was already tried (never twice).
        public bool Urgent, Person, Tried;
        // The prompt's sender for the transcript: absent for the person, else the agent or another, never shown as the owner's words.
        public UserMessageFrom? From;
        public long HeldAt;
        // Admission order: the cap evicts the oldest settled identity (a Dictionary reuses freed slots, so its order is not admission order).
        public long Admitted;
        // The caller's token: a steer not taken goes back to the FIFO only if it was not cancelled meanwhile, and its withdrawal is re-armed.
        public CancellationToken Cancel;
    }
    // Claimed: its end is being taken, by the prompt response or by its idle (SettleAsync), never both. Idles: its idles and model-turn starts seen.
    // Done: cancelled at its end. Quiet: how long it has gone without runtime activity (any session/update or session event for our session),
    // summed over the silent checks (Checked: when the last one ran). Silent: it has faulted turn-silent, until its next activity. Running: its
    // tool calls not yet completed or failed. Answered: its prompt's answer came malformed, so it ends at its next idle whatever it showed.
    // Ending: its last top-level model event was its assistant.idle, so SettleAsync may end it at any moment. Kept: a real idle read before
    // any turn content (its aborted flag and the generation it was read in), for a malformed answer to settle on unless a model turn followed.
    sealed record Turn(string Id, Op Op, TaskCompletionSource<string?> End)
    {
        public (bool Aborted, int Idles)? Kept;
        public readonly CancellationTokenSource Stall = new(), Done = new();
        public bool Acted, Claimed, Ending, Silent, Answered;
        public int Idles;
        public TimeSpan Quiet;
        public DateTimeOffset Checked;
        public readonly HashSet<string> Running = [];
        public readonly List<Op> Steered = [];
    }
    // An open session/request_permission or elicitation/create: the agent's request id, to answer it, its tool call (for resolution
    // evidence), the turn it was asked in (closed at that turn's end) and what is shown. A form's Question has Fields; a permission's has Options.
    sealed record Asked(JsonElement NativeId, string? ToolCall, string Turn, AcpQuestion Question, JsonElement? Form = null);
    // What the turn's tool calls said of themselves (title, kind), so an id-only permission request still shows what it would allow.
    readonly Dictionary<string, (string? Title, string? Kind, string? Turn)> tools = [];
    // Questions answered or closed in the live turn: a replayed request never reopens one. Scoped to the turn (cleared at its end, so a
    // later turn asking again is a new question a person must answer) and never evicted: past the cap, new requests fail closed.
    readonly Dictionary<Guid, (string Turn, string Native)> retired = [];
    readonly Lock gate = new();
    readonly Dictionary<Guid, Asked> questions = [];
    // Reserved before the response is written, so a retry shares the one attempt and a conflicting fingerprint never claims a question.
    readonly Dictionary<Guid, (string Fingerprint, Task<AdapterResult> Result)> answers = [];
    // Answer operations whose question-resolved evidence was seen, so the keeper's query can settle them answer-resolved (headless ask_user Q2).
    readonly HashSet<Guid> answerResolved = [];
    // Answered questions awaiting the agent's tool_call_update for their tool call: the correlated evidence that it took the answer. Only an
    // update that shows the call progressing counts (the call is blocked on the request until the response reaches the agent; a pending one
    // proves nothing). One seen while the response is still being written is kept, and counts once that write succeeds.
    sealed class Resolving(Guid question, Guid op, string? turn) { public readonly Guid Question = question, Op = op; public readonly string? Turn = turn; public bool Written, Seen; }
    readonly Dictionary<string, Resolving> resolving = [];
    readonly SemaphoreSlim responding = new(1, 1); // orders each answer's claim and write against a cancel's responses and session/cancel
    int holdPrompts; // responses that must reach the agent before any next prompt (a claimed answer's, a cancel's, a finished turn's) are being written
    string? cancelling; // the turn being cancelled: permission requests for it are answered "cancelled", never opened
    readonly Dictionary<Guid, Op> ops = [];
    long admitted; // under gate: the last admission's order
    readonly List<Op> held = [];
    readonly Dictionary<string, string> ended = []; // turn id -> stopReason
    readonly Dictionary<string, AdapterResult> cancels = [];
    readonly List<RuntimeEvent> log = [];
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<Negotiation>? negotiation;
    string? sessionId;
    Turn? current, writing; // writing: its prompt write has started; current: written, awaiting its stopReason
    // #8288 row 1: a turn the runtime started itself (a scheduled prompt, background work), from its assistant.turn_start to its assistant.idle.
    // It holds prompts as our own turn does, and its questions bind to it. Never one while ours is writing or running.
    sealed record RuntimeTurn(string Id, DateTimeOffset Since) { public readonly List<Op> Steered = []; }
    RuntimeTurn? runtime;
    string? pendingPrompt, pendingSource; // a runtime turn's prompt and its sender (#9828)
    long runs;
    // #8288 row 9 (N9): background work the session still runs. `settling`: the main loop went idle (assistant.idle) but the session has not
    // (session.idle defers while background agents or attached shells are in flight, CLI 1.0.129); `agents`: subagents started and not yet
    // ended, by their parent tool call. session.idle clears both, so an end never seen is not waited on. It never holds a prompt.
    // `overflow`: a start was dropped at `capacity`, so an empty set is not proof that no subagent runs; session.idle clears it too.
    bool settling, overflow;
    readonly HashSet<string> agents = [];
    int Background => Math.Max(agents.Count, settling || overflow ? 1 : 0);
    // How much background work is running: nonzero from the loop's idle until the session's, or while a subagent runs. A "background" event
    // says each change.
    public int BackgroundWork { get { lock (gate) { return Background; } } }
    // N6b (#8288 row 6): the form (ask_user) the session has open, as keeper.turn's openQuestion; the lowest id when several are; null when none.
    public Guid? OpenForm { get { lock (gate) { return questions.Values.Where(q => q.Question.Kind == "form").Select(q => (Guid?)q.Question.Id).Min(); } } }
    // #9148: `stirred`: the runtime took a user.message (a schedule firing, or one typed into the runtime) and the session has not been idle
    // since, so a turn may be about to start. `closing`: the keeper agreed to end between turns; no prompt goes or is steered after it.
    bool stirred, closing;
    // #9148 (inbox-contract §6 keeper.end-if-between): decided under the gate that sends prompts. False, with the open turn's id when there is
    // one, while any turn is open or starting: our prompt writing or running, a runtime turn, a response that must reach the agent, a prompt
    // held to go next, a user.message or turn start not yet followed by session.idle, or background work. Also false while turn state is
    // unknown: no session yet (lifecycle events are still held) or the transport lost (a runtime turn's end can no longer be seen). Otherwise
    // true, and from then on (idempotent) no prompt is sent or steered. A turn the runtime starts on its own after this is not refused; the keeper ends the runtime next.
    // #10639: judged (a stuck-turn recovery's), true only while that turn, by id and start, ours or the runtime's, is the one open, and no steer or
    // response is being written into it (one paused before its write would still go after the close; the recovery tries again).
    public bool TryCloseBetweenTurns(out string? open, (string Turn, DateTimeOffset Since)? judged = null)
    {
        lock (gate)
        {
            open = Live;
            if (closing) { return true; }
            if (sessionId is null || lost) { return false; }
            if (judged is { } j) { if (steering || holdPrompts > 0 || (current is { } t ? (t.Id, since) : runtime is { } r ? (r.Id, r.Since) : default((string, DateTimeOffset)?)) != j) { return false; } }
            else if (open is not null || steering || holdPrompts > 0 || held.Count > 0 || stirred || Background > 0) { return false; }
            closing = true;
            return true;
        }
    }
    string? Live => (current ?? writing)?.Id ?? runtime?.Id; // under gate: the turn a question or tool call now belongs to
    bool early, quiesced, lost, retrying; // early: turn content arrived for `writing` before its write completed
    bool? earlyIdle; // under gate: `writing`'s top-level assistant.idle after its early content (its aborted flag), applied once the write completes
    bool? keptIdle; // under gate: `writing`'s top-level assistant.idle with no early content, kept on its turn once the write completes
    bool steering; // under gate: a steer is out (marked, written or awaiting its answer); no other is chosen until it settles
    int failures; // prompt errors since the last turn that ended normally
    object? backoff; // the backoff holding `retrying`, so only it, or a withdraw of its prompt, releases it
    string? fault; // "prompt-failed" or "prompt-stalled" until a turn ends normally
    long cursor, turns;
    // Why this session is not taking its prompts, for the keeper to raise; null when it is.
    public string? Fault { get { lock (gate) { return fault; } } }
    DateTimeOffset since; // when `current`'s prompt was written
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
    // The turn every next prompt waits on (one prompt per turn): its id, when its prompt was written (or the runtime started it), and how many
    // prompts are held behind it. Null between turns. A turn that never ends (an agent looping, a lost response) holds them all, so the keeper
    // watches this (KeeperWatch).
    public (string Turn, DateTimeOffset Since, int Held)? Running { get { lock (gate) { return current is { } t ? (t.Id, since, held.Count)
        : runtime is { } r ? (r.Id, r.Since, held.Count) : null; } } }
    // The same, with how many held prompts are urgent: what the keeper reports to its host (KeeperTurnReport).
    public KeeperTurn? TurnReport { get { lock (gate) { return current is { } t ? new(t.Id, since, held.Count, held.Count(o => o.Urgent && !o.Command), RuntimeEpoch, Fault: t.Silent ? TurnSettle.TurnSilent : null)
        : runtime is { } r ? new(r.Id, r.Since, held.Count, held.Count(o => o.Urgent && !o.Command), RuntimeEpoch) : null; } } }
    // Whether our own turn is past its assistant.idle and may settle at any moment: a steer must not target it (#8143's stale:turn guard).
    internal bool Ending { get { lock (gate) { return current?.Ending == true; } } }
    // #8288 row 2: the session's commands[], the slash command names (no '/') from the agent's latest available_commands_update, each
    // update replacing the last ("commands" event when it changes). Empty until the agent lists any.
    IReadOnlyList<string> commands = [];
    public IReadOnlyList<string> Commands { get { lock (gate) { return commands; } } }
    readonly Dictionary<string, IReadOnlyList<string>> earlyCommands = new(StringComparer.Ordinal);
    IReadOnlyList<string> Listed(JsonElement update) => update.TryGetProperty("availableCommands", out var listed) && listed.ValueKind == JsonValueKind.Array
        ? [.. listed.EnumerateArray().Select(c => Text(c, "name")?.TrimStart('/')).OfType<string>().Where(n => n.Length > 0).Distinct().Take(capacity)] : [];
    void ListCommands(IReadOnlyList<string> now) { if (!now.SequenceEqual(commands)) { commands = now; Emit("commands", null, null); } }
    // #8288 row 10 (N10a): the session's usage (AcpUsage), null until the runtime reports any. No event says a change: updates come with every
    // model call and would crowd the turn events out of the log, so the keeper reads it when it reports. A malformed report is dropped, and
    // the first one logged ("acp:usage-malformed").
    AcpUsage? usage;
    bool usageLogged;
    public AcpUsage? Usage { get { lock (gate) { return usage; } } }
    const string UsageMalformed = "acp:usage-malformed";
    // Whether text's first token is a listed slash command ("/compact now"): such a message is never steered (SteerAsync, Op.Command).
    public bool IsCommand(string text)
    {
        var token = text.AsSpan().TrimStart();
        if (token is not ['/', ..]) { return false; }
        var end = token.IndexOfAny(" \t\r\n");
        var name = (end < 0 ? token[1..] : token[1..end]).ToString();
        lock (gate) { return commands.Contains(name, StringComparer.Ordinal); }
    }
    public Guid RuntimeEpoch { get; } = Guid.NewGuid();
    // #8288 row 1 (N1b): the runtime's schedules as it reports them (created, fired), for the keeper's ledger (KeeperSchedules). The runtime
    // keeps them in memory only, so the ledger is what outlives it. Raised on the reader, outside the gate: a handler must not block.
    public event Action<ScheduleNotice>? Scheduled;
    public bool CanLoadSession { get; private set; }
    // promptCapabilities.image from initialize: whether an attached image may go inline rather than as a link to its staged copy.
    public bool TakesImages { get; private set; }
    // _meta.steering.supported from initialize (Copilot CLI 1.0.128; the pre-standard ACP steering extension): held mail may join a running turn.
    public bool Steers { get; private set; }
    // #9730 N7a: _meta["github.com/copilot"].approveReadOnlyShellCommands as initialize echoed it (CLI 1.0.129): read-only shell commands run
    // without a permission request. Off, or not said, the runtime did not confirm it (an AllowAll launch still passes --allow-all).
    public bool ApprovesReadOnlyShell { get; private set; }
    // The agent's session id from session/new (or the loaded one); null until negotiated, and after a failed load. The keeper reports it to
    // the host (keeper.session) before any prompt.
    public string? SessionId { get { lock (gate) { return sessionId; } } }
    // Why the session to resume was not loaded: "acp:load-unsupported" (the agent declared no loadSession) or the load's error. Negotiation
    // still completes, with no session, so the keeper sends nothing and ends.
    public string? ResumeFailure { get { lock (gate) { return resumeFailure; } } }
    string? resumeFailure;
    // F25 #7807: initialize and session/new (or session/load) must be answered within this, or negotiation fails with a TimeoutException
    // (its owner then ends the runtime, which fails the requests still waiting). Null: no bound, as long as the runtime runs.
    public TimeSpan? NegotiateWithin { get; init; }
    // #8288 row 5: the launch's model, effort, mode and context, applied after session/new or session/load through session/set_config_option.
    // Only what the launch asked for, and only an option the runtime advertises with that value; a refused value is recorded and logged
    // (ConfigRefusals, Log), never retried.
    public AcpLaunchOptions? Options { get; init; }
    // N7b #9730: the launch's Permissions choice (true: allowAll, false: Ask) mirrored onto the session's allow_all option before the other options
    // and before any prompt, as a loaded session may carry it from before and the spawn flag (AcpPermissions) does not reset it. Never widened:
    // a set the runtime refuses, or does not answer, fails the launch, and so does an Ask launch whose advertised allow_all offers no off value.
    // A runtime that does not advertise allow_all keeps the spawn flag alone (an Ask spawn has none), logged. Null: left as the runtime has it.
    public bool? AllowAll { get; init; }
    // Where negotiation facts worth a line go (the keeper's log): option refusals, and acp:-prefixed facts; null: none.
    public Action<string>? Log { get; init; }
    // Each set must be answered within this, or it is refused as a timeout and the next option is sent; the launch is not failed for it.
    public const int ConfigureSeconds = 15;
    public TimeSpan ConfigureWithin { get; init; } = TimeSpan.FromSeconds(ConfigureSeconds);
    // The runtime's latest configOptions: from session/new or session/load, each set's answer, and each config_option_update. Null until advertised.
    public JsonElement? Config { get { lock (gate) { return config; } } }
    public IReadOnlyList<string> ConfigRefusals { get { lock (gate) { return [.. refusals]; } } }
    JsonElement? config;
    string? configuring; // the session being configured, before sessionId is set
    // A config_option_update read after session/new or session/load answered but before its continuation set configuring: it is newer than
    // the answer, so it is applied over it once the answer's id is known. One read before the answer (a load's replay) is superseded by it.
    (string Of, JsonElement Options)? pendingConfig;
    // #8308 P2: config_option_updates applied while configuring, and how many had been when the reader read the last answer. A set's answer is
    // applied only if none came after it (one request is in flight at a time while configuring), so a newer update is never overwritten.
    long updates, updatesAtAnswer;
    // #8308 review: the session's own turn events, permission requests, forms and updates, read after its session/new or session/load answered
    // but before sessionId is set, are held and replayed in order under the lock that sets it, so none is dropped or left unanswered and
    // nothing is dispatched until configuration is done. As for pendingConfig: what was read before an answer (a load's replay) is dropped
    // when the reader reads the answer (OnAnswered), and only the configured session's are kept once its id is known. Bounded by capacity:
    // past it they are handled as for another session, a permission request failing closed. A held request not replayed is closed, never left.
    // A turn event (a lifecycle event) is never what gives way: past the cap it takes the place of the oldest held content update, and is kept
    // even when there is none, so a turn started while configuring still ends and never leaves later prompts waiting.
    List<(string Of, Action Handle, Action? Drop, bool Lifecycle)>? whileConfiguring;
    bool abandoned;
    void Abandon() { lock (gate) { abandoned = true; Replay(keep: false); } }
    bool Held(string? of, Action handle, Action? drop = null, bool lifecycle = false)
    {
        if (sessionId is not null || of is null || configuring is not null && of != configuring || lost || abandoned) { return false; }
        whileConfiguring ??= [];
        if (whileConfiguring.Count >= capacity)
        {
            // Past the cap a request is closed there and then (fails closed), never left to fall through unanswered while sessionId is unset.
            if (!lifecycle) { drop?.Invoke(); return true; }
            var content = whileConfiguring.FindIndex(h => h.Drop is null && !h.Lifecycle);
            if (content >= 0) { whileConfiguring.RemoveAt(content); }
        }
        whileConfiguring.Add((of, handle, drop, lifecycle));
        return true;
    }
    // Under gate: just after sessionId is set (the gate is reentrant, so each handler takes it again in place), or with keep false when
    // what was held is superseded (an answer read) or the session never came up.
    void Replay(bool keep = true)
    {
        var waiting = whileConfiguring;
        whileConfiguring = null;
        foreach (var (of, handle, drop, _) in waiting ?? []) { if (keep && of == sessionId) { handle(); } else { drop?.Invoke(); } }
    }
    readonly List<string> refusals = [];
    // #8288 row 16: the session's turns kept for session.history (written per completed turn; a load's replay replaces them).
    public KeeperTranscript? Transcript { get; init; }
    // While a load's replay is read: from session/load until the reader reads its answer (or the load fails).
    bool loading;
    public async Task<Negotiation> NegotiateAsync(CancellationToken ct)
    {
        lock (gate) { negotiation ??= Bounded(NegotiateOnceAsync()); }
        var n = await negotiation.WaitAsync(ct);
        lock (gate) { return n with { Snapshot = new(current?.Id ?? runtime?.Id, new HashSet<Guid>(questions.Keys)) }; }
    }
    // What an open question shows a person: the tool call's title and kind, and the options the agent offered. Null once resolved.
    public AcpQuestion? Question(Guid questionId) { lock (gate) { return questions.GetValueOrDefault(questionId)?.Question; } }
    async Task<Negotiation> Bounded(Task<Negotiation> work)
    {
        // A negotiation that fails or times out never sets sessionId: whatever was held for it is closed, and nothing more is held.
        try { return await Within(work); }
        catch { Abandon(); throw; }
    }
    async Task<Negotiation> Within(Task<Negotiation> work)
    {
        if (NegotiateWithin is not { } within) { return await work; }
        try { return await work.WaitAsync(within); }
        catch (TimeoutException)
        {
            // The abandoned negotiation fails once the transport closes; observed here, never left unobserved.
            _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new TimeoutException($"acp:negotiation-timeout: the agent did not answer within {within.TotalSeconds:0} s");
        }
    }
    // https://agentclientprotocol.com/protocol/v1/initialization (version 1) then /session-setup (session/new; cwd is required).
    async Task<Negotiation> NegotiateOnceAsync()
    {
        acp.Notified += OnNotified; acp.Closed += OnClosed; acp.Requested += OnRequested; acp.Answered += OnAnswered;
        _ = acp.RunAsync();
        var init = await acp.RequestAsync("initialize", new(1, new(new(false, false), false, forms ? new(new()) : null, Subscribed), new("agent-bridge", "1")), AcpJson.Default.AcpInitialize, default);
        if (init.GetProperty("protocolVersion").GetInt32() != 1) { throw new NotSupportedException("acp:protocol-version"); }
        CanLoadSession = init.TryGetProperty("agentCapabilities", out var caps) && caps.TryGetProperty("loadSession", out var load) && load.ValueKind == JsonValueKind.True;
        TakesImages = caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("promptCapabilities", out var prompts) && prompts.ValueKind == JsonValueKind.Object
            && prompts.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.True;
        Steers = init.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("steering", out var steer)
            && steer.ValueKind == JsonValueKind.Object && steer.TryGetProperty("supported", out var on) && on.ValueKind == JsonValueKind.True;
        var readOnly = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("github.com/copilot", out var copilot) && copilot.ValueKind == JsonValueKind.Object
            && copilot.TryGetProperty("approveReadOnlyShellCommands", out var echo) ? echo.ValueKind : JsonValueKind.Undefined;
        ApprovesReadOnlyShell = readOnly == JsonValueKind.True;
        if (!ApprovesReadOnlyShell)
        {
            Log?.Invoke($"acp: the runtime did not confirm the read-only shell opt-in (approveReadOnlyShellCommands: {(readOnly == JsonValueKind.False ? "false" : "absent")})");
        }
        if (resume is not null)
        {
            // The load replays the session's history as session/update before it answers; sessionId is set only after, so none of it is
            // read as a turn's content.
            string? failure = !CanLoadSession ? "acp:load-unsupported" : null;
            if (failure is null)
            {
                lock (gate) { loading = true; Transcript?.BeginReplay(); }
                JsonElement loaded = default;
                try { loaded = await acp.RequestAsync("session/load", new(resume, cwd, []), AcpJson.Default.AcpLoadSession, default); }
                catch (Exception e) when (e is not OutOfMemoryException) { failure = $"acp:load-failed: {e.GetType().Name}: {e.Message}"; }
                if (failure is null && await ConfigureAsync(resume, loaded) is { } refused)
                {
                    lock (gate) { modeRefusal = refused; loading = false; Transcript?.AbortReplay(); }
                    Transcript?.Flush();
                    return Unnamed();
                }
            }
            // A failed load leaves no session, so the runtime is never reported up, and no commands the replay listed are kept.
            lock (gate)
            {
                if (failure is null) { Permitted(); sessionId = resume; Transcript?.CommitReplay(resume); Emit("negotiated", null, null); Replay(); }
                else { resumeFailure = failure; commands = []; abandoned = true; Replay(keep: false); loading = false; Transcript?.AbortReplay(); }
            }
            Transcript?.Flush();
            return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
        }
        var session = await acp.RequestAsync("session/new", new(cwd, []), AcpJson.Default.AcpNewSession, default);
        var id = session.GetProperty("sessionId").GetString()!;
        if (await ConfigureAsync(id, session) is { } modeRefused) { lock (gate) { modeRefusal = modeRefused; } return Unnamed(); }
        lock (gate) { Permitted(); sessionId = id; Emit("negotiated", null, null); Replay(); }
        return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
    }
    // #9322: the session is never named, as for a failed load, so the keeper sends nothing and ends.
    Negotiation Unnamed()
    {
        lock (gate) { commands = []; abandoned = true; Replay(keep: false); }
        return new(Declared, RuntimeEpoch, new(null, new HashSet<Guid>()));
    }
    // #9322: the mode the launch asked for, refused or not offered. A launch never runs on in another mode (plan refused could edit files):
    // negotiation completes with no session, and the keeper ends before the first prompt.
    public string? ModeRefusal { get { lock (gate) { return modeRefusal; } } }
    string? modeRefusal;
    // Returns the mode's refusal, if the mode asked for was not applied; the options after it are then not sent.
    async Task<string?> ConfigureAsync(string id, JsonElement result)
    {
        lock (gate)
        {
            configuring = id;
            if (earlyCommands.TryGetValue(id, out var listedEarly)) { ListCommands(listedEarly); }
            earlyCommands.Clear();
            Advertised(result);
            if (pendingConfig is { } e && e.Of == id) { config = e.Options; }
            permissionAdvertised |= pendingAdvertised.Contains(id);
            pendingAdvertised.Clear();
            pendingConfig = null;
        }
        await PermitAsync(id);
        if (Options is not { } o) { return null; }
        // The model first: what a model offers (its efforts, its context tiers) is read again after it changes.
        foreach (var (configId, wanted) in new[] { ("model", o.Model), ("reasoning_effort", o.Effort), ("mode", o.Mode), ("contextTier", o.Context) })
        {
            if (wanted is null) { continue; }
            var (value, current) = Offered(configId, wanted);
            if (current) { continue; }
            string? reason = null;
            if (value is null) { reason = "acp:config-not-offered"; }
            else
            {
                using var bound = new CancellationTokenSource(ConfigureWithin, clock);
                try
                {
                    var answer = await acp.RequestAsync("session/set_config_option", new(id, configId, value), AcpJson.Default.AcpSetConfigOption, bound.Token);
                    lock (gate) { if (updates == updatesAtAnswer) { Advertised(answer); } else { Superseded(answer); } }
                }
                // The runtime's error text may echo anything, and this goes to host.log: a fixed label and its code only, as AcpTrace logs shapes.
                catch (AcpException e) { reason = $"acp:config-refused: code {e.Code}"; }
                catch (OperationCanceledException) when (bound.IsCancellationRequested)
                { reason = $"acp:config-timeout: no answer within {ConfigureWithin.TotalSeconds:0.###} s"; }
            }
            if (reason is null) { continue; }
            var refusal = Refused(configId, wanted, reason);
            if (configId == "mode") { return refusal; }
        }
        return null;
    }
    void Advertised(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("configOptions", out var o) && o.ValueKind == JsonValueKind.Array) { lock (gate) { config = o.Clone(); Seen(o); } }
    }
    public const string AllowAllOption = "allow_all";
    static readonly string[] AllowAllOn = ["true", "on", "enabled"], AllowAllOff = ["false", "off", "disabled"];
    // N7b: an exception here fails negotiation (Bounded), so no session is reported and nothing is prompted.
    async Task PermitAsync(string id)
    {
        if (AllowAll is not { } allow) { return; }
        var wanted = allow ? "on" : "off";
        var (found, current, value) = Permission(allow);
        lock (gate) { permissionAdvertised |= found; }
        if (!found)
        {
            // The spawn alone decides (AcpPermissions): an Ask spawn carries no allow flag, and one that would is refused before it starts.
            Refused(AllowAllOption, wanted, "acp:config-not-offered");
            return;
        }
        if (current == allow) { return; }
        if (value is null)
        {
            Refused(AllowAllOption, wanted, "acp:config-not-offered");
            // Ask is never left on, or at a value this cannot read as off; allowAll without an on value keeps the spawn flag.
            if (!allow) { throw new InvalidOperationException("acp:permissions-unmatched: allow_all offers no off value"); }
            return;
        }
        using var bound = new CancellationTokenSource(ConfigureWithin, clock);
        try
        {
            var answer = await acp.RequestAsync("session/set_config_option", new(id, AllowAllOption, value), AcpJson.Default.AcpSetConfigOption, bound.Token);
            lock (gate) { if (updates == updatesAtAnswer) { Advertised(answer); } else { Superseded(answer); } }
        }
        catch (AcpException e)
        {
            Refused(AllowAllOption, wanted, $"acp:config-refused: code {e.Code}");
            throw new InvalidOperationException($"acp:permissions-refused: code {e.Code}");
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            Refused(AllowAllOption, wanted, $"acp:config-timeout: no answer within {ConfigureWithin.TotalSeconds:0.###} s");
            throw new TimeoutException($"acp:permissions-timeout: no answer within {ConfigureWithin.TotalSeconds:0.###} s");
        }
    }
    // #9783 CCR: latched by every configOptions taken for the session being configured (an answer, an update, or one held as pending for it),
    // so allow_all advertised and then withdrawn still counts as advertised: nothing then says it is off.
    bool permissionAdvertised;
    readonly HashSet<string> pendingAdvertised = new(StringComparer.Ordinal);
    // An answer an update overtook is not the config, but what it advertised was still advertised.
    void Superseded(JsonElement result) { if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("configOptions", out var o)) { Seen(o); } }
    void Seen(JsonElement options) { if (Offers(options)) { permissionAdvertised = true; } }
    static bool Offers(JsonElement options) => options.ValueKind == JsonValueKind.Array && options.EnumerateArray().Any(o => Text(o, "id") == AllowAllOption);
    // #9783 P1: under gate, just before the session is named. A later set's answer or a config_option_update after the last answer can put
    // allow_all back on, or advertise it on where it was absent, so an Ask launch is named only if the latest advertised allow_all reads off:
    // on or unreadable fails it, and so does one since withdrawn after it was advertised. Absent throughout keeps the spawn flag (PermitAsync).
    void Permitted()
    {
        if (AllowAll != false) { return; }
        var (found, current, _) = Permission(false);
        if (found ? current != false : permissionAdvertised) { throw new InvalidOperationException("acp:permissions-reverted: allow_all is not off when the session is named"); }
    }
    // Whether allow_all is advertised, what it is now (null: unreadable), and the advertised value that reads as the launch's choice.
    (bool Found, bool? Current, string? Value) Permission(bool allow)
    {
        lock (gate)
        {
            if (config is not { } all) { return (false, null, null); }
            foreach (var option in all.EnumerateArray())
            {
                if (Text(option, "id") != AllowAllOption) { continue; }
                bool? current = option.TryGetProperty("currentValue", out var c) ? c.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => Reads(c.GetString()),
                    _ => null,
                } : null;
                string? value = null;
                if (option.TryGetProperty("options", out var values) && values.ValueKind == JsonValueKind.Array)
                {
                    value = Values(values).Select(v => Text(v, "value")).FirstOrDefault(v => Reads(v) == allow);
                }
                return (true, current, value);
            }
            return (false, null, null);
        }
    }
    static bool? Reads(string? value) => value is null ? null
        : AllowAllOn.Contains(value, StringComparer.OrdinalIgnoreCase) ? true : AllowAllOff.Contains(value, StringComparer.OrdinalIgnoreCase) ? false : null;
    string Refused(string configId, string wanted, string reason)
    {
        var refusal = $"{configId}={wanted}: {reason}";
        lock (gate) { refusals.Add(refusal); }
        Log?.Invoke(refusal);
        return refusal;
    }
    // The advertised value for what the launch asked (a mode also by its name, the URL's fragment), and whether it is already current.
    (string? Value, bool Current) Offered(string configId, string wanted)
    {
        lock (gate)
        {
            if (config is not { } all) { return (null, false); }
            foreach (var option in all.EnumerateArray())
            {
                if (Text(option, "id") != configId || !option.TryGetProperty("options", out var values) || values.ValueKind != JsonValueKind.Array) { continue; }
                foreach (var v in Values(values))
                {
                    if (Text(v, "value") is { } value && (value == wanted || configId == "mode" && value.EndsWith("#" + wanted, StringComparison.Ordinal)))
                    {
                        return (value, Text(option, "currentValue") == value);
                    }
                }
            }
            return (null, false);
        }
    }
    // Select values, flat or in groups ({group, name, options}).
    static IEnumerable<JsonElement> Values(JsonElement values)
    {
        foreach (var v in values.EnumerateArray())
        {
            if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("options", out var g) && g.ValueKind == JsonValueKind.Array) { foreach (var x in g.EnumerateArray()) { yield return x; } }
            else { yield return v; }
        }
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
        var command = IsCommand(body.Text);
        Op op;
        lock (gate)
        {
            if (ops.TryGetValue(f.OperationId, out var old)) { return old.Key.Fingerprint == envelope.Fingerprint ? old.Admission.Task : Done(Outcome.Refused, "identity-conflict", IdentityConflict); }
            if (lost || sessionId is null) { return Done(Outcome.Refused, lost ? "acp:transport-closed" : "acp:not-negotiated"); }
            // At the cap the oldest settled identity makes room (one that just settled may not be reconciled yet); unsettled work is never
            // evicted, so new work is refused without effect instead.
            if (ops.Count >= capacity && ops.Values.Where(o => o.Now.Settled).MinBy(o => o.Admitted) is { } settled) { ops.Remove(settled.Key.Id); }
            if (ops.Count >= capacity) { return Done(Outcome.Refused, "backpressure:adapter-capacity"); }
            // A person's (the owner's) mail is never limited (steering contract V2-5) and does not use up an agent's minute.
            ops[f.OperationId] = op = new(f.OperationId, envelope.Fingerprint, body)
            { Urgent = f.Class == MessageClass.Urgent, Person = envelope.Origin.Kind == OriginKind.Person,
              From = envelope.Origin.Kind switch { OriginKind.Person => null, OriginKind.Agent => UserMessageFrom.Agent, _ => UserMessageFrom.Other }, HeldAt = clock.GetTimestamp(), Admitted = ++admitted, Cancel = ct, Command = command };
            if (op.Urgent && Steerable(op) && CanSteer(out var running) && Due(op) <= TimeSpan.Zero)
            {
                Steer(op, running);
                return op.Admission.Task;
            }
            Hold(op);
            ArmSteer();
        }
        Withdrawable(op);
        _ = PumpAsync();
        return op.Admission.Task;
    }
    // #8288 row 1 (N1c): the keeper's own prompt, a schedule re-armed after a load (KeeperSchedules.RearmAsync). It is queued ahead of any held
    // mail, behind earlier keeper prompts, and is no receipt's: nothing queries or withdraws it. Null once queued, or why it was not.
    public string? Arm(string text) => Arm(() => text);
    public string? Arm(Func<string> text)
    {
        lock (gate)
        {
            if (lost || sessionId is null) { return lost ? "acp:transport-closed" : "acp:not-negotiated"; }
            if (held.Count(o => o.Keeper) >= capacity) { return "backpressure:adapter-capacity"; }
            // After the last keeper prompt, so ahead of all held mail, including a prompt waiting to go again after an error answer (#8305).
            held.Insert(held.FindLastIndex(o => o.Keeper) + 1, new(Guid.NewGuid(), "keeper-arm", new InboxPromptBody("", [])) { Keeper = true, Late = text });
        }
        _ = PumpAsync();
        return null;
    }
    // Outside gate (a callback already due runs at once and takes it): the caller's cancel withdraws the op while it is held.
    void Withdrawable(Op op)
    {
        if (!op.Cancel.CanBeCanceled) { return; }
        var withdrawal = op.Cancel.Register(() => Withdraw(op, "withdrawn-before-prompt"));
        lock (gate) { if (held.Contains(op)) { op.Withdrawal = withdrawal; } else { withdrawal.Unregister(); } }
    }
    // Under gate: how long a held op still waits before it may be steered into a running turn. Urgent mail goes at once and normal mail once
    // held HoldBound; an agent's steer also waits out the minute since the last one (a person's is never limited).
    TimeSpan Due(Op op)
    {
        var wait = op.Urgent ? TimeSpan.Zero : HoldBound - clock.GetElapsedTime(op.HeldAt);
        if (!op.Person && steeredAt is { } at && SteerEvery - clock.GetElapsedTime(at) is var limit && limit > wait) { wait = limit; }
        return wait;
    }
    // Under gate. Never a prompt waiting to go again after an error, nor one whose steer was already tried (an unknown steer is never retried),
    // nor a slash command: steering skips CLI command handling, so it waits to go as a prompt when idle (inbox-contract §11 row 2).
    static bool Steerable(Op op) => op.Prompt is not null && !op.Keeper && op.Now.Turn is null && !op.Tried && !op.Prompt.Text.TrimStart().StartsWith('/');
    // Under gate: the running turn to steer into, ours or one the runtime started (its idle settles what was steered). Never while quiesced, as
    // no prompt goes then either, and never into a turn already lost (no definitive end: it stays current, so dispatch stays blocked): nothing
    // would ever settle the steer. Nor while a keeper prompt is held or running: mail steered then would get ahead of the re-arm or land in it.
    bool CanSteer(out (string Id, List<Op> Steered) running)
    {
        running = current is { } t ? (t.Id, t.Steered) : runtime is { } r ? (r.Id, r.Steered) : default;
        if (!Steers || lost || quiesced || closing || steering || running.Id is null || cancelling == running.Id) { return false; }
        if (current?.Op.Keeper == true || held.Any(o => o.Keeper)) { return false; }
        return current is null || !current.Op.Now.Reconciling;
    }
    void Steer(Op op, (string Id, List<Op> Steered) running)
    {
        op.Tried = true;
        steering = true;
        if (!op.Person) { steeredAt = clock.GetTimestamp(); }
        _ = SteerOne(op, running);
    }
    // One steer is out at a time, so steers are written in the order chosen (urgent first); the next is chosen once this one is answered.
    async Task SteerOne(Op op, (string Id, List<Op> Steered) running)
    {
        try { await SteerUrgent(op, running); }
        finally { lock (gate) { steering = false; ArmSteer(); } _ = PumpAsync(); }
    }
    // Under gate: urgent mail waits ahead of normal mail, behind other urgent mail and any prompt going again after an error; mail back from a
    // steer that did not go in keeps its place among its own class by when it was held.
    void Hold(Op op) => held.Insert(held.FindIndex(o => o.Urgent == op.Urgent && o.Now.Turn is null && o.HeldAt > op.HeldAt) is var i and >= 0 ? i
        : op.Urgent ? held.FindLastIndex(o => o.Urgent || o.Keeper || o.Now.Turn is not null) + 1 : held.Count, op);
    // Under gate: wakes when the soonest held op is due, so held mail never waits on a turn held open by background agents.
    void ArmSteer()
    {
        if (!CanSteer(out _) || !held.Any(Steerable)) { return; }
        var wait = held.Where(Steerable).Min(Due);
        if (wait < TimeSpan.Zero) { wait = TimeSpan.Zero; }
        var at = clock.GetTimestamp() + (long)(wait.TotalSeconds * clock.TimestampFrequency);
        if (steerWake is { } armed && armed <= at) { return; }
        steerWake = at;
        _ = SteerLater(wait, at);
    }
    async Task SteerLater(TimeSpan wait, long at)
    {
        await (wait > TimeSpan.Zero ? after(wait, CancellationToken.None) : Task.Run(() => { }));
        lock (gate)
        {
            if (steerWake != at) { return; }
            steerWake = null;
            if (CanSteer(out var running) && held.Where(o => Steerable(o) && Due(o) <= TimeSpan.Zero).OrderBy(o => o.Urgent ? 0 : 1).FirstOrDefault() is { } due)
            {
                held.Remove(due);
                due.Withdrawal.Unregister();
                Steer(due, running);
            }
            ArmSteer();
        }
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
    // #8288 row 2: a listed slash command is never steered into a running turn; it waits (SendAsync) and goes as the next turn's prompt.
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) =>
        envelope.Fields.ContentType != InboxPrompt.ContentType && IsCommand(Encoding.UTF8.GetString(envelope.Fields.Payload.Span))
            ? Done(Outcome.Unsupported, "acp:command-next-turn") : Done(Outcome.Unsupported, Capabilities.Unsupported(Cap.Steer));
    // Urgent mail during a running turn: _session/steering adds it to that turn without cancelling it (a background agent keeps running, a
    // foreground tool is moved to the background). "injected" is provider admission on that turn. The CLI never echoes steered text, so no turn
    // content is correlated to it: it stays provider-admitted, never claimed ingested or processed (§ Copilot steer), and reads steer-settled
    // once that turn ends. Only "promptRequired" (the turn already ended) or a JSON-RPC error sends it the usual way, as the next prompt; a failed
    // write, an unreadable answer or any other outcome leaves it reconciling, never sent again. Like a prompt it is written only after the keeper's
    // mark. Urgent grants priority, not an abort: nothing is cancelled.
    async Task SteerUrgent(Op op, (string Id, List<Op> Steered) turn)
    {
        await Task.Yield(); // the caller holds the gate; the mark is a store write
        if (BeforeWrite?.Invoke(op.Key.Id) == false)
        {
            lock (gate) { op.Prompt = null; ops.Remove(op.Key.Id); }
            op.Admission.TrySetResult(new(Outcome.Refused, Reason: "acp:unmarked-before-write", ProvenNoEffect: true));
            return;
        }
        op.Marked = true;
        var (body, session) = (op.Prompt!, sessionId!);
        string? outcome = null;
        long started;
        // A turn that ended (or was succeeded by the runtime) during the mark is never steered; a runtime turn started after this check
        // leaves an injected steer unknown, as the turn it went into is unproven.
        lock (gate) { started = (current?.Id ?? runtime?.Id) == turn.Id ? runs : -1; }
        using var bound = new CancellationTokenSource();
        if (started < 0) { outcome = "promptRequired"; }
        else try
        {
            var asked = acp.RequestAsync("_session/steering", new AcpSteering(session, Content(body, TakesImages), new(new("promptRequired"))),
                AcpJson.Default.AcpSteering, default);
            if (await Task.WhenAny(asked, after(SteerAnswerWithin, bound.Token)) != asked)
            {
                // Its late answer is never read: the steer stays reconciling and the guard (released by SteerOne) is not held for it.
                _ = asked.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                Unknown("unanswered");
                return;
            }
            bound.Cancel();
            outcome = Text(await asked, "outcome");
        }
        catch (AcpException e) when (e.Message != AcpClient.MalformedResponse) { outcome = "promptRequired"; }
        catch (Exception e) when (e is not OutOfMemoryException) { Unknown(e.GetType().Name); return; }
        if (outcome is not ("injected" or "promptRequired")) { Unknown("answer"); return; }
        if (outcome == "injected" && Volatile.Read(ref runs) != started) { Unknown("successor"); return; }
        string? refused = null; var closed = false;
        lock (gate)
        {
            if (outcome != "injected")
            {
                // Mail cancelled while its steer was answered is withdrawn, never sent as a prompt (its withdrawal was off while it was out of the FIFO).
                refused = lost ? "acp:transport-closed" : op.Cancel.IsCancellationRequested ? "withdrawn-before-prompt" : null;
                if (refused is not null) { op.Prompt = null; ops.Remove(op.Key.Id); }
                else { Hold(op); }
            }
            else if (lost) { closed = true; } // closed before this answer was taken: the turn's end can no longer be seen, so never settled
            else
            {
                // A turn that ended while this was answered settles it now; a running one settles it at its end.
                var over = (current?.Id ?? runtime?.Id) != turn.Id;
                (op.Prompt, op.Now, op.Cancel, op.Steered) = (null, (ProviderAdmitted, false, over, turn.Id), default, true);
                if (!over) { turn.Steered.Add(op); }
                Transcript?.Steered(session, body.Text, op.From);
                Emit("steered", null, ProviderAdmitted, op: op.Key.Id, turnId: turn.Id);
            }
        }
        if (closed) { Unknown("transport-closed"); return; }
        Transcript?.Flush();
        if (outcome != "injected")
        {
            if (refused is not null) { op.Admission.TrySetResult(new(Outcome.Refused, Reason: refused, ProvenNoEffect: true)); }
            else { Withdrawable(op); _ = PumpAsync(); }
            return;
        }
        op.Admission.TrySetResult(new(Outcome.Admitted, turn.Id, State: ProviderAdmitted));

        void Unknown(string why)
        {
            lock (gate) { (op.Prompt, op.Now) = (null, (ProviderAdmitted, true, false, turn.Id)); }
            op.Admission.TrySetResult(new(Outcome.Unknown, turn.Id, "outcome-unknown:steer-" + why));
        }
    }
    // An answer selects one option the agent offered for that open question (the payload is its optionId), or for a form gives its fields
    // (the payload is a JSON object of the form's own field names to values, sent as the elicitation's content). Writing it is provider admission
    // only: JSON-RPC carries no acknowledgement. Resolution is the agent's later, progressing tool_call_update for that question's tool call,
    // reported as a question-resolved event (§3 answer-resolved needs correlated runtime evidence). A question no longer open is stale with no
    // effect. The operation, its capacity and its question are reserved together, so a retry shares the one attempt, another fingerprint
    // conflicts, and nothing is claimed that cannot be kept. Claim and write hold `responding`, so a cancel can never overtake a claimed answer.
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct)
    {
        var (op, choice) = (envelope.Fields.OperationId, Encoding.UTF8.GetString(envelope.Fields.Payload.Span));
        JsonElement? content = null;
        string? selected = null;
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
                        : asked.Turn != Live ? Done(Outcome.Stale, "stale:turn", RejectedStale)
                        : asked.Form is { } form ? (content = FormContent(choice, form)) is null ? Done(Outcome.Refused, "answer:not-the-forms-fields") : null
                        : (selected = Offered(choice, asked.Question.Options)) is null ? Done(Outcome.Refused, "answer:not-an-offered-option")
                        : answers.Count >= capacity && !answers.Any(a => a.Value.Result.IsCompleted) ? Done(Outcome.Refused, "backpressure:adapter-capacity")
                        : null);
                    if (early is null)
                    {
                        if (answers.Count >= capacity) { var evicted = answers.First(a => a.Value.Result.IsCompleted).Key; answers.Remove(evicted); answerResolved.Remove(evicted); }
                        questions.Remove(questionId); // claimed: no second answer or cancel can respond to the same request
                        holdPrompts++; // and no next prompt (which may reuse its native id) is written before its response
                        Retire(asked);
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
                    await (content is { } given ? acp.RespondAsync(asked.NativeId, new AcpElicitationResult("accept", given), AcpJson.Default.AcpElicitationResult, CancellationToken.None)
                        : acp.RespondAsync(asked.NativeId, new AcpPermissionResult(new("selected", selected)), AcpJson.Default.AcpPermissionResult, CancellationToken.None));
                    result = new(Outcome.Answered, content is null ? selected : "accept", State: ProviderAdmitted);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { result = new(Outcome.Unknown, content is null ? selected : choice, "outcome-unknown:" + e.GetType().Name); }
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
            if (writing is not null || current is not null || runtime is not null || steering || holdPrompts > 0 || quiesced || closing || lost || retrying || held.Count == 0) { return; }
            // A prompt going again after an error answer keeps its turn id: its admission, receipt and any cancel all name that one.
            (writing, early, earlyIdle, keptIdle) = (turn = new(held[0].Now.Turn ?? $"acp-turn-{++turns}", held[0], new(TaskCreationOptions.RunContinuationsAsynchronously)), false, null, null);
            held[0].Withdrawal.Unregister(); held[0].Cancel = default;
            held.RemoveAt(0);
            (turn.Op.Now.Turn, body, session, turn.Op.Prompt) = (turn.Id, turn.Op.Late is { } late ? new(late(), []) : turn.Op.Prompt!, sessionId!, null);
            Transcript?.Begin(TurnKind.User, body.Text, turn.Op.From);
            var old = $"acp-turn-{turns - capacity}"; // bounded per-turn history
            ended.Remove(old); cancels.Remove(old);
        }
        // #8397: the keeper commits this prompt's written mark here, before its first byte. Without the mark nothing is written and the prompt
        // is refused as never sent. One going again after an error answer was marked at its first write.
        if (!turn.Op.Admission.Task.IsCompleted && !turn.Op.Marked && !turn.Op.Keeper && BeforeWrite?.Invoke(turn.Op.Key.Id) == false)
        {
            // A refused prompt is never kept (#9600 review): its turn was begun as it was taken, so it is dropped here.
            lock (gate) { writing = null; ops.Remove(turn.Op.Key.Id); Transcript?.Abandon(session); }
            Transcript?.Flush();
            turn.Op.Admission.TrySetResult(new(Outcome.Refused, Reason: "acp:unmarked-before-write", ProvenNoEffect: true));
            _ = Task.Run(PumpAsync);
            return;
        }
        Task<JsonElement> response;
        // Built outside the gate (it may read images); `writing` holds dispatch meanwhile.
        try { response = await acp.SendRequestAsync("session/prompt", new AcpPrompt(session, Content(body, TakesImages)), AcpJson.Default.AcpPrompt, default); }
        // A partial write may have reached the agent: the op reconciles, `writing` stays set so dispatch stays blocked, and early content is discarded.
        catch (Exception e) when (e is not OutOfMemoryException) { Lose(turn); turn.Op.Admission.TrySetResult(new(Outcome.Unknown, turn.Id, "outcome-unknown:" + e.GetType().Name)); return; }
        // Turn content counts only from the start of this prompt's write, and only once the write succeeded.
        lock (gate)
        {
            (current, writing, turn.Op.Now.State, since) = (turn, null, early ? RuntimeIngested : ProviderAdmitted, Clock());
            turn.Checked = since;
            Emit("turn-start", turn, ProviderAdmitted); if (early) { Emit("ingested", turn, RuntimeIngested); Recovered(); }
            ArmSteer();
            // Its idle read while the write was completing (#8442): the turn settles as it would have had the idle come after.
            if (earlyIdle is { } idled) { earlyIdle = null; Idled(turn, idled); }
            else if (keptIdle is { } kept) { (keptIdle, turn.Kept) = (null, (kept, turn.Idles)); }
        }
        turn.Op.Admission.TrySetResult(new(Outcome.Admitted, turn.Id, State: ProviderAdmitted));
        _ = Watch(turn);
        _ = SilentAsync(turn);
        string stop;
        // A response to a turn its idle already settled (the CLI answers it once the background work is done, or "cancelled" when the next
        // prompt goes) is ignored.
        try { stop = (await response).GetProperty("stopReason").GetString() ?? throw new KeyNotFoundException(); }
        catch (AcpException e) when (e.Message != AcpClient.MalformedResponse) { if (Claim(turn)) { await Failed(turn, body, e.Code); } return; }
        // No definitive turn end: the op reconciles and `current` stays set, so one-prompt-per-turn keeps dispatch blocked until exit or close.
        catch (IOException) { if (Claim(turn)) { Lose(turn); turn.End.TrySetResult(null); } return; }
        // A malformed answer (#8353) proves nothing: the op reconciles, and `current` stays set. No idle is made up for it (Q19 on #8461):
        // the turn settles only at the runtime's own idle, which then counts whatever the turn showed; until then its questions stay open
        // and held work stays held.
        catch (Exception e) when (e is AcpException or KeyNotFoundException or InvalidOperationException)
        {
            lock (gate)
            {
                if (turn.Claimed) { return; }
                Lose(turn);
                turn.Answered = true;
                // A real idle read before this answer was handled is the turn's idle, unless a later model turn started (HWVaw on #8461).
                if (turn.Kept is (var aborted, var at) && at == turn.Idles) { Idled(turn, aborted); }
            }
            return;
        }
        if (Take(turn, stop) is not { } orphaned) { return; }
        await Finish(turn, stop, orphaned);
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
        lock (gate) { orphaned = TearDown(turn, stop); }
        await Finish(turn, stop, orphaned);
    }
    // Under gate: in the same hold as the claim of its end, so no model turn's start is read as this turn's once it is taken (Q25 #9644).
    Asked[] TearDown(Turn turn, string? stop)
    {
        Asked[] orphaned;
        {
            // The prompt response is correlated turn evidence; "cancelled" (and an idle that settled the turn without it) ends the turn without
            // proving the input was processed, and an error proves nothing beyond what was seen.
            if (stop is "error") { turn.Op.Now.Settled = true; }
            // A malformed answer's turn settled before any turn content keeps its state: nothing proves the runtime took the input.
            else if (turn.Op.IdleSettled && turn.Op.Now.State < RuntimeIngested) { turn.Op.Now.Settled = true; }
            else if (stop is not null) { turn.Op.Now = turn.Op.Now with { State = stop is "cancelled" or IdleUnanswered ? RuntimeIngested : Processed, Settled = true }; }
            if (stop is not null) { ended[turn.Id] = stop; }
            foreach (var steered in turn.Steered) { (steered.Now.Settled, steered.SteerConfirmed) = (true, stop is not (null or "cancelled" or "error")); }
            if (current == turn) { current = null; }
            turn.Stall.Cancel();
            turn.Done.Cancel();
            orphaned = EndUnderGate(turn.Id);
            // A prompt that goes again is begun anew in the transcript when it does; one that ended (even in an error) is kept.
            if (sessionId is { } session) { if (stop is null) { Transcript?.Abandon(session); } else { Transcript?.End(session); } }
            Emit(stop is null ? "prompt-error" : "turn-end:" + stop, turn, stop is null or "cancelled" or "error" or IdleUnanswered ? null : Processed);
            if (stop is not (null or "error")) { Recovered(); }
        }
        return orphaned;
    }
    async Task Finish(Turn turn, string? stop, Asked[] orphaned)
    {
        Transcript?.Flush();
        await CloseOrphansAsync(orphaned);
        turn.End.TrySetResult(stop);
    }
    // Under gate, as a turn ends: what it leaves behind is cleared, and the questions it outlived are closed (returned, for their "cancelled").
    Asked[] EndUnderGate(string turnId)
    {
        // Its tool calls are done: an answer still unresolved stays admitted, never resolved later by a stray update. One whose evidence
        // came while its response was still being written keeps it, and settles when that write does.
        foreach (var call in resolving.Where(x => x.Value.Turn == turnId && !(x.Value.Seen && !x.Value.Written)).Select(x => x.Key).ToArray()) { resolving.Remove(call); }
        foreach (var tool in tools.Where(x => x.Value.Turn == turnId).Select(x => x.Key).ToArray()) { tools.Remove(tool); }
        // A question its turn outlived is closed for good: it can no longer be answered, and the agent is told "cancelled".
        Asked[] orphaned = [.. questions.Values.Where(q => q.Turn == turnId)];
        foreach (var q in orphaned) { questions.Remove(q.Question.Id); Retire(q); Emit("question-closed", null, null, q.Question.Id); }
        foreach (var gone in retired.Where(x => x.Value.Turn == turnId).Select(x => x.Key).ToArray()) { retired.Remove(gone); }
        // Their "cancelled" must reach the agent before any next prompt: a later turn may reuse a native request id.
        if (orphaned.Length > 0) { holdPrompts++; }
        return orphaned;
    }
    async Task CloseOrphansAsync(Asked[] orphaned)
    {
        if (orphaned.Length == 0) { return; }
        try
        {
            foreach (var q in orphaned) { await Close(q.NativeId, q.Question.Fields is not null); }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { } // the transport is gone: no next prompt can reach the agent either
        finally { lock (gate) { holdPrompts--; } }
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
                foreach (var a in pending) { Retire(a); Emit("question-closed", null, null, a.Question.Id); }
            }
            foreach (var a in pending) { await Close(a.NativeId, a.Question.Fields is not null); }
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
    static AdapterResult CancelResult(string turn, string? stop) => stop is null or "cancelled" or "error" or IdleUnanswered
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
    // An answer operation is known by its one written attempt: admitted, then answer-resolved once its correlated evidence is seen; its NativeId is
    // the answered one, so the keeper journal matches it to the admission it recorded.
    public Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct) { lock (gate) { return Task.FromResult(ops.TryGetValue(operationId, out var op)
        ? new(op.Now.Reconciling ? Outcome.Unknown : Outcome.Evidence, op.Now.Turn, op.Now.Reconciling ? "reconciling" : op.Steered && op.Now.Settled ? op.SteerConfirmed ? Host.InboxHost.SteerSettled : Receipt.SteerUnconfirmed
            : op.Now is { Settled: true, State: RuntimeIngested or ProviderAdmitted } && !op.Steered
                ? op.IdleSettled && op.Now.State is RuntimeIngested ? Receipt.IdleSettled : Receipt.TurnSettled : null, State: op.Now.State)
        : answers.TryGetValue(operationId, out var a) && a.Result is { IsCompletedSuccessfully: true, Result: { Outcome: Outcome.Answered } answered }
            ? new AdapterResult(Outcome.Evidence, answered.NativeId, State: answerResolved.Contains(operationId) ? AnswerResolved : ProviderAdmitted)
        : new AdapterResult(Outcome.Unknown, Reason: "unknown-operation")); } }
    // Quiesce stops new prompts; held work keeps custody. Resume only for this runtime incarnation.
    public Task QuiesceAsync(CancellationToken ct) { lock (gate) { quiesced = true; } return Task.CompletedTask; }
    public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => runtimeEpoch != RuntimeEpoch ? throw new InvalidOperationException("stale:runtime-epoch") : Resume();
    Task Resume() { lock (gate) { quiesced = false; ArmSteer(); } return PumpAsync(); }
    // §6: ended needs keeper-observed process exit; a closed stream alone is unknown.
    public void ProcessExited() { lock (gate) { Emit("ended", null, null); } }
    // Turn content for our session after the prompt was written is turn activity correlated to it: runtime-ingested.
    void OnNotified(string method, JsonElement p)
    {
        if (method == "github.com/copilot/sessionEvent") { OnSessionEvent(p); return; }
        if (method == "session/update" && UsageUpdated(p) is var (taken, bad) && taken) { if (bad) { Log?.Invoke(UsageMalformed); } return; }
        Notified(method, p);
        Transcript?.Flush(); // the running turn, as it goes
    }
    void Notified(string method, JsonElement p)
    {
        lock (gate)
        {
            var update = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("update", out var up) ? up : default;
            if (method == "session/update" && Text(p, "sessionId") == sessionId && current is { } heard) { Heard(heard); }
            if (method == "session/update" && Text(update, "sessionUpdate") == "config_option_update" && Text(p, "sessionId") is { } of
                && update.TryGetProperty("configOptions", out var options) && options.ValueKind == JsonValueKind.Array)
            {
                if (of == (sessionId ?? configuring)) { config = options.Clone(); Seen(options); updates++; return; }
                if (sessionId is null && configuring is null) { pendingConfig = (of, options.Clone()); if (Offers(options)) { pendingAdvertised.Add(of); } return; }
            }
            // Kept for session.history. A load's replay, read before its answer (it is held, then dropped on the answer), only rebuilds the
            // transcript; the session's updates held after the answer are applied once, when they are replayed with sessionId set.
            if (method == "session/update" && Transcript is { } kept && Text(p, "sessionId") is { } keptOf)
            {
                if (sessionId is null && loading && keptOf == resume) { kept.ApplyReplay(update); } else if (keptOf == sessionId) { kept.Apply(update, keptOf); }
            }
            // #8425: a new session's commands can be listed before session/new answers, so before its id is known: kept by session until
            // configuring names it (ConfigureAsync). The latest per session wins; a list never answered for is never applied.
            if (method == "session/update" && resume is null && sessionId is null && configuring is null && Text(p, "sessionId") is { } unnamed
                && Text(update, "sessionUpdate") == "available_commands_update" && !abandoned)
            {
                if (!earlyCommands.ContainsKey(unnamed) && earlyCommands.Count >= capacity) { earlyCommands.Clear(); }
                earlyCommands[unnamed] = Listed(update);
                return;
            }
            // A load replays the session's commands before sessionId is set, so the session being loaded counts too.
            if (method == "session/update" && Text(p, "sessionId") is { } listing && listing == (sessionId ?? (resumeFailure is null ? resume : null))
                && Text(update, "sessionUpdate") == "available_commands_update")
            {
                ListCommands(Listed(update));
                return;
            }
            // #8308 review: the session's own updates (its turn's tool calls, content) read while configuring are handled once it is set.
            if (method == "session/update" && Text(p, "sessionId") is { } ofSession && Held(ofSession, Replayed(method, p))) { return; }
            if (method == "session/update" && Text(p, "sessionId") == sessionId && Text(update, "sessionUpdate") is "tool_call" or "tool_call_update"
                && Text(update, "toolCallId") is { } tool && Live is { } toolTurn)
            {
                var known = tools.GetValueOrDefault(tool);
                if (!tools.ContainsKey(tool) && tools.Count >= capacity) { tools.Remove(tools.Keys.First()); }
                tools[tool] = (Text(update, "title") ?? known.Title, Text(update, "kind") ?? known.Kind, toolTurn);
                // Our turn waits on a tool call until it says completed or failed (a long synchronous tool streams nothing meanwhile).
                // A status-less tool_call_update leaves it as it was; one read while the prompt write completes is that turn's.
                if ((current ?? writing) is { } waiting && waiting.Id == toolTurn)
                {
                    var status = Text(update, "status");
                    if (status is "completed" or "failed") { waiting.Running.Remove(tool); }
                    else if ((status is "pending" or "in_progress" || status is null && Text(update, "sessionUpdate") == "tool_call")
                        && waiting.Running.Count < capacity) { waiting.Running.Add(tool); }
                }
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
    // A usage_update for our session (taken), and whether it was the first malformed one (bad: log it). One read while configuring is held
    // and replayed; another session's is taken and ignored. used and size are token counts: whole, nonnegative, used within size.
    (bool Taken, bool Bad) UsageUpdated(JsonElement p)
    {
        var update = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("update", out var up) ? up : default;
        if (Text(update, "sessionUpdate") != "usage_update" || Text(p, "sessionId") is not { } of) { return (false, false); }
        lock (gate)
        {
            if (Held(of, Replayed("session/update", p)) || of != sessionId) { return (true, false); }
            if (current is { } heard) { Heard(heard); }
            if (Tokens(update, "used", out var used) && Tokens(update, "size", out var size) && used is { } u && size is { } s && s > 0 && u <= s)
            {
                usage = (usage ?? new(null, null, null)) with { Used = u, Size = s };
                return (true, false);
            }
            return (true, FirstMalformed());
        }
    }
    // Under gate: an assistant.usage (a model call, a subagent's included) is the last call, and is added to the total. Its token counts are
    // each optional.
    bool Called(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !Tokens(data, "inputTokens", out var input) || !Tokens(data, "outputTokens", out var output)
            || !Tokens(data, "cacheReadTokens", out var read) || !Tokens(data, "cacheWriteTokens", out var write)) { return FirstMalformed(); }
        var total = usage?.Total is { } t
            ? new AcpTotal(t.Calls + 1, Sum(t.InputTokens, input), Sum(t.OutputTokens, output), Sum(t.CacheReadTokens, read), Sum(t.CacheWriteTokens, write), t.Since)
            : new AcpTotal(1, input, output, read, write, Clock());
        usage = (usage ?? new(null, null, null)) with { LastCall = new(Text(data, "model"), input, output, read, write), Total = total };
        return false;
    }
    // A part no call reported stays unknown (null), never 0.
    static long? Sum(long? sum, long? n) => n is { } x ? (sum ?? 0) + x : sum;
    bool FirstMalformed() => !usageLogged && (usageLogged = true);
    // A token count: absent (or null) is n = null and fine; present, it must be a whole nonnegative number.
    static bool Tokens(JsonElement e, string name, out long? n)
    {
        n = null;
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) { return true; }
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var x) && x >= 0) { n = x; return true; }
        return false;
    }
    Action Replayed(string method, JsonElement p) { var kept = p.Clone(); return () => OnNotified(method, kept); }
    static long? Long(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
        && v.TryGetInt64(out var n) && n > 0 ? n : null;
    static bool True(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    // session.schedule_created {id, intervalMs?, prompt, recurring, selfPaced?} is a schedule made (/every, /after; a self-paced one has no
    // interval, and is recurring even when the runtime omits the flag). A fire is the user.message the runtime sends for it, its source
    // "schedule-<id>". Anything else, or a malformed one, is not a schedule.
    ScheduleNotice? ScheduleOf(string session, string? type, JsonElement data) => type switch
    {
        "session.schedule_created" when Long(data, "id") is { } id && Text(data, "prompt") is { Length: > 0 } prompt
            && (Long(data, "intervalMs") is not null || True(data, "selfPaced")) =>
            new(session, RuntimeEpoch, id, false, prompt, True(data, "selfPaced") ? null : Long(data, "intervalMs"),
                True(data, "recurring") || True(data, "selfPaced"), Clock()),
        "user.message" when Text(data, "source") is { } source && source.StartsWith("schedule-", StringComparison.Ordinal)
            && long.TryParse(source.AsSpan("schedule-".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 =>
            new(session, RuntimeEpoch, id, true, null, null, false, Clock()),
        _ => null,
    };
    // #8288 row 1: a turn the runtime started, not us (a scheduled prompt). While our own prompt is writing or running, its events are that
    // prompt's turn. A subagent's events (params.agentId) are not the session's foreground. The wire carries no origin, so a runtime turn that
    // starts while our prompt write is in flight is read as ours.
    void OnSessionEvent(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object) { return; }
        // A subagent's events are activity for our turn (Heard), never its end.
        var data = p.TryGetProperty("data", out var d) ? d : default;
        var sub = p.TryGetProperty("agentId", out _);
        var malformed = false;
        var applied = false; // a top-level start or idle of our own prompt's turn, already applied in the first hold
        lock (gate)
        {
            // #8308: held before anything reads sessionId, so an event read while configuring is replayed whole once it is set.
            if (Held(Text(p, "sessionId"), Replayed("github.com/copilot/sessionEvent", p), lifecycle: true)) { return; }
            if (sessionId is null || Text(p, "sessionId") != sessionId || lost) { return; }
            if (current is { } mine) { Heard(mine); } // a sub-agent's events too
            var before = Background;
            switch (Text(p, "type"))
            {
                case "assistant.usage": malformed = Called(data); break;
                case "subagent.started" when Text(data, "toolCallId") is { } call:
                    if (agents.Count < capacity || agents.Contains(call)) { agents.Add(call); } else { overflow = true; }
                    break;
                case "subagent.completed" or "subagent.failed" when Text(data, "toolCallId") is { } call: agents.Remove(call); break;
                case "assistant.idle" when !sub: settling = true; applied = Ours(Text(p, "type"), data); break;
                case "session.idle" when !sub: settling = stirred = overflow = false; agents.Clear(); break;
                // A turn start is a stir too: closure is refused from here, before the section below records the runtime turn.
                case "user.message" or "assistant.turn_start" when !sub:
                    stirred = true;
                    if (Text(p, "type") != "assistant.turn_start") { break; }
                    // Q25 #9644: our prompt's model-turn start and idle are applied in this first hold, so a settle never runs between the holds
                    // on a turn a later event has superseded (a repeated idle, or a start read while our write completes).
                    applied = Ours(Text(p, "type"), data);
                    // CCR #9644: with nothing of ours writing or running, the runtime's turn is reserved in this hold too, so no prompt is taken
                    // before the hold below reads it.
                    if (!applied && runtime is null) { Run(); }
                    break;
            }
            if (Background != before) { Emit("background", null, null); }
        }
        if (malformed) { Log?.Invoke(UsageMalformed); }
        Paused?.Invoke(Text(p, "type"));
        Asked[] orphaned;
        ScheduleNotice? notice;
        lock (gate)
        {
            // Before the turn checks: a schedule is the session's whatever turn is running. Load's replay comes before sessionId is set, so
            // a replayed history never records a schedule again.
            notice = sub || sessionId is null || Text(p, "sessionId") != sessionId ? null : ScheduleOf(sessionId, Text(p, "type"), data);
            // #8303 HIAAC: a schedule made shows the prompt ran, so an error answering it never sends it again (that would make it twice).
            if (notice is { Fired: false } && (current ?? writing) is { } at) { at.Acted = true; }
            // A runtime turn's prompt comes only as this notification, before its turn_start (inbox-contract §11.1, #9600 review).
            if (Text(p, "type") == "user.message" && writing is null && current is null && runtime is null) { (pendingPrompt, pendingSource) = (Text(data, "content"), Text(data, "source")); }
        }
        if (notice is not null) { Scheduled?.Invoke(notice); return; }
        lock (gate)
        {
            if (sessionId is null || Text(p, "sessionId") != sessionId || lost || applied) { return; }
            // Our prompt's own turn while its write completes: its start and idle were applied in the first hold (Ours).
            if (writing is not null) { return; }
            if (current is { } mine) { if (!sub) { Settling(mine, Text(p, "type"), data); } return; }
            if (sub) { return; }
            switch (Text(p, "type"))
            {
                case "assistant.turn_start" when runtime is null: Run(); return;
                case "assistant.idle" when runtime is { } r:
                    var aborted = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("aborted", out var a) && a.ValueKind == JsonValueKind.True;
                    foreach (var steered in r.Steered) { (steered.Now.Settled, steered.SteerConfirmed) = (true, !aborted); }
                    orphaned = EndUnderGate(r.Id);
                    Transcript?.End(sessionId);
                    Emit("turn-end:" + (aborted ? "aborted" : "idle"), null, null, turnId: r.Id);
                    runtime = null;
                    break;
                default: return;
            }
        }
        Transcript?.Flush();
        _ = Task.Run(async () => { await CloseOrphansAsync(orphaned); await PumpAsync(); });
    }
    // Under gate: a top-level start or idle while our prompt writes or runs is its turn's; false when neither, so the runtime may own it.
    bool Ours(string? type, JsonElement data)
    {
        // Our prompt's own turn while its write completes: its idle is kept for when the write has (#8442).
        if (writing is not null)
        {
            if (type == "assistant.turn_start") { earlyIdle = keptIdle = null; }
            else if (type == "assistant.idle" && early) { earlyIdle = Aborted(data); }
            else if (type == "assistant.idle") { keptIdle = Aborted(data); }
            return true;
        }
        if (current is not { } mine) { return false; }
        Settling(mine, type, data);
        return true;
    }
    // Under gate: the runtime's turn begins, with the prompt its user.message carried.
    void Run()
    {
        runtime = new($"acp-run-{++runs}", Clock());
        var (kind, from) = RuntimeSender(pendingSource);
        Transcript?.Begin(kind, pendingPrompt, from);
        (pendingPrompt, pendingSource) = (null, null);
        Emit("turn-start", null, null, turnId: runtime.Id);
        ArmSteer();
    }
    // Under gate, while our own prompt runs (#8353 keeper-turn-never-ends). CLI 1.0.128+ answers session/prompt only at session.idle, which
    // waits for the background work the turn left running (an async shell, a background agent) and has been seen never to come (the CLI's own
    // session.queue.drainDeferredIdle unhandled). So the prompt's top-level assistant.idle, after its turn content, ends its turn: unless its
    // response comes or another model turn starts within IdleSettleAfter. The background work keeps running, and the next prompt is taken
    // (the CLI answers the held one "cancelled"); its completion later runs as a runtime turn (CLI 1.0.129 probe).
    void Settling(Turn turn, string? type, JsonElement data)
    {
        if (type == "assistant.turn_start") { turn.Idles++; turn.Ending = false; return; }
        if (type != "assistant.idle") { return; }
        if (turn.Op.Now.State < RuntimeIngested && !turn.Answered) { turn.Kept = (Aborted(data), turn.Idles); return; }
        Idled(turn, Aborted(data));
    }
    static bool Aborted(JsonElement data) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty("aborted", out var a) && a.ValueKind == JsonValueKind.True;
    // Under gate: the prompt's top-level idle after its turn content; the turn settles after IdleSettleAfter unless superseded.
    void Idled(Turn turn, bool aborted)
    {
        turn.Ending = true;
        // Its generation is taken now, under the gate: a later model turn's start may be read before the settle runs, and must supersede it.
        var idle = ++turn.Idles;
        SettleRuns(() => SettleAsync(turn, idle, aborted));
    }
    async Task SettleAsync(Turn turn, int idle, bool aborted)
    {
        try { await after(IdleSettleAfter, turn.Done.Token); } catch (OperationCanceledException) { return; }
        var stop = aborted ? "cancelled" : IdleUnanswered;
        Asked[] orphaned;
        lock (gate)
        {
            if (current != turn || turn.Idles != idle || turn.Claimed || lost) { return; }
            turn.Claimed = turn.Op.IdleSettled = true;
            orphaned = TearDown(turn, stop);
        }
        if (Settled is { } settled) { await settled(); }
        await Finish(turn, stop, orphaned);
        _ = PumpAsync();
    }
    // Takes the turn's end for its prompt response, unless its idle already settled it.
    bool Claim(Turn turn) { lock (gate) { return !turn.Claimed && (turn.Claimed = true); } }
    // Takes it and tears it down in one gate hold (Q25 #9644): null when its idle already settled it.
    Asked[]? Take(Turn turn, string stop) { lock (gate) { return Claim(turn) ? TearDown(turn, stop) : null; } }
    // A runtime turn keeps its prompt's sender, as history reads it (CopilotParser.Source): a schedule's is Scheduled, a system notice (a shell's
    // completion) a Notification, and an agent's or another's a User turn from them, never all Scheduled (#9828).
    internal static (TurnKind Kind, UserMessageFrom? From) RuntimeSender(string? source) => source switch
    {
        "system" => (TurnKind.Notification, UserMessageFrom.Notification),
        null or "" => (TurnKind.Scheduled, null),
        _ when source.StartsWith("schedule-", StringComparison.Ordinal) => (TurnKind.Scheduled, null),
        _ when source.StartsWith("agent-", StringComparison.Ordinal) => (TurnKind.User, UserMessageFrom.Agent),
        "user" => (TurnKind.User, null),
        _ => (TurnKind.User, UserMessageFrom.Other),
    };
    // session/request_permission for our session becomes one open question, bound to the turn it was asked in. Its id is
    // PermissionQuestionId(session, toolCallId) (N7c1 part 2, #9730): the host names it by the same tool call, read from the
    // permission request in the session's own events, so it can address the approval without the adapter. A request naming no tool call
    // cannot be addressed, so it fails closed; a duplicate of the open request (the same native id) keeps its mapping; any other request for
    // a tool call already asked, open or answered, could not be told apart by the host, so it fails closed too, and a replay never reopens one.
    // The id is scoped to the session: the same tool call id in another session never collides. The request's toolCall may carry only its id
    // (ToolCallUpdate): what the turn's tool calls said of themselves fills in the rest. A request that still cannot say what it would allow,
    // or comes outside any turn, fails closed ("cancelled": the tool does not run), as does one offering no usable option, so no request is left unanswered.
    void OnRequested(JsonElement id, string method, JsonElement p)
    {
        if (method == "elicitation/create") { OnElicitation(id, p); return; }
        if (method != "session/request_permission" || Text(p, "sessionId") is not { } session) { return; }
        var options = p.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array
            ? o.EnumerateArray().Select(x => (Id: Text(x, "optionId"), Name: Text(x, "name"), Kind: Text(x, "kind"))).ToArray() : [];
        var call = p.TryGetProperty("toolCall", out var tc) ? tc : default;
        try { Request(id, method, p, session, options, call); }
        finally { Transcript?.Flush(); }
    }
    void Request(JsonElement id, string method, JsonElement p, string session, (string? Id, string? Name, string? Kind)[] options, JsonElement call)
    {
        lock (gate)
        {
            if (Held(session, Requested(id, method, p), Closed(id, form: false))) { return; }
            if (session != sessionId || lost) { return; }
            // The turn waits on this request: chunks the throttle held back are served now, never stale for the whole wait (#9828).
            Transcript?.Serve(session);
            // prompt-turn#cancellation: a request for a turn being cancelled is answered "cancelled", never opened to anyone. So is one past
            // the open-question cap: failing closed (the tool does not run) rather than evicting a question someone may be answering.
            // The question stays bound to the turn it was asked in. A prompt that asked one is never sent again, so no attempt of it shares its tool calls.
            var at = current ?? writing;
            // A permission request shows the agent running the prompt: a tool may have run, so an error answering it never sends it again.
            if (at is not null) { at.Acted = true; }
            var turn = Live;
            var toolCall = Text(call, "toolCallId");
            var qid = string.IsNullOrEmpty(toolCall) ? Guid.Empty : PermissionQuestionId(session, toolCall);
            // A duplicate of the open request, or a replay of the one answered or closed, keeps its mapping and is never answered twice.
            if (questions.TryGetValue(qid, out var open) && open.NativeId.GetRawText() == id.GetRawText()
                || retired.TryGetValue(qid, out var gone) && gone.Native == id.GetRawText()) { return; }
            var known = toolCall is null ? default : tools.GetValueOrDefault(toolCall);
            var (title, kind) = (Text(call, "title") ?? known.Title, Text(call, "kind") ?? known.Kind);
            // Refused requests never opened, so they retire nothing: a duplicate of one is simply refused again.
            if (qid == Guid.Empty || questions.ContainsKey(qid) || retired.ContainsKey(qid)
                || cancelling is not null && cancelling == current?.Id || questions.Count >= capacity || retired.Count >= capacity
                || string.IsNullOrWhiteSpace(title) || turn is null || options.Length == 0 || options.Any(x => x.Id is null))
            {
                _ = acp.RespondAsync(id, new AcpPermissionResult(new("cancelled", null)), AcpJson.Default.AcpPermissionResult, default)
                    .ContinueWith(_ => { }, TaskScheduler.Default);
                return;
            }
            questions[qid] = new(id, toolCall, turn, new(qid, title, kind ?? "", [.. options.Select(x => new AcpOption(x.Id!, x.Name ?? x.Id!, x.Kind ?? ""))]));
            Emit("question", current ?? writing, null, qid, turnId: turn);
        }
    }
    // elicitation/create (https://agentclientprotocol.com/rfds/elicitation), which Copilot's ask_user sends once forms are offered, becomes
    // one open question bound to its turn, as a permission request does. Its id is FormQuestionId(session, toolCallId): the host names the
    // question by the same tool call, from the ask_user call in the session's own events, so it can address the answer without the adapter.
    // Never left unanswered: forms not offered is method-not-found and a mode other than form is invalid params (url mode is not offered);
    // a form that comes outside any turn, names no session or tool call, says nothing, has no fields or is past the caps is cancelled, as is any
    // during a cancel.
    void OnElicitation(JsonElement id, JsonElement p)
    {
        if (!forms || Text(p, "mode") != "form")
        {
            _ = acp.RespondErrorAsync(id, forms ? -32602 : -32601, forms ? "acp:elicitation-mode-unsupported" : "acp:elicitation-not-offered", default)
                .ContinueWith(_ => { }, TaskScheduler.Default);
            return;
        }
        var (message, toolCall) = (Text(p, "message"), Text(p, "toolCallId"));
        var form = FormSchema(p);
        var schema = form is { } f ? f.GetProperty("properties").EnumerateObject().Select(x => x.Name).ToArray() : [];
        lock (gate)
        {
            if (lost) { return; }
            var session = Text(p, "sessionId");
            if (Held(session, Requested(id, "elicitation/create", p), Closed(id, form: true))) { return; }
            var at = current ?? writing;
            // A form shows the agent running the prompt (its ask_user tool ran), so the turn is never stalled or sent again, as for a permission request.
            if (at is not null && session == sessionId) { at.Acted = true; }
            var turn = Live;
            var qid = toolCall is null || session is null ? Guid.Empty : FormQuestionId(session, toolCall);
            // A duplicate of the open request keeps it. Another request for the same tool call (or one for an answered or closed one) cannot
            // be told apart from it by the host, so it is cancelled, as is a request-scoped form or one for another session.
            // A duplicate of the open request, or a replay of the one answered or closed, keeps its mapping and is never answered twice.
            if (questions.TryGetValue(qid, out var open) && open.NativeId.GetRawText() == id.GetRawText()
                || retired.TryGetValue(qid, out var gone) && gone.Native == id.GetRawText()) { return; }
            if (session != sessionId || questions.ContainsKey(qid) || retired.ContainsKey(qid) || cancelling is not null && cancelling == current?.Id
                || questions.Count >= capacity || retired.Count >= capacity
                || turn is null || toolCall is null || string.IsNullOrWhiteSpace(message) || schema.Length == 0)
            {
                _ = Close(id, form: true).ContinueWith(_ => { }, TaskScheduler.Default);
                return;
            }
            questions[qid] = new(id, toolCall, turn, new(qid, message, "form", [], schema), form);
            Emit("question", current ?? writing, null, qid, turnId: turn);
        }
    }
    // The question a form for this tool call is, in this session: what the host names when it answers the ask_user it read from the events.
    public static Guid FormQuestionId(string session, string toolCall) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"acp-form|{session}|{toolCall}")).AsSpan(0, 16));
    // The question a permission request for this tool call is, in this session: what the host names when it answers the approval it read.
    public static Guid PermissionQuestionId(string session, string toolCall) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"acp-permission|{session}|{toolCall}")).AsSpan(0, 16));
    // The offered option a permission answer selects: its optionId as given, or the host's approval {"decision":"approve"|"deny"} (only that
    // field) as the offered allow_once or reject_once option (N7c1, #9730). Never an "always" option. Null when it selects none.
    static string? Offered(string payload, IReadOnlyList<AcpOption> options)
    {
        if (options.Any(o => o.Id == payload)) { return payload; }
        string? decision;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 || !root.TryGetProperty("decision", out var d) || d.ValueKind != JsonValueKind.String) { return null; }
            decision = d.GetString();
        }
        catch (JsonException) { return null; }
        var kind = decision switch { "approve" => "allow_once", "deny" => "reject_once", _ => null };
        return kind is null ? null : options.FirstOrDefault(o => o.Kind == kind)?.Id;
    }
    // N6 (#8288 row 6): the RFD's restricted schema (https://agentclientprotocol.com/rfds/elicitation): an object with one or more flat fields,
    // each a string (free, or one of enum/oneOf), number, integer, boolean, or an array choosing among items' enum/anyOf, and required naming
    // only its fields. Anything else (a nested object, an unknown or "_" type) has no known control, so the form is not shown. Null then.
    static JsonElement? FormSchema(JsonElement p) =>
        p.TryGetProperty("requestedSchema", out var rs) && Text(rs, "type") == "object" && rs.TryGetProperty("properties", out var props)
        && props.ValueKind == JsonValueKind.Object && props.EnumerateObject().Any() && props.EnumerateObject().All(x => Field(x.Value))
        && (!rs.TryGetProperty("required", out var req) || req.ValueKind == JsonValueKind.Array
            && req.EnumerateArray().All(r => r.ValueKind == JsonValueKind.String && props.TryGetProperty(r.GetString()!, out _)))
            ? rs.Clone() : null;
    static bool Field(JsonElement f) => Text(f, "type") switch
    {
        "string" => Choices(f) is not { Count: 0 },
        "number" or "integer" or "boolean" => true,
        "array" => f.TryGetProperty("items", out var items) && Choices(items) is { Count: > 0 },
        _ => false,
    };
    // A field's offered values: enum's strings, or oneOf/anyOf's string consts; null when it offers none (free text), empty when malformed.
    static HashSet<string>? Choices(JsonElement f)
    {
        if (f.ValueKind != JsonValueKind.Object) { return []; }
        var (list, key) = f.TryGetProperty("enum", out var e) ? (e, (string?)null) : f.TryGetProperty("oneOf", out var o) ? (o, "const")
            : f.TryGetProperty("anyOf", out var a) ? (a, "const") : (default, null);
        if (list.ValueKind == JsonValueKind.Undefined) { return null; }
        if (list.ValueKind != JsonValueKind.Array) { return []; }
        var values = list.EnumerateArray().Select(v => key is null ? v : v.ValueKind == JsonValueKind.Object && v.TryGetProperty(key, out var c) ? c : default)
            .ToList();
        return values.Count > 0 && values.All(v => v.ValueKind == JsonValueKind.String) ? values.Select(v => v.GetString()!).ToHashSet(StringComparer.Ordinal) : [];
    }
    // A form answer's content: a JSON object naming only the form's own fields, every required one, each value fitting its field. Null otherwise.
    static JsonElement? FormContent(string payload, JsonElement form)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var (answer, props) = (doc.RootElement, form.GetProperty("properties"));
            return answer.ValueKind == JsonValueKind.Object
                && answer.EnumerateObject().All(x => props.TryGetProperty(x.Name, out var f) && Fits(f, x.Value))
                && (!form.TryGetProperty("required", out var req) || req.EnumerateArray().All(r => answer.TryGetProperty(r.GetString()!, out _)))
                ? answer.Clone() : null;
        }
        catch (JsonException) { return null; }
    }
    static bool Fits(JsonElement f, JsonElement v) => Text(f, "type") switch
    {
        "string" => v.ValueKind == JsonValueKind.String && (Choices(f) is not { } offered || offered.Contains(v.GetString()!)),
        "number" => v.ValueKind == JsonValueKind.Number,
        "integer" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _),
        "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "array" => v.ValueKind == JsonValueKind.Array && Choices(f.GetProperty("items")) is { } offered
            && v.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String && offered.Contains(x.GetString()!)),
        _ => false,
    };
    // A question closed without an answer: a permission is "cancelled" (its tool does not run), a form is "cancel".
    Task Close(JsonElement id, bool form) => form
        ? acp.RespondAsync(id, new AcpElicitationResult("cancel"), AcpJson.Default.AcpElicitationResult, CancellationToken.None)
        : acp.RespondAsync(id, new AcpPermissionResult(new("cancelled", null)), AcpJson.Default.AcpPermissionResult, CancellationToken.None);
    Action Closed(JsonElement id, bool form) { var kept = id.Clone(); return () => _ = Close(kept, form).ContinueWith(_ => { }, TaskScheduler.Default); }
    Action Requested(JsonElement id, string method, JsonElement p) { var (i, q) = (id.Clone(), p.Clone()); return () => OnRequested(i, method, q); }
    // Under gate: an opened question leaves for good within its turn.
    void Retire(Asked asked) => retired[asked.Question.Id] = (asked.Turn, asked.NativeId.GetRawText());
    void Lose(Turn t) { lock (gate) { (t.Op.Now.Reconciling, early) = (true, false); t.Stall.Cancel(); Emit("unknown", t, null); } }
    // #8493, under gate: runtime activity for our session while our turn runs clears the turn's silence, never the session's prompt faults.
    void Heard(Turn turn) { turn.Quiet = TimeSpan.Zero; if (turn.Silent) { turn.Silent = false; Emit("turn-heard", turn, null); } }
    // #8493, the silent bound (TurnSettle): a turn with no runtime activity for SilentHeld with prompts held, or SilentAfter at all, faults
    // turn-silent; its next activity clears that, and it may fault again. Kept apart from the prompt faults (Fault). Silence is summed over the
    // checks, each counting at most SilentGap, never read off the wall clock. A turn waiting on a person (a question bound to it is open) or on a
    // running tool call is not silent. Report-only: nothing is ended or sent.
    async Task SilentAsync(Turn turn)
    {
        while (true)
        {
            try { await after(TurnSettle.SilentCheck, turn.Done.Token); } catch (OperationCanceledException) { return; }
            lock (gate)
            {
                if (current != turn || lost) { return; }
                var now = Clock();
                (turn.Quiet, turn.Checked) = (turn.Quiet + TurnSettle.Step(turn.Checked, now), now);
                if (turn.Running.Count > 0 || questions.Values.Any(q => q.Turn == turn.Id)) { Heard(turn); }
                if (!turn.Silent && TurnSettle.Silent(turn.Quiet, held.Count)) { turn.Silent = true; Emit("fault:" + TurnSettle.TurnSilent, turn, null); }
            }
        }
    }
    // A response read during negotiation supersedes any config update read before it (a load's replay); only later ones are kept.
    void OnAnswered() { lock (gate) { if (sessionId is null && configuring is null) { pendingConfig = null; pendingAdvertised.Clear(); Replay(keep: false); loading = false; } updatesAtAnswer = updates; } }
    void OnClosed()
    {
        Op[] dropped;
        lock (gate)
        {
            (lost, dropped) = (true, [.. held]);
            if (current is { } t) { t.Op.Now.Reconciling = true; t.Stall.Cancel(); t.Done.Cancel(); }
            // As is a prompt waiting to go again (Withdraw), before "unknown" is seen.
            foreach (var op in held.Where(o => o.Admission.Task.IsCompleted)) { op.Now.Reconciling = true; }
            Emit("unknown", current, null, turnId: runtime?.Id); // a runtime turn's end can no longer be seen either
            runtime = null;
            settling = stirred = overflow = false; agents.Clear(); // nor can the end of its background work
            foreach (var q in questions.Values) { Retire(q); Emit("question-closed", null, null, q.Question.Id); } // no response can reach the agent any more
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
    void Emit(string kind, Turn? t, ReceiptState? state, Guid? question = null, Guid? op = null, string? turnId = null)
    {
        log.Add(new(++cursor, kind, op ?? t?.Op.Key.Id, t?.Id ?? turnId, question, state));
        if (log.Count > capacity) { log.RemoveAt(0); }
        Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
    }
    // Under gate: the agent took the answer (its tool call moved on after the response was written).
    void Resolved(string call, Resolving r) { resolving.Remove(call); if (answers.ContainsKey(r.Op)) { answerResolved.Add(r.Op); } Emit("question-resolved", null, AnswerResolved, r.Question, r.Op); }
    static Task<AdapterResult> Done(Outcome outcome, string reason, ReceiptState? state = null) => Task.FromResult(new AdapterResult(outcome, Reason: reason, ProvenNoEffect: true, State: state));
}

// #8288 row 10 (N10a): the session's usage as the runtime last reported it. Used and Size (tokens in the context window, and its size) come
// from usage_update; LastCall from the latest assistant.usage, a subagent's included. A part never reported is null: unknown, never 0.
// Total (#9758 N10c): every assistant.usage this runtime saw summed, since Since (its first). It is counted since this keeper started: a
// keeper restart (a resumed session too) starts a new total with a new Since, never one that continues or looks like the old.
public sealed record AcpUsage(long? Used, long? Size, AcpCall? LastCall, AcpTotal? Total = null);
public sealed record AcpCall(string? Model, long? InputTokens, long? OutputTokens, long? CacheReadTokens, long? CacheWriteTokens);
public sealed record AcpTotal(long Calls, long? InputTokens, long? OutputTokens, long? CacheReadTokens, long? CacheWriteTokens, DateTimeOffset Since);

// An open permission question as a person sees it: what the tool call would do, and the options the agent offered (allow once, always
// allow, deny, ...). Answering means choosing one optionId.
// A form (Kind "form") has its field names, from its requestedSchema, and no options; a permission has its options and no fields.
public sealed record AcpLaunchOptions(string? Model = null, string? Effort = null, string? Mode = null, string? Context = null);
public sealed record AcpQuestion(Guid Id, string Title, string Kind, IReadOnlyList<AcpOption> Options, IReadOnlyList<string>? Fields = null);
public sealed record AcpOption(string Id, string Name, string Kind);
