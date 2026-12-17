using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageSocketTests
{
    static readonly World Roster = Scenario();
    static World Scenario()
    {
        var world = new World { AccountId = "7" };
        world.Genesis(); world.Add("H", "G", "H", "G", kind: "host");
        world.Add("T", "G", "T", "H", kind: "host");
        return world;
    }

    static async Task<WebApplication> App(IRosterStore store)
    {
        var app = RelayApp.Build([], options =>
        {
            options.TokenKey = Convert.ToBase64String(new byte[32]);
            options.Messages.Enabled = true; options.Messages.Store = store; MessagePolicy.Set(options.Messages);
        }, builder => builder.Logging.ClearProviders());
        var roster = app.Services.GetRequiredService<DeviceRoster>();
        await roster.AppendAsync("7", new[] { "G", "H", "T" }.Select(name => Roster.Entry(name).Canonical()).ToArray());
        Assert.True(await roster.EnforceAsync("7", Roster.Id("G")));
        return app;
    }

    static RelayMessageSockets Sockets(WebApplication app, IRosterStore store, FakeTimeProvider clock) =>
        new(app.Services.GetRequiredService<RelayMessageIngress>(), store, NullLoggerFactory.Instance, clock);
    static Task Control(RelayMessageSocket socket, object control) =>
        socket.HandleAsync(JsonSerializer.SerializeToUtf8Bytes(control));
    static async Task<Guid> Put(RelayMessageSocket socket, Peer sender)
    {
        var request = Guid.NewGuid();
        var binding = new DurableMessageBinding("7", Roster.Id("H"), "agent:sender", Roster.Id("T"), "a", "instance", request);
        var capsule = Convert.ToBase64String(DurableMessageCapsule.Seal("opaque evidence"u8, binding, World.Keys("T").Dh.Public));
        await Control(socket, new { t = "message-put", request, host = Roster.Id("T"), session = "a", principal = "agent:sender", capsule });
        var reply = await sender.Next();
        Assert.Equal("queued", reply.GetProperty("state").GetString());
        Assert.Null(reply.GetProperty("error").GetString());
        Assert.Equal(request, reply.GetProperty("request").GetGuid());
        return request;
    }

    [Fact]
    public async Task Subscribing_immediately_reconciles_custody_committed_on_another_replica()
    {
        var store = new MemoryRosterStore(); var clock = new FakeTimeProvider();
        await using var a = await App(store); await using var b = await App(store);
        using var sender = new Peer("H"); using var target = new Peer("T");
        await using var put = Sockets(a, store, clock).Attach(sender);
        await using var subscribed = Sockets(b, store, clock).Attach(target);
        var request = await Put(put, sender);

        await Control(subscribed, new { t = "message-subscribe" });

        var delivery = await target.Next();
        Assert.Equal("message-deliver", delivery.GetProperty("t").GetString());
        Assert.Equal(request, delivery.GetProperty("request").GetGuid());
        Assert.Equal(Roster.Id("T"), delivery.GetProperty("host").GetString());
        Assert.Equal(Roster.Id("H"), delivery.GetProperty("senderHost").GetString());
        Assert.Equal("agent:sender", delivery.GetProperty("principal").GetString());
        // O1: the relay's first acceptance time rides along, so the receiver judges the sender's envelope by it.
        Assert.True(delivery.GetProperty("acceptedAt").GetInt64() > 0);
        Assert.Null((await target.Next()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_subscribed_replica_discovers_remote_puts_and_retries_the_same_head_until_its_ack_commits()
    {
        var store = new MemoryRosterStore(); var clock = new FakeTimeProvider();
        await using var a = await App(store); await using var b = await App(store);
        using var sender = new Peer("H"); using var target = new Peer("T");
        await using var put = Sockets(a, store, clock).Attach(sender);
        await using var subscribed = Sockets(b, store, clock).Attach(target);
        await Control(subscribed, new { t = "message-subscribe" });
        Assert.Null((await target.Next()).GetProperty("error").GetString());
        var first = await Put(put, sender); var second = await Put(put, sender);
        Assert.False(target.TryNext(out _));

        clock.Advance(TimeSpan.FromSeconds(2));
        var delivery = await target.Next();
        Assert.Equal("message-deliver", delivery.GetProperty("t").GetString());
        Assert.Equal(first, delivery.GetProperty("request").GetGuid());
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(delivery.GetRawText(), (await target.Next()).GetRawText());

        await Control(subscribed, new { t = "message-ack", request = first, host = Roster.Id("T"), session = "a" });
        Assert.Equal(RelayMessageQueue.DeliveredToHost, (await target.Next()).GetProperty("state").GetString());
        clock.Advance(TimeSpan.FromSeconds(2));
        var next = await target.Next();
        Assert.Equal("message-deliver", next.GetProperty("t").GetString());
        Assert.Equal(second, next.GetProperty("request").GetGuid());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposal_cancels_and_awaits_the_worker_even_when_a_store_read_has_not_returned(bool disconnect)
    {
        var store = new PausedStore(); var clock = new FakeTimeProvider();
        await using var app = await App(store); using var target = new Peer("T");
        await using var socket = Sockets(app, store, clock).Attach(target);
        await Control(socket, new { t = "message-subscribe" });
        await target.Next();
        store.Pause = true;
        clock.Advance(TimeSpan.FromSeconds(2));
        Task? closing = null;
        try
        {
            await store.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (disconnect)
            {
                target.Disconnect.Cancel();
                Assert.True(store.ReadToken.IsCancellationRequested);
            }
            closing = socket.DisposeAsync().AsTask();
            Assert.True(store.ReadToken.IsCancellationRequested);
            Assert.False(closing.IsCompleted);
            store.Release.SetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(store.Exited.Task.IsCompletedSuccessfully);
            Assert.False(target.TryNext(out _));
        }
        finally
        {
            store.Release.TrySetResult();
            if (closing is not null) { await closing.WaitAsync(TimeSpan.FromSeconds(5)); }
        }
    }

    // S10: the original sender host's own principal reads its receipt; another principal of that host reads not-found, and a principal
    // that is not the asking host's own, or a host that only received the message, is not approved. Answers carry S9's uncertain.
    [Fact]
    public async Task Only_the_original_sender_principal_reads_a_receipt()
    {
        var store = new MemoryRosterStore(); var clock = new FakeTimeProvider();
        await using var app = await App(store);
        using var sender = new Peer("H"); using var target = new Peer("T");
        var sockets = Sockets(app, store, clock);
        await using var put = sockets.Attach(sender);
        await using var held = sockets.Attach(target);
        var request = Guid.NewGuid(); var principal = $"agent:{Roster.Id("H")}/agent_bridge_00000000000000a1";
        var binding = new DurableMessageBinding("7", Roster.Id("H"), principal, Roster.Id("T"), "a", "instance", request);
        var capsule = Convert.ToBase64String(DurableMessageCapsule.Seal("opaque evidence"u8, binding, World.Keys("T").Dh.Public));
        await Control(put, new { t = "message-put", request, host = Roster.Id("T"), session = "a", principal, capsule });
        Assert.Equal("queued", (await sender.Next()).GetProperty("state").GetString());
        async Task<(string? State, string? Error)> Ask(RelayMessageSocket socket, Peer peer, string asking)
        {
            await Control(socket, new { t = "message-receipt", request, host = Roster.Id("T"), principal = asking });
            var reply = await peer.Next();
            Assert.Equal(("message-receipt-result", request), (reply.GetProperty("t").GetString(), reply.GetProperty("request").GetGuid()));
            return (reply.GetProperty("state").GetString(), reply.GetProperty("error").GetString());
        }
        Assert.Equal(("queued", null), await Ask(put, sender, principal));
        Assert.Equal((null, "not-found"), await Ask(put, sender, $"agent:{Roster.Id("H")}/agent_bridge_00000000000000a2"));
        Assert.Equal((null, "not-approved"), await Ask(put, sender, $"agent:{Roster.Id("T")}/agent_bridge_00000000000000a1"));
        Assert.Equal((null, "not-approved"), await Ask(held, target, principal));
        await Control(held, new { t = "message-outcome", request, host = Roster.Id("T"), session = "a", outcome = "uncertain" });
        Assert.True((await target.Next()).GetProperty("uncertain").GetBoolean());
        await Control(put, new { t = "message-receipt", request, host = Roster.Id("T"), principal });
        var answer = await sender.Next();
        Assert.Equal(("delivered-to-host", true), (answer.GetProperty("state").GetString(), answer.GetProperty("uncertain").GetBoolean()));
    }

    sealed class Peer(string name) : IRelayMessagePeer, IDisposable
    {
        readonly Channel<JsonElement> sent = Channel.CreateUnbounded<JsonElement>();
        public readonly CancellationTokenSource Disconnect = new();
        public string Account => "7";
        public string Device => Roster.Id(name);
        public string Kind => "host";
        public CancellationToken Disconnected => Disconnect.Token;
        public Task<bool> ApprovedAsync(CancellationToken ct) => Task.FromResult(true);
        public Task SendAsync(object control, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.True(sent.Writer.TryWrite(JsonSerializer.SerializeToElement(control)));
            return Task.CompletedTask;
        }
        public bool TryNext(out JsonElement control) => sent.Reader.TryRead(out control);
        public Task<JsonElement> Next() => sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public void Dispose() => Disconnect.Dispose();
    }

    sealed class PausedStore : IRosterStore
    {
        readonly MemoryRosterStore inner = new();
        public bool Pause;
        public CancellationToken ReadToken;
        public readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        {
            if (Pause)
            {
                Pause = false; ReadToken = ct; Reading.SetResult();
                try { await Release.Task; ct.ThrowIfCancellationRequested(); }
                finally { Exited.SetResult(); }
            }
            return await inner.ReadAsync(name, ct);
        }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) =>
            inner.WriteAsync(name, body, etag, ct);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => inner.DeleteAsync(name, etag, ct);
    }
}
