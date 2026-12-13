using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Inbox.Adapters.Copilot;

namespace AgentBridge.Inbox.Adapters.Claude;

public sealed class ClaudeControlException(string message) : Exception(message);

// Claude Code's stream-JSON stdio (`claude -p --input-format stream-json --output-format stream-json`), the process under the Agent SDK's
// streaming client: one JSON object per line, user messages in, typed messages out, and the SDK's control requests correlated by
// request_id. The keeper owns the runtime's stdio and supplies the line seam. The CLI's own control requests (can_use_tool) stay
// unanswered here: questions are slice K2.
public sealed class ClaudeStreamClient(IAcpLines lines)
{
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    readonly SemaphoreSlim writes = new(1, 1);
    long nextId;
    volatile bool closed;
    public event Action<string, JsonElement>? Received;
    public event Action? Closed;
    public Task RunAsync() => Task.Run(async () =>
    {
        try
        {
            while (await lines.ReadLineAsync(default) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var m = doc.RootElement;
                var type = m.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
                if (type != "control_response") { Received?.Invoke(type, m.Clone()); continue; }
                var r = m.GetProperty("response");
                if (r.TryGetProperty("request_id", out var id) && id.ValueKind == JsonValueKind.String && pending.TryRemove(id.GetString()!, out var call))
                {
                    _ = r.TryGetProperty("subtype", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() == "success"
                        ? call.TrySetResult(r.TryGetProperty("response", out var body) ? body.Clone() : default)
                        : call.TrySetException(new ClaudeControlException(r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "claude:control-error"));
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or ObjectDisposedException or InvalidOperationException or KeyNotFoundException) { }
        finally
        {
            closed = true;
            foreach (var id in pending.Keys) { if (pending.TryRemove(id, out var call)) { call.TrySetException(new IOException("claude transport closed")); } }
            Closed?.Invoke();
        }
    });
    // A control request (initialize, interrupt) answered by its control_response; the caller's token ends the wait and drops it.
    public async Task<JsonElement> ControlAsync(string subtype, CancellationToken ct)
    {
        var id = $"req_{Interlocked.Increment(ref nextId)}";
        var call = pending[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await WriteAsync(JsonSerializer.Serialize(new ClaudeControl("control_request", id, new(subtype)), ClaudeJson.Default.ClaudeControl), ct); return await call.Task.WaitAsync(ct); }
        finally { pending.TryRemove(id, out _); }
    }
    public Task SendUserAsync(string text, CancellationToken ct) =>
        WriteAsync(JsonSerializer.Serialize(new ClaudeUser("user", new("user", [new("text", text)])), ClaudeJson.Default.ClaudeUser), ct);
    async Task WriteAsync(string line, CancellationToken ct)
    {
        // Source-generated JSON is unindented and escapes control characters, so the line has no embedded newline.
        await writes.WaitAsync(ct);
        try { await (closed ? throw new IOException("claude transport closed") : lines.WriteLineAsync(line, ct)); }
        finally { writes.Release(); }
    }
}
public sealed record ClaudeText(string Type, string Text);
public sealed record ClaudeMessage(string Role, IReadOnlyList<ClaudeText> Content);
public sealed record ClaudeUser(string Type, ClaudeMessage Message);
public sealed record ClaudeControlBody(string Subtype);
public sealed record ClaudeControl(string Type, string RequestId, ClaudeControlBody Request);
[JsonSerializable(typeof(ClaudeUser)), JsonSerializable(typeof(ClaudeControl))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class ClaudeJson : JsonSerializerContext;
