using System.Text;
using System.Text.Json;

namespace AgentBridge.McpShim;

internal sealed record RelayTiming(TimeSpan FirstRetry, TimeSpan MaxRetry, TimeSpan Hold, TimeSpan Replay, int MaxStarts)
{
    public static readonly RelayTiming Default = new(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), 5);
}

// The agent CLI's stdio, relayed line by line to the real MCP server (#7455). When the server ends while the CLI is still there (an update's
// Update.exe ends it with the installation), the requests it held are answered with an error that says they may have taken effect, and the
// next line starts the server again from the host pointer: the client's own initialize (under an id of the shim's, whose answer goes no
// further) and initialized are replayed first, then the client is told the tool list may have changed. A line that finds no server within
// Hold, or after MaxStarts failed starts, is answered as "updating" and never sent; the next line tries again. Nothing the lines carry is
// logged: the log gets only the shim's own fixed reasons.
internal sealed class Relay(Func<CancellationToken, Task<IMcpChild>> start, TextWriter client, TextWriter? log = null, RelayTiming? timing = null, TimeProvider? time = null)
{
    internal const string Updating = "Slipgates is updating its host; call again in a moment.";
    internal const string Interrupted = "The Slipgates MCP server restarted (a host update) before it answered. The call may have taken effect: check before repeating a send, launch or end.";
    const string ListChanged = """{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""";

    readonly RelayTiming timing = timing ?? RelayTiming.Default;
    readonly TimeProvider time = time ?? TimeProvider.System;
    readonly SemaphoreSlim writing = new(1, 1);
    readonly object gate = new();
    Generation? current;
    bool ever;
    string? initialize;
    string? initialized;
    int replays;

    sealed class Generation(IMcpChild child)
    {
        public IMcpChild Child { get; } = child;
        public Dictionary<string, string> InFlight { get; } = new(StringComparer.Ordinal);
        public bool Dead;
        public string? ReplayKey;
        public readonly TaskCompletionSource<bool> Replayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Pump = Task.CompletedTask;
    }

    public async Task RunAsync(TextReader input, CancellationToken ct = default)
    {
        try
        {
            while (await input.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) { continue; }
                var (method, key, raw) = Inspect(line);
                if (method == "initialize") { initialize = line; }
                if (method == "notifications/initialized") { initialized = line; }
                var request = method is not null && key is not null;
                if (!await DeliverAsync(line, request ? key : null, raw, ct) && request) { await SendAsync(Error(raw!, Updating)); }
            }
        }
        finally
        {
            if (current is { } last)
            {
                await last.Child.DisposeAsync();
                await last.Pump;
            }
        }
    }

    // True once the line is with a server, or (a request) already answered. Only a line no server was given is tried on another: a failed
    // write proves nothing about what the server read, so its request is answered as interrupted, never sent again (a notification is let go).
    async Task<bool> DeliverAsync(string line, string? key, string? raw, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await EnsureAsync(ct) is not { } generation) { return false; }
            lock (gate)
            {
                if (generation.Dead) { continue; }
                if (key is not null) { generation.InFlight[key] = raw!; }
            }
            try
            {
                await generation.Child.WriteLineAsync(line, ct);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                bool unanswered;
                lock (gate)
                {
                    generation.Dead = true;
                    // The pump may already have answered it as interrupted; then that answer stands.
                    unanswered = key is not null && generation.InFlight.Remove(key);
                }
                if (unanswered) { await SendAsync(Error(raw!, Interrupted)); }
            }
            return true;
        }
        return false;
    }

    async Task<Generation?> EnsureAsync(CancellationToken ct)
    {
        if (current is { Dead: false } live) { return live; }
        if (current is { } gone) { await gone.Child.DisposeAsync(); await gone.Pump; current = null; }
        var deadline = time.GetUtcNow() + timing.Hold;
        var delay = timing.FirstRetry;
        for (var starts = 0; starts < timing.MaxStarts; starts++)
        {
            if (starts > 0)
            {
                if (time.GetUtcNow() + delay > deadline) { break; }
                await Task.Delay(delay, time, ct);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, timing.MaxRetry.Ticks));
            }
            IMcpChild child;
            try { child = await start(ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log?.WriteLine("agent-bridge-mcp: the MCP server did not start: " + (e is HostImageException ? e.Message : e.GetType().Name));
                continue;
            }
            var generation = new Generation(child);
            generation.Pump = PumpAsync(generation, ct);
            if (ever && initialize is not null && !await ReplayAsync(generation, ct))
            {
                lock (gate) { generation.Dead = true; }
                await child.DisposeAsync();
                await generation.Pump;
                log?.WriteLine("agent-bridge-mcp: the restarted MCP server did not initialize");
                continue;
            }
            var restarted = ever;
            ever = true;
            current = generation;
            if (restarted && initialized is not null) { await SendAsync(ListChanged); }
            return generation;
        }
        return null;
    }

    async Task<bool> ReplayAsync(Generation generation, CancellationToken ct)
    {
        var id = "agent-bridge-mcp-replay-" + ++replays;
        generation.ReplayKey = "s:" + id;
        try
        {
            await generation.Child.WriteLineAsync(WithId(initialize!, id), ct);
            if (!await generation.Replayed.Task.WaitAsync(timing.Replay, time, ct)) { return false; }
            if (initialized is not null) { await generation.Child.WriteLineAsync(initialized, ct); }
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException) { return false; }
    }

    async Task PumpAsync(Generation generation, CancellationToken ct)
    {
        try
        {
            while (await generation.Child.ReadLineAsync(ct) is { } line)
            {
                var (method, key, _) = Inspect(line);
                if (method is null && key is not null)
                {
                    if (key == generation.ReplayKey)
                    {
                        generation.ReplayKey = null;
                        generation.Replayed.TrySetResult(true);
                        continue;
                    }
                    // Only a request still in flight is answered: one already answered as interrupted stays answered once.
                    bool held;
                    lock (gate) { held = generation.InFlight.Remove(key); }
                    if (!held) { continue; }
                }
                await SendAsync(line);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
        string[] lost;
        lock (gate)
        {
            generation.Dead = true;
            lost = [.. generation.InFlight.Values];
            generation.InFlight.Clear();
        }
        generation.Replayed.TrySetResult(false);
        try
        {
            foreach (var raw in lost) { await SendAsync(Error(raw, Interrupted)); }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    async Task SendAsync(string line)
    {
        await writing.WaitAsync();
        try
        {
            await client.WriteLineAsync(line);
            await client.FlushAsync();
        }
        finally { writing.Release(); }
    }

    // A message's method, and its id as a key (a string id by its value, however escaped; a number by its text) and as written.
    internal static (string? Method, string? Key, string? Raw) Inspect(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { return (null, null, null); }
            var method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (!root.TryGetProperty("id", out var id)) { return (method, null, null); }
            return id.ValueKind switch
            {
                JsonValueKind.String => (method, "s:" + id.GetString(), id.GetRawText()),
                JsonValueKind.Number => (method, "n:" + id.GetRawText(), id.GetRawText()),
                _ => (method, null, null),
            };
        }
        catch (JsonException) { return (null, null, null); }
    }

    static string Error(string raw, string message) =>
        $$$"""{"jsonrpc":"2.0","id":{{{raw}}},"error":{"code":-32000,"message":"{{{message}}}"}}""";

    static string WithId(string line, string id)
    {
        using var document = JsonDocument.Parse(line);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals("id")) { writer.WriteString("id", id); }
                else { property.WriteTo(writer); }
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
