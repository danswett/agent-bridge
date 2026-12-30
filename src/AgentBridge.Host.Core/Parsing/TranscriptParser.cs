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
    internal event Action<DriverPrompt>? PromptRead;
    // The shown prompt's readable record survives a later boundary losing activity.turn.
    internal string? PromptTurn { get; private set; }
    // A prompt may be in bytes that were never read or could not be parsed.
    internal event Action? PromptsLost;
    // A parsed record could not be read since the last reset: lost to the session's state, as a dropped line is
    // (TranscriptTail.Dropped).
    internal bool Lost { get; private set; }

    public virtual void Reset()
    {
        S.Reset();
        PromptTurn = null;
        _record = null;
        _completePrefix = true;
        Lost = false;
        Malformed = false;
    }

    // #8458 Hp5Kx, Hsma8: a line read in full that could not be applied may have been any event (a turn start, a tool, a sub-agent's
    // start), and no later event says what it lost, so the status is not known to be the runtime's own until the transcript is read anew.
    internal bool Malformed { get; private set; }

    // A line that parsed but lacks what its event needs: the reading it would have given is lost (r5092250782).
    protected void MarkMalformed() => Malformed = Lost = true;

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
    protected void TurnStarts(UserMessageFrom? from = null)
    {
        S.TurnId = PromptTurn = RecordId;
        S.TurnStartedAt = S.TurnId is null ? null : _lineAt;
        if (S.TurnId is { } turn && S.UserMessage is { } text) { PromptRead?.Invoke(new(turn, text, from)); }
    }

    // What a record that may start a turn carries (Conversation.TurnMarks); null for an agent
    // without history.
    protected virtual Conversation.TurnMarks? Turns => null;

    protected virtual bool MayStartTurn(ReadOnlySpan<byte> line) => Turns?.MayStart(line) == true;

    // Any unreadable line may be a prompt, even one torn in its turn mark, so prompt evidence is
    // lost. An unreadable turn boundary makes reply ownership unknown until a readable boundary
    // establishes it. History gives an unreadable prompt its own id, never the last prompt's.
    protected virtual void Unreadable(ReadOnlySpan<byte> line)
    {
        PromptsLost?.Invoke();
        if (MayStartTurn(line)) { UnreadableTurn(); }
    }

    protected virtual void UnreadableTurn() => (S.TurnId, S.TurnStartedAt) = (null, null);

    protected void Unreadable() => Unreadable(_line.Span);

    // A line longer than the tail reads, of which only its start was seen: as history decides
    // (HistoryReader.Examine), by that start alone. Its start cannot rule out a prompt.
    void ILineSink.Dropped(ReadOnlySpan<byte> head) { Malformed = true; LoseProvenance(); Unreadable(head); }

    void ILineSink.Skipped()
    {
        LoseProvenance();
        PromptsLost?.Invoke();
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
            Lost = true;
            Malformed = true;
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
        var applied = true;
        S.Undated = at is null;
        try { visible = Apply(d.RootElement, at); }
        catch (InvalidOperationException)
        {
            _mainText = null;
            Lost = true;
            LoseProvenance();
            Unreadable(line.Span);
            visible = true;
            applied = false;
        }
        finally { _line = default; _lineAt = null; S.Undated = false; }
        S.Observe(at, before, visible);
        if (!applied) { Malformed = true; }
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
        TurnStarts(from);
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
