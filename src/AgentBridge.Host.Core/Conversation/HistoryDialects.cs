using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Conversation;

// What one read of a session's history knows beyond the turn it is building: the delegates it has
// seen start and what each is called, the main agent's task calls, whose tool calls are whose. One
// per request; turns are built oldest first, so a start is known before its report.
internal sealed class HistoryContext(IReadOnlyDictionary<string, string?> listed, IReadOnlyDictionary<string, string> calls, bool remoteApproval, IReadOnlyDictionary<string, string>? owners = null, IReadOnlySet<string>? sync = null, IReadOnlyDictionary<string, string>? parents = null)
{
    // What one read remembers, Keep entries of each at most (Newest): past that the oldest goes,
    // never the newest. Refusing new ones once full lost what the newest records said, which are the
    // ones a page shows: a permission's outcome, and whose a call was, so a delegate's approval read
    // as the main agent's (review of #686). What the session knows is kept apart, never dropped.
    const int Keep = 4096;

    // The main agent's own delegates, by id, with their names: those this read saw start, and those
    // the session lists now (its subagents with no parent), whose starts may be on an older page.
    readonly Newest<string?> _main = new(Keep, listed);
    readonly Newest<Run> _runs = new(Keep);
    readonly Newest<string?> _tasks = new(Keep);
    // Who made a call (a delegate's own calls), and which delegate a task call started: two maps,
    // since a nested delegate's task call is made by one delegate and starts another. The session
    // knows both, so an unstamped end, permission prompt or nested start names the same delegate
    // whatever page its call is on (found in review of #292).
    readonly Newest<string> _callAgent = new(Keep, owners);
    readonly Newest<string> _callDelegate = new(Keep, calls);
    readonly Newest<string> _permissions = new(Keep);
    // Delegates known to run synchronously, whose task call returning ends them: those this read
    // saw start, and those the session knows (BackgroundWork.SyncAgents), so it does not depend on
    // the page.
    readonly Newest<bool> _sync = new(Keep, sync?.Select(a => KeyValuePair.Create(a, true)));
    // The delegate each nested delegate was started by: this read's starts, and the session's.
    readonly Newest<string> _parents = new(Keep, parents);

    // A delegate's runs as the main agent hears of them within one turn, as BackgroundWork keeps
    // them live: a run ends once, whoever says so first, and a notice for a run already said to have
    // ended is owed to it, never spent on one a message has started since (a Codex wait, then its
    // notice). Within a turn only: a turn must read the same whatever page it is on, and a page
    // starting at it knows nothing of the turns before (found in review of #292).
    sealed class Run
    {
        public bool Working;
        public bool Said;
        public int Owed;
        // Claude's notices this turn may still report for it (RunNoticed): one for the run its start
        // began, and one for each message. A bound only once this turn saw it start (Begun): a run
        // begun in an earlier turn may have had any number of messages there (#830).
        public int Allowed = 1;
        public bool Begun;
        // The Claude notices this turn reported for it, their <usage> aside: one fired again is the
        // same run's, reported once (anthropics/claude-code#95742, #830).
        public readonly HashSet<string> Notices = new(StringComparer.Ordinal);
    }

    public void TurnBegins()
    {
        _runs.Clear();
        _walked = 0;
    }

    // How many delegates EndTurnOf may pass over in one turn. A delegate's end walks every
    // synchronous one below it, and ended again and again it walked them again: 60,000 ends of one
    // with 4,096 below it took 31 s for one turn (review of #686). Past this, an end withdraws only
    // its own delegate's questions and the turn says it was read in part.
    const int WalkBudget = 64 * Keep;
    int _walked;

    public bool RemoteApproval { get; } = remoteApproval;
    // What every ask_user this read meets may spend on its patterns, together (PatternBudget): each
    // with its own 250 ms, a page of slow patterns held a history worker for minutes (Engineering's
    // second-family review of #686). Past it, a pattern is one that can't be checked, as live.
    public PatternBudget Patterns { get; init; } = new();
    // The session's own thread (Codex), from its first record.
    public string? Thread { get; set; }

    public void TaskCalled(string callId, string? description) => _tasks.Set(callId, description);

    public string? TaskDescription(string? callId) => callId is not null ? _tasks.Get(callId) : null;

    public void CallBy(string callId, string agent) => _callAgent.Set(callId, agent);

    public string? AgentOfCall(string? callId) => callId is not null ? _callAgent.Get(callId) : null;

    public void CallStarted(string callId, string agent) => _callDelegate.Set(callId, agent);

    public string? DelegateOfCall(string? callId) => callId is not null ? _callDelegate.Get(callId) : null;

    public void Permission(string requestId, string questionId) => _permissions.Set(requestId, questionId);

    public string? QuestionOf(string? requestId) => requestId is not null ? _permissions.Get(requestId) : null;

    public bool IsMain(string agent) => _main.Contains(agent);

    public void KnowMode(string agent, bool background)
    {
        if (background) { _sync.Remove(agent); }
        else { _sync.Set(agent, true); }
    }

    public bool IsSync(string agent) => _sync.Contains(agent);

    public void StartedBy(string agent, string parent)
    {
        if (_parents.Get(agent) is { } was) { _children.GetValueOrDefault(was)?.Remove(agent); }
        if (_parents.Set(agent, parent) is { } dropped) { _children.GetValueOrDefault(dropped.Value)?.Remove(dropped.Key); }
        Child(agent, parent);
    }

    void Child(string agent, string parent)
    {
        if (!_children.TryGetValue(parent, out var children)) { _children[parent] = children = new HashSet<string>(StringComparer.Ordinal); }
        children.Add(agent);
    }

    // Each delegate's nested ones, from _parents, so a delegate's end walks only what is below it:
    // walking every synchronous delegate on each abort was quadratic as well (review of #686).
    Dictionary<string, HashSet<string>>? _childrenOf;
    Dictionary<string, HashSet<string>> _children
    {
        get
        {
            if (_childrenOf is null)
            {
                _childrenOf = new(StringComparer.Ordinal);
                foreach (var (agent, parent) in _parents.Entries)
                {
                    if (!_childrenOf.TryGetValue(parent, out var children)) { _childrenOf[parent] = children = new HashSet<string>(StringComparer.Ordinal); }
                    children.Add(agent);
                }
            }
            return _childrenOf;
        }
    }

    // A map that keeps what the session knows (its seed) whole, and of what this read adds at most
    // `keep` entries, dropping its oldest to take a new one. The seed is never dropped: it is what
    // makes a turn read the same whatever page it is on, and evicting it let thousands of delegates
    // on an earlier page of the same read drop a report a later turn read alone kept (review of
    // #686). Setting a key it holds keeps its place; one removed and set again is new. The order
    // holds stale keys of removed entries, which are passed over and pruned once it is twice the size.
    sealed class Newest<T>
    {
        readonly int _keep;
        readonly Dictionary<string, T> _seed = new(StringComparer.Ordinal);
        readonly Dictionary<string, (T Value, long Stamp)> _map = new(StringComparer.Ordinal);
        readonly Queue<(string Key, long Stamp)> _order = new();
        long _next;

        public Newest(int keep, IEnumerable<KeyValuePair<string, T>>? seed = null)
        {
            _keep = keep;
            foreach (var (key, value) in seed ?? []) { _seed[key] = value; }
        }

        public bool Contains(string key) => _map.ContainsKey(key) || _seed.ContainsKey(key);

        public T? Get(string key) => _map.TryGetValue(key, out var e) ? e.Value : _seed.TryGetValue(key, out var s) ? s : default;

        public IEnumerable<(string Key, T Value)> Entries =>
            _seed.Where(s => !_map.ContainsKey(s.Key)).Select(s => (s.Key, s.Value)).Concat(_map.Select(e => (e.Key, e.Value.Value)));

        // The entry it dropped to make room, if any.
        public KeyValuePair<string, T>? Set(string key, T value)
        {
            if (_seed.ContainsKey(key))
            {
                _seed[key] = value;
                return null;
            }
            if (_map.TryGetValue(key, out var held))
            {
                _map[key] = (value, held.Stamp);
                return null;
            }
            KeyValuePair<string, T>? dropped = null;
            while (_map.Count >= _keep && _order.TryDequeue(out var oldest))
            {
                if (_map.TryGetValue(oldest.Key, out var e) && e.Stamp == oldest.Stamp)
                {
                    _map.Remove(oldest.Key);
                    dropped = KeyValuePair.Create(oldest.Key, e.Value);
                }
            }
            var stamp = _next++;
            _map[key] = (value, stamp);
            _order.Enqueue((key, stamp));
            if (_order.Count > 2 * _keep)
            {
                var live = _order.Where(o => _map.TryGetValue(o.Key, out var e) && e.Stamp == o.Stamp).ToList();
                _order.Clear();
                foreach (var o in live) { _order.Enqueue(o); }
            }
            return dropped;
        }

        // An explicit removal takes the key from the seed too.
        public void Remove(string key)
        {
            _map.Remove(key);
            _seed.Remove(key);
        }

        public void Clear()
        {
            _seed.Clear();
            _map.Clear();
            _order.Clear();
        }
    }

    // A delegate's turn ended for good: what it asked, and what every synchronous delegate it was
    // waiting on asked, as far down as a background one, is asked of no one, as live
    // (BackgroundWork.EndTurnOf). Only the direct delegate's was withdrawn, so a nested one's
    // approval stayed unknown in the latest turn while live dropped it (#789).
    public void EndTurnOf(TurnBuilder turn, string root, DateTimeOffset at)
    {
        turn.Withdrawn(root, at);
        // Down from the root through synchronous delegates only, at most 64 deep, as before.
        var level = new List<string> { root };
        var seen = new HashSet<string>(StringComparer.Ordinal) { root };
        for (var depth = 0; depth < 64 && level.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var parent in level)
            {
                if (!_children.TryGetValue(parent, out var children)) { continue; }
                foreach (var child in children)
                {
                    if (++_walked > WalkBudget)
                    {
                        turn.Truncated = true;
                        return;
                    }
                    if (!_sync.Contains(child) || !seen.Add(child)) { continue; }
                    turn.Withdrawn(child, at);
                    next.Add(child);
                }
            }
            level = next;
        }
    }

    public void Started(TurnBuilder turn, string agent, string? name, SubagentKind kind, DateTimeOffset at)
    {
        // The session's name for it first, as a report's: the task call that gave the name may be
        // on an older page, and the start's own description is not always the same (found in
        // review of #292).
        if (listed.TryGetValue(agent, out var known) && known is not null) { name = known; }
        _main.Set(agent, name ?? _main.Get(agent));
        if (RunOf(agent) is { } run) { (run.Working, run.Said, run.Owed, run.Allowed, run.Begun) = (true, false, 0, 1, true); }
        turn.Delegate(new DelegateEvent { Agent = agent, Event = DelegateEventKind.Started, Name = name, Kind = kind }, at);
    }

    // A delegate's run began again (woken by a message): its next end is reported again.
    public void Woken(string agent)
    {
        if (_main.Contains(agent) && RunOf(agent) is { Working: false } run) { (run.Working, run.Said) = (true, false); }
    }

    // A delegate's run ended, said by the run's own end (Copilot's subagent.completed or .failed, a
    // Codex wait returning its state): reported unless this run's end was already, and a notice
    // that says it again is owed to it.
    public void Ended(TurnBuilder turn, string agent, SubagentOutcome outcome, DateTimeOffset at)
    {
        if (!_main.Contains(agent) || RunOf(agent) is not { } run) { return; }
        // The same end said again (a second wait on a run already reported) owes nothing more: owed,
        // it would swallow the next run's notice (found in review of #292).
        if (!run.Working && run.Said) { return; }
        Report(turn, agent, run, outcome, at);
        run.Owed++;
    }

    // A notice of a delegate's end (Copilot's agent_idle, Claude's task notification, Codex's
    // subagent notification): spent on a run already said to have ended if one is owed, else it
    // ends the run, once.
    public void Noticed(TurnBuilder turn, string agent, SubagentOutcome outcome, DateTimeOffset at)
    {
        if (!_main.Contains(agent) || RunOf(agent) is not { } run) { return; }
        if (run.Owed > 0) { run.Owed--; return; }
        if (run.Working || !run.Said) { Report(turn, agent, run, outcome, at); }
    }

    // A message to a Claude delegate (SendMessage) starts another run, even while one is going or
    // its notice is still to come: one more notice may report.
    public void Messaged(string agent)
    {
        if (_main.Contains(agent) && RunOf(agent) is { } run) { run.Allowed++; }
    }

    // Claude's notice of a delegate's end, the only way Claude says one. A message can wake the
    // delegate after one run stopped and before that run's notice was delivered, so the next
    // notice ends the run the message started: spending it on the run before dropped the resumed
    // run's report and outcome (found in review of #292). Claude also fires a run's notice again,
    // hours later (anthropics/claude-code#95742), which live takes once (BackgroundWork.AgentIdle):
    // reported, a stale "completed" would follow a run's "failed" and repeats would push other
    // delegates' parts past the turn's cap. So a turn reports each notice once, its <usage> aside,
    // and no more than one for each run it can hold (Run.Allowed) when it saw the run start; a run
    // begun in an earlier turn may have had any number of runs since, so there only the repeats are
    // dropped (#830). Both are counted from the turn's own records, so it reads the same on every
    // page. A notice fired again in a later turn is reported again there: a turn knows nothing of
    // the ones before. Live tells the runs apart by when each notice was queued
    // (ClaudeParser.Delivered); a turn cannot, as the queue may be in an earlier one.
    public void RunNoticed(TurnBuilder turn, string agent, SubagentOutcome outcome, string notice, DateTimeOffset at)
    {
        if (!_main.Contains(agent) || RunOf(agent) is not { } run || run.Begun && run.Allowed <= 0) { return; }
        if (!run.Notices.Add(WithoutUsage(notice))) { return; }
        run.Allowed--;
        Report(turn, agent, run, outcome, at);
    }

    static string WithoutUsage(string notice)
    {
        var start = notice.IndexOf("<usage>", StringComparison.Ordinal);
        var end = start < 0 ? -1 : notice.IndexOf("</usage>", start, StringComparison.Ordinal);
        return end < 0 ? notice : string.Concat(notice.AsSpan(0, start), notice.AsSpan(end + "</usage>".Length));
    }

    void Report(TurnBuilder turn, string agent, Run run, SubagentOutcome outcome, DateTimeOffset at)
    {
        (run.Working, run.Said) = (false, true);
        // The session's name for it first, which is the same whatever page this is.
        var name = listed.TryGetValue(agent, out var known) && known is not null ? known : _main.Get(agent);
        turn.Delegate(new DelegateEvent { Agent = agent, Event = DelegateEventKind.Reported, Name = name, Outcome = outcome }, at);
    }

    Run? RunOf(string agent)
    {
        if (_runs.Get(agent) is { } run) { return run; }
        run = new Run();
        _runs.Set(agent, run);
        return run;
    }
}

// One agent's transcript as history reads it (docs/protocol/v1-history.md, Where a host gets each
// part). Which records start a turn is exactly what moves activity.userMessage in that agent's
// parser, by the same predicate, so a turn's id here is the id activity.turn gives it.
internal abstract class HistoryDialect
{
    public static HistoryDialect? For(AgentKind agent) => agent switch
    {
        AgentKind.Copilot => new CopilotHistory(),
        AgentKind.Claude => new ClaudeHistory(),
        AgentKind.Codex => new CodexHistory(),
        _ => null,
    };

    // What a line that may start a turn carries: only those are parsed while paging back.
    public abstract TurnMarks Marks { get; }

    public bool MayStart(ReadOnlySpan<byte> line) => Marks.MayStart(line);

    // Whether a parsed record starts a turn, and with what prompt.
    public abstract HistoryPrompt? Start(JsonElement e);

    // A byte search: could the line add anything to a turn? Lines that cannot are never parsed.
    public abstract bool Wants(ReadOnlySpan<byte> line);

    public abstract void Apply(JsonElement e, DateTimeOffset at, TurnBuilder turn, HistoryContext context);

    // What the transcript's first records say of the session (Codex's own thread).
    public virtual void First(JsonElement e, HistoryContext context) { }

    // A turn is about to be read: nothing a dialect kept from the turn read before it holds.
    public virtual void TurnBegins() { }

    protected static bool Has(ReadOnlySpan<byte> line, ReadOnlySpan<byte> marker) => line.IndexOf(marker) >= 0;

    public static HistoryPrompt Prompt(string text, UserMessageFrom? from = null, string? label = null)
    {
        var kept = Limits.KeepStart(text, HistoryLimits.Prompt)!;
        return new HistoryPrompt { Text = kept, Truncated = kept.Length < text.Length ? true : null, From = from, Label = label };
    }
}

internal sealed class CopilotHistory : HistoryDialect
{
    // The error that ended the turn being read, as CopilotParser keeps it for its notice (#846).
    string? _turnError;

    public override TurnMarks Marks => TurnMarks.Copilot;

    // Each turn's error is its own. One request reads its turns oldest first, and a turn longer
    // than TurnBytes is read only at its end, past its turn_start: its notice took the older
    // turn's error, so the sentence differed by page (review of #686). Unread, it is the generic
    // one, as a notice in the parser's tail is (CopilotParser, the tail's start).
    public override void TurnBegins() => _turnError = null;

    public override HistoryPrompt? Start(JsonElement e) =>
        CopilotParser.TurnStart(e) is { } p ? Prompt(p.Text, p.From, p.Label) : null;

    public override bool Wants(ReadOnlySpan<byte> line) =>
        Has(line, "\"assistant.message\""u8) || Has(line, "\"tool.execution_start\""u8) || Has(line, "\"tool.execution_complete\""u8)
        || Has(line, "\"permission.requested\""u8) || Has(line, "\"permission.completed\""u8) || Has(line, "\"human_response.recorded\""u8)
        || Has(line, "\"subagent.started\""u8) || Has(line, "\"subagent.completed\""u8) || Has(line, "\"subagent.failed\""u8)
        || Has(line, "\"agent_idle\""u8) || Has(line, "\"abort\""u8) || Has(line, "\"session.shutdown\""u8) || Has(line, "\"user.message\""u8)
        || Has(line, "\"session.error\""u8) || Has(line, "\"assistant.turn_start\""u8);

    public override void Apply(JsonElement e, DateTimeOffset at, TurnBuilder turn, HistoryContext context)
    {
        var data = Json.Obj(e, "data") ?? default;
        var agent = Json.Str(e, "agentId") is { Length: > 0 } a ? a : null;
        switch (Json.Str(e, "type"))
        {
            case "assistant.message" when agent is null:
                if (Text.NonBlank(Json.Str(data, "reasoningText")) is { } reasoning) { turn.Reasoning(reasoning, at); }
                // As activity shows it: the CLI's turn-error notice as the host's sentence for the
                // error that ended the turn, none of its words (#840, #841, #846).
                if (CopilotParser.MainText(data, _turnError) is { } content) { turn.Response(content, at); }
                break;
            // An error that ends the main agent's turn, as live reads it (AgentErrors.Copilot, then
            // SessionState.FailTurn): what it was running fails and what it asked is cancelled
            // (#857), and its notice names it (#846).
            case "session.error" when agent is null:
                if (AgentErrors.Copilot(data, at) is { } failure)
                {
                    _turnError = failure.Message;
                    turn.Failed(at);
                }
                break;
            case "assistant.turn_start" when agent is null:
                _turnError = null;
                break;
            // A delegate's first message is its prompt; a later one wakes it for another run.
            case "user.message" when agent is not null:
                context.Woken(agent);
                break;
            case "tool.execution_start":
                {
                    var id = Json.Str(data, "toolCallId");
                    var name = Json.Str(data, "toolName");
                    if (id is null || name is null) { break; }
                    var arguments = Json.Get(data, "arguments");
                    if (name == "task") { context.TaskCalled(id, arguments is { ValueKind: JsonValueKind.Object } args ? Text.NonBlank(Json.Str(args, "description")) : null); }
                    if (agent is not null)
                    {
                        // A delegate's call is its own work, not the main agent's; remembered for
                        // a permission prompt that names only the call, and for a task call's
                        // delegate being that delegate's. What it asks is still asked of the
                        // person, as live (status rule 2): the question is kept, with whose it is.
                        context.CallBy(id, agent);
                        if (name == "ask_user" && arguments is { } asked) { turn.Asked(QuestionMapper.FromCopilotAskUser(id, asked, at, context.Patterns) with { Agent = agent }, at); }
                        break;
                    }
                    turn.ToolStarted(id, name, ToolSummary.From(arguments, command: false), at);
                    if (name == "ask_user" && arguments is { } ask) { turn.Asked(QuestionMapper.FromCopilotAskUser(id, ask, at, context.Patterns), at); }
                    break;
                }
            // Anyone's: a delegate's call ending answers its question as the main agent's does.
            case "tool.execution_complete":
                {
                    var id = Json.Str(data, "toolCallId");
                    var failed = Json.Bool(data, "success") == false || Json.Get(data, "error") is not null;
                    turn.ToolEnded(id, !failed, at);
                    // A synchronous delegate's task call returning ends it, failed or not
                    // (BackgroundWork.TaskCallDone): what it was still asking is asked of no one,
                    // as live, instead of left pending (found in review of #292).
                    // Failed, the synchronous delegates it was waiting on go with it.
                    if (context.DelegateOfCall(id) is { } ended && context.IsSync(ended))
                    {
                        if (failed) { context.EndTurnOf(turn, ended, at); }
                        else { turn.Withdrawn(ended, at); }
                    }
                    if (id is not null && turn.Pending(id))
                    {
                        var result = Json.Obj(data, "result") is { } r ? Json.Str(r, "content") : null;
                        turn.Resolved(id, failed ? QuestionOutcome.Cancelled : QuestionOutcome.Answered, at, result);
                    }
                    break;
                }
            case "human_response.recorded":
                turn.Resolved(Json.Str(data, "toolCallId"), QuestionOutcome.Answered, at, Json.Obj(data, "response") is { } response ? AnswerText(Json.Get(response, "content")) : null);
                break;
            case "permission.requested":
                {
                    if (CopilotPermission.Describe(data) is not { } prompt) { break; }
                    var by = agent ?? context.AgentOfCall(prompt.ToolCallId);
                    context.Permission(prompt.RequestId, prompt.QuestionId);
                    turn.Asked(QuestionMapper.Approval(prompt.QuestionId, prompt.Message, at, atMachine: !context.RemoteApproval || prompt.AtMachine is not null) with { Agent = by }, at);
                    break;
                }
            case "permission.completed":
                {
                    var kind = Json.Obj(data, "result") is { } result ? Json.Str(result, "kind") : null;
                    var outcome = kind is null ? QuestionOutcome.Unknown
                        : kind.StartsWith("approved", StringComparison.Ordinal) ? QuestionOutcome.Approved
                        : kind.StartsWith("denied", StringComparison.Ordinal) ? QuestionOutcome.Denied
                        : QuestionOutcome.Unknown;
                    turn.Resolved(context.QuestionOf(Json.Str(data, "requestId")), outcome, at);
                    break;
                }
            // Only the main agent's own delegates: a nested one's start names its parent, or its
            // task call was made by a delegate (the parent then is only that call's stamp).
            case "subagent.started" when agent is not null:
                {
                    var call = Json.Str(data, "toolCallId");
                    context.KnowMode(agent, Json.Str(data, "executionMode") == "background");
                    var parentId = Json.Str(data, "parentId");
                    var parented = parentId is { Length: > 0 };
                    if ((parented ? parentId : context.AgentOfCall(call)) is { } parent) { context.StartedBy(agent, parent); }
                    if (call is not null)
                    {
                        var nested = parented || context.AgentOfCall(call) is not null;
                        context.CallStarted(call, agent);
                        if (nested) { break; }
                    }
                    if (parented) { break; }
                    var name = DelegateName.Clean(context.TaskDescription(call)) ?? DelegateName.Clean(Json.Str(data, "agentDescription"))
                        ?? DelegateName.Clean(Json.Str(data, "agentDisplayName"))
                        ?? DelegateName.Clean(Json.Str(data, "agentType") ?? Json.Str(data, "agentName"));
                    context.Started(turn, agent, name, Json.Str(data, "executionMode") == "background" ? SubagentKind.Background : SubagentKind.Task, at);
                    break;
                }
            case "subagent.completed":
                if ((agent ?? context.DelegateOfCall(Json.Str(data, "toolCallId"))) is { } done) { context.Ended(turn, done, SubagentOutcome.Done, at); }
                break;
            case "subagent.failed":
                if ((agent ?? context.DelegateOfCall(Json.Str(data, "toolCallId"))) is { } lost)
                {
                    context.Ended(turn, lost, SubagentOutcome.Failed, at);
                    context.EndTurnOf(turn, lost, at);
                }
                break;
            case "system.notification" when Json.Obj(data, "kind") is { } kind && Json.Str(kind, "type") == "agent_idle" && Json.Str(kind, "agentId") is { Length: > 0 } idle:
                context.Noticed(turn, idle, SubagentOutcome.Done, at);
                break;
            case "abort" or "session.shutdown" when agent is null:
                turn.Abandoned(at);
                break;

            // A delegate's own abort or shutdown: what it was asking is asked of no one, as live.
            case "abort" or "session.shutdown":
                context.EndTurnOf(turn, agent!, at);
                break;
        }
    }

    // A form's answer as Copilot recorded it: text as it is, a value per field one per line.
    static string? AnswerText(JsonElement? content)
    {
        switch (content)
        {
            case { ValueKind: JsonValueKind.String } s:
                return s.GetString();
            case { ValueKind: JsonValueKind.Object } o:
                {
                    var sb = new StringBuilder();
                    foreach (var p in o.EnumerateObject())
                    {
                        if (sb.Length > 0) { sb.Append('\n'); }
                        sb.Append(p.Name).Append(": ").Append(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText());
                        if (sb.Length > HistoryLimits.Answer) { break; }
                    }
                    return sb.ToString();
                }
            default:
                return null;
        }
    }
}

internal sealed class ClaudeHistory : HistoryDialect
{
    // A tool result is never a prompt, and is most of the user entries.
    public override TurnMarks Marks => TurnMarks.Claude;

    public override HistoryPrompt? Start(JsonElement e) => ClaudeParser.TurnStart(e) is { } text ? Prompt(text) : null;

    public override bool Wants(ReadOnlySpan<byte> line) => Has(line, "\"assistant\""u8) || Has(line, "\"user\""u8);

    public override void Apply(JsonElement e, DateTimeOffset at, TurnBuilder turn, HistoryContext context)
    {
        if (Json.Bool(e, "isSidechain") == true || Json.Bool(e, "isMeta") == true) { return; }
        var message = Json.Obj(e, "message");
        switch (Json.Str(e, "type"))
        {
            case "user":
                {
                    if (message is { } m && Json.Get(m, "content") is { ValueKind: JsonValueKind.String } s && s.GetString() is { } said)
                    {
                        if (ClaudeParser.IsNotice(e, said))
                        {
                            if (ClaudeParser.Tag(said, "task-id") is { } task)
                            {
                                context.RunNoticed(turn, task, ClaudeParser.Tag(said, "status") == "completed" ? SubagentOutcome.Done : SubagentOutcome.Failed, said, at);
                            }
                            break;
                        }
                        if (ClaudeParser.IsInterrupt(said)) { turn.Abandoned(at); }
                        break;
                    }
                    foreach (var block in Blocks(message).Where(b => Json.Str(b, "type") == "tool_result"))
                    {
                        var id = Json.Str(block, "tool_use_id");
                        var error = Json.Bool(block, "is_error") == true;
                        turn.ToolEnded(id, !error, at);
                        if (id is not null && turn.Pending(id)) { turn.Resolved(id, error ? QuestionOutcome.Cancelled : QuestionOutcome.Answered, at, ResultText(block)); }
                    }
                    if (Json.Obj(e, "toolUseResult") is { } result && Json.Str(result, "status") == "async_launched" && Text.NonBlank(Json.Str(result, "agentId")) is { } agent)
                    {
                        context.Started(turn, agent, DelegateName.Clean(Json.Str(result, "description")), SubagentKind.Background, at);
                    }
                    if (ClaudeParser.Prompt(e) is { } text && ClaudeParser.IsInterrupt(text)) { turn.Abandoned(at); }
                    break;
                }
            case "assistant":
                {
                    var key = message is { } msg ? Json.Str(msg, "id") : null;
                    // As live shows it (ClaudeParser.Assistant): an API error as the host's sentence, none of its words (#867).
                    var failure = AgentErrors.Claude(e, at);
                    foreach (var block in Blocks(message))
                    {
                        switch (Json.Str(block, "type"))
                        {
                            case "thinking" when Text.NonBlank(Json.Str(block, "thinking")) is { } thinking:
                                turn.Reasoning(thinking, at);
                                break;
                            case "text" when Text.NonBlank(Json.Str(block, "text")) is { } text:
                                turn.Response(failure?.Message ?? text, at, key);
                                break;
                            case "tool_use":
                                {
                                    var id = Json.Str(block, "id");
                                    var name = Json.Str(block, "name");
                                    if (id is null || name is null) { break; }
                                    var input = Json.Get(block, "input");
                                    turn.ToolStarted(id, name, ToolSummary.From(input, command: false), at);
                                    if (name == "AskUserQuestion" && input is { } i) { turn.Asked(QuestionMapper.FromClaudeAskUserQuestion(id, i, at), at); }
                                    if (name == "SendMessage" && input is { ValueKind: JsonValueKind.Object } sent && Json.Str(sent, "to") is { } to) { context.Messaged(to); }
                                    break;
                                }
                        }
                    }
                    if (failure is not null) { turn.Failed(at); }
                    break;
                }
        }
    }

    static string? ResultText(JsonElement block) => Json.Get(block, "content") switch
    {
        { ValueKind: JsonValueKind.String } s => s.GetString(),
        { ValueKind: JsonValueKind.Array } a => string.Join('\n', a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object && Json.Str(x, "type") == "text").Select(x => Json.Str(x, "text"))),
        _ => null,
    };

    static IEnumerable<JsonElement> Blocks(JsonElement? message)
    {
        if (message is not { } m || Json.Arr(m, "content") is not { } content) { yield break; }
        foreach (var b in content.EnumerateArray())
        {
            if (b.ValueKind == JsonValueKind.Object) { yield return b; }
        }
    }
}

internal sealed class CodexHistory : HistoryDialect
{
    public override TurnMarks Marks => TurnMarks.Codex;

    public override HistoryPrompt? Start(JsonElement e) => CodexParser.TurnStart(e) is { } text ? Prompt(text) : null;

    public override bool Wants(ReadOnlySpan<byte> line) => Has(line, "\"event_msg\""u8) || Has(line, "\"response_item\""u8);

    public override void First(JsonElement e, HistoryContext context)
    {
        if (Json.Str(e, "type") == "session_meta" && Json.Obj(e, "payload") is { } p) { context.Thread ??= Text.NonBlank(Json.Str(p, "id")); }
    }

    public override void Apply(JsonElement e, DateTimeOffset at, TurnBuilder turn, HistoryContext context)
    {
        var p = Json.Obj(e, "payload") ?? default;
        var reply = CodexReplyIds.Read(e);
        turn.ValidateReplyScope(reply);
        switch (Json.Str(e, "type"))
        {
            case "event_msg":
                Event(p, at, turn, context, reply);
                break;
            case "response_item":
                switch (Json.Str(p, "type"))
                {
                    case "message" when Json.Str(p, "role") == "user":
                        Notification(p, at, turn, context);
                        break;
                    // The same reply and reasoning as the event stream's, in rollouts that write
                    // both: said once (TurnBuilder.Said).
                    case "message" when Json.Str(p, "role") == "assistant" && CodexParser.OutputText(p) is { } text:
                        turn.Said(HistoryPartKind.Response, text, at, reply);
                        break;
                    case "reasoning" when Json.Arr(p, "summary") is { } summary:
                        foreach (var s in summary.EnumerateArray())
                        {
                            if (Text.NonBlank(s.ValueKind == JsonValueKind.String ? s.GetString() : Json.Str(s, "text")) is { } said) { turn.Said(HistoryPartKind.Reasoning, said, at); }
                        }
                        break;
                    case "web_search_call" when (Json.Str(p, "id") ?? Json.Str(p, "call_id")) is { } search:
                        Started(turn, search, "web_search", ToolSummary.From(Json.Obj(p, "action"), command: false), at);
                        turn.ToolEnded(search, true, at);
                        break;
                    case "function_call":
                        Started(turn, Json.Str(p, "call_id"), Json.Str(p, "name") ?? "function", ToolSummary.From(Json.Get(p, "arguments"), command: false), at);
                        break;
                    case "custom_tool_call":
                        Started(turn, Json.Str(p, "call_id"), Json.Str(p, "name") ?? "tool", ToolSummary.From(Json.Get(p, "input"), command: false), at);
                        break;
                    case "local_shell_call":
                        Started(turn, Json.Str(p, "call_id") ?? Json.Str(p, "id"), "shell", ToolSummary.From(Json.Obj(p, "action"), command: false), at);
                        break;
                    case "function_call_output" or "custom_tool_call_output":
                        turn.ToolEnded(Json.Str(p, "call_id"), true, at);
                        break;
                }
                break;
        }
    }

    static void Event(JsonElement p, DateTimeOffset at, TurnBuilder turn, HistoryContext context, CodexReplyKey reply)
    {
        switch (Json.Str(p, "type"))
        {
            case "task_started":
                turn.ReplyScope(false);
                break;
            case "agent_message" when Text.NonBlank(Json.Str(p, "message")) is { } text:
                turn.Said(HistoryPartKind.Response, text, at);
                break;
            case "agent_reasoning" when Text.NonBlank(Json.Str(p, "text")) is { } text:
                turn.Said(HistoryPartKind.Reasoning, text, at);
                break;
            // The turn's final reply, which the live parser takes over any said before it.
            case "task_complete" when Text.NonBlank(Json.Str(p, "last_agent_message")) is { } text:
                turn.Said(HistoryPartKind.Response, text, at);
                break;
            case "turn_aborted":
                turn.Abandoned(at);
                break;
            case "exec_command_begin":
                Started(turn, Json.Str(p, "call_id"), "shell", ToolSummary.From(p, command: false), at);
                break;
            case "exec_command_end":
                turn.ToolEnded(Json.Str(p, "call_id"), Json.Int(p, "exit_code") is null or 0, at);
                break;
            case "patch_apply_begin":
                Started(turn, Json.Str(p, "call_id"), "apply_patch", CodexParser.Files(p), at);
                break;
            case "patch_apply_end":
                turn.ToolEnded(Json.Str(p, "call_id"), Json.Bool(p, "success") != false, at);
                break;
            case "mcp_tool_call_begin":
                {
                    var invocation = Json.Obj(p, "invocation") ?? default;
                    var name = string.Join('.', new[] { Json.Str(invocation, "server"), Json.Str(invocation, "tool") }.Where(x => x is not null));
                    Started(turn, Json.Str(p, "call_id"), name.Length == 0 ? "mcp" : name, ToolSummary.From(Json.Get(invocation, "arguments"), command: false), at);
                    break;
                }
            case "mcp_tool_call_end":
                turn.ToolEnded(Json.Str(p, "call_id"), Json.Obj(p, "result") is not { } r || Json.Get(r, "Err") is null, at);
                break;
            case "exec_approval_request" when Json.Str(p, "call_id") is { } id:
                turn.Asked(CodexParser.ApprovalQuestion(id, "Allow **Codex** to run a command?", Json.Str(p, "reason"), ToolSummary.From(p), at), at);
                break;
            case "apply_patch_approval_request" when Json.Str(p, "call_id") is { } id:
                turn.Asked(CodexParser.ApprovalQuestion(id, "Allow **Codex** to change files?", Json.Str(p, "reason"), CodexParser.Files(p), at), at);
                break;
            case "item_completed" when Json.Obj(p, "item") is { } item:
                switch (Json.Str(item, "type"))
                {
                    case "AgentMessage" when CodexParser.ContentText(item) is { } text:
                        turn.Said(HistoryPartKind.Response, text, at, reply);
                        break;
                    case "Reasoning" when Json.Arr(item, "summary_text") is { } summary:
                        foreach (var s in summary.EnumerateArray())
                        {
                            if (s.ValueKind == JsonValueKind.String && Text.NonBlank(s.GetString()) is { } said) { turn.Said(HistoryPartKind.Reasoning, said, at); }
                        }
                        break;
                    case "CommandExecution":
                        {
                            var id = Json.Str(item, "id");
                            Started(turn, id, "shell", ToolSummary.From(item, command: false), at);
                            if (Json.Str(item, "status") is { } status and not "in_progress") { turn.ToolEnded(id, status == "completed" && Json.Int(item, "exit_code") is null or 0, at); }
                            break;
                        }
                    case "CollabAgentToolCall":
                        Collab(item, at, turn, context);
                        break;
                }
                break;
        }
    }

    // A call starting means the approval it waited for was given.
    static void Started(TurnBuilder turn, string? id, string name, string? summary, DateTimeOffset at)
    {
        if (id is null) { return; }
        turn.ToolStarted(id, name, summary, at);
        turn.Resolved(id, QuestionOutcome.Approved, at);
    }

    // One multi-agent call, as CodexParser.Collab reads it live: the delegates it started, woke or
    // closed, and how each stood as it returned, which is the main agent hearing how a run ended.
    static void Collab(JsonElement item, DateTimeOffset at, TurnBuilder turn, HistoryContext context)
    {
        // Only the session's own: one a sub-agent called is that sub-agent's.
        var sender = Text.NonBlank(Json.Str(item, "sender_thread_id"));
        if (sender is not null && context.Thread is not null && sender != context.Thread) { return; }
        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (Json.Arr(item, "receiver_agents") is { } agents)
        {
            foreach (var a in agents.EnumerateArray())
            {
                if (a.ValueKind == JsonValueKind.Object && Text.NonBlank(Json.Str(a, "thread_id")) is { } id)
                {
                    names[id] = DelegateName.Clean(Json.Str(a, "agent_nickname")) ?? DelegateName.Clean(Json.Str(a, "agent_role"));
                }
            }
        }
        if (Json.Arr(item, "receiver_thread_ids") is { } ids)
        {
            foreach (var x in ids.EnumerateArray())
            {
                if (x.ValueKind == JsonValueKind.String && x.GetString() is { Length: > 0 } id) { names.TryAdd(id, null); }
            }
        }
        // A call that failed did what it says to no one; the states it reports still hold.
        switch (Json.Str(item, "status") == "failed" ? null : Json.Str(item, "tool"))
        {
            case "spawn_agent":
                foreach (var (id, name) in names) { context.Started(turn, id, name, SubagentKind.Background, at); }
                break;
            // Input wakes a delegate for another run; its state as the call returned says
            // nothing of how that run will go.
            case "send_input" or "resume_agent" or "send_message" or "followup_task":
                foreach (var id in names.Keys) { context.Woken(id); }
                return;
            case "close_agent":
                return;
        }
        if (Json.Obj(item, "agents_states") is { } states)
        {
            foreach (var s in states.EnumerateObject())
            {
                if (CodexParser.StopOf(s.Value) is { } outcome) { context.Ended(turn, s.Name, outcome, at); }
            }
        }
    }

    static void Notification(JsonElement p, DateTimeOffset at, TurnBuilder turn, HistoryContext context)
    {
        if (CodexParser.ReadNotification(p) is { } n) { context.Noticed(turn, n.Agent, n.Outcome, at); }
    }
}
