using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AgentBridge.Inbox.Adapters.Copilot;

namespace AgentBridge.Inbox.Adapters.Codex;

public sealed class CodexException(int code, string message) : Exception(message) { public int Code => code; }

// `codex app-server` over stdio: one JSON-RPC 2.0 message per line with the "jsonrpc" member omitted on the wire
// (codex-rs/app-server/README.md). The keeper owns the runtime's stdio and supplies the line seam. A request the server makes of
// the client (a method with an id: item/tool/requestUserInput, the approvals) goes to Requested with its id as written, and is
// answered with RespondAsync.
public sealed class CodexClient(IAcpLines lines)
{
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    readonly SemaphoreSlim writes = new(1, 1);
    long nextId = -1;
    volatile bool closed;
    public event Action<string, JsonElement>? Notified;
    public event Action<JsonElement, string, JsonElement>? Requested;
    public event Action? Closed;
    public Task RunAsync() => Task.Run(async () =>
    {
        try
        {
            while (await lines.ReadLineAsync(default) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var (m, hasId) = (doc.RootElement, doc.RootElement.TryGetProperty("id", out var id));
                if (m.TryGetProperty("method", out var method))
                {
                    // A method that is not a string names nothing this client knows: passed over, as any unknown method is. Reading it
                    // as text threw, and that closed the transport under work in flight (review of #8051).
                    if (method.ValueKind != JsonValueKind.String) { continue; }
                    var p = m.TryGetProperty("params", out var given) ? given.Clone() : default;
                    if (hasId) { Requested?.Invoke(id.Clone(), method.GetString()!, p); } else { Notified?.Invoke(method.GetString()!, p); }
                }
                else if (hasId && id.ValueKind == JsonValueKind.Number && pending.TryRemove(id.GetInt64(), out var call))
                {
                    try { _ = m.TryGetProperty("error", out var e) ? call.TrySetException(new CodexException(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString() ?? ""))
                        : call.TrySetResult(m.GetProperty("result").Clone()); }
                    catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException) { call.TrySetException(new InvalidDataException("codex:malformed-response")); }
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or ObjectDisposedException or InvalidOperationException or KeyNotFoundException or FormatException) { }
        finally
        {
            closed = true;
            foreach (var id in pending.Keys) { if (pending.TryRemove(id, out var call)) { call.TrySetException(new IOException("codex transport closed")); } }
            Closed?.Invoke();
        }
    });
    public async Task<JsonElement> RequestAsync<T>(string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref nextId);
        var call = pending[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await WriteAsync($"{{\"id\":{id},\"method\":\"{method}\",\"params\":{JsonSerializer.Serialize(parameters, info)}}}", ct); return await call.Task.WaitAsync(ct); }
        finally { pending.TryRemove(id, out _); }
    }
    public Task NotifyAsync(string method, CancellationToken ct) => WriteAsync($"{{\"method\":\"{method}\"}}", ct);
    // Answers a request the server made, by its id exactly as the server wrote it. `result` is one JSON object, unindented.
    // still: asked once this write holds the line, immediately before it is written; false and nothing is written (the answer is false).
    // An answer can wait here behind another write, and the request it answers may be settled by the server meanwhile.
    public Task<bool> RespondAsync(JsonElement id, string result, CancellationToken ct, Func<bool>? still = null) =>
        WriteAsync("{\"id\":" + id.GetRawText() + ",\"result\":" + result + "}", ct, still);
    async Task<bool> WriteAsync(string line, CancellationToken ct, Func<bool>? still = null)
    {
        // Method names are fixed ASCII literals and the source-generated params JSON is unindented, so the line has no embedded newline.
        await writes.WaitAsync(ct);
        try
        {
            if (still?.Invoke() == false) { return false; }
            await (closed ? throw new IOException("codex transport closed") : lines.WriteLineAsync(line, ct));
            return true;
        }
        finally { writes.Release(); }
    }
}
// Capabilities is sent only to ask for the experimental API, which Plan mode is part of (collaborationMode on turn/start).
public sealed record CodexInitialize(CodexClientInfo ClientInfo, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CodexCapabilities? Capabilities = null);
public sealed record CodexCapabilities(bool ExperimentalApi);
public sealed record CodexClientInfo(string Name, string Title, string Version);
public sealed record CodexThreadStart(string Cwd, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApprovalPolicy = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sandbox = null);
public sealed record CodexText(string Type, string Text);
public sealed record CodexTurnStart(string ThreadId, IReadOnlyList<CodexText> Input, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CodexCollaborationMode? CollaborationMode = null);
// EXPERIMENTAL in the app-server protocol (TurnStartParams.collaborationMode, read from the generated schema and run live Dec 16).
// The settings' own names are snake_case on the wire; a null effort or instructions means the mode's built-in ones.
public sealed record CodexCollaborationMode(string Mode, CodexModeSettings Settings);
public sealed record CodexModeSettings(string Model, [property: JsonPropertyName("reasoning_effort")] string? ReasoningEffort = null, [property: JsonPropertyName("developer_instructions")] string? DeveloperInstructions = null);
public sealed record CodexInterrupt(string ThreadId, string TurnId);
// turn/steer (TurnSteerParams, read from the generated schema): expectedTurnId is required and the request fails when it is not the active
// turn. clientUserMessageId comes back on the item Codex makes of the message.
public sealed record CodexTurnSteer(string ThreadId, IReadOnlyList<CodexText> Input, string ExpectedTurnId, string ClientUserMessageId);
[JsonSerializable(typeof(CodexInitialize)), JsonSerializable(typeof(CodexThreadStart)), JsonSerializable(typeof(CodexTurnStart)), JsonSerializable(typeof(CodexInterrupt)), JsonSerializable(typeof(CodexTurnSteer))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class CodexJson : JsonSerializerContext;
