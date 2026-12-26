using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Delivery.Copilot;

namespace AgentBridge.Host.Delivery.AgentReplies;

// Where Claude's transcript stands, and whether Claude has taken a relay prompt (docs/message-delivery.md "Busy sends to Claude", #3856).
// A prompt Claude takes from its queue is recorded as a "user" entry with promptSource "queued" and the same words (2.1.312, seen live; see
// ClaudePrompts); one typed while it was idle is a plain "user" entry; one taken while it works (2.1.317) is a queued_command attachment of the
// person's prompt and no user entry (#6061). A relay prompt is found by the request id its framed sender line carries
// (" request <id> "), so no message text is kept anywhere. Tool results, sidechains, meta entries, a notice's attachment and the queue's own enqueue row are not it.
public static class ClaudeQueue
{
    // The transcript's length: where to start looking for what a send is followed by. 0 when it cannot be read.
    public static long Mark(string path) => Jsonl.Length(path);

    // Whether a prompt carrying this request id was recorded at or after the offset. A missing or unreadable transcript is never "taken".
    public static bool Taken(string path, long from, string requestId) => Scan(path, from, requestId).Found;

    // #6258: the lane's keyless watch for the take of a relay prompt Claude queued: true once a prompt carrying the enqueued prompt's
    // own request id is taken, null until then (never false: the lane's watch ends it). Each read resumes where the last stopped.
    // A queued prompt with no relay frame has no id to match, so it has no probe and stays unconfirmed.
    public static Func<bool?>? TakeProbe(string path, long from, string enqueued)
    {
        if (RelayPrompt(enqueued) is not { } prompt) { return null; }
        var start = from;
        var taken = false;
        var gate = new object();
        return () =>
        {
            lock (gate)
            {
                if (!taken)
                {
                    var (found, to) = Scan(path, start, prompt.Request);
                    taken = found;
                    if (to is { } end) { start = end; }
                }
                return taken ? true : null;
            }
        };
    }

    static (bool Found, long? To) Scan(string path, long from, string requestId)
    {
        var needle = Encoding.UTF8.GetBytes(requestId);
        var found = false;
        var to = Jsonl.Lines(path, from, skipFirst: false, Line);
        return (found && to is not null, to);

        void Line(ReadOnlySpan<byte> bytes, long start)
        {
            if (found || bytes.IndexOf(needle) < 0 || bytes.IndexOf("\"type\":\"user\""u8) < 0 && bytes.IndexOf("\"queued_command\""u8) < 0) { return; }
            JsonDocument doc;
            try { doc = JsonDocument.Parse(bytes.ToArray()); }
            catch (JsonException) { return; }
            using (doc)
            {
                var e = doc.RootElement;
                if (e.ValueKind != JsonValueKind.Object || Flag(e, "isSidechain") || Flag(e, "isMeta")) { return; }
                if (TakenText(e) is { } text && RelayPrompt(text) is { } prompt && prompt.Request == requestId) { found = true; }   // root type, as in Unconsumed: an assistant quote is not taken
            }
        }
    }

    // Whether a relay prompt enqueued since is untaken, or bounded history cannot prove this session's queue empty.
    public static bool Unconsumed(string path, DateTimeOffset since)
    {
        var length = HistoryLength();
        if (length == -1) { return false; }
        if (length is null or > TailBytes) { return true; }
        var enqueued = new HashSet<string>(StringComparer.Ordinal);
        var end = Jsonl.Lines(path, 0, skipFirst: false, Line);
        return end is null || end != HistoryLength() || enqueued.Count > 0;

        long? HistoryLength()
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return file.Length;
            }
            catch (FileNotFoundException) { return -1; }
            catch (DirectoryNotFoundException) { return -1; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }

        void Line(ReadOnlySpan<byte> bytes, long start)
        {
            var queue = bytes.IndexOf("\"type\":\"queue-operation\""u8) >= 0;
            // Every queue row is parsed: one cut before its request is still unknown, so held.
            if (!queue && (bytes.IndexOf("\"type\":\"user\""u8) < 0 && bytes.IndexOf("\"queued_command\""u8) < 0 || bytes.IndexOf(" request "u8) < 0)) { return; }
            JsonDocument doc;
            try { doc = JsonDocument.Parse(bytes.ToArray()); }
            catch (JsonException) { if (queue) { enqueued.Add(""); } return; }   // an unreadable queue row's request is unknown: held, never proven free ("" no prompt key removes)
            using (doc)
            {
                var e = doc.RootElement;
                if (e.ValueKind != JsonValueKind.Object || Flag(e, "isSidechain") || Flag(e, "isMeta")) { return; }
                var type = ClaudePrompts.Str(e, "type");   // the root type: a nested {"type":"user"} (tool input) is not a prompt
                if (type == "queue-operation")
                {
                    // A row with no time stays: a relay prompt that cannot be placed before the process is held, the safe side.
                    if (ClaudePrompts.Str(e, "operation") == "enqueue" && ClaudePrompts.Str(e, "content") is { } content
                        && RelayPrompt(content) is { } prompt && (Jsonl.Timestamp(e) is not { } at || at >= since)) { enqueued.Add(prompt.Key); }
                }
                else if (TakenText(e) is { } text && RelayPrompt(text) is { } prompt) { enqueued.Remove(prompt.Key); }
            }
        }
    }

    // The words of a prompt Claude took: a "user" entry's, or, for one taken while it works (2.1.317, #6061), a queued_command
    // attachment's of the person's prompt (as ClaudeParser.QueuedPrompt reads it). A notice's attachment is not one.
    static string? TakenText(JsonElement e)
    {
        var type = ClaudePrompts.Str(e, "type");
        if (type == "user") { return ClaudePrompts.Text(e); }
        if (type != "attachment" || !e.TryGetProperty("attachment", out var a) || a.ValueKind != JsonValueKind.Object
            || ClaudePrompts.Str(a, "type") != "queued_command" || ClaudePrompts.Str(a, "commandMode") != "prompt"
            || !a.TryGetProperty("origin", out var origin) || origin.ValueKind != JsonValueKind.Object || ClaudePrompts.Str(origin, "kind") != "human") { return null; }
        return ClaudePrompts.Str(a, "prompt");
    }

    // Bound transcript-derived admission; omitted history leaves the slot held/unknown, never proven free. A longer transcript
    // refusing queueHeld is intended (#6061 item 3; docs/message-delivery.md "Incomplete history on admission").
    const long TailBytes = 4L << 20;
    // The key keeps the sender and request, but not optional presentation markers, the backlog summary or message text.
    static readonly Regex Relay = new(@"^(\[[^\]]*? · request )([0-9a-fA-F-]{36})(?: · STALE: sent [0-9]{2}:[0-9]{2} PT, a newer message from this sender was delivered first)?(?: · send time not given)?(?: · [^·\]]+?)? · not typed by your user\]", RegexOptions.CultureInvariant);
    static (string Key, string Request)? RelayPrompt(string text) => Relay.Match(text) is { Success: true } m
        && Guid.TryParseExact(m.Groups[2].Value, "D", out var request) ? (m.Groups[1].Value + request.ToString("D"), m.Groups[2].Value) : null;

    static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}