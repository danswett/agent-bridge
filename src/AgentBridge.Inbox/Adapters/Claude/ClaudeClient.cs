using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AgentBridge.Inbox.Adapters.Copilot;

namespace AgentBridge.Inbox.Adapters.Claude;

// A control request answered with a subtype other than "success".
public sealed class ClaudeException(string subtype) : Exception("claude:control-" + subtype) { public string Subtype => subtype; }

// `claude -p --input-format stream-json --output-format stream-json --verbose --replay-user-messages --session-id <ours>
// --permission-prompt-tool stdio` over stdio: one JSON object per line each way. The wire is not documented; every shape here is from the
// live capture of Claude Code 2.1.341 (Dec 16) and nothing else. The keeper owns the runtime's stdio and supplies the line seam.
// Only what the adapter core needs is surfaced: the answer to a control request of ours, command_lifecycle, result, system/init and the
// runtime's own control requests (can_use_tool), which stay unanswered here. Every other line type, and every unknown member, is passed over.
// The two capability lists differ: the initialize answer's does not name msg_lifecycle_v1; system/init's does.
public sealed class ClaudeClient(IAcpLines lines)
{
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    readonly SemaphoreSlim writes = new(1, 1);
    long nextId;
    volatile bool closed;
    public event Action<ClaudeLifecycle>? Lifecycle;
    public event Action<ClaudeResult>? Result;
    // system/init, written at the start of every turn (not once, and so only after the first message is written).
    public event Action<ClaudeTurnInit>? TurnInit;
    public event Action<ClaudeControlRequest>? Requested;
    public event Action? Closed;
    public Task RunAsync() => Task.Run(async () =>
    {
        try
        {
            while (await lines.ReadLineAsync(default) is { } line)
            {
                // Unlike CodexClient, and as AcpClient since #7800: a line that is not JSON (a stray log line, a blank) is passed over. Ending
                // the read on one left every later message transport-closed while the runtime ran on with nobody reading it. Only a closed
                // stream or an I/O failure ends the read. A line that is JSON but of no known shape is skipped too: the runtime writes many
                // line types and adds members.
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using var parsed = doc;
                var m = doc.RootElement;
                switch (Text(m, "type"))
                {
                    // The runtime also echoes our own control_response lines back; their request ids are never pending, so they fall through.
                    case "control_response" when Prop(m, "response") is var r && Text(r, "request_id") is { } id && pending.TryRemove(id, out var call):
                        _ = Text(r, "subtype") is "success" ? call.TrySetResult(Kept(Prop(r, "response"))) : call.TrySetException(new ClaudeException(Text(r, "subtype") ?? "malformed"));
                        break;
                    case "command_lifecycle" when Text(m, "command_uuid") is { } uuid && Text(m, "state") is { } state:
                        Lifecycle?.Invoke(new(uuid, state, Text(m, "session_id")));
                        break;
                    case "result":
                        var named = Prop(m, "user_message_uuids") is { ValueKind: JsonValueKind.Array } list
                            ? list.EnumerateArray().Where(u => u.ValueKind == JsonValueKind.String).Select(u => u.GetString()!).ToArray() : [];
                        Result?.Invoke(new(Text(m, "subtype"), Prop(m, "is_error").ValueKind == JsonValueKind.True, Text(m, "terminal_reason"), named, Text(m, "session_id")));
                        break;
                    case "system" when Text(m, "subtype") is "init":
                        TurnInit?.Invoke(new(Text(m, "session_id"), Names(Prop(m, "capabilities"))));
                        break;
                    case "control_request" when Text(m, "request_id") is { } id:
                        Requested?.Invoke(new(id, Text(Prop(m, "request"), "subtype"), Kept(Prop(m, "request"))));
                        break;
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or ObjectDisposedException or InvalidOperationException or KeyNotFoundException or FormatException) { }
        finally
        {
            closed = true; // set before draining so a racing request sees it after registering
            foreach (var id in pending.Keys) { if (pending.TryRemove(id, out var call)) { call.TrySetException(new IOException("claude transport closed")); } }
            Closed?.Invoke();
        }
    });
    // {"type":"control_request","request_id":"<id>","request":{...}}, answered by a control_response naming that id: returns its inner response.
    public async Task<JsonElement> RequestAsync<T>(T request, JsonTypeInfo<T> info, CancellationToken ct)
    {
        var id = "bridge-" + Interlocked.Increment(ref nextId);
        var call = pending[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await WriteAsync($"{{\"type\":\"control_request\",\"request_id\":\"{id}\",\"request\":{JsonSerializer.Serialize(request, info)}}}", ct); return await call.Task.WaitAsync(ct); }
        finally { pending.TryRemove(id, out _); }
    }
    // The handshake: the answer's own capability names.
    public async Task<IReadOnlyList<string>> InitializeAsync(CancellationToken ct) =>
        Names(Prop(await RequestAsync(new ClaudeInitialize("initialize", null), ClaudeJson.Default.ClaudeInitialize, ct), "capabilities"));
    // One user message under a uuid we choose; the runtime names that uuid in command_lifecycle and in the turn's result. Priority is
    // "next" (read at the next tool boundary of an open turn), "later" (waits for the turn's end) or absent.
    public Task SendUserAsync(string uuid, string sessionId, string text, string? priority, CancellationToken ct) =>
        WriteAsync(JsonSerializer.Serialize(new("user", uuid, sessionId, null, new("user", [new("text", text)]), priority), ClaudeJson.Default.ClaudeUser), ct);
    async Task WriteAsync(string line, CancellationToken ct)
    {
        // Request ids are fixed ASCII and the source-generated JSON is unindented with control characters escaped, so the line has no embedded newline.
        await writes.WaitAsync(ct);
        try { await (closed ? throw new IOException("claude transport closed") : lines.WriteLineAsync(line, ct)); }
        finally { writes.Release(); }
    }
    static JsonElement Prop(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
    static string? Text(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    // A capability list is an array of strings; anything else names nothing.
    static IReadOnlyList<string> Names(JsonElement e) => e.ValueKind == JsonValueKind.Array ? [.. e.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!)] : [];
    static JsonElement Kept(JsonElement e) => e.ValueKind == JsonValueKind.Undefined ? default : e.Clone();
}
// command_lifecycle: the state ("queued", "started", "completed", "cancelled") of the message written under that uuid.
public sealed record ClaudeLifecycle(string Uuid, string State, string? SessionId);
// system/init: the session it is written for and the capabilities it declares (msg_lifecycle_v1, which the receipts need, is declared here).
public sealed record ClaudeTurnInit(string? SessionId, IReadOnlyList<string> Capabilities);
// A turn's result: the messages it answered, by the uuids they were written under.
public sealed record ClaudeResult(string? Subtype, bool IsError, string? TerminalReason, IReadOnlyList<string> UserMessageUuids, string? SessionId);
// A request from the runtime (can_use_tool: a permission or an AskUserQuestion). Request is the raw "request" member, kept for the questions slice.
public sealed record ClaudeControlRequest(string RequestId, string? Subtype, JsonElement Request);
public sealed record ClaudeInitialize(string Subtype, string? Hooks);
public sealed record ClaudeText(string Type, string Text);
public sealed record ClaudeMessage(string Role, IReadOnlyList<ClaudeText> Content);
public sealed record ClaudeUser(string Type, string Uuid, string SessionId, string? ParentToolUseId, ClaudeMessage Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Priority);
[JsonSerializable(typeof(ClaudeInitialize)), JsonSerializable(typeof(ClaudeUser))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class ClaudeJson : JsonSerializerContext;
