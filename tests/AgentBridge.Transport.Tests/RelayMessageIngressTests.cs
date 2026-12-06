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

    [Theory]
    [InlineData("oversize", "host", true, "frame-too-large")]
    [InlineData("json", "host", true, "bad-request")]
    [InlineData("put", "app", true, "not-approved")]
    [InlineData("put", "host", false, "not-approved")]
    public async Task Message_socket_refuses_oversize_and_unauthenticated_frames_before_queuing(
        string frame, string kind, bool approved, string code)
    {
        var store = new Store(); await using var app = await App(store);
        var peer = new Peer(World.Id("H"), kind, approved);
        await using (var socket = app.Services.GetRequiredService<RelayMessageSockets>().Attach(peer))
        {
            var put = JsonSerializer.SerializeToUtf8Bytes(Put(Guid.NewGuid()));
            byte[] bytes = frame switch
            {
                "oversize" => [.. put[..^1], .. ",\"pad\":\""u8, .. Enumerable.Repeat((byte)'x', Wire.MaxFrame), .. "\"}"u8],
                "json" => "{\"t\":\"message-put\""u8.ToArray(),
                _ => put
            };
            await socket.HandleAsync(bytes);
            Refused(await peer.Next(), code);
            Assert.Equal(frame == "put" && kind == "host" ? 1 : 0, peer.Approvals);
        }
        Assert.Empty(store.Inner.Names);
    }

    [Fact]
    public async Task Message_socket_puts_only_through_ingress_admission_and_subscribed_target_drains_same_store()
    {
        var store = new Store(); await using var app = await App(store);
        var sockets = app.Services.GetRequiredService<RelayMessageSockets>();
        var sender = new Peer(World.Id("H")); var target = new Peer(World.Id("T")); var request = Guid.NewGuid();
        await using (var socket = sockets.Attach(sender))
        {
            // The inert handlers' own put path would accept both; only ingress admission refuses them.
            var unframed = JsonNode.Parse(Put(Guid.NewGuid()).GetRawText())!; unframed["capsule"] = Convert.ToBase64String(new byte[200]);
            await socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(unframed));
            Refused(await sender.Next(), "bad-request");
            var unapproved = JsonNode.Parse(Put(Guid.NewGuid()).GetRawText())!; unapproved["host"] = World.Id("G");
            await socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(unapproved));
            Refused(await sender.Next(), "not-approved");
            Assert.Empty(store.Inner.Names);
            await socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(Put(request)));
            Assert.Equal("queued", (await sender.Next()).GetProperty("state").GetString());
        }
        var host = sockets.Attach(target);
        await host.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "message-subscribe" }));
        var deliver = await target.Next("message-deliver");
        Assert.Equal(request, deliver.GetProperty("request").GetGuid());
        Assert.Null((await target.Next()).GetProperty("error").GetString());
        await host.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "message-ack", request, host = World.Id("T"), session = "a" }));
        Assert.Equal(RelayMessageQueue.DeliveredToHost, (await target.Next()).GetProperty("state").GetString());
        Assert.Empty(await Queue(store).PendingAsync("7", World.Id("T")));
        target.Disconnect.Cancel();
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Message_socket_with_messaging_disabled_refuses_subscribe_without_a_worker()
    {
        var store = new Store(); await using var app = await App(store, enabled: false);
        var peer = new Peer(World.Id("T"));
        await using var socket = app.Services.GetRequiredService<RelayMessageSockets>().Attach(peer);
        await socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "message-subscribe" }));
        Refused(await peer.Next(), "unsupported");
        Assert.Empty(store.Inner.Names);
    }

    [Fact]
    public async Task Message_socket_with_messaging_disabled_refuses_put_and_ack_without_waiting_for_approval_and_keeps_correlation()
    {
        var store = new Store(); await using var app = await App(store, enabled: false);
        var peer = new Peer(World.Id("T")) { Hold = new() };
        await using var socket = app.Services.GetRequiredService<RelayMessageSockets>().Attach(peer);
        var request = Guid.NewGuid();
        await socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(Put(request))).WaitAsync(TimeSpan.FromSeconds(5));
        Correlated(await peer.Next(), "unsupported", request);
        await socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(
            new { t = "message-ack", request, host = World.Id("T").ToUpperInvariant(), session = "a" }));
        Correlated(await peer.Next(), "unsupported", request);
        Assert.Equal(0, peer.Approvals);
        Assert.Empty(store.Inner.Names);
    }

    [Fact]
    public async Task Message_socket_approval_failure_refuses_a_parsed_put_with_its_correlation_but_not_an_unparsed_frame()
    {
        var store = new Store(); await using var app = await App(store);
        var peer = new Peer(World.Id("H")) { Fail = new TimeoutException() };
        await using var socket = app.Services.GetRequiredService<RelayMessageSockets>().Attach(peer);
        var request = Guid.NewGuid();
        await socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(Put(request)));
        Correlated(await peer.Next(), "unavailable", request);
        await socket.HandleAsync("{\"t\":\"message-put\""u8.ToArray());
        var unparsed = await peer.Next();
        Refused(unparsed, "bad-request");
        Assert.Equal(Guid.Empty, unparsed.GetProperty("request").GetGuid());
        Assert.Equal(JsonValueKind.Null, unparsed.GetProperty("host").ValueKind);
        Assert.Empty(store.Inner.Names);
    }

    static void Correlated(JsonElement reply, string code, Guid request)
    {
        Refused(reply, code);
        Assert.Equal(request, reply.GetProperty("request").GetGuid());
        Assert.Equal(World.Id("T").ToLowerInvariant(), reply.GetProperty("host").GetString());
    }

    [Fact]
    public async Task Message_socket_disconnect_during_token_ignoring_approval_ends_the_put_without_custody()
    {
        var store = new Store(); await using var app = await App(store);
        var peer = new Peer(World.Id("H")) { Hold = new() };
        await using var socket = app.Services.GetRequiredService<RelayMessageSockets>().Attach(peer);
        var pending = socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(Put(Guid.NewGuid())));
        peer.Disconnect.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        peer.Hold.SetResult(true);
        Assert.Empty(store.Inner.Names);
    }

    sealed class Peer(string device, string kind = "host", bool approved = true) : IRelayMessagePeer
    {
        readonly Channel<JsonElement> sent = Channel.CreateUnbounded<JsonElement>();
        public readonly CancellationTokenSource Disconnect = new();
        public int Approvals;
        public TaskCompletionSource<bool>? Hold;
        public Exception? Fail;
        public string Account => "7";
        public string Device => device;
        public string Kind => kind;
        public CancellationToken Disconnected => Disconnect.Token;
        public Task<bool> ApprovedAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Approvals);
            return Fail is { } e ? Task.FromException<bool>(e) : Hold?.Task ?? Task.FromResult(approved);
        }
        public Task SendAsync(object control, CancellationToken ct)
        { sent.Writer.TryWrite(JsonSerializer.SerializeToElement(control)); return Task.CompletedTask; }
        // A worker tick may re-offer the head; callers name the control they expect next.
        public async Task<JsonElement> Next(string t = "message-result")
        {
            while (true)
            {
                var m = await sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                if (m.GetProperty("t").GetString() == t) { return m; }
            }
        }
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
        public async Task<JsonElement> Ask(JsonElement control)
        {
            incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(control));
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
