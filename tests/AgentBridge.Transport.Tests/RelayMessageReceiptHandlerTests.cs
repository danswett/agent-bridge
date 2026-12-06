using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageReceiptHandlerTests
{
    const string Host = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Sender = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    static RelayMessageQueue Queue(Store store, FakeTimeProvider? clock = null, TimeSpan? ttl = null,
        TimeSpan? retention = null) =>
        new(store, NullLogger<RelayMessageQueue>.Instance, clock, messageTtl: ttl, receiptRetention: retention);
    static async Task<JsonElement> Query(Store store, Peer peer, Guid request, string? host = Host,
        FakeTimeProvider? clock = null, TimeSpan? retention = null)
    {
        var handler = new RelayMessageReceiptHandler(Queue(store, clock, retention: retention), peer,
            NullLogger<RelayMessageReceiptHandler>.Instance);
        await handler.HandleAsync(JsonSerializer.SerializeToElement(new { t = "message-receipt", request, host,
            account = "7", senderHost = Sender, principal = "principal" }));
        return Assert.Single(peer.Replies);
    }
    static void Result(JsonElement result, string? state, string? reason = null, string? error = null)
    {
        Assert.Equal("message-receipt-result", result.GetProperty("t").GetString());
        Assert.Equal(state, result.GetProperty("state").GetString());
        Assert.Equal(reason, result.GetProperty("reason").GetString());
        Assert.Equal(error, result.GetProperty("error").GetString());
        Assert.DoesNotContain("AQID", result.GetRawText());
    }

    [Theory]
    [InlineData("queued", null)]
    [InlineData("delivered-to-host", null)]
    [InlineData("failed", "expired")]
    [InlineData("expired-retention", null)]
    public async Task Original_sender_reads_each_retained_state_after_reopen(string state, string? reason)
    {
        var store = new Store(); var request = await store.Seed(state);
        var writes = store.Inner.Writes;
        var result = await Query(store, new Peer { Device = Sender.ToUpperInvariant() }, request, Host.ToUpperInvariant());
        Result(result, state, reason);
        Assert.Equal(request, result.GetProperty("request").GetGuid());
        Assert.Equal(Host, result.GetProperty("host").GetString());
        Assert.Equal(writes, store.Inner.Writes);
    }

    [Theory]
    [InlineData("device")]
    [InlineData("principal")]
    [InlineData("account")]
    [InlineData("host")]
    public async Task Claimed_identity_cannot_read_another_sender_account_or_host(string mismatch)
    {
        var store = new Store(); var request = await store.Seed("queued");
        var peer = new Peer { Device = mismatch == "device" ? Host : Sender,
            Principal = mismatch == "principal" ? "other" : "principal",
            Account = mismatch == "account" ? "8" : "7" };
        Result(await Query(store, peer, request, mismatch == "host" ? Sender : Host), null, error: "not-found");
        Result(await Query(store, new Peer(), request), "queued");
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("delivered-to-host")]
    [InlineData("failed")]
    [InlineData("expired-retention")]
    public async Task Non_owner_refusal_is_identical_to_unknown_even_after_retention(string state)
    {
        var store = new Store(); var request = await store.Seed(state);
        foreach (var peer in new[] { new Peer { Principal = "other" }, new Peer { Device = Host } })
        {
            var hidden = await Query(store, peer, request);
            var unknown = await Query(new Store(), new Peer { Principal = peer.Principal, Device = peer.Device }, request);
            Result(hidden, null, error: "not-found");
            Assert.Equal(unknown.GetRawText(), hidden.GetRawText());
        }
    }

    [Fact]
    public async Task Unknown_expired_retention_and_unavailable_storage_are_distinct()
    {
        var clock = new FakeTimeProvider(); var store = new Store();
        var retention = TimeSpan.FromSeconds(1);
        var request = await store.Seed("delivered-to-host", clock);
        Result(await Query(store, new Peer(), request, clock: clock, retention: retention), "delivered-to-host");
        clock.Advance(TimeSpan.FromSeconds(1));
        Result(await Query(store, new Peer(), request, clock: clock, retention: retention), "expired-retention");
        Result(await Query(store, new Peer(), Guid.NewGuid(), clock: clock), null, error: "not-found");
        store.Fail = true;
        var unavailable = await Query(store, new Peer(), request, clock: clock);
        Result(unavailable, null, error: "unavailable");
        Assert.DoesNotContain("private storage", unavailable.GetRawText());
    }

    [Fact]
    public async Task Same_request_in_two_target_mailboxes_returns_only_that_mailbox_outcome()
    {
        var store = new Store(); var request = await store.Seed("queued");
        await Queue(store).AcceptAsync("7", Sender, new(request, Sender, "principal", "a", [1, 2, 3]));
        await Queue(store).AcknowledgeAsync("7", Sender, request);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new Peer { BeforeApproval = () => release.Task };
        var handler = new RelayMessageReceiptHandler(Queue(store), peer,
            NullLogger<RelayMessageReceiptHandler>.Instance);
        var first = handler.HandleAsync(JsonSerializer.SerializeToElement(new { t = "message-receipt", request, host = Host }));
        try { await handler.HandleAsync(JsonSerializer.SerializeToElement(new { t = "message-receipt", request, host = Sender })); }
        finally { release.TrySetResult(); }
        await first;
        Assert.Collection(peer.Replies,
            result => { Result(result, "delivered-to-host"); Assert.Equal(Sender, result.GetProperty("host").GetString()); },
            result => { Result(result, "queued"); Assert.Equal(Host, result.GetProperty("host").GetString()); });
        Assert.All(peer.Replies, result => Assert.Equal(request, result.GetProperty("request").GetGuid()));
    }

    [Fact]
    public async Task Incomplete_address_or_unapproved_socket_cannot_observe_a_receipt()
    {
        var store = new Store(); var request = await store.Seed("queued");
        var reads = store.Reads;
        Result(await Query(store, new Peer(), request, null), null, error: "bad-request");
        var invalidHost = await Query(store, new Peer(), request, "not-a-host");
        Result(invalidHost, null, error: "bad-request");
        Assert.Null(invalidHost.GetProperty("host").GetString());
        Result(await Query(store, new Peer(), Guid.Empty), null, error: "bad-request");
        foreach (var peer in new[] { new Peer { Approved = false }, new Peer { Kind = "app" },
            new Peer { Principal = "" } })
        { Result(await Query(store, peer, request), null, error: "not-approved"); }
        Assert.Equal(reads, store.Reads);
    }

    [Theory]
    [InlineData("delivered-to-session")]
    [InlineData("failed:queue-bound")]
    [InlineData("failed:target-ended")]
    [InlineData("failed:revoked")]
    [InlineData("failed:key-unavailable")]
    [InlineData("private storage details")]
    public async Task Unsupported_terminal_state_is_storage_unavailable_not_returned_to_the_sender(string state)
    {
        var store = new Store(); var request = await store.Seed("failed");
        var name = Assert.Single(store.Inner.Names); var stored = (await store.Inner.ReadAsync(name, default))!;
        var doc = JsonNode.Parse(stored.Body)!; doc["Entries"]![0]!["State"] = state;
        await store.Inner.WriteAsync(name, JsonSerializer.SerializeToUtf8Bytes(doc), stored.ETag, default);
        var result = await Query(store, new Peer(), request);
        Result(result, null, error: "unavailable");
        Assert.DoesNotContain("private storage", result.GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Caller_cancel_or_disconnect_ends_a_lookup_whose_approval_ignores_cancellation(bool disconnect)
    {
        var store = new Store(); var request = await store.Seed("queued");
        using var caller = new CancellationTokenSource(); using var socket = new CancellationTokenSource();
        var pending = new TaskCompletionSource();
        var peer = new Peer { BeforeApproval = () => pending.Task, Disconnected = socket.Token };
        var handler = new RelayMessageReceiptHandler(Queue(store), peer,
            NullLogger<RelayMessageReceiptHandler>.Instance);
        var lookup = handler.HandleAsync(JsonSerializer.SerializeToElement(
            new { t = "message-receipt", request, host = Host }), caller.Token);
        await (disconnect ? socket : caller).CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(peer.Replies);
    }

    [Fact]
    public async Task Delayed_host_ack_and_duplicate_put_preserve_a_terminal_outcome()
    {
        var store = new Store(); var request = await store.Seed("failed");
        var ack = await Queue(store).AcknowledgeAsync("7", Host, request);
        Assert.Equal("failed", ack.State);
        var retry = await Queue(store).AcceptAsync("7", Host, new(request, Sender, "principal", "a", [1, 2, 3]));
        Assert.Equal("failed", retry.State);
        Result(await Query(store, new Peer(), request), "failed", "expired");
        Assert.Empty(await Queue(store).PendingAsync("7", Host));
    }

    sealed class Peer : IRelayMessageReceiptPeer
    {
        public string Account { get; init; } = "7";
        public string Device { get; init; } = Sender;
        public string Principal { get; init; } = "principal";
        public string Kind { get; init; } = "host";
        public bool Approved { get; init; } = true;
        public Func<Task>? BeforeApproval { get; set; }
        public CancellationToken Disconnected { get; init; }
        public readonly List<JsonElement> Replies = [];
        public async Task<bool> ApprovedAsync(CancellationToken ct)
        {
            if (BeforeApproval is { } before) { BeforeApproval = null; await before(); }
            return Approved;
        }
        public Task SendAsync(object control, CancellationToken ct)
        { Replies.Add(JsonSerializer.SerializeToElement(control)); return Task.CompletedTask; }
    }

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool Fail;
        public int Reads;
        public async Task<Guid> Seed(string state, FakeTimeProvider? clock = null)
        {
            clock ??= new();
            var request = Guid.NewGuid();
            var duration = TimeSpan.FromSeconds(1);
            var queue = Queue(this, clock, ttl: state == "failed" ? duration : null,
                retention: state == "expired-retention" ? duration : null);
            await queue.AcceptAsync("7", Host, new(request, Sender, "principal", "a", [1, 2, 3]));
            if (state is "delivered-to-host" or "expired-retention") { await queue.AcknowledgeAsync("7", Host, request); }
            if (state is "failed" or "expired-retention")
            {
                clock.Advance(duration);
                await queue.LookupAsync("7", Host, Sender, "principal", request);
            }
            return request;
        }
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        { Reads++; return Fail ? throw new IOException("private storage path") : Inner.ReadAsync(name, ct); }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) =>
            Inner.WriteAsync(name, body, etag, ct);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new NotSupportedException();
    }
}
