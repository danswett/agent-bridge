using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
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

    static readonly DateTimeOffset At = new(2026, 12, 9, 20, 0, 0, TimeSpan.FromHours(-8));
    static JsonElement Record(string machine, long seq, int page = 0, int pages = 1, int count = 1) => JsonSerializer.SerializeToElement(new
    {
        v = 1, machine, epoch = "0123456789abcdef", seq, at = At, truncated = false, page, pages,
        sessions = Enumerable.Range(0, count).Select(i => new { id = i.ToString("x16"), node = "agent_bridge_aaaaaaaaaaaaaaaa", state = "idle", since = At }).ToArray(),
    });

    static WebApplication App(MemoryRosterStore store, FakeTimeProvider time) => RelayApp.Build([], o =>
    { o.TokenKey = Convert.ToBase64String(new byte[32]); o.Roster.RegistryStore = store; o.Roster.Time = time; o.Roster.FlushEvery = TimeSpan.FromDays(1); }, b => b.Logging.ClearProviders());
    static RegistrySnapshot Writer(WebApplication app) => app.Services.GetServices<IHostedService>().OfType<RegistrySnapshot>().Single();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_never_exposes_an_incomplete_or_conflicting_page_set(bool conflicting)
    {
        var registry = new SessionRegistry(new FakeTimeProvider(At));
        var rows = new List<(string, string, string)> { ("7", "m", Record("m", 1, 0, 2).GetRawText()) };
        if (conflicting) { rows.Add(("7", "m", Record("m", 2, 1, 2).GetRawText())); }
        Assert.Equal(0, registry.Rehydrate(rows));
        Assert.Empty(registry.Read("7"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Checkpoint_restarts_preserve_unconfirmed_pages_and_receipt_deadlines_and_never_flush_during_drain(int pages)
    {
        var store = new MemoryRosterStore();
        var time = new FakeTimeProvider(At);
        await using var first = App(store, time);
        var registry = first.Services.GetRequiredService<RelayHub>().Registry;
        var writer = Writer(first);
        await writer.StartAsync(default);
        foreach (var machine in new[] { "aaaaaaaaaaaaaaaa", "bbbbbbbbbbbbbbbb" })
            for (var page = 0; page < pages; page++) { Assert.Null(registry.Put("7", machine, Record(machine, 50, page, pages))); }
        await writer.FlushAsync(default);
        Assert.Equal(1, store.Writes);
        await writer.StopAsync(default);
        time.Advance(TimeSpan.FromSeconds(20));
        await using var second = App(store, time);
        writer = Writer(second);
        await writer.StartAsync(default);
        registry = second.Services.GetRequiredService<RelayHub>().Registry;
        Assert.Equal(2 * pages, registry.Snapshot().Count);
        Assert.All(registry.Snapshot(), row => { Assert.True(registry.IsStale(row.Account, row.Machine)); Assert.Equal(At, row.ReceivedAt); });
        for (var page = 0; page < pages; page++)
        {
            Assert.Null(registry.Put("7", "aaaaaaaaaaaaaaaa", Record("aaaaaaaaaaaaaaaa", 1, page, pages)));
            Assert.Equal(page < pages - 1, registry.IsStale("7", "aaaaaaaaaaaaaaaa"));
        }
        Assert.Null(registry.Put("7", "bbbbbbbbbbbbbbbb", Record("bbbbbbbbbbbbbbbb", 1, 0, 2)));
        Assert.True(registry.IsStale("7", "bbbbbbbbbbbbbbbb"));
        await writer.FlushAsync(default);
        await writer.StopAsync(default);
        time.Advance(TimeSpan.FromSeconds(20));
        await using var third = App(store, time);
        writer = Writer(third);
        await writer.StartAsync(default);
        registry = third.Services.GetRequiredService<RelayHub>().Registry;
        Assert.Equal(2 * pages, registry.Snapshot().Count);
        Assert.All(registry.Snapshot(), row => Assert.Equal(row.Machine == "aaaaaaaaaaaaaaaa" ? At.AddSeconds(20) : At, row.ReceivedAt));
        Assert.All(registry.Snapshot().Where(row => row.Machine == "bbbbbbbbbbbbbbbb"),
            row => Assert.Equal(50, JsonSerializer.Deserialize<JsonElement>(row.Json).GetProperty("seq").GetInt64()));
        time.Advance(TimeSpan.FromSeconds(21));
        Assert.Equal(pages, registry.Snapshot().Count);
        Assert.All(registry.Snapshot(), row => Assert.Equal("aaaaaaaaaaaaaaaa", row.Machine));
        await writer.FlushAsync(default);
        var writes = store.Writes;
        Assert.Null(registry.Put("7", "cccccccccccccccc", Record("cccccccccccccccc", 1)));
        await third.Services.GetRequiredService<RelayHub>().DrainAsync();
        await writer.FlushAsync(default);
        await writer.StopAsync(default);
        Assert.Equal(writes, store.Writes);
        time.Advance(TimeSpan.FromSeconds(20));
        await using var fourth = App(store, time);
        writer = Writer(fourth);
        await writer.StartAsync(default);
        Assert.Empty(fourth.Services.GetRequiredService<RelayHub>().Registry.Snapshot());
        await writer.StopAsync(default);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, 1, 600)]
    [InlineData(false, false, 2, 1)]
    public async Task Recovered_records_require_stale_aware_readers_even_after_the_host_returns(bool staleAware, bool hostPresent, int pages = 1, int count = 1)
    {
        await using var app = RelayApp.Build([], o => o.TokenKey = Convert.ToBase64String(new byte[32]), b => b.Logging.ClearProviders());
        await using var socket = new Socket();
        using var absent = P256KeyPair.Generate();
        var machine = hostPresent ? socket.Id : Wire.DeviceId(absent.Public);
        var registry = app.Services.GetRequiredService<RelayHub>().Registry;
        if (count > 1) { Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(Record(machine, 50, count: count).GetRawText()), Wire.MaxFrame + 1, RosterFields.MaxRecordBytes); }
        Assert.Equal(1, registry.Rehydrate(Enumerable.Range(0, pages).Select(page => ("7", machine, Record(machine, 50, page, pages, count).GetRawText()))));
        var ready = await socket.OpenAsync(app, staleAware);
        Assert.Contains(ready.GetProperty("capabilities").EnumerateArray(), c => c.GetString() == RegistryStreamProtocol.RelayCapability);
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

    // #6394: a recovered page set has no legacy companion. A stale-aware reader without page sets reads it offline and keeps
    // its stream, rather than losing the stream for the connection's lifetime.
    [Fact]
    public async Task A_recovered_page_set_reads_offline_to_a_stale_aware_reader_without_page_sets()
    {
        await using var app = RelayApp.Build([], o => o.TokenKey = Convert.ToBase64String(new byte[32]), b => b.Logging.ClearProviders());
        await using var socket = new Socket();
        using var absent = P256KeyPair.Generate();
        var machine = Wire.DeviceId(absent.Public);
        Assert.Equal(1, app.Services.GetRequiredService<RelayHub>().Registry.Rehydrate(Enumerable.Range(0, 2).Select(page => ("7", machine, Record(machine, 50, page, 2).GetRawText()))));
        var ready = await socket.OpenAsync(app, staleAware: true);
        Assert.Contains(ready.GetProperty("capabilities").EnumerateArray(), c => c.GetString() == RegistryStreamProtocol.RelayCapability);
        socket.Send(new { t = "registry-get", id = 1 });
        var row = await socket.Next("registry");
        Assert.Equal(machine, row.GetProperty("machine").GetString());
        Assert.False(row.GetProperty("online").GetBoolean());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("record").ValueKind);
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
        public async Task<JsonElement> OpenAsync(WebApplication app, bool staleAware)
        {
            var token = app.Services.GetRequiredService<Tokens>().Issue(new Account("7", "test")).Token;
            var registry = new Dictionary<string, object> { ["maxFrameBytes"] = Wire.MaxFrame };
            if (staleAware) { registry["stale"] = true; }
            Send(new { t = "hello", token, pub = Wire.Hex(key.Public), kind = "host", name = "fake", registry });
            hub = app.Services.GetRequiredService<RelayHub>();
            run = hub.RunAsync(this, lifetime.Token);
            return await Next("ready");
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
