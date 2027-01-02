using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Parsing;

// What a transcript has said so far, accumulated event by event. Text is kept whole here
// and cut to the contract's limits only when a Session is built.
internal sealed class SessionState
{
    public string? FirstUserMessage;
    // A title the agent generated itself (Claude's ai-title), better than the first message.
    public string? AgentTitle;
    // The session's set name (Claude's custom-title: a rename, a hook's or a branch's): beats ai-title.
    public string? CustomTitle;
    public string? UserMessage;
    // Who wrote UserMessage when it was not the person, and its label (activity.userMessageFrom,
    // #489). Only Copilot's transcripts say so; null is the person.
    public UserMessageFrom? UserMessageFrom;
    public string? UserMessageLabel;
    // The record UserMessage came from (Copilot's event id, Codex's time), where the parser knows
    // it: the same words sent twice are two prompts, and a driver tells them apart by this.
    public string? UserMessageKey;
    // The id of the latest turn (activity.turn): of the record that started it, as history gives it.
    public string? TurnId;
    // When that record was written: the turn's start (roster turn.startedAt, #5728). Null with the id, or when the record has no time.
    public DateTimeOffset? TurnStartedAt;
    // The latest text, from whichever agent wrote it last, as older clients have it.
    public string? Response;
    // The turn the main agent's own latest reply was written in (activity.responseTurn): a new
    // prompt leaves the last turn's reply showing until the new turn has one, and a client
    // drawing the latest turn must not put that reply under the new prompt.
    public string? ResponseTurn;
    public string? ResponseId;
    // The main agent's replies in TurnId, in order, by ResponseId (null where a reply has none): a keeper names a turn's replies by
    // place, and the host names its page's by these (#10719). Replaced, never changed, so activity built twice is equal.
    public IReadOnlyList<string?>? ReplyIds;
    // Whether the main agent asked for tools since its latest reply. A keeper joins a reply said straight after another into one part,
    // which neither id names: the two have one place, unnamed (Q35, #10719).
    public bool ToolsSince;
    // Each place in ReplyIds' reply, as its whole words' length and SHA-256 (null for a place the keeper joins): a keeper turn can also hold a
    // delegate's words, which the host then tells from the main agent's by these (S59; whole words, never an ending, Q42 on #10793). Both
    // sides are the words as the keeper keeps a completed reply: its end, within HistoryLimits.Response (KeeperTranscript.Finish).
    public IReadOnlyList<string?>? ReplyPrints;
    public static string? PrintOf(string? text) => Limits.KeepEnd(text, HistoryLimits.Response).Text?.ReplaceLineEndings("\n").Trim() is { Length: > 0 } t
        ? $"{t.Length}:{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(t)))}" : null;
    public void Replied(string? text = null)
    {
        if (ResponseTurn is null || ResponseTurn != TurnId || ReplyIds?.Count >= 256 || ResponseId is not null && ReplyIds?.Contains(ResponseId) == true) { return; }
        var joined = ReplyIds is [.., _] && !ToolsSince;
        ReplyPrints = ReplyPrints?.Count == ReplyIds?.Count ? [.. (ReplyPrints ?? []).SkipLast(joined ? 1 : 0), joined ? null : PrintOf(text)] : null;
        ReplyIds = joined ? [.. ReplyIds!.SkipLast(1), null] : [.. ReplyIds ?? [], ResponseId];
        ToolsSince = false;
    }
    // activity.responseRef (#4245): which reply the latest one is, kept when ResponseId is lost.
    public string? ResponseRef;
    public Transcripts.MainTextPublication? MainText;
    public HistoryTurn? Notice;
    public string? Reasoning;
    // The sub-agent that wrote Response or Reasoning, null for the main agent's own.
    public string? ResponseBy;
    public string? ReasoningBy;
    // The main agent's own latest text, and when it wrote it: activity.own.
    public string? OwnResponse;
    // OwnResponse was cut as the skim took it: kept bounded, since only the skim holds it.
    public bool OwnResponseCut;
    public string? OwnReasoning;
    public DateTimeOffset? OwnAt;
    public string? Model;
    // The agent's own reported effort and context option ids; null is unknown.
    public string? Effort;
    public string? Context;
    public string? Cwd;
    public string? Branch;
    public string? Repository;
    public DateTimeOffset? StartedAt;
    public DateTimeOffset? UpdatedAt;
    // The newest entry that is the session's own work (a prompt, a reply, a tool result),
    // so a hook's status can be told apart from the transcript tail it came after.
    public DateTimeOffset? LastActivityAt;
    // The newest event of any kind, however little it changes (a model call, a hook, a delegate's
    // tool): a session still writing these is busy, not stalled (the Not responding watchdog).
    public DateTimeOffset? LastEventAt;
    // When the model was last seen answering: its own text or a tool it asked for, never the CLI's turn-error notice
    // (the #800 rule). Durable-error recovery for the same activation (#6398); null where a parser does not say.
    public DateTimeOffset? AnsweredAt;
    // The latest error or sign-in failure, so the skim keeps reading the main agent's replies until one answers past it.
    // Both are this execution's only: a resume clears them, so an earlier process's answer never recovers a later error.
    public DateTimeOffset? FailedAt;
    // Prompts the user sent; turnCount is these less the one still in progress.
    public int Prompts;
    // When the newest of them was sent, by its own record: a restore tells a prompt after it by this.
    public DateTimeOffset? LastPromptAt;
    // The turn in progress is not a prompt's (Claude's turn for a delegate's notice), so no
    // prompt is still in progress.
    public bool UncountedTurn;
    public int Compactions;
    public bool Seen;

    public SessionStatus Status = SessionStatus.Idle;
    public DateTimeOffset? StatusSince;
    SessionStatus statusSeen;

    public readonly ToolHistory Tools = new();
    // Work started in the background that outlives the turn (Copilot's agents and shells).
    public readonly BackgroundWork Background = new();
    // Questions the agent is waiting on, oldest first; the newest is the one shown.
    public readonly PendingQuestions Pending = new();
    // A restored session's boundary (#780): a question the interrupted run left went with it, so it
    // neither shows nor makes the session waiting. Set by the session source; not the transcript's,
    // so a reset keeps it. Which questions are the interrupted run's is told by transcript position,
    // not by time: those pending when the boundary is set, or read in the pass that first reads with
    // it, and asked before it. One read after that is new whatever its time: compared on the clock,
    // a new question after the clock was set back was dated before the restore and never shown
    // (Copilot on #837).
    public DateTimeOffset? AskedFrom
    {
        get => askedFrom;
        set
        {
            if (value == askedFrom) { return; }
            askedFrom = value;
            interrupted.Clear();
            knownSeen.Clear();
            if (value is { } from)
            {
                foreach (var q in Pending.Where(q => known is { } k ? k.Contains(q.Id) : q.AskedAt < from)) { interrupted.Add(q.Id); knownSeen.Add(q.Id); }
            }
            Pending.Hide(interrupted);
            backlog = value is not null;
        }
    }
    DateTimeOffset? askedFrom;
    // The interrupted run's questions as an earlier host run found them (RestoreEntry.Interrupted),
    // set with the boundary after a host restart: told by identity, not by time, so a new question a
    // clock set back dated before the restore is not set aside again (Engineering, cr2-837g). Of
    // each, only its first ask in the transcript is the interrupted run's; asked again, it is the new
    // run's. Null when not known: told by time in the read that first reads with the boundary.
    public IReadOnlySet<string>? Known
    {
        get => known;
        set => known = value;
    }
    IReadOnlySet<string>? known;
    readonly HashSet<string> knownSeen = new(StringComparer.Ordinal);

    // The interrupted run's questions set aside now, by id.
    public IReadOnlySet<string> Interrupted => interrupted;
    // The interrupted run's questions, by id, and whether the pass that first reads with the
    // boundary is still reading (what it reads may be from before the restore).
    readonly HashSet<string> interrupted = new(StringComparer.Ordinal);
    bool backlog;

    // The first read with the boundary is done: a question read from now on is new.
    public void EndBacklog() => backlog = false;

    // What is asking now: Pending, less what the interrupted run left.
    public IReadOnlyCollection<Question> Asking => Pending.Asking;
    public Question? ShownQuestion => Pending.Newest;
    // session.attention (#800): what went wrong that the status cannot say. An error lasts until
    // the next turn, a sign-in until the model is seen answering (CopilotParser.Answered).
    public Attention? Attention;
    // Each pending Copilot permission prompt, by its question id: whether it can be told from the
    // others waiting on the session's screen is read from them (CopilotDialogs.Identifiable).
    public readonly Dictionary<string, CopilotPermissionPrompt> Permissions = new(StringComparer.Ordinal);

    public SessionStatus Effective => Asking.Count > 0 ? SessionStatus.Waiting : Status;
    public DateTimeOffset? EffectiveSince;
    // Whether EffectiveSince is the time of a status change this transcript records (#8458): metadata alone dates the default Idle but is not
    // the runtime's own idle.
    public bool StatusDated;

    public void Reset()
    {
        FirstUserMessage = null;
        CustomTitle = null; AgentTitle = null; UserMessage = null; UserMessageFrom = null; UserMessageLabel = null; UserMessageKey = null; TurnId = null; TurnStartedAt = null; ResponseTurn = null; Response = null; Reasoning = null; Model = null; Effort = null; Context = null;
        ResponseBy = null; ReasoningBy = null; OwnResponse = null; OwnResponseCut = false; OwnReasoning = null; OwnAt = null;
        Notice = null; ResponseId = null; ResponseRef = null; ReplyIds = null; ReplyPrints = null;
        MainText = null;
        Cwd = null; Branch = null; Repository = null; StartedAt = null; UpdatedAt = null; LastActivityAt = null; LastEventAt = null; AnsweredAt = null; FailedAt = null;
        Prompts = 0; LastPromptAt = null; Compactions = 0; Seen = false; UncountedTurn = false;
        Status = SessionStatus.Idle; StatusSince = null; EffectiveSince = null; StatusDated = false; statusSeen = SessionStatus.Idle;
        Tools.Clear();
        Background.Clear();
        Pending.Clear();
        Attention = null;
        // Read again from the start: what it asked is told apart as on the first read.
        interrupted.Clear();
        knownSeen.Clear();
        backlog = askedFrom is not null;
        Permissions.Clear();
    }

    // Called after every event, with its time, so StatusSince is when the change happened
    // in the transcript rather than when the host noticed it.
    public void Observe(DateTimeOffset? at, SessionStatus before, bool visible)
    {
        Seen = true;
        if (at is { } heard && (LastEventAt is null || heard > LastEventAt)) { LastEventAt = heard; }
        if (!visible) { return; }
        if (at is { } t && (UpdatedAt is null || t > UpdatedAt)) { UpdatedAt = t; }
        if (Effective != before || EffectiveSince is null) { EffectiveSince = at ?? EffectiveSince; }
        if (Effective != before) { StatusDated = at is not null; }
        if (Status != statusSeen || StatusSince is null) { StatusSince = at ?? StatusSince; statusSeen = Status; }
    }

    public void SetStatus(SessionStatus status) => Status = status;

    public void Activity(DateTimeOffset? at)
    {
        if (at is { } t && (LastActivityAt is null || t > LastActivityAt)) { LastActivityAt = t; }
    }

    // The ids of the last questions the transcript asked, so a hook's record of one (#3838) is spent once the
    // transcript knows it, answered or not.
    readonly HashSet<string> askedIds = [];
    readonly Queue<string> askedOrder = new();
    public bool Knows(string id) => askedIds.Contains(id);

    // Whether the line being applied carried no time (its asks' AskedAt is then when it was read).
    public bool Undated { get; set; }

    public void Ask(Question question)
    {
        if (Undated) { question = question with { AskedAtGuessed = true }; }
        if (askedIds.Add(question.Id))
        {
            askedOrder.Enqueue(question.Id);
            if (askedOrder.Count > 64) { askedIds.Remove(askedOrder.Dequeue()); }
        }
        if (askedFrom is { } from)
        {
            // Asked again by the new run, in the first read too, it is the new run's: kept apart, it
            // was hidden though the agent was asking it (Copilot on #837).
            var interruptedAsk = backlog && (known is { } k ? k.Contains(question.Id) && knownSeen.Add(question.Id) : question.AskedAt < from);
            if (interruptedAsk) { interrupted.Add(question.Id); }
            else { interrupted.Remove(question.Id); }
        }
        Pending.Add(question, interrupted.Contains(question.Id));
    }

    public bool Answer(string? id) => id is not null && Pending.Remove(id);

    // What the main agent wrote: the latest text, and its own.
    public void MainSaid(string? content, string? reasoning, DateTimeOffset? at)
    {
        if (reasoning is not null) { Reasoning = OwnReasoning = reasoning; ReasoningBy = null; OwnAt = at ?? OwnAt; }
        if (content is not null) { Response = OwnResponse = content; OwnResponseCut = false; ResponseBy = null; OwnAt = at ?? OwnAt; ResponseTurn = TurnId; }
    }

    // What a sub-agent wrote: the latest text still, as on agent-ha-bridge's card, now
    // attributed, so a newer client can show the main agent's own beside it.
    public void SubagentSaid(string agentId, string? content, string? reasoning)
    {
        if (reasoning is not null) { Reasoning = reasoning; ReasoningBy = agentId; }
        if (content is not null) { Response = content; ResponseBy = agentId; }
    }

    // A new prompt starts a new turn: last turn's reasoning would otherwise sit under its status.
    public void ForgetReasoning()
    {
        Reasoning = null;
        ReasoningBy = null;
        OwnReasoning = null;
    }

    public void Prompt(DateTimeOffset? at)
    {
        Prompts++;
        if (at is { } t && !(LastPromptAt >= t)) { LastPromptAt = t; }
    }

    // The turn ended without finishing (the user interrupted, or the agent shut down):
    // nothing is running any more and nothing is still being asked.
    public void Abandon(DateTimeOffset? at)
    {
        Tools.FailRunning(at);
        Pending.Clear();
        Permissions.Clear();
        Status = SessionStatus.Idle;
    }

    // The main agent's turn failed (#800, a session.error): its own tools and questions end with
    // it. A background delegate may still be running, and its permission prompt is still the
    // person's to answer.
    public void FailTurn(DateTimeOffset? at)
    {
        Tools.FailRunning(at, mainOnly: true);
        Pending.RemoveFor(null);
        Status = SessionStatus.Idle;
    }
}

// The latest tool calls, oldest first. Keeps a little more than the contract shows so
// a tool finishing late still finds its entry.
internal sealed class ToolHistory
{
    const int Keep = Limits.History * 2;
    readonly List<Entry> _entries = [];
    readonly Dictionary<string, Entry> _byId = new(StringComparer.Ordinal);

    internal sealed class Entry
    {
        public required string Id;
        public required string Name;
        public string? Summary;
        public ToolStatus Status;
        public DateTimeOffset StartedAt;
        public DateTimeOffset? EndedAt;
        // The sub-agent that made the call, null for the main agent's: a permission prompt
        // names only the call it gates.
        public string? Agent;
    }

    public int Count => _entries.Count;

    public void Clear() { _entries.Clear(); _byId.Clear(); }

    public void Start(string id, string name, string? summary, DateTimeOffset at, string? agent = null)
    {
        if (_byId.TryGetValue(id, out var known))
        {
            // Seen twice (Codex writes a call in both its streams): keep the first, and
            // fill in what it lacked.
            known.Summary ??= summary;
            return;
        }
        var entry = new Entry { Id = id, Name = name, Summary = summary, Status = ToolStatus.Running, StartedAt = at, Agent = agent };
        _entries.Add(entry);
        _byId[id] = entry;
        while (_entries.Count > Keep)
        {
            _byId.Remove(_entries[0].Id);
            _entries.RemoveAt(0);
        }
    }

    // The first report of a call's end wins. Codex reports one call in both its streams,
    // and the response stream's output says nothing about success: letting it overwrite
    // a failure the event stream recorded showed failed commands as done.
    public bool End(string? id, bool succeeded, DateTimeOffset? at)
    {
        if (id is null || !_byId.TryGetValue(id, out var entry) || entry.Status != ToolStatus.Running) { return false; }
        entry.Status = succeeded ? ToolStatus.Done : ToolStatus.Failed;
        entry.EndedAt = at ?? entry.EndedAt;
        return true;
    }

    public bool IsRunning(string id) => _byId.TryGetValue(id, out var e) && e.Status == ToolStatus.Running;

    public bool AnyRunning => _entries.Any(e => e.Status == ToolStatus.Running);

    // mainOnly: the main agent's tools, leaving a live delegate's running.
    public void FailRunning(DateTimeOffset? at, bool mainOnly = false)
    {
        foreach (var e in _entries.Where(e => e.Status == ToolStatus.Running && (!mainOnly || e.Agent is null)))
        {
            e.Status = ToolStatus.Failed;
            e.EndedAt = at;
        }
    }

    public ToolCall? Current()
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Status == ToolStatus.Running) { return ToRecord(_entries[i]); }
        }
        return null;
    }

    public Entry? Find(string id) => _byId.GetValueOrDefault(id);

    public IReadOnlyList<ToolCall> Latest(int count) => [.. _entries.Skip(Math.Max(0, _entries.Count - count)).Select(ToRecord)];

    static ToolCall ToRecord(Entry e) => new()
    {
        Id = e.Id,
        Name = e.Name,
        Summary = e.Summary,
        Status = e.Status,
        StartedAt = e.StartedAt,
        EndedAt = e.EndedAt,
    };
}
