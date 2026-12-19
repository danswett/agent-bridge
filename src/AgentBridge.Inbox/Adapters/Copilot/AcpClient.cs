using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AgentBridge.Inbox.Adapters.Copilot;

// ACP stdio framing: one UTF-8 JSON-RPC 2.0 message per line, no embedded newlines (https://agentclientprotocol.com/protocol/v1/transports#stdio).
// The keeper (cut f) owns the runtime's stdio and supplies this seam.
public interface IAcpLines { ValueTask<string?> ReadLineAsync(CancellationToken ct); ValueTask WriteLineAsync(string line, CancellationToken ct); }

public sealed class AcpException(int code, string message) : Exception(message) { public int Code => code; }

// Minimal client side: id-correlated requests, notifications, and the agent's notifications and requests. Agent-to-client requests
// (session/request_permission, and elicitation/create once forms are offered; no fs/terminal capability is) go to Requested; with no
// handler they stay unanswered.
public sealed class AcpClient(IAcpLines lines)
{
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    readonly SemaphoreSlim writes = new(1, 1);
    long nextId = -1;
    volatile bool closed;
    public event Action<string, JsonElement>? Notified;
    // An agent-to-client request: its id (as sent, number or string), method and params. Answer it with RespondAsync.
    public event Action<JsonElement, string, JsonElement>? Requested;
    public event Action? Closed;
    // Raised on the reading thread as a response is read, before its call completes, so it is ordered with Notified as the lines arrived;
    // the call's own continuation runs later, on another thread.
    public event Action? Answered;
    // A response this client could not decode, not an error the agent sent.
    public const string MalformedResponse = "acp:malformed-response";
    public Task RunAsync() => Task.Run(async () =>
    {
        try
        {
            while (await lines.ReadLineAsync(default) is { } line)
            {
                // #7800: the runtime's stdout can carry a line that is no message (a banner, a stray log line, a blank). Parsing it
                // threw, the loop ended, and every later prompt read as transport-closed while the runtime ran on with nobody
                // reading it. Such a line is passed over; a message that is JSON but wrongly shaped still ends the read as before.
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using var parsed = doc;
                if (doc.RootElement.ValueKind != JsonValueKind.Object) { continue; }
                var (m, hasId) = (doc.RootElement, doc.RootElement.TryGetProperty("id", out var id));
                if (m.TryGetProperty("method", out var method))
                {
                    var p = m.TryGetProperty("params", out var ps) ? ps.Clone() : default;
                    if (!hasId) { Notified?.Invoke(method.GetString()!, p); }
                    else if (id.ValueKind is JsonValueKind.Number or JsonValueKind.String) { Requested?.Invoke(id.Clone(), method.GetString()!, p); }
                }
                else if (hasId && id.ValueKind == JsonValueKind.Number && pending.TryRemove(id.GetInt64(), out var call))
                {
                    Answered?.Invoke();
                    // Removed from pending, so any decoding failure must fault the call rather than strand it.
                    try { _ = m.TryGetProperty("error", out var e) ? call.TrySetException(new AcpException(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString() ?? ""))
                        : call.TrySetResult(m.GetProperty("result").Clone()); }
                    catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException) { call.TrySetException(new AcpException(-32603, MalformedResponse)); }
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or ObjectDisposedException or InvalidOperationException or KeyNotFoundException or FormatException) { }
        finally
        {
            closed = true; // set before draining so a racing request sees it after registering
            foreach (var id in pending.Keys) { if (pending.TryRemove(id, out var call)) { call.TrySetException(new IOException("acp transport closed")); } }
            Closed?.Invoke();
        }
    });
    // Completes once the request is written; the returned task completes with its response.
    public async Task<Task<JsonElement>> SendRequestAsync<T>(string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct) =>
        (await SendAsync(method, parameters, info, ct)).Response;
    async Task<(long Id, Task<JsonElement> Response)> SendAsync<T>(string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref nextId);
        var call = pending[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await WriteAsync(id, method, parameters, info, ct); }
        catch { pending.TryRemove(id, out _); throw; }
        return (id, call.Task);
    }
    // ct also abandons the wait for the answer: the call leaves pending, so a late answer is dropped.
    public async Task<JsonElement> RequestAsync<T>(string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct)
    {
        var (id, response) = await SendAsync(method, parameters, info, ct);
        using (ct.Register(() => { if (pending.TryRemove(id, out var call)) { call.TrySetCanceled(ct); } })) { return await response; }
    }
    public Task NotifyAsync<T>(string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct) => WriteAsync(null, method, parameters, info, ct);
    // Answers an agent-to-client request; result is source-generated JSON for its result shape.
    public Task RespondAsync<T>(JsonElement id, T result, JsonTypeInfo<T> info, CancellationToken ct) =>
        WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() + ",\"result\":" + JsonSerializer.Serialize(result, info) + "}", ct);
    // Refuses an agent-to-client request with a JSON-RPC error; the message is escaped, so the line has no embedded newline.
    public Task RespondErrorAsync(JsonElement id, int code, string message, CancellationToken ct) =>
        WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() + ",\"error\":{\"code\":" + code + ",\"message\":\"" + JsonEncodedText.Encode(message) + "\"}}", ct);
    Task WriteAsync<T>(long? id, string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct) =>
        // Method names are fixed ASCII literals and the source-generated params JSON is unindented, so the line has no embedded newline.
        WriteLineAsync("{\"jsonrpc\":\"2.0\"," + (id is { } n ? $"\"id\":{n}," : "") + $"\"method\":\"{method}\",\"params\":" + JsonSerializer.Serialize(parameters, info) + "}", ct);
    async Task WriteLineAsync(string line, CancellationToken ct)
    {
        await writes.WaitAsync(ct);
        try { await (closed ? throw new IOException("acp transport closed") : lines.WriteLineAsync(line, ct)); }
        finally { writes.Release(); }
    }
}
// Request shapes: https://agentclientprotocol.com/protocol/v1/initialization, /session-setup, /prompt-turn (ContentBlock, session/cancel).
public sealed record AcpInitialize(int ProtocolVersion, AcpClientCapabilities ClientCapabilities, AcpImplementation ClientInfo);
public sealed record AcpClientCapabilities(AcpFs Fs, bool Terminal,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AcpElicitation? Elicitation = null,
    [property: JsonPropertyName("_meta"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AcpClientMeta? Meta = null);
// Copilot's ACP extension (its "Foreground activity notifications", protocol version 1): the session events the client subscribes to, sent as
// github.com/copilot/sessionEvent notifications, and whether a person is at the client. interactive:false is what Copilot assumes of any client it
// does not know as a first-party integration; it is stated, not left to that default.
public sealed record AcpClientMeta([property: JsonPropertyName("github.com/copilot")] AcpCopilotMeta Copilot);
public sealed record AcpCopilotMeta(IReadOnlyList<string> Events, bool Interactive);
// https://agentclientprotocol.com/rfds/elicitation: form support is a present, non-null `form` object (url mode is not offered).
public sealed record AcpElicitation(AcpElicitationForm Form);
public sealed record AcpElicitationForm;
public sealed record AcpFs(bool ReadTextFile, bool WriteTextFile);
public sealed record AcpImplementation(string Name, string Version);
public sealed record AcpNewSession(string Cwd, IReadOnlyList<JsonElement> McpServers);
public sealed record AcpLoadSession(string SessionId, string Cwd, IReadOnlyList<JsonElement> McpServers);
// https://agentclientprotocol.com/protocol/v1/session-config-options: one select option set to one of its advertised values.
public sealed record AcpSetConfigOption(string SessionId, string ConfigId, string Value);
// A prompt ContentBlock (https://agentclientprotocol.com/protocol/v1/content): text and resource_link are baseline; image only when the agent
// declared promptCapabilities.image. Fields a type does not use are left out.
public sealed record AcpContent(string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Data = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MimeType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Uri = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Size = null);
public sealed record AcpPrompt(string SessionId, IReadOnlyList<AcpContent> Prompt);
public sealed record AcpCancel(string SessionId);
// https://agentclientprotocol.com/protocol/v1/tool-calls#requesting-permission: the client's answer to session/request_permission.
public sealed record AcpPermissionOutcome(string Outcome, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OptionId);
public sealed record AcpPermissionResult(AcpPermissionOutcome Outcome);
// The client's answer to elicitation/create: "accept" with the form's content (field name to value), or "decline" or "cancel" without it.
public sealed record AcpElicitationResult(string Action, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Content = null);
[JsonSerializable(typeof(AcpInitialize)), JsonSerializable(typeof(AcpNewSession)), JsonSerializable(typeof(AcpLoadSession)), JsonSerializable(typeof(AcpSetConfigOption)), JsonSerializable(typeof(AcpPrompt)), JsonSerializable(typeof(AcpCancel)),
 JsonSerializable(typeof(AcpPermissionResult)), JsonSerializable(typeof(AcpElicitationResult))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class AcpJson : JsonSerializerContext;