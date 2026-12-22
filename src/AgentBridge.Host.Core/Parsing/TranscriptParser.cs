using System.Text.Json;
using AgentBridge.Host.Core.Transcripts;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Parsing;

// Reduces one agent's transcript lines to a SessionState.
internal abstract class TranscriptParser(SessionState state, TimeProvider time) : ILineSink
{
    protected SessionState S { get; } = state;

    protected TimeProvider Time { get; } = time;

    TranscriptRecord? _record;
    string? _mainText;
    bool _completePrefix = true;
    internal event Action<MainTextPublication>? MainTextPublished;

    public virtual void Reset()
    {
        S.Reset();
        _record = null;
        _completePrefix = true;
        QuestionsKnown = true;
    }

    // Whether every question the agent may still be asking was parsed (HaVHz on #8643): a read that started past the
    // transcript's start saw none asked before it, until a turn starts in what it parsed.
    public bool QuestionsKnown { get; private set; } = true;

    void ILineSink.Record(TranscriptRecord record) => _record = record;

    void ILineSink.ProvenanceLost() => LoseProvenance();

    void LoseProvenance()
    {
        _completePrefix = false;
        _record = null;
        S.MainText = null;
    }

    protected void PublishMainText(string text) => _mainText = text;

    // Skimmed lines are outside the parsed window: only a few cheap facts are taken
    // from them (the first prompt, counts), and only lines a byte search says can carry
    // them are parsed at all. Markers are bare quoted values, never `"type":"…"`: JSON
    // may put whitespace after the colon, and a whole record kind then went uncounted.
    // An unescaped quoted value can only be a JSON token, never text inside a string,
    // and Count checks the parsed type anyway.
    public void Skim(ReadOnlyMemory<byte> line)
    {
        LoseProvenance();
        QuestionsKnown = false;
        // Every turn mark (TurnMarks) is a skim marker, so a line that may start a turn is parsed.
        if (!SkimWants(line.Span)) { return; }
        using var doc = TryParse(line);
        if (doc is { RootElement.ValueKind: JsonValueKind.Object } d)
        {
            _line = line;
            _lineAt = Json.Time(d.RootElement, "timestamp");
            try { Count(d.RootElement); }
            // A backstop: text that still can't be read costs this record, never the session.
            catch (InvalidOperationException) { Unreadable(line.Span); }
            finally { _line = default; _lineAt = null; }
        }
        else { Unreadable(line.Span); }
    }

    // The line being read, for the id of a turn its record starts (TurnIds): history gives the
    // turn the same id from the same bytes.
    ReadOnlyMemory<byte> _line;
    // And its own time, for when that turn started.
    DateTimeOffset? _lineAt;

    // The id of the turn the record being read starts, for activity.turn.
    protected string? RecordId => _line.IsEmpty ? null : Conversation.TurnIds.Of(_line.Span);
    protected void TurnStarts()
    {
        S.TurnId = RecordId;
        S.TurnStartedAt = S.TurnId is null ? null : _lineAt;
        // A skim clears QuestionsKnown first and records no questions, so a turn start it reads still makes them known (7HgTW4).
        QuestionsKnown = true;
    }

    // What a record that may start a turn carries (Conversation.TurnMarks); null for an agent
    // without history.
    protected virtual Conversation.TurnMarks? Turns => null;

    protected virtual bool MayStartTurn(ReadOnlySpan<byte> line) => Turns?.MayStart(line) == true;

    // An unreadable turn boundary makes reply ownership unknown until a readable boundary
    // establishes it. History gives an unreadable prompt its own id, never the last prompt's.
    protected virtual void Unreadable(ReadOnlySpan<byte> line)
    {
        if (MayStartTurn(line)) { UnreadableTurn(); }
    }

    protected virtual void UnreadableTurn() => (S.TurnId, S.TurnStartedAt) = (null, null);

    // A line longer than the tail reads, of which only its start was seen: as history decides
    // (HistoryReader.Examine), by that start alone. Counted: the agent wrote it, so it was heard (HaVHU on #8643).
    void ILineSink.Dropped(ReadOnlySpan<byte> head)
    {
        DroppedLines++;
        LoseProvenance();
        // An unread record that may open a question leaves questions unknown until a turn starts (7Hg3ib/7HhaMI on #8643).
        if (MayAsk(head)) { QuestionsKnown = false; }
        Unreadable(head);
    }

    // Whether a record, of which only its start was seen, may open a question; any may, unless its agent says.
    protected virtual bool MayAsk(ReadOnlySpan<byte> head) => true;

    internal int DroppedLines { get; private set; }

    void ILineSink.Skipped()
    {
        LoseProvenance();
        QuestionsKnown = false;
        // The latest turn may have begun in the bytes never read: its id is not known, and the
        // last one the skim saw is not it.
        (S.TurnId, S.TurnStartedAt) = (null, null);
        Skipped();
    }

    protected virtual bool SkimWants(ReadOnlySpan<byte> line)
    {
        foreach (var m in SkimMarkers)
        {
            if (line.IndexOf(m) >= 0) { return true; }
        }
        return false;
    }

    public void Parse(ReadOnlyMemory<byte> line)
    {
        _mainText = null;
        using var doc = TryParse(line);
        if (doc is not { RootElement.ValueKind: JsonValueKind.Object } d)
        {
            LoseProvenance();
            Unreadable(line.Span);
            return;
        }
        var before = S.Effective;
        var at = Json.Time(d.RootElement, "timestamp");
        // Only events that can change what a client shows move updatedAt: hook runs,
        // usage records and model internals are a fifth of a Copilot transcript, and
        // counting them sent an upsert for every one.
        _line = line;
        _lineAt = at;
        bool visible;
        try { visible = Apply(d.RootElement, at); }
        catch (InvalidOperationException)
        {
            _mainText = null;
            LoseProvenance();
            Unreadable(line.Span);
            visible = true;
        }
        finally { _line = default; _lineAt = null; }
        S.Observe(at, before, visible);
        if (_mainText is { } text)
        {
            var record = _record is { } r ? r with { CompletePrefix = r.CompletePrefix && _completePrefix } : null;
            var publication = new MainTextPublication(text, record);
            S.MainText = publication;
            MainTextPublished?.Invoke(publication);
        }
        _record = null;
        _mainText = null;
    }

    // Whatever the skim took as still going may have ended in the bytes never read.
    public virtual void Skipped() { }

    protected abstract IReadOnlyList<byte[]> SkimMarkers { get; }

    // What a skimmed line contributes: counts and first-seen facts, and the few facts that
    // outlive any window (a session's model, a background shell still running), never the
    // rest of its current state.
    protected abstract void Count(JsonElement e);

    // Applies one event and says whether it is one that can change what a client shows.
    protected abstract bool Apply(JsonElement e, DateTimeOffset? at);

    protected DateTimeOffset Now(DateTimeOffset? at) => at ?? Time.GetUtcNow();

    // Half a surrogate pair ("\uD800") is read as the replacement character (Json.Repaired), as
    // history reads it: reading its text threw, which left the session unlisted (found in review
    // of #292). The turn's id is still hashed from the line as written (_line).
    static JsonDocument? TryParse(ReadOnlyMemory<byte> line)
    {
        try { return JsonDocument.Parse(Json.Repaired(line), new JsonDocumentOptions { MaxDepth = 256 }); }
        catch (JsonException) { return null; }
    }

    protected static byte[] Marker(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    protected void Prompted(string text, UserMessageFrom? from = null, string? label = null, string? key = null)
    {
        S.UserMessage = text;
        S.FirstUserMessage ??= text;
        S.UserMessageFrom = from;
        S.UserMessageLabel = label;
        S.UserMessageKey = key;
        TurnStarts();
    }

    // from and label: who wrote it, when not the person (#489). injected: context the agent was
    // given rather than a prompt anybody sent, which starts the turn but leaves userMessage alone.
    protected void UserPrompt(string text, DateTimeOffset? at, bool countsAsTurn = true, UserMessageFrom? from = null, string? label = null, bool injected = false, string? key = null, bool notice = false)
    {
        if (injected)
        {
            // No prompt: counted, it moved the turn a driver keys on, and an agent's reply lost its
            // edge to a skill loaded in the middle of its turn. A notice arriving while idle (a
            // shell's) starts a turn that is no prompt's, as Claude's notices do.
            if (notice && S.Status != SessionStatus.Working)
            {
                S.UncountedTurn = true;
                S.ForgetReasoning();
            }
            S.SetStatus(SessionStatus.Working);
            S.Activity(at);
            return;
        }
        Prompted(text, from, label, key);
        if (countsAsTurn) { S.Prompt(at); }
        S.UncountedTurn = !countsAsTurn;
        // A new message starts a new turn: last turn's reasoning would otherwise sit under
        // this turn's status.
        S.ForgetReasoning();
        S.SetStatus(SessionStatus.Working);
        S.Activity(at);
    }
}
