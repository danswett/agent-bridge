using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RegistryRecoveryCompatibilityTests
{
    [Theory]
    [InlineData("null", false)]
    [InlineData("{}", false)]
    [InlineData("""{"registry":null}""", false)]
    [InlineData("""{"registry":{"stale":false}}""", false)]
    [InlineData("""{"registry":{"stale":"true"}}""", false)]
    [InlineData("""{"registry":{"stale":1}}""", false)]
    [InlineData("""{"registry":{"stale":false,"stale":true}}""", false)]
    [InlineData("""{"registry":{},"registry":{"stale":true}}""", false)]
    [InlineData("""{"registry":{"stale":true}}""", true)]
    public void Recovered_records_need_an_unambiguous_stale_capability(string hello, bool capable) =>
        Assert.Equal(capable, RosterFields.ReaderHandlesStale(JsonSerializer.Deserialize<JsonElement>(hello)));

    static JsonElement Record(string machine, long seq) => JsonSerializer.SerializeToElement(new
    {
        v = 1, machine, epoch = "0123456789abcdef", seq, at = DateTimeOffset.UtcNow, truncated = false,
        sessions = new[] { new { id = "aaaaaaaaaaaaaaaa", node = "agent_bridge_aaaaaaaaaaaaaaaa", state = "idle", since = DateTimeOffset.UtcNow } },
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Recovered_records_require_stale_aware_readers_even_after_the_host_returns(bool staleAware, bool hostPresent)
    {
        await using var app = RelayApp.Build([], o => o.TokenKey = Convert.ToBase64String(new byte[32]), b => b.Logging.ClearProviders());
        await using var socket = new Socket();
        using var absent = P256KeyPair.Generate();
        var machine = hostPresent ? socket.Id : Wire.DeviceId(absent.Public);
        var registry = app.Services.GetRequiredService<RelayHub>().Registry;
        Assert.Equal(1, registry.Rehydrate([("7", machine, Record(machine, 50).GetRawText())]));
        await socket.OpenAsync(app, staleAware);
        socket.Send(new { t = "registry-subscribe" });
        socket.Send(new { t = "registry-get", id = 1 });
        var row = await socket.Next("registry");
        Assert.Equal(machine, row.GetProperty("machine").GetString());
        Assert.Equal(staleAware, row.GetProperty("online").GetBoolean());
        Assert.Equal(staleAware ? JsonValueKind.Object : JsonValueKind.Null, row.GetProperty("record").ValueKind);
        Assert.Equal(staleAware, row.TryGetProperty("stale", out var stale) && stale.GetBoolean());
        if (hostPresent)
        {
            socket.Send(new { t = "registry-put", id = 2, record = Record(machine, 1) });
            var confirmed = await socket.Next("registry-changed");
            Assert.True(confirmed.GetProperty("online").GetBoolean());
            Assert.False(confirmed.TryGetProperty("stale", out _));
            Assert.Equal(1, confirmed.GetProperty("record").GetProperty("seq").GetInt64());
        }
    }

    sealed class Socket : WebSocket, IAsyncDisposable
    {
        readonly P256KeyPair key = P256KeyPair.Generate();
        readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();
        readonly Channel<JsonElement> outgoing = Channel.CreateUnbounded<JsonElement>();
        readonly CancellationTokenSource lifetime = new();
        RelayHub? hub;
        Task run = Task.CompletedTask;
        public string Id => Wire.DeviceId(key.Public);
        public async Task OpenAsync(WebApplication app, bool staleAware)
        {
            var token = app.Services.GetRequiredService<Tokens>().Issue(new Account("7", "test")).Token;
            var registry = new Dictionary<string, object> { ["maxFrameBytes"] = Wire.MaxFrame };
            if (staleAware) { registry["stale"] = true; }
            Send(new { t = "hello", token, pub = Wire.Hex(key.Public), kind = "host", name = "fake", registry });
            hub = app.Services.GetRequiredService<RelayHub>();
            run = hub.RunAsync(this, lifetime.Token);
            await Next("ready");
        }
        public void Send(object message) => incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(message));
        public async Task<JsonElement> Next(string type)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var frame = await outgoing.Reader.ReadAsync(timeout.Token);
                if (frame.GetProperty("t").GetString() == type) { return frame; }
            }
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            var frame = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan());
            if (frame.GetProperty("t").GetString() == "challenge")
            {
                var mac = Wire.ProofMac(key.Dh(Wire.Unhex(frame.GetProperty("eph").GetString()!)),
                    Wire.Unhex(frame.GetProperty("nonce").GetString()!), "7");
                Send(new { t = "proof", mac = Wire.Hex(mac) });
            }
            else { outgoing.Writer.TryWrite(frame); }
            return Task.CompletedTask;
        }
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            var bytes = await incoming.Reader.ReadAsync(ct);
            bytes.AsSpan().CopyTo(buffer.AsSpan());
            return new(bytes.Length, WebSocketMessageType.Text, true);
        }
        public override WebSocketState State => lifetime.IsCancellationRequested ? WebSocketState.Closed : WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => lifetime.Cancel();
        public override void Dispose() => Abort();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) { Abort(); return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public async ValueTask DisposeAsync()
        { lifetime.Cancel(); await run; if (hub is not null) { await hub.DrainAsync(); } key.Dispose(); lifetime.Dispose(); }
    }
}
