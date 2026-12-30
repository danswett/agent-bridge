using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Core.Discovery;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Host.Core.Transcripts;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core;

// One live session: its transcript reader, parser and accumulated state, and how it is
// turned into the contract's Session.
internal sealed class SessionTracker
{
    readonly SessionSourceOptions _options;
    readonly TimeProvider _time;
    readonly string? _hostId;
    (long? Bytes, string? Unavailable)? _transcriptSize;
    // Q8's read of #8458 (P1-1): how far this tracker's last pass parsed the transcript, set only when that read succeeded and covered the
    // whole file; null otherwise. A stat taken before a failed read is not a reading (KeeperTurnWatch.Current).
    // Nor is one since the transcript was read anew (emptied or replaced: Q8 at dfb20a52) until its own events date the status (_undated).
    // A new read epoch marks that reset even when the read then fails (Q17 at f04588e9), so a later unchanged pass stays undated.
    internal long? TranscriptConsumed { get => _undated || _parser.Malformed ? null : field; private set; }
    // The bytes just before TranscriptConsumed, so a same-size rewrite is not taken for that reading (KeeperTurnWatch.Current).
    internal byte[]? TranscriptAnchor { get; private set; }
    byte[]? _anchor;
    bool _undated;
    Guid _epoch;
    TranscriptObservation? _transcriptObservation;
    readonly SessionState _state = new();
    readonly TranscriptParser _parser;
    readonly AssistantReceiptSink? _receiptSink;
    readonly MainTextReadIssuer? _mainTextIssuer;
    MainTextPublication? _observedMainText;
    MainTextEnvelope? _candidateMainText;
    Guid? _mainEpoch;
    string? _mainLineage;
    long _mainPosition;
    TranscriptTail? _tail;
    ClaudeSubagents? _subagents;
    Workspace? _workspace;
    (DateTime, long) _workspaceStamp;
    SessionStatus? _lastStatus;
    DateTimeOffset _lastSince;
    SessionStatus? _lastTurnStatus;
    string? _lastShown;
    DateTimeOffset? _lastUpdatedAt;
    IReadOnlyList<Subagent>? _lastSubagents;
    (long? Bytes, string? Unavailable, TranscriptObservation? Observation)? _lastTranscript;
    DateTimeOffset _firstSeen;
    // The last session built, and the nested agents' records it was built with.
    Session? _built;
    // The restore boundary the last build was made with (QuestionsFrom).
    DateTimeOffset? _builtFrom;
    // The boundary the hook status was last looked at with, and the interrupted run's hook status
    // time it found, if any.
    DateTimeOffset? _hookFrom;
    (DateTimeOffset At, string? Tool)? _staleHook;
    // The id of the prompt the host held (#1003 C1) when last looked at.
    string? _heldId;
    // The restore boundary the session last built set the interrupted run's questions aside by.
    public DateTimeOffset? BuiltFrom => _builtFrom;
    IReadOnlyList<ClaudeSubagents.Record> _nested = [];
    // What the last build asked Stalled, while the session could be called Not responding: null
    // when it could not (not working, or already showing another attention).
    (SessionStatus Effective, DateTimeOffset? LastEvent, bool Background, IReadOnlyList<Subagent>? Subagents, int? More)? _stall;

    public SessionTracker(DiscoveredSession discovered, SessionSourceOptions options, TimeProvider time, string? hostId = null,
        MainTextReadIssuer? mainTextIssuer = null, AssistantMessageJournal? assistantJournal = null)
    {
        _options = options;
        _time = time;
        _hostId = hostId;
        _mainTextIssuer = mainTextIssuer;
        Discovered = discovered;
        _firstSeen = time.GetUtcNow();
        _parser = discovered.Agent switch
        {
            AgentKind.Copilot => new CopilotParser(_state, time, options.CopilotRemoteApproval, options.EscapedApproval),
            AgentKind.Claude => new ClaudeParser(_state, time),
            _ => new CodexParser(_state, time),
        };
        if (mainTextIssuer is not null) { _parser.MainTextPublished += ObserveMainText; }
        _parser.PromptRead += prompt =>
        {
            ReadPrompts.Add(prompt);
            _promptChars += prompt.Text.Length;
            // Bounded by count and size; a prompt is dropped whole, never cut, and the newest kept (its mismatch blocks a false label).
            while (ReadPrompts.Count > HistoryLimits.Kept || (_promptChars > PromptChars && ReadPrompts.Count > 1))
            { _promptChars -= ReadPrompts[0].Text.Length; ReadPrompts.RemoveAt(0); PromptsDiscarded = true; }
        };
        _parser.PromptsLost += () => PromptsDiscarded = true;
        if (assistantJournal is not null && discovered.Agent == AgentKind.Copilot)
        {
            _receiptSink = new(discovered.Id, assistantJournal, _parser, options.Log ?? (_ => { }));
        }
    }

    const long PromptChars = (long)HistoryLimits.Kept * HistoryLimits.Prompt;
    long _promptChars; bool _readFromStart;

    public DiscoveredSession Discovered { get; private set; }
    public bool TranscriptRead { get; private set; }
    public bool TranscriptComplete { get; private set; }
    // Part of the transcript was not applied (TranscriptTail.Dropped, or a record the parser could not read).
    public bool TranscriptDropped { get; private set; }
    // How far the transcript was read, when it was.
    public long? TranscriptLength { get; private set; }
    // The transcript file does not exist yet (a Copilot session writes none before its first turn).
    public bool TranscriptMissing { get; private set; }
    public DateTimeOffset? LastEventAt => _state.LastEventAt;

    // Tests: the transcript being followed.
    internal TranscriptTail? Tail => _tail;
    internal SessionState State => _state;
    internal MainTextEnvelope? MainTextEnvelope { get; private set; }

    void InvalidateMainText()
    {
        _observedMainText = _state.MainText;
        _candidateMainText = MainTextEnvelope = null;
        _mainEpoch = null;
        _mainLineage = null;
        _mainPosition = 0;
    }

    void ObserveMainText(MainTextPublication publication)
    {
        if (publication.Record is not { CompletePrefix: true } record || record.Start < 0 || record.End <= record.Start)
        {
            InvalidateMainText();
            return;
        }
        if (_mainEpoch != record.ReadEpoch)
        {
            _mainEpoch = record.ReadEpoch;
            _mainLineage = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            _mainPosition = 0;
        }
        if (record.Start < _mainPosition || record.End <= _mainPosition) { InvalidateMainText(); return; }
        _mainPosition = record.End;
        _candidateMainText = null;
        // Live occurrences reserve separately; reconstruction reserves only its validated final snapshot.
        if (record.Kind == TranscriptReadKind.Append)
        {
            _observedMainText = publication;
            _candidateMainText = _mainTextIssuer!.Issue(Discovered.Id, publication.Text,
                new(_mainLineage!, record.End), MainTextLineage.Append);
        }
    }

    void FinishMainText()
    {
        if (_mainTextIssuer is null) { return; }
        if (Discovered.TranscriptPath is null || !TranscriptRead || !TranscriptComplete
            || _state.MainText is not { Record: { CompletePrefix: true } record } publication
            || _mainLineage is null || record.ReadEpoch != _mainEpoch || record.End != _mainPosition)
        {
            InvalidateMainText();
            return;
        }
        if (!ReferenceEquals(publication, _observedMainText))
        {
            _observedMainText = publication;
            _candidateMainText = _mainTextIssuer.Issue(Discovered.Id, publication.Text,
                new(_mainLineage, record.End), MainTextLineage.Unknown);
        }
        MainTextEnvelope = _candidateMainText;
    }

    // The shells judged older than the stale limit, by id and the mark they were judged at, which the source keeps in its
    // state file so a host restart does not start their watch again (#4571).
    internal IReadOnlyDictionary<string, DateTimeOffset> AgedShells => _state.Background.AgedShells;
    internal void RestoreAgedShells(IEnumerable<KeyValuePair<string, DateTimeOffset>> aged) => _state.Background.RestoreAged(aged);

    public Session Update(DiscoveredSession discovered)
    {
        try { return UpdateCore(discovered); }
        catch
        {
            InvalidateMainText();
            throw;
        }
    }

    Session UpdateCore(DiscoveredSession discovered)
    {
        ReadPrompts.Clear();
        _promptChars = 0;
        PromptsDiscarded = false;
        TranscriptRead = false;
        TranscriptComplete = false;
        TranscriptDropped = false;
        TranscriptMissing = false;
        TranscriptLength = null;
        TranscriptConsumed = null;
        TranscriptAnchor = null;
        // What Build reads: the parsed transcript, its nested agents, discovery's view and the
        // workspace, and for a working session the clock and its delegates' transcripts. Every pass
        // rebuilt and re-serialised every session, changed or not: about 35 MB/min of the host's
        // allocation (#608).
        var changed = _built is null || discovered != Discovered;
        var pathChanged = discovered.TranscriptPath != Discovered.TranscriptPath;
        Discovered = discovered;
        if (_hostId is not null)
        {
            var size = TranscriptFileSize.Read(discovered.TranscriptPath);
            if (_transcriptSize != size || pathChanged)
            {
                _transcriptSize = size;
                _transcriptObservation = new(_time.GetUtcNow(), "file-size", _hostId);
                changed |= pathChanged || SizeShows(size.Bytes, size.Unavailable);
            }
        }
        if (discovered.TranscriptPath is { } path)
        {
            if (_tail is null || !string.Equals(_tail.Path, path, StringComparison.Ordinal))
            {
                InvalidateMainText();
                _tail = new TranscriptTail(path, _options);
                _subagents = null;
                _nested = [];
                _parser.Reset();
                changed = true;
            }
            // Unreadable too: a read can parse new lines and then fail (the anchor after them), and
            // the parser has moved though the read says it failed. A transcript that stays
            // unreadable is rebuilt each pass, which is rare and costs no revision (the JSON is
            // the same).
            var datedBefore = _state.StatusDated;
            var outcome = _tail.Read(_receiptSink is null ? _parser : _receiptSink);
            _receiptSink?.Finish(outcome);
            // A read from the start after the first (reset, or another file) may hold rows changed since an arm.
            // Unreadable too: a reset can parse replayed prompts and then fail at the anchor.
            if (outcome is TailOutcome.Restarted or TailOutcome.Unreadable) { PromptsDiscarded |= _readFromStart; _readFromStart = true; }
            TranscriptRead = outcome is not (TailOutcome.Missing or TailOutcome.Unreadable);
            if (!TranscriptRead) { _anchor = null; }
            TranscriptComplete = _tail.Complete;
            TranscriptDropped = _tail.Dropped || _parser.Lost;
            TranscriptMissing = outcome is TailOutcome.Missing;
            TranscriptLength = TranscriptRead ? _tail.Offset : null;
            TranscriptConsumed = TranscriptRead && TranscriptComplete ? _tail.Offset : null;
            TranscriptAnchor = !TranscriptRead || !TranscriptComplete ? null
                : outcome == TailOutcome.Unchanged && _anchor is { } kept ? kept : _anchor = _tail.Anchor;
            // An undated event that moved a dated status: its idle is no evidence until a dated one follows.
            _undated |= _tail.Epoch != _epoch || datedBefore && !_state.StatusDated;
            _epoch = _tail.Epoch;
            // A replay that reset the parser and then failed: its default Idle is no evidence, and a running turn shown idle can be
            // cancelled or ended (StuckTurnCancel, EndWhenIdle, fleet stop). The last build stands until a replay parses through,
            // except that a busier status the partial parse or the hooks show (a running turn, a question) overrides it, and running
            // background work it reached is shown. Kept as the last build, so a later replay failing before that evidence keeps it.
            if (_tail.Replaying && _built is { } before)
            {
                FinishMainText();
                return _built = Settle(Unfinished(before));
            }
            changed |= outcome is TailOutcome.Appended or TailOutcome.Restarted or TailOutcome.Unreadable;
            // A nested Claude delegate's start and parent are written only beside the session's
            // transcript; one can exist only once a delegate of the session's does.
            if (_parser is ClaudeParser claude && _state.Background.HasAgents)
            {
                _subagents ??= new ClaudeSubagents();
                var nested = _subagents.Read(path);
                // What Nested took counts as well as which records there are: a child sorted before
                // its parent (spawnDepth left out reads as 2) is taken a pass later, from the same
                // records (#634).
                foreach (var record in nested) { changed |= claude.Nested(record); }
                if (!nested.SequenceEqual(_nested)) { (_nested, changed) = (nested, true); }
            }
        }
        // None named yet (Claude names it at the first message): nothing written, so nothing to restore, when
        // the search proved none (SessionSource.SearchFailed). One gone since a switch's baseline is caught by the health report,
        // against the length the baseline recorded (SwitchHealthReport).
        else { TranscriptMissing = true; }
        FinishMainText();
        if (discovered.StateDirectory is { } dir)
        {
            var workspace = _workspace;
            RefreshWorkspace(Path.Combine(dir, "workspace.yaml"));
            changed |= !ReferenceEquals(workspace, _workspace);
        }
        if (_state.Background.Version != _delegatesVersion || _state.Background.CallsVersion != _callsVersion)
        {
            var (names, calls) = _state.Background.MainAgents();
            MainDelegates = new Conversation.HistorySeed(names, calls) { CallOwners = _state.Background.CallOwners(), SyncAgents = _state.Background.SyncAgents(), Parents = _state.Background.Parents() };
            _delegatesVersion = _state.Background.Version;
            _callsVersion = _state.Background.CallsVersion;
        }
        // Not responding (#800) comes from the clock and from the delegates' own transcripts, which
        // nothing above looks at: a hung session is exactly one whose transcript stops changing, so
        // skipping its build left it working with no attention for ever (#634 review, H1). Asked
        // again with what the last build asked it; only a different answer builds the session.
        if (!changed && _stall is { } stall
            && Stalled(stall.Effective, stall.LastEvent, stall.Background, stall.Subagents, stall.More, _time.GetUtcNow()) != _built!.Attention)
        {
            changed = true;
        }
        // A shell that never reported back stops counting once it is older than Limits.BackgroundShellStale (#1108):
        // the clock alone changes the answer, with nothing written to the transcript, so ask again with what the
        // last build SHOWED, as for Stalled above. Against what is shown, not only when something is: a shell dropped for
        // age counts again if the wall clock is put back, and nothing shown would ask for it.
        if (!changed && _built is { } shown
            && _state.Background.Running(Discovered.ProcessStartedAt, _time) is var (agentsNow, shellsNow)
            && (shellsNow != (shown.Activity.Background?.Shells ?? 0) || agentsNow != (shown.Activity.Background?.Agents ?? 0)))
        {
            changed = true;
        }
        // A restore's boundary (QuestionsFrom) set or moved since the last build changes what it
        // shows as asked (#780), though nothing it reads did.
        // The hook status a restored Claude session's registration carries when the boundary is
        // first read with, from before it, is the interrupted run's: SessionStart keeps the last
        // status recorded (as agent-ha-bridge's hook does), so its old "waiting" read as the new
        // run asking (Copilot on #837). Told by being that same record, not by its time; a hook
        // event since is the new run's.
        if (_hookFrom != _state.AskedFrom)
        {
            _hookFrom = _state.AskedFrom;
            // After a host restart, by identity: the stale one is the one an earlier run set aside, by
            // its tool and its time, so a different approval a clock set back gave the same time is
            // not taken for it (Engineering, cr2-837h). A record from before kept the time alone.
            var tool = _state.Tools.Current()?.Id;
            _staleHook = null;
            if (_state.AskedFrom is { } from && discovered.Registration?.HookStatusAt is { } hook)
            {
                if (_state.Known is { } known) { _staleHook = KnownHook(known, hook, tool); }
                else if (hook < from) { _staleHook = (hook, tool); }
            }
            changed = true;
        }
        // A prompt the host holds (#1003 C1) is listed, settled or let go with nothing written to the transcript.
        var held = discovered.Agent == AgentKind.Claude ? _options.ClaudeApprovals?.Invoke(discovered.Id)?.Id : null;
        if (held != _heldId)
        {
            _heldId = held;
            changed = true;
        }
        changed |= _builtFrom != _state.AskedFrom;
        _state.EndBacklog();
        if (!changed) { return _built!; }
        Builds++;
        _builtFrom = _state.AskedFrom;
        return _built = Settle(Build());
    }

    // Tests: how many times the session was built.
    internal int Builds { get; private set; }

    // The main agent's own delegates as of the last update, for a history read on another thread:
    // replaced whole, never changed in place.
    public Conversation.HistorySeed MainDelegates { get; private set; } = new(new Dictionary<string, string?>(), new Dictionary<string, string>());
    int _delegatesVersion = -1;
    int _callsVersion = -1;

    // updatedAt moves only when something a client shows changed. An event can be of a
    // kind that usually matters (a turn starting) and still change nothing (the session
    // was already working); then the session, and its updatedAt, stay exactly as they
    // were, so no upsert goes out for it. A sub-agent's line changing alone is not such a
    // change either (subagents.md §5): busy delegates would flood upserts. The line shown
    // stays as it was until something else changes.
    //
    // The transcript's size alone is not such a change either (#7703 P14): every append moves it, mostly with nothing
    // a client shows, and each one woke every session subscriber and the fleet roster. Any change shown carries the
    // size as it is then; alone it is shown once it shrank, became readable or not, or grew TranscriptStep or more
    // since the size last shown, so the size published is never more than that behind.
    Session Settle(Session built)
    {
        var shown = JsonSerializer.Serialize(built with
        {
            UpdatedAt = default, Subagents = WithoutLines(built.Subagents), TranscriptBytes = null, TranscriptBytesUnavailable = null, TranscriptObservation = null,
        }, ProtocolJson.Options);
        if (_lastShown == shown && _lastUpdatedAt is { } kept && _lastTranscript is { } size && !SizeShows(built.TranscriptBytes, built.TranscriptBytesUnavailable))
        {
            return built with { UpdatedAt = kept, Subagents = _lastSubagents, TranscriptBytes = size.Bytes, TranscriptBytesUnavailable = size.Unavailable, TranscriptObservation = size.Observation };
        }
        // A change the transcript did not date (a registration's status, say) is dated now.
        if (_lastUpdatedAt is { } previous && built.UpdatedAt <= previous) { built = built with { UpdatedAt = _time.GetUtcNow() }; }
        _lastShown = shown;
        _lastUpdatedAt = built.UpdatedAt;
        _lastSubagents = built.Subagents;
        _lastTranscript = (built.TranscriptBytes, built.TranscriptBytesUnavailable, built.TranscriptObservation);
        return built;
    }

    internal const long TranscriptStep = 1024 * 1024;

    bool SizeShows(long? bytes, string? unavailable) => _lastTranscript is not { } last || unavailable != last.Unavailable
        || (bytes, last.Bytes) switch { ({ } now, { } was) => now < was || now - was >= TranscriptStep, (null, null) => false, _ => true };

    static IReadOnlyList<Subagent>? WithoutLines(IReadOnlyList<Subagent>? list) =>
        list is null ? null : [.. list.Select(a => a with { Line = null })];

    void RefreshWorkspace(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { _workspace = null; return; }
            var stamp = (info.LastWriteTimeUtc, info.Length);
            if (stamp == _workspaceStamp && _workspace is not null) { return; }
            _workspace = Workspace.Read(path);
            _workspaceStamp = stamp;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static Question? HookQuestion(AskMarker ask, DateTimeOffset fallback)
    {
        try
        {
            using var input = JsonDocument.Parse(ask.InputJson);
            // Only a real AskUserQuestion input: a non-empty questions array.
            if (!input.RootElement.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array || questions.GetArrayLength() == 0) { return null; }
            return QuestionMapper.FromClaudeAskUserQuestion(ask.ToolUseId, input.RootElement, ask.Created ?? fallback) with { AnswerAtMachine = true, AnswerAtMachineReason = "hook" };
        }
        catch (JsonException) { return null; }
    }

    // A failed replay's partial parse laid over the last build: Build reads the effective status, the question and the hooks, but its
    // record of the status shown stays the last build's, as the partial parse is no evidence of an Idle. The turn's own status and what is
    // beside a form go with whichever build is shown (#10017 CCR), so a form set aside shows neither the wrong turn nor the wrong question.
    Session Unfinished(Session before)
    {
        var kept = (_lastStatus, _lastSince, _undated, _stall);
        var turn = (TurnStatus, TurnStatusSince, _lastTurnStatus, BesideForm);
        var partial = Build();
        (_lastStatus, _lastSince, _undated, _stall) = kept;
        static int Busy(SessionStatus s) => s switch { SessionStatus.Waiting => 2, SessionStatus.Working => 1, _ => 0 };
        var busier = Busy(partial.Status) > 0 && Busy(partial.Status) >= Busy(before.Status);
        if (!busier) { (TurnStatus, TurnStatusSince, _lastTurnStatus, BesideForm) = turn; }
        // Nor is it evidence the turn ended: a parse that stopped at an old form's turn end, short of the turn now running, keeps it Working.
        else if (Busy(TurnStatus) < Busy(turn.TurnStatus)) { (TurnStatus, TurnStatusSince, _lastTurnStatus) = (turn.TurnStatus, turn.TurnStatusSince, turn._lastTurnStatus); }
        var last = busier
            ? before with { Status = partial.Status, StatusSince = partial.StatusSince, Question = partial.Question, WaitingOn = partial.WaitingOn }
            : before;
        return partial.Activity.Background is null && partial.BackgroundUnaged is null ? last : last with
        {
            Activity = last.Activity with { Background = partial.Activity.Background },
            BackgroundUnaged = partial.BackgroundUnaged,
            Subagents = partial.Subagents,
            SubagentsMore = partial.SubagentsMore,
        };
    }

    Session Build()
    {
        var d = Discovered;
        var reg = d.Registration;
        var now = _time.GetUtcNow();
        var status = _state.Status;
        // Without what an interrupted run left asking (a restored session's boundary, #780): it went
        // with that run, and must neither hide what is asked now nor hold the status at waiting.
        var pending = _state.Asking;
        // Status precedence (docs/design/subagents.md §4): the session's own question wins over
        // a sub-agent's (rule 1, "question wins"), and a sub-agent's makes it waiting too (rule 2).
        var question = _state.ShownQuestion;
        // Copilot asks a permission for each of a batch of parallel tool calls at once, and its
        // one dialog shows them one at a time; seen answered at the machine in the order asked
        // (#690). Listing the newest offered Approve once for a request the screen was not
        // showing, so the earliest is listed, saying how many wait; each is its own question,
        // so an answer meant for one never reaches the next. Delivery still types only when
        // the screen shows that request and none of the others.
        if (d.Agent == AgentKind.Copilot && question is { Kind: QuestionKind.Approval })
        {
            var approvals = pending.Where(q => q.Kind == QuestionKind.Approval).ToList();
            if (approvals.Count > 1)
            {
                // One the host cannot tell from the others on screen (a dialog it does not know,
                // text that could draw part of Copilot's frame, or another that would be drawn
                // the same) is never typed for while they wait (CopilotPermissionScreen), so it is
                // shown as answered at the machine, under the same id, until it can be.
                question = approvals[0] with { Waiting = approvals.Count };
                var told = _state.Permissions.TryGetValue(question.Id, out var mine)
                    && approvals.Skip(1).All(a => _state.Permissions.ContainsKey(a.Id))
                    && CopilotDialogs.Identifiable(mine, approvals.Skip(1).Select(a => _state.Permissions[a.Id]));
                if (!told) { question = question with { AnswerAtMachine = true }; }
            }
        }
        // Delivery types only into the main agent's ask_user (AnswerService refuses a stamped
        // call), so nothing proves where keys for a sub-agent's would land: it is answered at
        // the machine. Nor for a Copilot form while a permission prompt or a sub-agent's
        // question is also pending: the CLI shows one of them, and a sub-agent's permission
        // dialog can be the one on screen while the session's own question is the one listed.
        // A permission prompt carries its own proof (CopilotPermission).
        if (question is { Kind: QuestionKind.Form } && (question.Agent is not null
            || (d.Agent == AgentKind.Copilot && pending.Any(q => q != question && (q.Kind == QuestionKind.Approval || q.Agent is not null)))))
        {
            question = question with { AnswerAtMachine = true };
        }
        DateTimeOffset? hintAt = null;

        // A Claude AskUserQuestion the transcript has not written yet (#3838): Claude Code writes it only once it is
        // answered when parallel tool calls follow it, but the claude/ask hook recorded it when it fired. It is shown
        // at the machine, never typed into (the spool is not authenticated), and the transcript's own copy, which
        // takes its place by id, is what can be answered. A session that waits on a question is never not responding.
        if (d.Agent == AgentKind.Claude && question is null && reg?.Ask is { } ask && !_state.Knows(ask.ToolUseId) && HookQuestion(ask, reg.Updated ?? now) is { } hookQuestion)
        {
            question = hookQuestion;
            hintAt = question.AskedAt;
        }

        // A Claude permission prompt the host holds itself (#1003 C1): its own hook is waiting on the host for the answer, so it
        // is the prompt on screen, answerable under the id made for it, in place of any form the transcript or the claude/ask hook
        // lists (#9077 review, #9516), which its hook would otherwise time out behind; the form is listed again once it settles. The
        // Notification hook's mirror below then lists nothing.
        if (d.Agent == AgentKind.Claude && _options.ClaudeApprovals?.Invoke(d.Id) is { } held)
        {
            question = QuestionMapper.Approval(held.Id, held.Shown, held.At, approve: _options.EscapedApproval, marks: held.Marks);
            hintAt = held.At;
        }

        if (d.Agent == AgentKind.Claude && reg?.HookStatusAt is { } hookAt && (_state.LastActivityAt is not { } last || hookAt > last))
        {
            // agent-ha-bridge's hooks report turn ends and permission prompts the
            // transcript cannot; trusted only when newer than anything the transcript said.
            switch (reg.HookStatus)
            {
                case "idle": status = SessionStatus.Idle; hintAt = hookAt; break;
                case "working": status = SessionStatus.Working; hintAt = hookAt; break;
                case "waiting" when question is null && _state.Tools.Current() is { } tool && !(_staleHook is { } stale && stale.At == hookAt && (stale.Tool is null || stale.Tool == tool.Id)):
                    // A permission prompt, which agent-ha-bridge's Notification hook reports
                    // and only mirrors: it offers the reply box at best, never a proven
                    // answer, so it is answered at the machine.
                    question = QuestionMapper.Approval(tool.Id, tool.Summary is null ? $"Allow **{CopilotPermission.Plain(tool.Name)}**?" : $"Allow **{CopilotPermission.Plain(tool.Name)}**?\n\n{CopilotPermission.Fence(tool.Summary)}", hookAt, atMachine: true);
                    hintAt = hookAt;
                    break;
            }
        }
        if (d.Agent == AgentKind.Codex && reg is not null)
        {
            // The approval agent-ha-bridge's hook recorded is the one that can be answered:
            // its generation is what is checked before typing. It stands for whatever the
            // rollout shows pending, which is the same prompt. One that agent-ha-bridge has
            // already typed into is never typed into again, so it is answered at the machine.
            if (reg.Approval is { } marker && (question is null || question.Kind == QuestionKind.Approval))
            {
                question = QuestionMapper.CodexApproval(marker.DecisionId, marker.Tool, marker.Command, marker.CommandCut, marker.Question, marker.Created ?? reg.Updated ?? now, atMachine: marker.Attempted,                 approve: _options.EscapedApproval, lossy: marker.Lossy);
                hintAt = question.AskedAt;
            }
            // Codex's hooks report status directly, at UserPromptSubmit and Stop.
            if (reg.Updated is { } updated && (_state.LastActivityAt is not { } lastActivity || updated > lastActivity))
            {
                switch (reg.Status)
                {
                    case "idle": status = SessionStatus.Idle; hintAt ??= updated; break;
                    case "working" or "waiting": status = SessionStatus.Working; hintAt ??= updated; break;
                }
            }
        }

        var effective = question is not null ? SessionStatus.Waiting : status;
        TurnStatus = status;
        if (_lastTurnStatus != status || (status == _state.Status && _state.StatusSince > TurnStatusSince))
        {
            _lastTurnStatus = status;
            TurnStatusSince = status == _state.Status && _state.StatusSince is { } ss ? ss : hintAt ?? (TurnStatusSince is null ? _state.UpdatedAt ?? _firstSeen : now);
        }
        BesideForm = question is { Kind: QuestionKind.Form } form ? Beside(pending, form.Id) : null;
        DateTimeOffset since;
        if (_lastStatus == effective)
        {
            // Same status as last read, but it may have ended and begun again in between
            // (a whole turn appended between two reads): the transcript's own time for the
            // current status, when later, is when it began.
            since = _lastSince;
            DateTimeOffset? began = effective == _state.Effective ? _state.EffectiveSince
                : effective == SessionStatus.Waiting ? question?.AskedAt : null;
            if (began is { } b && b > since) { since = b; }
        }
        else
        {
            since = effective == _state.Effective && _state.EffectiveSince is { } s ? s
                : effective == SessionStatus.Waiting && question is not null ? question.AskedAt
                : hintAt ?? (_lastStatus is null ? _state.UpdatedAt ?? _firstSeen : now);
            // Never earlier than the status it replaces.
            if (_lastStatus is not null && since < _lastSince) { since = _lastSince; }
        }
        _lastStatus = effective;
        _lastSince = since;
        if (_state.StatusDated && _state.EffectiveSince >= since) { _undated = false; }

        var ws = _workspace;
        var title = d.Agent switch
        {
            AgentKind.Copilot => ws?.Name ?? _state.FirstUserMessage,
            AgentKind.Claude => _state.CustomTitle ?? _state.AgentTitle ?? _state.FirstUserMessage,
            _ => _state.FirstUserMessage,
        };
        var (response, responseCut) = Limits.KeepEnd(_state.Response, Limits.Response);
        var history = _state.Tools.Count > 0 ? _state.Tools.Latest(Limits.History) : null;
        var (agents, shells) = _state.Background.Running(d.ProcessStartedAt, _time);
        var (subagents, more) = _state.Background.Entries(d.ProcessStartedAt, Waiting());
        var source = _state.ResponseBy is null && _state.ReasoningBy is null ? null
            : new ActivitySource { Response = _state.ResponseBy, Reasoning = _state.ReasoningBy };
        // The main agent's own text for each field whose top-level text is not it: a
        // sub-agent's (source names it), or none at all where the host has the main agent's
        // only from the part of the transcript it skimmed.
        var (ownResponse, ownCut) = source?.Response is not null || _state.Response is null ? Limits.KeepEnd(_state.OwnResponse, Limits.Response) : (null, false);
        ownCut |= ownResponse is not null && _state.OwnResponseCut;
        var ownReasoning = source?.Reasoning is not null || _state.Reasoning is null ? Limits.KeepEnd(_state.OwnReasoning, Limits.Reasoning).Text : null;
        var own = ownResponse is null && ownReasoning is null ? null
            : new OwnActivity { Response = ownResponse, ResponseTruncated = ownCut ? true : null, Reasoning = ownReasoning, At = _state.OwnAt };
        var lastEvent = Later(_state.LastEventAt, hintAt);
        var background = agents + shells > 0;
        _stall = _state.Attention is null && effective == SessionStatus.Working ? (effective, lastEvent, background, subagents, more) : null;

        // What an agent's End must still see (StopService): the shells counted without the stale limit, only when it dropped one.
        var rawShells = _state.Background.Running(d.ProcessStartedAt).Shells;
        return new Session
        {
            BackgroundUnaged = rawShells != shells ? Protocol.Background.Of(agents, rawShells) : null,
            TurnStartedAt = _state.TurnId is null ? null : _state.TurnStartedAt,
            LastActivityAt = _state.LastActivityAt,
            Id = d.Id,
            Machine = _hostId,
            Owner = _hostId is null ? null : new(),
            Pr = _hostId is null ? null : new(),
            Finished = _hostId is null ? null : new(),
            Agent = d.Agent,
            Title = Text.Title(title),
            NamedTitle = d.Agent switch
            {
                AgentKind.Copilot => ws is { UserNamed: true } ? ws.Name : null,
                AgentKind.Claude => _state.CustomTitle,
                _ => null,
            },
            Cwd = ws?.Cwd ?? _state.Cwd ?? reg?.WorkingDirectory,
            Repository = ws?.Repository ?? _state.Repository,
            Branch = ws?.Branch ?? _state.Branch,
            Model = _state.Model ?? Text.NonBlank(reg?.Model),
            Effort = Text.NonBlank(_state.Effort),
            Context = Text.NonBlank(_state.Context),
            Status = effective,
            StatusSince = since,
            UpdatedAt = _state.UpdatedAt ?? reg?.Updated ?? ws?.UpdatedAt ?? _firstSeen,
            AnsweredAt = _state.AnsweredAt,
            ProcessId = d.ProcessId,
            TranscriptBytes = _transcriptSize?.Bytes,
            TranscriptBytesUnavailable = _transcriptSize?.Unavailable,
            TranscriptObservation = _transcriptObservation,
            Question = question,
            WaitingOn = question?.Agent,
            Subagents = subagents,
            SubagentsMore = more,
            Attention = _state.Attention is { } attention ? attention with { LastEventAt = lastEvent }
                : Stalled(effective, lastEvent, background, subagents, more, now),
            Activity = new Activity
            {
                Kind = _state.UserMessageFrom == UserMessageFrom.Schedule ? TurnKind.Scheduled : TurnKind.User,
                Notice = _state.Notice,
                Response = response,
                ResponseTruncated = responseCut ? true : null,
                Reasoning = Limits.KeepEnd(_state.Reasoning, Limits.Reasoning).Text,
                CurrentTool = effective == SessionStatus.Working ? _state.Tools.Current() : null,
                History = history,
                UserMessage = Limits.KeepStart(_state.UserMessage, Limits.UserMessage),
                UserMessageFrom = _state.UserMessage is null ? null : _state.UserMessageFrom,
                UserMessageLabel = _state.UserMessage is null ? null : Limits.KeepStart(_state.UserMessageLabel, Limits.UserMessageLabel),
                Turn = _state.TurnId,
                ResponseTurn = (ownResponse ?? (source?.Response is null ? response : null)) is null ? null : _state.ResponseTurn,
                ResponseId = (ownResponse ?? (source?.Response is null ? response : null)) is null ? null : _state.ResponseId,
                ResponseRef = (ownResponse ?? (source?.Response is null ? response : null)) is null ? null : _state.ResponseRef,
                TurnCount = _state.Seen ? Math.Max(0, _state.Prompts - (effective == SessionStatus.Idle || _state.UncountedTurn ? 0 : 1)) : null,
                Compactions = _state.Seen ? _state.Compactions : null,
                Background = Protocol.Background.Of(agents, shells),
                Source = source,
                Own = own,
            },
        };
    }

    // Not responding (#800): still working, and nothing at all written for longer than a turn ever
    // goes quiet. A 401 that the CLI never writes, or a CLI hung on its own network call, left a
    // session reading working for an hour with nothing to say it had stopped. Never over a
    // question (it is waiting on the person) or another attention; any event clears it.
    Attention? Stalled(SessionStatus effective, DateTimeOffset? lastEvent, bool background, IReadOnlyList<Subagent>? subagents, int? more, DateTimeOffset now)
    {
        if (effective != SessionStatus.Working || lastEvent is not { } last) { return null; }
        var busy = background || _state.Tools.Current() is not null;
        var after = busy ? _options.NotRespondingBusyAfter : _options.NotRespondingAfter;
        if (now - last < after) { return null; }
        // A delegate that writes only its own transcript (Claude's beside the session's, Codex's a
        // rollout of its own) leaves the session's quiet while it works. Its last event, read from
        // that transcript, counts as the session's; one that cannot be checked never lets it read
        // stalled: a false Not responding is worse than a late one.
        if (DelegatesAlive(subagents, more, now, after)) { return null; }
        var agent = Discovered.Agent;
        return new Attention
        {
            Kind = AttentionKind.NotResponding,
            Since = last,
            Agent = agent,
            Message = AgentErrors.Template(AttentionKind.NotResponding, null, null, agent),
            LastEventAt = last,
        };
    }

    static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    // Whether the session's working delegates keep it alive (Claude's and Codex's: Copilot's write
    // into the session's own events, already counted): one wrote an event within `after`, or not
    // every one could be checked (more working than listed, a transcript not found or unread).
    // Read only once the session already looks stalled.
    bool DelegatesAlive(IReadOnlyList<Subagent>? subagents, int? more, DateTimeOffset now, TimeSpan after)
    {
        if (Discovered.Agent is not (AgentKind.Claude or AgentKind.Codex) || subagents is null) { return false; }
        var working = subagents.Where(a => a.Status == SubagentStatus.Working).ToList();
        if (working.Count == 0) { return false; }
        // Working delegates are listed first: with every listed one working and more left out, the
        // one still writing may be one that was not listed.
        if (more > 0 && working.Count == subagents.Count) { return true; }
        foreach (var a in working)
        {
            if (DelegateLastEvent(a) is not { } at || now - at < after) { return true; }
        }
        return false;
    }

    // What each delegate transcript's last event was, by the length it was read at: a stalled
    // session is checked every pass, and a long transcript is not read again unchanged.
    readonly Dictionary<string, (long Length, DateTimeOffset? At)> _delegateEvents = new(StringComparer.Ordinal);

    // The last event a delegate wrote: the timestamp of the last complete record of its own
    // transcript, never the file's write time, which Windows leaves stale while the writer holds
    // the file open (CodexRollout.IsOwnThread). Null when it cannot be found or read.
    DateTimeOffset? DelegateLastEvent(Subagent a)
    {
        if (Discovered.TranscriptPath is not { } transcript || Path.GetDirectoryName(transcript) is not { } here) { return null; }
        if (a.Id.Length == 0 || !a.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) { return null; }
        try
        {
            string? path;
            if (Discovered.Agent == AgentKind.Claude)
            {
                path = Path.Combine(here, Path.GetFileNameWithoutExtension(transcript), "subagents", $"agent-{a.Id}.jsonl");
                if (!File.Exists(path)) { return null; }
            }
            else
            {
                // A Codex sub-agent's rollout-<time>-<thread id>.jsonl, in the day folder it started
                // in: the session's, or its own.
                var days = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(here)));
                var day = a.StartedAt is { } started && days is not null
                    ? Path.Combine(days, started.UtcDateTime.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture)) : null;
                path = new[] { here, day }.OfType<string>().Distinct().Where(Directory.Exists)
                    .SelectMany(d => Directory.EnumerateFiles(d, $"rollout-*-{a.Id}.jsonl")).FirstOrDefault();
                if (path is null) { return null; }
            }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (_delegateEvents.TryGetValue(path, out var known) && known.Length == stream.Length) { return known.At; }
            var at = CodexRollout.LastTimestamp(stream);
            if (_delegateEvents.Count > ClaudeSubagents.MaxRecords) { _delegateEvents.Clear(); }
            _delegateEvents[path] = (stream.Length, at);
            return at;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // Which prompt the session's userMessage is, for the driver (#489): its record where the parser
    // knows it, beside its words, so the same words sent again are another prompt.
    public string? PromptKey => _state.UserMessage is { } text ? (_state.UserMessageKey ?? "") + "\n" + text : null;
    internal string? PromptTurn => _parser.PromptTurn;
    internal List<DriverPrompt> ReadPrompts { get; } = [];
    internal bool PromptsDiscarded { get; private set; }

    // How many prompts the transcript has had, so the driver can tell when more than one came in one
    // read, and so cannot know which of them a reply's arm was for.
    public int Prompts => _state.Prompts;
    // The turn's own status, before a pending question makes it Waiting: what a restored session
    // shows once a question the interrupted run left is set aside (SessionSource.Commit, #780).
    public SessionStatus TurnStatus { get; private set; }
    // Whether the turn shown is left out of TurnCount (SessionState.UncountedTurn): a Waiting session counts its turn only once it is Idle.
    public bool TurnUncounted => _state.UncountedTurn;
    // N8 (#10017 CCR): what the session would list with its shown form set aside (a keeper reports it closed): another pending question,
    // a delegate's approval often, which still needs a person. Chosen as the shown one is; answered at the machine whenever it is not alone.
    public Question? BesideForm { get; private set; }
    // #10017 Q37: when TurnStatus last changed, by the transcript's own time for it (SessionState.StatusSince) where it has one: a form closed mid-turn
    // shows Idle from the turn's end, not from the close.
    public DateTimeOffset? TurnStatusSince { get; private set; }

    static Question? Beside(IReadOnlyCollection<Question> asking, string form)
    {
        var rest = asking.Where(q => q.Id != form).ToList();
        var question = rest.LastOrDefault(q => q.Agent is null) ?? rest.LastOrDefault();
        if (question is { Kind: QuestionKind.Approval } && rest.Where(q => q.Kind == QuestionKind.Approval).ToList() is { Count: > 1 } approvals)
        {
            return approvals[0] with { Waiting = approvals.Count, AnswerAtMachine = true };
        }
        return question is { Kind: QuestionKind.Form } && (question.Agent is not null || rest.Count > 1) ? question with { AnswerAtMachine = true } : question;
    }
    public DateTimeOffset? LastPromptAt => _state.LastPromptAt;

    // The sub-agents with a question pending.
    HashSet<string> Waiting() => [.. _state.Asking.Where(q => q.Agent is not null).Select(q => q.Agent!)];

    // The restored session's boundary (SessionState.AskedFrom), set before each read.
    public DateTimeOffset? QuestionsFrom
    {
        get => _state.AskedFrom;
        set => _state.AskedFrom = value;
    }

    // The boundary with the interrupted run's questions as an earlier host run found them
    // (SessionState.Known), the ids set first so the boundary is set with them.
    public void SetQuestionsFrom(DateTimeOffset? from, IReadOnlySet<string>? known)
    {
        if (from != _state.AskedFrom) { _state.Known = known; }
        _state.AskedFrom = from;
    }

    // The interrupted run's questions set aside and still unanswered, by id, oldest first, and a stale
    // hook approval by its tool and time: the newest RestoreFiles.MaxInterrupted of them. Answered ones
    // are not kept: with them, a long session went past the bound, and the record then fell back to
    // telling them by time, which hid a new question a clock set back (Engineering, cr2-837h). Past the
    // bound, the oldest are let go and so read as new after a restart: shown at the machine, never a
    // new question hidden.
    public IReadOnlyList<string> InterruptedQuestions
    {
        get
        {
            var ids = _state.Pending.Select(q => q.Id).Where(_state.Interrupted.Contains).Distinct(StringComparer.Ordinal).ToList();
            if (_staleHook is { } h) { ids.Add(HookKey(h.At, h.Tool)); }
            var max = AgentBridge.Host.Core.Restore.RestoreFiles.MaxInterrupted;
            return ids.Count > max ? [.. ids.Skip(ids.Count - max)] : ids;
        }
    }

    // The stale hook approval an earlier run set aside, if the registration's is it. With the tool not
    // known on this pass (the transcript unreadable, or not there yet), the one set aside at that time
    // is taken with its tool from the key; nothing set it aside again later, so missing it here showed
    // the old approval once the transcript was read (Engineering, cr-837j).
    static (DateTimeOffset At, string? Tool)? KnownHook(IReadOnlySet<string> known, DateTimeOffset at, string? tool)
    {
        if (tool is not null && known.Contains(HookKey(at, tool))) { return (at, tool); }
        if (known.Contains(HookKey(at, null))) { return (at, tool); }
        if (tool is not null) { return null; }
        var suffix = "@" + HookKey(at, null)["hook:".Length..];
        var key = known.Where(k => k.StartsWith("hook:", StringComparison.Ordinal) && k.EndsWith(suffix, StringComparison.Ordinal) && k.Length > "hook:".Length + suffix.Length)
            .OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault();
        return key is null ? null : (at, key["hook:".Length..^suffix.Length]);
    }

    static string HookKey(DateTimeOffset at, string? tool) =>
        "hook:" + (tool is null ? "" : tool + "@") + at.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    // session.get { id, agent }: one sub-agent with its own words and tools, or null when the
    // session has none by that id.
    public Subagent? Agent(string agentId) =>
        _state.Background.Detail(agentId, Discovered.ProcessStartedAt, Waiting()) is { } detail ? SessionBudget.Fit(detail) : null;
}
