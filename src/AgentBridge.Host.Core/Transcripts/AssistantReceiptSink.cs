using System.Text.Json;
using AgentBridge.Host.Core.Conversation;
using AgentBridge.Host.Core.Parsing;

namespace AgentBridge.Host.Core.Transcripts;

// Receipt ingestion includes skimmed lines and notification replies, independently of card text.
internal sealed class AssistantReceiptSink(string session, AssistantMessageJournal journal, ILineSink parser, Action<string> log) : ILineSink
{
    readonly HashSet<long> _observed = [];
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

    void Observe(ReadOnlyMemory<byte> line)
    {
        if (_failed) { return; }
        var boundaryKnown = false;
        try
        {
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 256 });
            var e = document.RootElement;
            if (e.ValueKind != JsonValueKind.Object) { Gap(); return; }
            if (e.TryGetProperty("agentId", out var agent) && agent.ValueKind == JsonValueKind.String && agent.GetString() is { Length: > 0 }) { return; }
            if (!e.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) { Gap(); return; }
            var kind = type.GetString();
            if (kind == "assistant.turn_start") { _turnIndex++; return; }
            boundaryKnown = true;
            if (kind != "assistant.message") { return; }
            if (e.TryGetProperty("data", out var said) && said.ValueKind == JsonValueKind.Object && CopilotParser.MainText(said, null) is not null)
            {
                _worded++;
                _line = TurnIds.Of(line.Span);
            }
            // A main-agent message whose text cannot be hashed is a gap too, but its turn is still known.
            if (!_indexKnown || _record is not { Start: >= 0 } record || _turnIndex < 0 || !e.TryGetProperty("timestamp", out var timestamp) || timestamp.ValueKind != JsonValueKind.String
                || !timestamp.TryGetDateTimeOffset(out var at) || !e.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String) { Gap(indexLost: false); return; }
            journal.Record(session, _turnIndex, record.Start, content.GetString()!, at, deferFlush: true);
            _observed.Add(record.Start);
        }
        catch (JsonException) { Gap(); }
        catch (InvalidOperationException) { Gap(indexLost: !boundaryKnown); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { _failed = true; Gap(indexLost: false); }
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
