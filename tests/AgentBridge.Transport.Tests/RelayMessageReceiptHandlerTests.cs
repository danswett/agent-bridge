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
    static RelayMessageQueue Queue(Store store, FakeTimeProvider? clock = null) =>
        new(store, NullLogger<RelayMessageQueue>.Instance, clock);
    static async Task<JsonElement> Query(Store store, Peer peer, Guid request, string? host = Host,
        FakeTimeProvider? clock = null)
    {
        var handler = new RelayMessageReceiptHandler(Queue(store, clock), peer,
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
    [InlineData("delivered-to-session", null)]
    [InlineData("failed", "expired")]
    [InlineData("failed", "queue-bound")]
    [InlineData("failed", "target-ended")]
    [InlineData("failed", "revoked")]
    [InlineData("failed", "key-unavailable")]
    public async Task Original_sender_reads_each_retained_state_after_reopen(string state, string? reason)
    {
        var store = new Store(); var request = await store.Seed(state, reason);
        var writes = store.Inner.Writes;
        var result = await Query(store, new Peer { Device = Sender.ToUpperInvariant() }, request, Host.ToUpperInvariant());
        Result(result, state, reason);
        Assert.Equal(request, result.GetProperty("request").GetGuid());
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
    [InlineData("queued", false)]
    [InlineData("failed", false)]
    [InlineData("delivered-to-session", true)]
    public async Task Non_owner_refusal_is_identical_to_unknown_even_after_retention(string state, bool expired)
    {
        var clock = new FakeTimeProvider(); var store = new Store();
        var request = await store.Seed(state, state == "failed" ? "revoked" : null,
            expired ? clock.GetUtcNow().AddSeconds(-1) : null);
        var hidden = await Query(store, new Peer { Principal = "other" }, request, clock: clock);
        var unknown = await Query(new Store(), new Peer { Principal = "other" }, request, clock: clock);
        Result(hidden, null, error: "not-found");
        Assert.Equal(unknown.GetRawText(), hidden.GetRawText());
    }

    [Fact]
    public async Task Unknown_expired_retention_and_unavailable_storage_are_distinct()
    {
        var clock = new FakeTimeProvider(); var store = new Store();
        var deadline = clock.GetUtcNow().AddSeconds(1);
        var request = await store.Seed("delivered-to-session", expires: deadline);
        Result(await Query(store, new Peer(), request, clock: clock), "delivered-to-session");
        clock.Advance(TimeSpan.FromSeconds(1));
        Result(await Query(store, new Peer(), request, clock: clock), null, error: "receipt-expired");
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
        Result(await Query(store, new Peer(), request), "queued");
        Result(await Query(store, new Peer(), request, Sender), "delivered-to-host");
    }

    [Fact]
    public async Task Incomplete_address_or_unapproved_socket_cannot_observe_a_receipt()
    {
        var store = new Store(); var request = await store.Seed("queued");
        Result(await Query(store, new Peer(), request, null), null, error: "bad-request");
        Result(await Query(store, new Peer(), Guid.Empty), null, error: "bad-request");
        foreach (var peer in new[] { new Peer { Approved = false }, new Peer { Kind = "app" },
            new Peer { Principal = "" } })
        { Result(await Query(store, peer, request), null, error: "not-approved"); }
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task Invalid_terminal_reason_is_storage_unavailable_not_returned_to_the_sender()
    {
        var store = new Store(); var request = await store.Seed("failed", "private storage details");
        Result(await Query(store, new Peer(), request), null, error: "unavailable");
    }

    [Fact]
    public async Task Delayed_host_ack_and_duplicate_put_preserve_a_terminal_outcome()
    {
        var store = new Store(); var request = await store.Seed("failed", "revoked");
        var ack = await Queue(store).AcknowledgeAsync("7", Host, request);
        Assert.Equal("failed", ack.State);
        var retry = await Queue(store).AcceptAsync("7", Host, new(request, Sender, "principal", "a", [1, 2, 3]));
        Assert.Equal("failed", retry.State);
        Result(await Query(store, new Peer(), request), "failed", "revoked");
        Assert.Empty(await Queue(store).PendingAsync("7", Host));
    }

    sealed class Peer : IRelayMessageReceiptPeer
    {
        public string Account { get; init; } = "7";
        public string Device { get; init; } = Sender;
        public string Principal { get; init; } = "principal";
        public string Kind { get; init; } = "host";
        public bool Approved { get; init; } = true;
        public CancellationToken Disconnected => CancellationToken.None;
        public readonly List<JsonElement> Replies = [];
        public Task<bool> ApprovedAsync(CancellationToken ct) => Task.FromResult(Approved);
        public Task SendAsync(object control, CancellationToken ct)
        { Replies.Add(JsonSerializer.SerializeToElement(control)); return Task.CompletedTask; }
    }

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool Fail;
        public int Reads;
        public async Task<Guid> Seed(string state, string? reason = null, DateTimeOffset? expires = null)
        {
            var request = Guid.NewGuid();
            await Queue(this).AcceptAsync("7", Host, new(request, Sender, "principal", "a", [1, 2, 3]));
            var name = Assert.Single(Inner.Names); var stored = (await Inner.ReadAsync(name, default))!;
            var doc = JsonNode.Parse(stored.Body)!; var entry = doc["Entries"]![0]!;
            entry["State"] = state; entry["Reason"] = reason; entry["ReceiptExpiresAt"] = JsonValue.Create(expires);
            if (state != "queued") { entry["Capsule"] = null; }
            await Inner.WriteAsync(name, JsonSerializer.SerializeToUtf8Bytes(doc), stored.ETag, default);
            return request;
        }
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        { Reads++; return Fail ? throw new IOException("private storage path") : Inner.ReadAsync(name, ct); }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) =>
            Inner.WriteAsync(name, body, etag, ct);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new NotSupportedException();
    }
}
