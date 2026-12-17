using System.Net.WebSockets;
using System.Security.Cryptography;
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

    static async Task<WebApplication> App(Store store, bool? enabled = true, bool enforce = true, Store? devices = null, bool seats = false)
    {
        var app = RelayApp.Build([], o =>
        {
            o.TokenKey = Convert.ToBase64String(new byte[32]);
            if (enabled is { } on) { o.Messages.Enabled = on; }
            o.Messages.Store = store;
            MessagePolicy.Set(o.Messages);
            if (devices is not null) { o.Roster.DevicesStore = devices; }
            if (seats) { o.RoleSeats.Enabled = true; o.RoleSeats.Table = new RoleSeatTestTable(); }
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
        Assert.Throws<InvalidOperationException>(() => RelayApp.Build([], o => { o.Messages.Enabled = true; MessagePolicy.Set(o.Messages); }));
    }

    // #7847: messages on with no store-and-forward policy would fill every mailbox for good, so the relay refuses to start.
    [Fact]
    public void Enabled_ingress_without_a_store_and_forward_policy_fails_startup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => RelayApp.Build([], o =>
        { o.TokenKey = Convert.ToBase64String(new byte[32]); o.Messages.Enabled = true; o.Messages.Store = new MemoryRosterStore(); }));
        Assert.Contains("MessageTtl, ReceiptRetention and RequestBindingLifetime", error.Message);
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
    public async Task Failed_storage_invalid_capsules_and_misdirected_acks_never_accept(string revoked)
    {
        var store = new Store { Fail = true }; await using var app = await App(store);
        await using var socket = await Socket.Open(app);
        var request = Guid.NewGuid(); var put = Put(request);
        Refused(await socket.Ask(put), "unavailable");
        Assert.Empty(store.Inner.Names);
        store.Fail = false;
        Refused(await socket.Ask(Put(request, capsule: "AQID")), "bad-request");
        Assert.Null((await socket.Ask(JsonSerializer.SerializeToElement(new { t = "message-subscribe" }))).GetProperty("error").GetString());
        Refused(await socket.Ask(JsonSerializer.SerializeToElement(new { t = "message-ack", request, host = World.Id("T"), session = "a" })), "not-target");
        Assert.Empty(store.Inner.Names);
        Assert.Equal("queued", (await socket.Ask(put)).GetProperty("state").GetString());
        World.Remove("remove" + revoked, "G", revoked, "T");
        await app.Services.GetRequiredService<DeviceRoster>().AppendAsync("7", [World.Entry("remove" + revoked).Canonical()]);
        Refused(await socket.Ask(Put(Guid.NewGuid())), "not-approved");
    }

    // X1 (#5660): the hub attaches each connection to message custody, so an admitted put reaches only
    // its target's own connection, and a target that is not connected leaves it queued, not refused.
    [Fact]
    public async Task Hub_routes_an_admitted_message_only_to_its_target_connection_and_holds_it_while_the_target_is_away()
    {
        var store = new Store(); await using var app = await App(store);
        await using var sender = await Socket.Open(app);
        await using var other = await Socket.Open(app, "G");
        var request = Guid.NewGuid();
        var queued = await sender.Ask(Put(request));
        Assert.Equal("queued", queued.GetProperty("state").GetString());
        Assert.Null(queued.GetProperty("error").GetString());
        Assert.Null((await sender.Ask(Subscribe)).GetProperty("error").GetString());
        // G connects as a host but the roster holds it as a person device: it is not a message host.
        Refused(await other.Ask(Subscribe), "not-approved");
        Assert.Equal(request, Assert.Single(await Queue(store).PendingAsync("7", World.Id("T"))).Message.Request);
        await using var target = await Socket.Open(app, "T");
        Assert.Null((await target.Ask(JsonSerializer.SerializeToElement(new { t = "message-subscribe" }))).GetProperty("error").GetString());
        var deliver = await target.Delivered();
        Assert.Equal(request, deliver.GetProperty("request").GetGuid());
        Assert.Equal(World.Id("T"), deliver.GetProperty("host").GetString());
        Assert.True(sender.NothingDelivered && other.NothingDelivered);
        var ack = await target.Ask(JsonSerializer.SerializeToElement(new { t = "message-ack", request, host = World.Id("T"), session = "a" }));
        Assert.Equal(RelayMessageQueue.DeliveredToHost, ack.GetProperty("state").GetString());
        Assert.Empty(await Queue(store).PendingAsync("7", World.Id("T")));
    }

    static JsonElement Subscribe => JsonSerializer.SerializeToElement(new { t = "message-subscribe" });
    static JsonElement Ack(Guid request) =>
        JsonSerializer.SerializeToElement(new { t = "message-ack", request, host = World.Id("T"), session = "a" });

    // The hub's own pending tag is not refreshed by a roster append another replica commits, so approval
    // must come from the shared roster on every subscribe, offer and ACK.
    [Fact]
    public async Task A_host_removed_through_another_replica_stops_subscribing_receiving_and_acking_and_custody_is_kept()
    {
        var store = new Store(); var devices = new Store();
        await using var app = await App(store, devices: devices);
        await using var replica = await App(store, devices: devices);
        await using var target = await Socket.Open(app, "T");
        Assert.Null((await target.Ask(Subscribe)).GetProperty("error").GetString());
        World.Remove("elsewhereT", "G", "T", "T");
        await replica.Services.GetRequiredService<DeviceRoster>().AppendAsync("7", [World.Entry("elsewhereT").Canonical()]);
        var request = Guid.NewGuid();
        await Queue(store).AcceptAsync("7", World.Id("T"),
            new(request, World.Id("H"), "agent:sender", "a", Convert.FromBase64String(Capsule(request, "a"))));
        Refused(await target.Ask(Subscribe), "not-approved");
        Refused(await target.Ask(Ack(request)), "not-approved");
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.True(target.NothingDelivered);
        Assert.Equal(request, Assert.Single(await Queue(store).PendingAsync("7", World.Id("T"))).Message.Request);
    }

    [Fact]
    public async Task An_unreadable_roster_refuses_subscribe_offers_and_ack_and_keeps_custody()
    {
        var store = new Store(); var devices = new Store();
        await using var app = await App(store, devices: devices);
        await using var target = await Socket.Open(app, "T");
        Assert.Null((await target.Ask(Subscribe)).GetProperty("error").GetString());
        devices.FailReads = true;
        var request = Guid.NewGuid();
        await Queue(store).AcceptAsync("7", World.Id("T"),
            new(request, World.Id("H"), "agent:sender", "a", Convert.FromBase64String(Capsule(request, "a"))));
        Refused(await target.Ask(Subscribe), "unavailable");
        Refused(await target.Ask(Ack(request)), "unavailable");
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.True(target.NothingDelivered);
        Assert.Equal(request, Assert.Single(await Queue(store).PendingAsync("7", World.Id("T"))).Message.Request);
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

    [Theory]
    [InlineData("message-subscribe")]
    [InlineData("message-ack")]
    public async Task Message_socket_approval_failure_on_subscribe_or_ack_replies_unavailable_instead_of_escaping(string t)
    {
        var store = new Store(); await using var app = await App(store);
        var peer = new Peer(World.Id("T")) { Fail = new TimeoutException() };
        await using var socket = app.Services.GetRequiredService<RelayMessageSockets>().Attach(peer);
        var request = Guid.NewGuid();
        await socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(new { t, request, host = World.Id("T"), session = "a" }));
        Correlated(await peer.Next(), "unavailable", request);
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

    sealed class Evidence : IRelayMessageAdmissionLog
    {
        public readonly List<RelayMessageAdmissionRecord> Records = [];
        public void Record(RelayMessageAdmissionRecord record) { lock (Records) { Records.Add(record); } }
    }

    [Theory]
    [InlineData(true, RelayMessageAdmissionReason.Unsupported)]
    [InlineData(false, RelayMessageAdmissionReason.Unavailable)]
    public async Task Message_socket_put_refused_before_admission_still_records_one_correlated_reason(
        bool disabled, RelayMessageAdmissionReason reason)
    {
        var store = new Store(); var evidence = new Evidence(); await using var app = await App(store, enabled: !disabled);
        var custody = disabled ? null : store;
        var sockets = new RelayMessageSockets(Ingress(app, custody, evidence), custody,
            NullLoggerFactory.Instance, TimeProvider.System);
        // Disabled messaging must not wait on approval; an enabled socket fails the approval check.
        var peer = disabled ? new Peer(World.Id("H")) { Hold = new() } : new Peer(World.Id("H")) { Fail = new TimeoutException() };
        await using var socket = sockets.Attach(peer);
        var request = Guid.NewGuid();
        await socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(Put(request))).WaitAsync(TimeSpan.FromSeconds(5));
        Correlated(await peer.Next(), RelayMessageAdmission.Key(reason), request);
        var record = Assert.Single(evidence.Records);
        Assert.Equal(("7", World.Id("H"), World.Id("T").ToLowerInvariant(), request),
            (record.Account, record.SenderDevice, record.TargetHost, record.Request));
        Reason(record, reason, RelayMessageAdmission.Key(reason), admitted: false);
        Assert.Empty(store.Inner.Names);
    }

    static string NodeOf(string holder) => "agent_bridge_" + holder.Replace("-", "")[..16];

    // #6866 role send: a put naming roleId and epoch is queued only through the seat store's S1 admission of that exact
    // binding (epoch, holder session, host); anything else is refused and nothing is queued, never sent unadmitted.
    [Fact]
    public async Task A_role_addressed_put_is_queued_only_for_the_exact_admitted_binding()
    {
        const string Seat = "11111111-1111-4111-8111-111111111111", Holder = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var store = new Store(); var evidence = new Evidence();
        await using var app = await App(store);
        var seats = new RoleSeatBackend(new RelayOptions { TokenKey = Convert.ToBase64String(new byte[32]), RoleSeats = { Enabled = true, Table = new RoleSeatTestTable() } });
        Assert.Null((await seats.Store!.OpenAsync("7", Seat, "builder")).Error);
        Assert.Null((await seats.Store.ClaimAsync("7", Seat, 0, Holder, "cccccccc-cccc-4ccc-8ccc-cccccccccccc", World.Id("T").ToLowerInvariant())).Error);
        var ingress = new RelayMessageIngress(store, app.Services.GetRequiredService<DeviceRoster>(), NullLogger<RelayMessageIngress>.Instance,
            NullLogger<RelayMessageQueue>.Instance, evidence, seats);
        // R2b: a role put routes to the holder's node (session) and names the holder's full session id (holder), which admission checks.
        JsonElement RolePut(string holder, int? epoch = 1, string? host = null, string? node = null)
        {
            var put = JsonNode.Parse(Put(Guid.NewGuid(), node ?? NodeOf(holder)).GetRawText())!.AsObject();
            put["roleId"] = Seat;
            put["holder"] = holder;
            if (epoch is { } e) { put["epoch"] = e; }
            if (host is not null) { put["host"] = host; }
            return JsonSerializer.SerializeToElement(put);
        }

        // A holder with no roleId or epoch is a half role put: refused, never queued as an ordinary one.
        JsonElement HolderOnly()
        {
            var put = JsonNode.Parse(Put(Guid.NewGuid(), NodeOf(Holder)).GetRawText())!.AsObject();
            put["holder"] = Holder;
            return JsonSerializer.SerializeToElement(put);
        }

        // The holder's session at the right epoch, but on another approved host than the binding's: never admitted.
        foreach (var (put, code) in new[] { (RolePut(Holder, 2), "stale"), (RolePut("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), "stale"),
            (RolePut(Holder, host: World.Id("H")), "stale"), (RolePut(Holder, null), "bad-request"),
            (RolePut(Holder, node: NodeOf("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb")), "bad-request"), (HolderOnly(), "bad-request") })
        {
            var (refused, record) = await Admit(ingress, evidence, put);
            Refused(refused, code);
            Assert.False(record.Admitted);
        }
        Assert.Empty(store.Inner.Names);
        var sent = RolePut(Holder);
        var (queued, admitted) = await Admit(ingress, evidence, sent);
        Assert.Equal("queued", queued.GetProperty("state").GetString());
        Assert.True(admitted.Admitted);

        Assert.Null((await seats.Store.ReleaseAsync("7", Seat, 1, Holder, "cccccccc-cccc-4ccc-8ccc-cccccccccccc")).Error);
        var (vacant, record2) = await Admit(ingress, evidence, RolePut(Holder, 2));
        Refused(vacant, "no-holder");
        Reason(record2, RelayMessageAdmissionReason.RoleRefused, "role-refused", admitted: false);
        // A retry of the committed put (its reply lost) gets its receipt, not the vacated seat's refusal.
        Assert.Equal("queued", (await Admit(ingress, evidence, sent)).Reply.GetProperty("state").GetString());
        Refused((await Admit(Ingress(app, store, evidence), evidence, RolePut(Holder))).Reply, "unsupported");
    }

    // The relay's own ingress (RelayApp wiring) admits role puts through its seat backend. A sender approved at the pre-check
    // but not when the fenced attempt asks is refused not-approved, as by the pre-check, never a retryable unavailable.
    [Fact]
    public async Task The_relays_wired_ingress_admits_role_puts_and_refuses_a_sender_unapproved_at_the_fence()
    {
        const string Seat = "22222222-2222-4222-8222-222222222222", Holder = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var store = new Store(); var devices = new Store();
        await using var app = await App(store, devices: devices, seats: true);
        var seats = app.Services.GetRequiredService<RoleSeatBackend>().Store!;
        Assert.Null((await seats.OpenAsync("7", Seat, "builder")).Error);
        Assert.Null((await seats.ClaimAsync("7", Seat, 0, Holder, "cccccccc-cccc-4ccc-8ccc-cccccccccccc", World.Id("T").ToLowerInvariant())).Error);
        var ingress = app.Services.GetRequiredService<RelayMessageIngress>();
        async Task<JsonElement> Send()
        {
            var put = JsonNode.Parse(Put(Guid.NewGuid(), NodeOf(Holder)).GetRawText())!.AsObject();
            put["roleId"] = Seat; put["epoch"] = 1; put["holder"] = Holder;
            return JsonSerializer.SerializeToElement(
                await ingress.HandleAsync("7", World.Id("H"), true, JsonSerializer.SerializeToElement(put), CancellationToken.None));
        }

        Assert.Equal("queued", (await Send()).GetProperty("state").GetString());
        devices.ReadsLeft = 1;
        Refused(await Send(), "not-approved");
        Assert.Single(await Queue(store).PendingAsync("7", World.Id("T")));
    }

    [Theory]
    [InlineData("stale", RelayMessageAdmissionReason.RoleRefused)]
    [InlineData("no-holder", RelayMessageAdmissionReason.RoleRefused)]
    [InlineData("closed", RelayMessageAdmissionReason.RoleRefused)]
    [InlineData("killed", RelayMessageAdmissionReason.RoleRefused)]
    [InlineData("busy", RelayMessageAdmissionReason.RoleRefused)]
    [InlineData("unknown", RelayMessageAdmissionReason.RoleRefused)]
    [InlineData("unavailable", RelayMessageAdmissionReason.Unavailable)]
    public void Each_seat_refusal_records_as_role_refused_and_an_unavailable_store_as_unavailable(string code, RelayMessageAdmissionReason reason) =>
        Assert.Equal(reason, RelayMessageAdmission.Classify(null, code));

    static RelayMessageIngress Ingress(WebApplication app, Store? store, Evidence evidence) =>
        new(store, app.Services.GetRequiredService<DeviceRoster>(), NullLogger<RelayMessageIngress>.Instance,
            NullLogger<RelayMessageQueue>.Instance, evidence);

    // Each put must leave exactly one record, whatever the outcome.
    static async Task<(JsonElement Reply, RelayMessageAdmissionRecord Record)> Admit(RelayMessageIngress ingress,
        Evidence evidence, JsonElement put, bool hostSocket = true)
    {
        var before = evidence.Records.Count;
        var reply = JsonSerializer.SerializeToElement(
            await ingress.HandleAsync("7", World.Id("H"), hostSocket, put, CancellationToken.None));
        var record = Assert.Single(evidence.Records.Skip(before));
        Assert.Equal(("7", World.Id("H")), (record.Account, record.SenderDevice));
        return (reply, record);
    }

    static void Reason(RelayMessageAdmissionRecord record, RelayMessageAdmissionReason reason, string key, bool admitted)
    { Assert.Equal(reason, record.Reason); Assert.Equal(key, record.Key); Assert.Equal(admitted, record.Admitted); }

    [Fact]
    public async Task Every_admitted_or_refused_put_records_one_reason_key_and_no_message_text()
    {
        var store = new Store(); var evidence = new Evidence(); await using var app = await App(store);
        var ingress = Ingress(app, store, evidence);
        var request = Guid.NewGuid(); var put = Put(request, "private-session-name");

        var (reply, record) = await Admit(ingress, evidence, put);
        Assert.Equal("queued", reply.GetProperty("state").GetString());
        Reason(record, RelayMessageAdmissionReason.Queued, "queued", admitted: true);
        Assert.Equal((World.Id("T"), request), (record.TargetHost, record.Request));
        var text = JsonSerializer.Serialize(record);
        Assert.DoesNotContain("private-session-name", text);
        Assert.DoesNotContain("agent:sender", text);
        Assert.DoesNotContain(put.GetProperty("capsule").GetString()!, text);

        Reason((await Admit(ingress, evidence, put)).Record, RelayMessageAdmissionReason.Queued, "queued", true);
        Reason((await Admit(ingress, evidence, Put(request, "changed"))).Record,
            RelayMessageAdmissionReason.RequestConflict, "request-conflict", false);
        Reason((await Admit(ingress, evidence, Put(Guid.NewGuid()), hostSocket: false)).Record,
            RelayMessageAdmissionReason.NotApproved, "not-approved", false);
        Reason((await Admit(ingress, evidence, Put(Guid.NewGuid(), capsule: "AQID"))).Record,
            RelayMessageAdmissionReason.BadRequest, "bad-request", false);
        Reason((await Admit(ingress, evidence, JsonSerializer.SerializeToElement(
            new { t = "message-ack", request, host = World.Id("T"), session = "a" }))).Record,
            RelayMessageAdmissionReason.Unsupported, "unsupported", false);
        store.Fail = true;
        var (unavailable, failed) = await Admit(ingress, evidence, Put(Guid.NewGuid()));
        Refused(unavailable, "unavailable");
        Reason(failed, RelayMessageAdmissionReason.Unavailable, "unavailable", false);
    }

    [Fact]
    public async Task Replaying_a_put_whose_custody_expired_records_one_expired_refusal()
    {
        var store = new Store(); var evidence = new Evidence(); await using var app = await App(store);
        var ingress = Ingress(app, store, evidence);
        var request = Guid.NewGuid(); var put = Put(request);
        Assert.True((await Admit(ingress, evidence, put)).Record.Admitted);

        // Another replica with a TTL commits the expiry; this ingress only sees the stored outcome.
        var later = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(1));
        Assert.Empty(await new RelayMessageQueue(store, NullLogger<RelayMessageQueue>.Instance, later,
            TimeSpan.FromMinutes(1)).PendingAsync("7", World.Id("T")));

        var (reply, record) = await Admit(ingress, evidence, put);
        Assert.Equal(("failed", "expired"), (reply.GetProperty("state").GetString(), reply.GetProperty("reason").GetString()));
        Reason(record, RelayMessageAdmissionReason.Expired, "expired", admitted: false);
        Assert.Equal(request, record.Request);
    }

    [Fact]
    public async Task A_put_over_the_mailbox_bound_records_one_bound_refusal_and_takes_no_custody()
    {
        var store = new Store(); var evidence = new Evidence(); await using var app = await App(store);
        var ingress = Ingress(app, store, evidence);
        var queue = Queue(store);
        // Halve on each refusal so even the smallest capsule no longer fits.
        for (var size = RelayMessageQueue.MaxCapsuleBytes; size > 0;)
        {
            try
            {
                await queue.AcceptAsync("7", World.Id("T"), new(Guid.NewGuid(), World.Id("H"), "agent:sender", "fill",
                    RandomNumberGenerator.GetBytes(size)));
            }
            catch (RelayQueueException e) when (e.Code == "queue-bound") { size /= 2; }
        }
        var writes = store.Inner.Writes;

        var (reply, record) = await Admit(ingress, evidence, Put(Guid.NewGuid()));
        Refused(reply, "queue-bound");
        Reason(record, RelayMessageAdmissionReason.QueueBound, "queue-bound", admitted: false);
        Assert.Equal(writes, store.Inner.Writes);
    }

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool Fail, Block, FailReads;
        // When set, that many more reads see the store; later reads find nothing, as if the roster were gone.
        public int? ReadsLeft;
        public readonly TaskCompletionSource Writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        {
            if (FailReads) { return Task.FromException<StoredRoster?>(new IOException()); }
            if (ReadsLeft is { } left && (ReadsLeft = left - 1) < 0) { return Task.FromResult<StoredRoster?>(null); }
            return Inner.ReadAsync(name, ct);
        }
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
        readonly Channel<JsonElement> deliveries = Channel.CreateUnbounded<JsonElement>();
        public Task<JsonElement> Delivered() => deliveries.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public bool NothingDelivered => !deliveries.Reader.TryPeek(out _);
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
                case "message-deliver": deliveries.Writer.TryWrite(m); break;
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
