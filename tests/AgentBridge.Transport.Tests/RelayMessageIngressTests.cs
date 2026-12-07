using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageIngressTests
{
    static readonly World World = Scenario();
    static World Scenario()
    {
        var w = new World { AccountId = "7" };
        w.Genesis(); w.Add("H", "G", "H", "G", kind: "host"); w.Add("T", "G", "T", "H", kind: "host");
        return w;
    }

    static P256KeyPair Key(string name)
    {
        var k = global::World.Keys(name).Dh;
        var d = k.D.ToByteArray(isUnsigned: true, isBigEndian: true);
        return P256KeyPair.FromParameters([.. new byte[32 - d.Length], .. d], k.Public[1..33], k.Public[33..65]);
    }

    static async Task<WebApplication> App(Store store, bool? enabled = true, bool enforce = true)
    {
        var app = RelayApp.Build([], o =>
        {
            o.TokenKey = Convert.ToBase64String(new byte[32]);
            if (enabled is { } on) { o.Messages.Enabled = on; }
            o.Messages.Store = store;
        }, b => b.Logging.ClearProviders());
        var roster = app.Services.GetRequiredService<DeviceRoster>();
        await roster.AppendAsync("7", new[] { "G", "H", "T" }.Select(l => World.Entry(l).Canonical()).ToArray());
        if (enforce) { Assert.True(await roster.EnforceAsync("7", World.Id("G"))); }
        return app;
    }

    static JsonElement Put(Guid request, string session = "a", string? capsule = null) =>
        JsonSerializer.SerializeToElement(new { t = "message-put", request, host = World.Id("T").ToUpperInvariant(),
            session, principal = "agent:sender", capsule = capsule ?? Capsule(request, session),
            account = "8", senderHost = World.Id("G") });
    static string Capsule(Guid request, string session)
    {
        var binding = new DurableMessageBinding("7", World.Id("H"), "agent:sender", World.Id("T"), session, "instance", request);
        return Convert.ToBase64String(DurableMessageCapsule.Seal("opaque evidence"u8, binding, global::World.Keys("T").Dh.Public));
    }
    static RelayMessageQueue Queue(Store store) => new(store, NullLogger<RelayMessageQueue>.Instance);
    static void Refused(JsonElement reply, string code)
    { Assert.Null(reply.GetProperty("state").GetString()); Assert.Equal(code, reply.GetProperty("error").GetString()); }

    [Fact]
    public async Task Socket_accept_waits_for_commit_and_restart_preserves_dedup_binding_and_session_order()
    {
        var store = new Store(); var first = Guid.NewGuid(); var second = Guid.NewGuid(); var put = Put(first);
        await using (var app = await App(store))
        await using (var socket = await Socket.Open(app))
        {
            store.Block = true;
            var pending = socket.Ask(put);
            await store.Writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<TimeoutException>(() => pending.WaitAsync(TimeSpan.FromMilliseconds(200)));
            Assert.False(pending.IsCompleted);
            store.Release.SetResult();
            var accepted = await pending;
            Assert.Equal("queued", accepted.GetProperty("state").GetString());
            Assert.Equal(World.Id("T"), accepted.GetProperty("host").GetString());
            Assert.Equal(first, accepted.GetProperty("request").GetGuid());
            await socket.Ask(Put(second));
        }
        await using var reopened = await App(store);
        await using var sender = await Socket.Open(reopened);
        var writes = store.Inner.Writes;
        Assert.Equal("queued", (await sender.Ask(put)).GetProperty("state").GetString());
        Refused(await sender.Ask(Put(first, "changed")), "request-conflict");
        Assert.Equal(writes, store.Inner.Writes);
        Assert.Equal(first, Assert.Single(await Queue(store).PendingAsync("7", World.Id("T"))).Message.Request);
        await Queue(store).AcknowledgeAsync("7", World.Id("T"), first);
        Assert.Equal(second, Assert.Single(await Queue(store).PendingAsync("7", World.Id("T"))).Message.Request);
        Assert.Null(await Queue(store).LookupAsync("8", World.Id("T"), World.Id("G"), "agent:sender", first));
        Assert.NotNull(await Queue(store).LookupAsync("7", World.Id("T"), World.Id("H"), "agent:sender", first));
    }

    [Fact]
    public async Task A_put_whose_socket_closed_mid_commit_is_held_once_after_reopen_and_never_requeued_after_ack()
    {
        var store = new Store(); var first = Guid.NewGuid(); var put = Put(first); var host = World.Id("T");
        await using var app = await App(store);
        var closed = await Socket.Open(app);
        store.Block = true;
        var unanswered = closed.Ask(put);
        await store.Writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        closed.Abort(); // The socket closes mid-commit: the write is abandoned and no reply is ever sent.
        store.Release.SetResult();
        await closed.DisposeAsync();
        Assert.Empty(await Queue(store).PendingAsync("7", host));
        await using (var lost = await Socket.Open(app))
        {
            lost.LoseReply = true;
            lost.Send(put);
            // The relay commits, then its message-result send fails as the socket drops: the sender never sees it.
            Assert.Equal("queued", (await lost.Lost.Task.WaitAsync(TimeSpan.FromSeconds(5))).GetProperty("state").GetString());
        }
        Assert.Equal(first, Assert.Single(await Queue(store).PendingAsync("7", host)).Message.Request);
        var second = Put(Guid.NewGuid());
        await using (var reopened = await Socket.Open(app))
        {
            var writes = store.Inner.Writes;
            Assert.Equal("queued", (await reopened.Ask(put)).GetProperty("state").GetString());
            Assert.Equal(writes, store.Inner.Writes);
            Assert.Equal("queued", (await reopened.Ask(second)).GetProperty("state").GetString());
        }
        Assert.Equal(first, Assert.Single(await Queue(store).PendingAsync("7", host)).Message.Request);
        Assert.Equal("delivered-to-host", (await Queue(store).AcknowledgeAsync("7", host, first)).State);
        await using (var again = await Socket.Open(app))
        {
            var writes = store.Inner.Writes;
            Assert.Equal("delivered-to-host", (await again.Ask(put)).GetProperty("state").GetString());
            Assert.Equal(writes, store.Inner.Writes);
        }
        Assert.Equal(second.GetProperty("request").GetGuid(),
            Assert.Single(await Queue(store).PendingAsync("7", host)).Message.Request);
        await Assert.ThrowsAsync<TimeoutException>(() => unanswered);
    }

    [Theory]
    [InlineData(null, true, "H", "host", "unsupported")]
    [InlineData(false, true, "H", "host", "unsupported")]
    [InlineData(true, false, "H", "host", "not-approved")]
    [InlineData(true, true, "G", "host", "not-approved")]
    [InlineData(true, true, "H", "app", "not-approved")]
    [InlineData(true, true, "X", "host", "not-approved")]
    public async Task Disabled_unapproved_and_nonhost_sockets_never_acquire_custody(
        bool? enabled, bool enforce, string key, string kind, string code)
    {
        var store = new Store(); await using var app = await App(store, enabled, enforce);
        await using var socket = await Socket.Open(app, key, kind);
        Refused(await socket.Ask(Put(Guid.NewGuid())), code);
        Assert.Empty(store.Inner.Names);
    }

    [Fact]
    public void Enabled_ingress_without_durable_backend_fails_startup_instead_of_using_roster_memory()
    {
        Assert.Throws<InvalidOperationException>(() => RelayApp.Build([], o => o.Messages.Enabled = true));
    }

    [Theory]
    [InlineData("H")]
    [InlineData("T")]
    public async Task Concurrent_person_capability_key_collision_refuses_host_custody(string host)
    {
        var store = new Store(); await using var app = await App(store);
        await using var socket = await Socket.Open(app);
        var cap = global::World.Keys(host).Dh;
        var signed = World.AddV3("collision" + host, "G", "P", "G", cap);
        var body = JsonNode.Parse(signed.Body)!;
        body["device"]!["capSignProof"] = Codec.Base64Url(cap.Sign(CapSignKey.Binding("7", World.GenerationId, global::World.Keys("P").Dh.Public)));
        var collision = signed with { Body = RosterFixture.Bytes(body) };
        var results = await app.Services.GetRequiredService<DeviceRoster>().AppendAsync("7", [collision.Wire]);
        Assert.NotNull(results);
        Assert.Equal("accepted", Assert.Single(results).Verdict);
        Refused(await socket.Ask(Put(Guid.NewGuid())), "not-approved");
        Assert.Empty(store.Inner.Names);
    }

    [Theory]
    [InlineData("host", "\"not-a-host\"")]
    [InlineData("request", "\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("session", "null")]
    [InlineData("principal", "42")]
    [InlineData("capsule", "\"not-base64\"")]
    public async Task Malformed_controls_are_refused_without_custody_and_socket_remains_usable(string field, string value)
    {
        var store = new Store(); await using var app = await App(store);
        await using var socket = await Socket.Open(app);
        var put = Put(Guid.NewGuid()); var malformed = JsonNode.Parse(put.GetRawText())!;
        malformed[field] = JsonNode.Parse(value);
        var reply = await socket.Ask(JsonSerializer.SerializeToElement(malformed));
        Refused(reply, "bad-request");
        if (field == "host") { Assert.Equal(JsonValueKind.Null, reply.GetProperty("host").ValueKind); }
        Assert.Empty(store.Inner.Names);
        malformed = JsonNode.Parse(put.GetRawText())!; malformed["host"] = World.Id("G");
        Refused(await socket.Ask(JsonSerializer.SerializeToElement(malformed)), "not-approved");
        Assert.Equal("queued", (await socket.Ask(put)).GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("H")]
    [InlineData("T")]
    public async Task Failed_storage_invalid_capsules_and_unsupported_delivery_controls_never_accept(string revoked)
    {
        var store = new Store { Fail = true }; await using var app = await App(store);
        await using var socket = await Socket.Open(app);
        var request = Guid.NewGuid(); var put = Put(request);
        Refused(await socket.Ask(put), "unavailable");
        Assert.Empty(store.Inner.Names);
        store.Fail = false;
        Refused(await socket.Ask(Put(request, capsule: "AQID")), "bad-request");
        foreach (var t in new[] { "message-subscribe", "message-ack" })
        { Refused(await socket.Ask(JsonSerializer.SerializeToElement(new { t, request, host = World.Id("T"), session = "a" })), "unsupported"); }
        Assert.Empty(store.Inner.Names);
        Assert.Equal("queued", (await socket.Ask(put)).GetProperty("state").GetString());
        World.Remove("remove" + revoked, "G", revoked, "T");
        await app.Services.GetRequiredService<DeviceRoster>().AppendAsync("7", [World.Entry("remove" + revoked).Canonical()]);
        Refused(await socket.Ask(Put(Guid.NewGuid())), "not-approved");
    }

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool Fail, Block;
        public readonly TaskCompletionSource Writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => Inner.ReadAsync(name, ct);
        public async Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct)
        {
            if (Fail) { throw new IOException(); }
            if (Block) { Writing.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return await Inner.WriteAsync(name, body, etag, ct);
        }
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => Inner.DeleteAsync(name, etag, ct);
    }

    sealed class Socket(P256KeyPair key) : WebSocket, IAsyncDisposable
    {
        P256KeyPair KeyPair => key;
        readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();
        readonly Channel<JsonElement> replies = Channel.CreateUnbounded<JsonElement>();
        readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly CancellationTokenSource lifetime = new();
        Task run = Task.CompletedTask;
        public static async Task<Socket> Open(WebApplication app, string device = "H", string kind = "host")
        {
            var socket = new Socket(Key(device));
            var token = app.Services.GetRequiredService<Tokens>().Issue(new Account("7", "test")).Token;
            socket.incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(new { t = "hello", token,
                pub = Wire.Hex(socket.KeyPair.Public), kind, name = "fake" }));
            socket.run = app.Services.GetRequiredService<RelayHub>().RunAsync(socket, socket.lifetime.Token);
            await socket.ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return socket;
        }
        public bool LoseReply;
        public readonly TaskCompletionSource<JsonElement> Lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Send(JsonElement control) => incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(control));
        public async Task<JsonElement> Ask(JsonElement control)
        {
            Send(control);
            return await replies.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            var m = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan());
            switch (m.GetProperty("t").GetString())
            {
                case "challenge":
                    var mac = Wire.ProofMac(key.Dh(Wire.Unhex(m.GetProperty("eph").GetString()!)),
                        Wire.Unhex(m.GetProperty("nonce").GetString()!), "7");
                    incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(new { t = "proof", mac = Wire.Hex(mac) }));
                    break;
                case "ready":
                    Assert.DoesNotContain("agentStoreForwardV1", m.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()));
                    ready.TrySetResult(); break;
                case "message-result" when LoseReply:
                    Abort(); Lost.TrySetResult(m);
                    throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
                case "message-result": replies.Writer.TryWrite(m); break;
            }
            return Task.CompletedTask;
        }
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            var bytes = await incoming.Reader.ReadAsync(ct); bytes.AsSpan().CopyTo(buffer.AsSpan());
            return new(bytes.Length, WebSocketMessageType.Text, true);
        }
        public override WebSocketState State => lifetime.IsCancellationRequested ? WebSocketState.Closed : WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => lifetime.Cancel();
        public override void Dispose() => Abort();
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) { Abort(); return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
        public async ValueTask DisposeAsync()
        { lifetime.Cancel(); await run; key.Dispose(); lifetime.Dispose(); }
    }
}
