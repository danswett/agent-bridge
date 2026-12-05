using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Delivery.Copilot;

namespace AgentBridge.Host.Delivery.AgentReplies;

// Where Claude's transcript stands, and whether Claude has taken a relay prompt (docs/message-delivery.md "Busy sends to Claude", #3856).
// A prompt Claude takes from its queue is recorded as a "user" entry with promptSource "queued" and the same words (2.1.312, seen live; see
// ClaudePrompts); one typed while it was idle is a plain "user" entry. A relay prompt is found by the request id its framed sender line carries
// (" request <id> "), so no message text is kept anywhere. Tool results, sidechains, meta entries and the queue's own enqueue row are not it.
public static class ClaudeQueue
{
    // The transcript's length: where to start looking for what a send is followed by. 0 when it cannot be read.
    public static long Mark(string path) => Jsonl.Length(path);

    // Whether a prompt carrying this request id was recorded at or after the offset. A missing or unreadable transcript is never "taken".
    public static bool Taken(string path, long from, string requestId)
    {
        var needle = Encoding.UTF8.GetBytes(requestId);
        var found = false;
        if (Jsonl.Lines(path, from, skipFirst: false, Line) is null) { return false; }
        return found;

        void Line(ReadOnlySpan<byte> bytes, long start)
        {
            if (found || bytes.IndexOf("\"type\":\"user\""u8) < 0 || bytes.IndexOf(needle) < 0) { return; }
            JsonDocument doc;
            try { doc = JsonDocument.Parse(bytes.ToArray()); }
            catch (JsonException) { return; }
            using (doc)
            {
                var e = doc.RootElement;
                if (e.ValueKind != JsonValueKind.Object || Flag(e, "isSidechain") || Flag(e, "isMeta")) { return; }
                if (ClaudePrompts.Text(e) is { } text && RelayPrompt(text) is { } prompt && prompt.Request == requestId) { found = true; }
            }
        }
    }

    // Whether the transcript's tail holds a relay prompt enqueued at or after since and not taken since: the slot a host restart forgot.
    public static bool Unconsumed(string path, DateTimeOffset since)
    {
        var from = Math.Max(0, Jsonl.Length(path) - TailBytes);
        var enqueued = new HashSet<string>(StringComparer.Ordinal);
        if (Jsonl.Lines(path, from, skipFirst: from > 0, Line) is null) { return false; }
        return enqueued.Count > 0;

        void Line(ReadOnlySpan<byte> bytes, long start)
        {
            var queue = bytes.IndexOf("\"type\":\"queue-operation\""u8) >= 0;
            if ((!queue && bytes.IndexOf("\"type\":\"user\""u8) < 0) || bytes.IndexOf(" request "u8) < 0) { return; }
            JsonDocument doc;
            try { doc = JsonDocument.Parse(bytes.ToArray()); }
            catch (JsonException) { return; }
            using (doc)
            {
                var e = doc.RootElement;
                if (e.ValueKind != JsonValueKind.Object || Flag(e, "isSidechain") || Flag(e, "isMeta")) { return; }
                if (queue)
                {
                    // A row with no time stays: a relay prompt that cannot be placed before the process is held, the safe side.
                    if (ClaudePrompts.Str(e, "operation") == "enqueue" && ClaudePrompts.Str(e, "content") is { } content
                        && RelayPrompt(content) is { } prompt && (Jsonl.Timestamp(e) is not { } at || at >= since)) { enqueued.Add(prompt.Key); }
                }
                else if (ClaudePrompts.Text(e) is { } text && RelayPrompt(text) is { } prompt) { enqueued.Remove(prompt.Key); }
            }
        }
    }

    // How far back the slot is looked for. A relay prompt older than this tail is treated as gone.
    const long TailBytes = 4L << 20;
    // The key keeps the sender and request, but not optional presentation markers or message text.
    static readonly Regex Relay = new(@"^(\[[^\]]*? · request )([0-9a-fA-F-]{36})(?: · STALE: sent [0-9]{2}:[0-9]{2} PT, a newer message from this sender was delivered first)?(?: · send time not given)? · not typed by your user\]", RegexOptions.CultureInvariant);
    static (string Key, string Request)? RelayPrompt(string text) => Relay.Match(text) is { Success: true } m
        && Guid.TryParseExact(m.Groups[2].Value, "D", out var request) ? (m.Groups[1].Value + request.ToString("D"), m.Groups[2].Value) : null;

    static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}