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

// Minimal client side: id-correlated requests, notifications, and the agent's notifications. Agent-to-client requests (only
// session/request_permission, since no fs/terminal capability is offered) stay unanswered: questions are cut g.
public sealed class AcpClient(IAcpLines lines)
{
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    readonly SemaphoreSlim writes = new(1, 1);
    long nextId = -1;
    volatile bool closed;
    public event Action<string, JsonElement>? Notified;
    public event Action? Closed;
    public Task RunAsync() => Task.Run(async () =>
    {
        try
        {
            while (await lines.ReadLineAsync(default) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var (m, hasId) = (doc.RootElement, doc.RootElement.TryGetProperty("id", out var id));
                if (m.TryGetProperty("method", out var method)) { if (!hasId) { Notified?.Invoke(method.GetString()!, m.TryGetProperty("params", out var p) ? p.Clone() : default); } }
                else if (hasId && id.ValueKind == JsonValueKind.Number && pending.TryRemove(id.GetInt64(), out var call))
                {
                    // Removed from pending, so any decoding failure must fault the call rather than strand it.
                    try { _ = m.TryGetProperty("error", out var e) ? call.TrySetException(new AcpException(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString() ?? ""))
                        : call.TrySetResult(m.GetProperty("result").Clone()); }
                    catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException) { call.TrySetException(new AcpException(-32603, "acp:malformed-response")); }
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
    public async Task<Task<JsonElement>> SendRequestAsync<T>(string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref nextId);
        var call = pending[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await WriteAsync(id, method, parameters, info, ct); }
        catch { pending.TryRemove(id, out _); throw; }
        return call.Task;
    }
    public async Task<JsonElement> RequestAsync<T>(string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct) => await await SendRequestAsync(method, parameters, info, ct);
    public Task NotifyAsync<T>(string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct) => WriteAsync(null, method, parameters, info, ct);
    async Task WriteAsync<T>(long? id, string method, T parameters, JsonTypeInfo<T> info, CancellationToken ct)
    {
        // Method names are fixed ASCII literals and the source-generated params JSON is unindented, so the line has no embedded newline.
        var line = "{\"jsonrpc\":\"2.0\"," + (id is { } n ? $"\"id\":{n}," : "") + $"\"method\":\"{method}\",\"params\":" + JsonSerializer.Serialize(parameters, info) + "}";
        await writes.WaitAsync(ct);
        try { await (closed ? throw new IOException("acp transport closed") : lines.WriteLineAsync(line, ct)); }
        finally { writes.Release(); }
    }
}
// Request shapes: https://agentclientprotocol.com/protocol/v1/initialization, /session-setup, /prompt-turn (text ContentBlock, session/cancel).
public sealed record AcpInitialize(int ProtocolVersion, AcpClientCapabilities ClientCapabilities, AcpImplementation ClientInfo);
public sealed record AcpClientCapabilities(AcpFs Fs, bool Terminal);
public sealed record AcpFs(bool ReadTextFile, bool WriteTextFile);
public sealed record AcpImplementation(string Name, string Version);
public sealed record AcpNewSession(string Cwd, IReadOnlyList<JsonElement> McpServers);
public sealed record AcpText(string Type, string Text);
public sealed record AcpPrompt(string SessionId, IReadOnlyList<AcpText> Prompt);
public sealed record AcpCancel(string SessionId);
[JsonSerializable(typeof(AcpInitialize)), JsonSerializable(typeof(AcpNewSession)), JsonSerializable(typeof(AcpPrompt)), JsonSerializable(typeof(AcpCancel))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class AcpJson : JsonSerializerContext;