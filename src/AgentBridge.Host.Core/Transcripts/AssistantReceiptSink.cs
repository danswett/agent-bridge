using System.Text.Json;
using AgentBridge.Host.Core.Conversation;
using AgentBridge.Host.Core.Parsing;

namespace AgentBridge.Host.Core.Transcripts;

// Receipt ingestion includes skimmed lines and notification replies, independently of card text.
internal sealed class AssistantReceiptSink(string session, AssistantMessageJournal journal, ILineSink parser, Action<string> log) : ILineSink
{
    readonly HashSet<long> _observed = [];
    readonly List<(int Name, int Value)> _top = [], _data = [];
    TranscriptRecord? _record;
    int _turnIndex = -1;
    bool _complete;
    bool _indexKnown;
    bool _failed;
    // This pass's replies with words, and the newest one's record, as history makes its parts (#9100).
    long _worded;
    string? _line;

    public void Reset() { journal.BeginReplay(session); _observed.Clear(); (_turnIndex, _record, _complete, _indexKnown, _worded, _line) = (-1, null, true, true, 0, null); parser.Reset(); }

    public void Record(TranscriptRecord record) { _record = record; parser.Record(record); }
    public void Parse(ReadOnlyMemory<byte> line) { Observe(line); parser.Parse(line); }
    public void Skim(ReadOnlyMemory<byte> line) { Observe(line); parser.Skim(line); }
    public void ProvenanceLost() { Gap(); parser.ProvenanceLost(); }
    public void Skipped() { Gap(); parser.Skipped(); }
    public void Dropped(ReadOnlySpan<byte> head) { Gap(); parser.Dropped(head); }

    void Gap(bool indexLost = true)
    {
        if (_complete) { log("assistant receipt journal: transcript-gap"); }
        _complete = false;
        if (indexLost) { _indexKnown = false; }
    }

    // A JsonDocument per line made cold replay build a DOM for up to the whole skim cap under the serial refresh lock.
    // One validating pass now records property offsets; lookups then run as TryGetProperty did (last duplicate wins,
    // names compared lazily in the old order), so an unreadable name or string still fails exactly where it did.
    void Observe(ReadOnlyMemory<byte> line)
    {
        if (_failed) { return; }
        var boundaryKnown = false;
        try
        {
            var span = line.Span;
            var r = Value(span, 0);
            if (r.TokenType != JsonTokenType.StartObject) { Gap(); return; }
            Properties(ref r, _top);
            if (r.Read()) { throw new JsonException(); }
            if (Find(span, _top, "agentId"u8, out var agent, out _) && agent.TokenType == JsonTokenType.String && agent.GetString() is { Length: > 0 }) { return; }
            if (!Find(span, _top, "type"u8, out var type, out _) || type.TokenType != JsonTokenType.String) { Gap(); return; }
            var kind = type.GetString();
            if (kind == "assistant.turn_start") { _turnIndex++; return; }
            boundaryKnown = true;
            if (kind != "assistant.message") { return; }
            // MainText reads a JsonElement: only an assistant message's data object is built into one, never the whole line.
            if (Find(span, _top, "data"u8, out var said, out _) && said.TokenType == JsonTokenType.StartObject && CopilotParser.MainText(JsonElement.ParseValue(ref said), null) is not null)
            {
                _worded++;
                _line = TurnIds.Of(line.Span);
            }
            // A main-agent message whose text cannot be hashed is a gap too, but its turn is still known.
            if (!_indexKnown || _record is not { Start: >= 0 } record || _turnIndex < 0 || !Find(span, _top, "timestamp"u8, out var timestamp, out _) || timestamp.TokenType != JsonTokenType.String
                || !timestamp.TryGetDateTimeOffset(out var at) || !Find(span, _top, "data"u8, out var data, out var dataAt) || data.TokenType != JsonTokenType.StartObject
                || !Find(span[dataAt..], Properties(ref data, _data), "content"u8, out var content, out _) || content.TokenType != JsonTokenType.String) { Gap(indexLost: false); return; }
            journal.Record(session, _turnIndex, record.Start, content.GetString()!, at, deferFlush: true);
            _observed.Add(record.Start);
        }
        catch (JsonException) { Gap(); }
        catch (InvalidOperationException) { Gap(indexLost: !boundaryKnown); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { _failed = true; Gap(indexLost: false); }
    }

    static Utf8JsonReader Value(ReadOnlySpan<byte> line, int at)
    {
        var r = new Utf8JsonReader(line[at..], new JsonReaderOptions { MaxDepth = 256 });
        if (!r.Read()) { throw new JsonException(); }
        return r;
    }

    // Offsets are relative to the start of the reader's span: the line, or the data object for its own properties.
    static List<(int Name, int Value)> Properties(ref Utf8JsonReader r, List<(int Name, int Value)> found)
    {
        found.Clear();
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            var name = (int)r.TokenStartIndex;
            r.Read();
            found.Add((name, (int)r.TokenStartIndex));
            r.Skip();
        }
        return found;
    }

    static bool Find(ReadOnlySpan<byte> line, List<(int Name, int Value)> found, ReadOnlySpan<byte> name, out Utf8JsonReader value, out int at)
    {
        for (var i = found.Count - 1; i >= 0; i--)
        {
            if (Named(Value(line, found[i].Name), name)) { at = found[i].Value; value = Value(line, at); return true; }
        }
        value = default;
        at = -1;
        return false;
    }

    // JsonDocument decodes an escaped name only when its raw form is longer than the name sought and matches it up to
    // the first backslash; decoding (and an invalid escape's throw) happens nowhere else. ValueTextEquals decodes the
    // same way but skips names over six times longer, which cannot match; comparing those with themselves still decodes.
    static bool Named(Utf8JsonReader n, ReadOnlySpan<byte> name)
    {
        var raw = n.ValueSpan;
        if (!n.ValueIsEscaped) { return raw.SequenceEqual(name); }
        var slash = raw.IndexOf((byte)'\\');
        if (raw.Length <= name.Length || name.Length <= slash || !raw[..slash].SequenceEqual(name[..slash])) { return false; }
        if (raw.Length / 6 > name.Length) { n.ValueTextEquals(raw); return false; }
        return n.ValueTextEquals(name);
    }

    public void Finish(TailOutcome outcome)
    {
        // Only a complete pass is verified; any other read ends the pass so its receipts can compact.
        if (_failed || !_complete || outcome != TailOutcome.Restarted) { journal.EndReplay(session); }
        if (_failed || outcome is not (TailOutcome.Restarted or TailOutcome.Appended)) { return; }
        try
        {
            if (_complete && outcome == TailOutcome.Restarted) { journal.VerifyReplay(session, _observed); }
            journal.Flush();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { _failed = true; Gap(indexLost: false); }
        // Only a transcript read whole since the host started says how many replies it holds; any other pass
        // leaves the last whole one's mark in place, and before the first there is none (#9100).
        if (!_failed && _complete) { journal.Mark(session, new ReplyMark(_worded, _line)); }
    }
}
