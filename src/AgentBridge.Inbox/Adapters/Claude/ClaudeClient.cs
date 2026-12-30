using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AgentBridge.Inbox.Adapters.Copilot;

namespace AgentBridge.Inbox.Adapters.Claude;

// A control request answered with a subtype other than "success".
public sealed class ClaudeException(string subtype) : Exception("claude:control-" + subtype) { public string Subtype => subtype; }
// A write refused because the transport is down: nothing of it was written.
public sealed class ClaudeClosedException() : IOException("claude transport closed");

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
    // control_cancel_request: the runtime withdrew a request of its own (its turn was interrupted). It must never be answered afterwards.
    public event Action<string>? Withdrawn;
    public event Action<ClaudeToolResult>? ToolResult;
    // #8493: every JSON line the runtime writes is activity, which keeps an open turn from faulting turn-silent: the session the line names
    // (null if none) and the tool calls it starts (an assistant tool_use block) and finishes (a tool_result block), since a long tool writes
    // nothing while it runs. Raised before the line's own event.
    public event Action<ClaudeActivity>? Activity;
    public event Action? Closed;
    // A write whose caller had stopped waiting failed (#8377 review): nobody saw it fail, so it is raised here, once. The client is down.
    public event Action? WriteFailed;
    int writeFailed;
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
                Activity?.Invoke(new(Text(m, "session_id"), Blocks(m, "assistant", "tool_use", "id"), Blocks(m, "user", "tool_result", "tool_use_id")));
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
                    case "control_cancel_request" when Text(m, "request_id") is { } id:
                        Withdrawn?.Invoke(id);
                        break;
                    // A tool's result as the runtime hands it to the model. Only its tool_result_meta is read: the tool call's id and what
                    // was decided about it. Our own messages' echoes and results without a decision carry none and are passed over.
                    case "user" when Prop(m, "tool_result_meta") is { ValueKind: JsonValueKind.Array } metas:
                        foreach (var meta in metas.EnumerateArray())
                        {
                            if (Text(meta, "id") is { } tool && Prop(meta, "permission_decision") is var d && Text(d, "decision") is { } decision) { ToolResult?.Invoke(new(tool, decision, Text(d, "source"), Text(m, "session_id"))); }
                        }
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
    // still: as for RespondAsync, asked once this write holds the line; false and nothing is written (ClaudeException "not-written").
    public async Task<JsonElement> RequestAsync<T>(T request, JsonTypeInfo<T> info, CancellationToken ct, Func<bool>? still = null)
    {
        var id = "bridge-" + Interlocked.Increment(ref nextId);
        var call = pending[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { return await WriteAsync($"{{\"type\":\"control_request\",\"request_id\":\"{id}\",\"request\":{JsonSerializer.Serialize(request, info)}}}", ct, still) ? await call.Task.WaitAsync(ct) : throw new ClaudeException("not-written"); }
        finally { pending.TryRemove(id, out _); }
    }
    // The handshake: the answer's own capability names.
    public async Task<IReadOnlyList<string>> InitializeAsync(CancellationToken ct) =>
        Names(Prop(await RequestAsync(new ClaudeInitialize("initialize", null), ClaudeJson.Default.ClaudeInitialize, ct), "capabilities"));
    // One user message under a uuid we choose; the runtime names that uuid in command_lifecycle and in the turn's result. Priority is
    // "next" (read at the next tool boundary of an open turn), "later" (waits for the turn's end) or absent.
    // begin: asked once this write holds the line and the client is open, immediately before it is written; false and nothing is
    // written (the result is false). True marks the write as begun for the caller, under the caller's own lock.
    public Task<bool> SendUserAsync(string uuid, string sessionId, string text, string? priority, CancellationToken ct, Func<bool>? begin = null) =>
        WriteAsync(JsonSerializer.Serialize(new("user", uuid, sessionId, null, new("user", [new("text", text)]), priority), ClaudeJson.Default.ClaudeUser), ct, begin: begin);
    // Answers a request of the runtime's (can_use_tool) with a control_response naming its id. response is JSON the caller built with a
    // JSON writer; the id is encoded here, so nothing reaches the line unescaped. still: asked once this write holds the line,
    // immediately before it is written; false and nothing is written (the answer is false). An answer can wait here behind another
    // write, and the request it answers may be withdrawn meanwhile.
    // The response is spliced into the line as it is, so one that holds a line break is refused before anything is written: JSON may
    // carry a raw CR or LF between tokens (what the runtime wrote goes back as written), and that would be two lines on this wire.
    public Task<bool> RespondAsync(string requestId, string response, CancellationToken ct, Func<bool>? still = null) =>
        response.AsSpan().IndexOfAny('\r', '\n') >= 0 ? throw new ArgumentException("claude: a response is one line", nameof(response)) :
        WriteAsync($"{{\"type\":\"control_response\",\"response\":{{\"subtype\":\"success\",\"request_id\":\"{JsonEncodedText.Encode(requestId)}\",\"response\":{response}}}}}", ct, still);
    // ct ends the waits and never the write: a write that has begun is never abandoned part-way (review, Dec 18: a cancel's token
    // reached the line writer). A caller that stops waiting on a write that blocks (review, Dec 21: a cancel could hang on it) leaves it
    // holding the line until it ends, so nothing is written alongside it; if it then fails, part of a line may be on the stream, and
    // every later write fails as after the stream closed.
    async Task<bool> WriteAsync(string line, CancellationToken ct, Func<bool>? still = null, Func<bool>? begin = null)
    {
        // Request ids are fixed ASCII or encoded, and the JSON is unindented with control characters escaped, so the line has no embedded newline.
        await writes.WaitAsync(ct);
        Task? write = null;
        var abandoned = false;
        try
        {
            if (still?.Invoke() == false) { return false; }
            if (closed) { throw new ClaudeClosedException(); }
            if (begin?.Invoke() == false) { return false; }
            // A writer that throws before returning its task may have written part of the line too: it fails as a faulted write does (#8377 CCR).
            try { write = lines.WriteLineAsync(line, CancellationToken.None).AsTask(); }
            catch (Exception e) when (e is not OutOfMemoryException) { write = Task.FromException(e); }
            try { await write.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { abandoned = true; throw; }
            return true;
        }
        finally
        {
            // A write its caller stopped waiting on goes to the handler even if it has ended by now (#8377 review: one that failed between
            // the caller's cancel and this check released the line and left the client open).
            // A write its caller waited on that failed may have left part of a line too (#8377 review: a write queued behind it went out
            // after the partial line), so the client closes before the line is released.
            if (write is null || (!abandoned && write.IsCompleted)) { if (write is { IsCompletedSuccessfully: false }) { closed = true; } writes.Release(); }
            // The line is released whatever a WriteFailed handler throws (#8377 review: one that threw held every later write for good).
            else { _ = write.ContinueWith(t => { try { if (!t.IsCompletedSuccessfully) { _ = t.Exception; closed = true; if (Interlocked.Exchange(ref writeFailed, 1) == 0) { WriteFailed?.Invoke(); } } } finally { writes.Release(); } }, TaskScheduler.Default); }
        }
    }
    static JsonElement Prop(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
    static string? Text(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    // A capability list is an array of strings; anything else names nothing.
    static IReadOnlyList<string> Names(JsonElement e) => e.ValueKind == JsonValueKind.Array ? [.. e.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!)] : [];
    static JsonElement Kept(JsonElement e) => e.ValueKind == JsonValueKind.Undefined ? default : e.Clone();
    // The ids a line of that type names in its message.content blocks of that kind: tool calls started (assistant tool_use) or finished (user tool_result).
    static IReadOnlyList<string> Blocks(JsonElement m, string type, string kind, string id) =>
        Text(m, "type") == type && Prop(Prop(m, "message"), "content") is { ValueKind: JsonValueKind.Array } content
            ? [.. content.EnumerateArray().Where(b => Text(b, "type") == kind).Select(b => Text(b, id)).OfType<string>()] : [];
}
// command_lifecycle: the state ("queued", "started", "completed", "cancelled") of the message written under that uuid.
public sealed record ClaudeLifecycle(string Uuid, string State, string? SessionId);
// system/init: the session it is written for and the capabilities it declares (msg_lifecycle_v1, which the receipts need, is declared here).
public sealed record ClaudeTurnInit(string? SessionId, IReadOnlyList<string> Capabilities);
// A turn's result: the messages it answered, by the uuids they were written under.
public sealed record ClaudeResult(string? Subtype, bool IsError, string? TerminalReason, IReadOnlyList<string> UserMessageUuids, string? SessionId);
// A request from the runtime (can_use_tool: a permission or an AskUserQuestion). Request is the raw "request" member, kept for the questions slice.
public sealed record ClaudeControlRequest(string RequestId, string? Subtype, JsonElement Request);
// What the runtime decided about one tool call, from a tool result's tool_result_meta: Decision is "accept" or "reject"; Source says who
// decided ("user_temporary" and "user_reject" for an answer of ours, "config" for the owner's own rules).
public sealed record ClaudeToolResult(string ToolUseId, string Decision, string? Source, string? SessionId);
public sealed record ClaudeActivity(string? SessionId, IReadOnlyList<string> Started, IReadOnlyList<string> Finished);
public sealed record ClaudeInitialize(string Subtype, string? Hooks);
// {"subtype":"interrupt"}: ends the turn that is running. Its answer's still_queued lists the messages left waiting, which then run.
public sealed record ClaudeInterrupt(string Subtype);
public sealed record ClaudeText(string Type, string Text);
public sealed record ClaudeMessage(string Role, IReadOnlyList<ClaudeText> Content);
public sealed record ClaudeUser(string Type, string Uuid, string SessionId, string? ParentToolUseId, ClaudeMessage Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Priority);
[JsonSerializable(typeof(ClaudeInitialize)), JsonSerializable(typeof(ClaudeInterrupt)), JsonSerializable(typeof(ClaudeUser))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class ClaudeJson : JsonSerializerContext;
