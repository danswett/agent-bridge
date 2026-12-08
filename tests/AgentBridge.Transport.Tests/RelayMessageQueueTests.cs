using AgentBridge.Relay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageQueueTests
{
    const string Host = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Sender = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    static RelayMessageQueue Queue(IRosterStore store) => new(store, NullLogger<RelayMessageQueue>.Instance);
    static RelayMessageQueue.Offer Offer(string session = "session-a") => new(Guid.NewGuid(), Sender, "principal", session, [1, 2, 3]);

    [Fact]
    public async Task Reopening_preserves_order_and_only_advances_a_session_after_durable_ack()
    {
        var store = new Store(); var first = Offer(); var second = Offer(); var other = Offer("session-b");
        foreach (var offer in new[] { first, second, other })
        { Assert.Equal("queued", (await Queue(store).AcceptAsync("7", Host, offer)).State); }
        first.Capsule[0] = 9;
        var pending = await Queue(store).PendingAsync("7", Host);
        Assert.Equal(new[] { first.Request, other.Request }, pending.Select(d => d.Message.Request));
        Assert.Equal(1, pending[0].Message.Capsule[0]);
        pending[0].Message.Capsule[0] = 8;
        Assert.Equal(1, (await Queue(store).PendingAsync("7", Host))[0].Message.Capsule[0]);
        store.FailWrite = true;
        await Code("unavailable", () => Queue(store).AcknowledgeAsync("7", Host, first.Request));
        Assert.Equal(first.Request, (await Queue(store).PendingAsync("7", Host))[0].Message.Request);
        store.FailWrite = false;
        Assert.Equal("delivered-to-host", (await Queue(store).AcknowledgeAsync("7", Host, first.Request)).State);
        Assert.Equal(new[] { second.Request, other.Request }, (await Queue(store).PendingAsync("7", Host)).Select(d => d.Message.Request));
        Assert.Equal("delivered-to-host", (await Queue(store).LookupAsync("7", Host, Sender, "principal", first.Request))!.State);
        using var stored = System.Text.Json.JsonDocument.Parse((await store.Inner.ReadAsync(Assert.Single(store.Inner.Names), default))!.Body);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, stored.RootElement.GetProperty("Entries")[0].GetProperty("Capsule").ValueKind);
    }

    [Fact]
    public async Task Lost_ack_retries_keep_the_same_head_and_terminal_ids_cannot_be_rebound()
    {
        var store = new Store(); var offer = Offer();
        await Queue(store).AcceptAsync("7", Host, offer);
        Assert.Equal("queued", (await Queue(store).AcceptAsync("7", Host, offer)).State);
        Assert.Single(await Queue(store).PendingAsync("7", Host));
        await Queue(store).AcknowledgeAsync("7", Host, offer.Request);
        await Queue(store).AcknowledgeAsync("7", Host, offer.Request);
        Assert.Equal("delivered-to-host", (await Queue(store).AcceptAsync("7", Host, offer)).State);
        foreach (var changed in new[] { offer with { Capsule = [4] }, offer with { Principal = "other" },
            offer with { SenderHost = Host }, offer with { Session = "other" } })
        { await Code("request-conflict", () => Queue(store).AcceptAsync("7", Host, changed)); }
        Assert.Empty(await Queue(store).PendingAsync("7", Host));
        Assert.Equal(2, store.Inner.Writes);
    }

    [Fact]
    public async Task Hexadecimal_device_id_case_does_not_create_a_second_mailbox_or_request_binding()
    {
        var store = new Store(); var offer = Offer();
        await Queue(store).AcceptAsync("7", Host, offer);
        Assert.Equal("queued", (await Queue(store).AcceptAsync("7", Host.ToUpperInvariant(),
            offer with { SenderHost = Sender.ToUpperInvariant() })).State);
        Assert.NotNull(await Queue(store).LookupAsync("7", Host, Sender.ToUpperInvariant(), "principal", offer.Request));
        Assert.Equal(1, store.Inner.Writes);
    }

    [Fact]
    public async Task Receipt_and_ack_scope_does_not_cross_accounts_hosts_or_sending_principals()
    {
        var store = new Store(); var offer = Offer(); var queue = Queue(store);
        await queue.AcceptAsync("7", Host, offer);
        Assert.Null(await queue.LookupAsync("8", Host, Sender, "principal", offer.Request));
        Assert.Null(await queue.LookupAsync("7", Sender, Sender, "principal", offer.Request));
        Assert.Null(await queue.LookupAsync("7", Host, Host, "principal", offer.Request));
        Assert.Null(await queue.LookupAsync("7", Host, Sender, "other", offer.Request));
        await Code("not-found", () => queue.AcknowledgeAsync("8", Host, offer.Request));
        await Code("not-found", () => queue.AcknowledgeAsync("7", Sender, offer.Request));
        Assert.Single(await queue.PendingAsync("7", Host));
    }

    [Fact]
    public async Task Earlier_mailbox_custody_is_a_migration_refusal_never_unknown_or_reaccepted()
    {
        var store = new Store(); var offer = Offer();
        var legacy = "messages/v1/" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("7\n" + Host)));
        await store.Inner.WriteAsync(legacy, [1], null, default);
        var queue = Queue(store);
        await Code("migration-required", () => queue.LookupAsync("7", Host, Sender, "principal", offer.Request));
        await Code("migration-required", () => queue.PendingAsync("7", Host));
        await Code("migration-required", () => queue.AcceptAsync("7", Host, offer));
        await Code("migration-required", () => queue.AcknowledgeAsync("7", Host, offer.Request));
        Assert.Equal(1, store.Inner.Writes);
    }

    [Fact]
    public async Task Failed_accept_and_corrupt_storage_never_return_acceptance_or_overwrite_custody()
    {
        var store = new Store { FailWrite = true }; var offer = Offer();
        await Code("unavailable", () => Queue(store).AcceptAsync("7", Host, offer));
        Assert.Empty(store.Inner.Names);
        store.FailWrite = false;
        await Queue(store).AcceptAsync("7", Host, offer);
        var name = Assert.Single(store.Inner.Names); var before = (await store.ReadAsync(name, default))!;
        await store.Inner.WriteAsync(name, [0, 255], before.ETag, default);
        await Code("unavailable", () => Queue(store).AcceptAsync("7", Host, Offer()));
        await Code("unavailable", () => Queue(store).PendingAsync("7", Host));
        Assert.Equal(2, store.Inner.Writes);
    }

    [Fact]
    public async Task Racing_hostless_accepts_resolved_to_two_hosts_bind_the_request_to_one_host_and_one_entry()
    {
        var store = new RaceStore(); var offer = Offer();
        var results = await Task.WhenAll(Queue(store).AcceptHostlessAsync("7", Host, offer),
            Queue(store).AcceptHostlessAsync("7", Sender.ToUpperInvariant(), offer));
        Assert.Equal(results[0], results[1]);
        Assert.Equal((1, 1), (store.Inner.Writes, store.RejectedWrites));
        Assert.Single((await Queue(store).PendingAsync("7", Host)).Concat(await Queue(store).PendingAsync("7", Sender)));
        Assert.Equal(results[0], await Queue(store).AcceptHostlessAsync("7", Host, offer));
        await Code("request-conflict", () => Queue(store).AcceptHostlessAsync("7", Sender, offer with { Capsule = [9] }));
        var other = results[0].Host == Host ? Sender : Host;
        await Code("request-conflict", () => Queue(store).BoundAsync("7", offer with { Capsule = [9] }));
        await Assert.ThrowsAsync<ArgumentException>(() => Queue(store).BoundAsync("7", offer with { Capsule = [] }));
        Assert.Null(await Queue(store).BoundAsync("7", offer with { Principal = "other" }));
        await store.Inner.WriteAsync("messages/v1/" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("7\n" + results[0].Host))), [1], null, default);
        await Code("migration-required", () => Queue(store).BoundAsync("7", offer));
        await Code("migration-required", () => Queue(store).AcceptHostlessAsync("7", other, offer));
        Assert.Equal("queued", (await Queue(store).AcceptAsync("7", other, offer)).State);
    }

    [Fact]
    public async Task Named_entries_never_bind_a_hostless_put_and_its_retry_checks_only_the_bound_hosts_legacy_mailbox()
    {
        var store = new Store(); var offer = Offer(); var queued = new RelayMessageQueue.Receipt(offer.Request, "queued");
        await Queue(store).AcceptAsync("7", Host, offer); await Queue(store).AcknowledgeAsync("7", Host, offer.Request);
        await Queue(store).AcceptAsync("7", Sender, offer);
        Assert.Null(await Queue(store).BoundAsync("7", offer));
        Assert.Equal((Sender, queued), await Queue(store).AcceptHostlessAsync("7", Sender, offer));
        await store.Inner.WriteAsync("messages/v1/" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("7\n" + Host))), [1], null, default);
        Assert.Equal((Sender, queued), await Queue(store).AcceptHostlessAsync("7", Host, offer));
        Assert.Equal((Sender, queued), (await Queue(store).BoundAsync("7", offer))!.Value);
        await Code("migration-required", () => Queue(store).BoundAsync("7", offer with { Request = Guid.NewGuid() }, host: Host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hostless_binding_is_fenced_from_previous_relays_that_would_rewrite_it_away(bool promoted)
    {
        var store = new Store(); var offer = Offer();
        if (promoted) { await Queue(store).AcceptAsync("7", Host, offer); }
        await Queue(store).AcceptHostlessAsync("7", Host, offer);
        var name = Assert.Single(store.Inner.Names);
        async Task<System.Text.Json.Nodes.JsonNode> Stored() =>
            System.Text.Json.Nodes.JsonNode.Parse((await store.Inner.ReadAsync(name, default))!.Body)!;
        // Previous relays read versions 2 and 3 only, and their entry has no Hostless member.
        Assert.Equal(4, (await Stored())["Version"]!.GetValue<int>());
        await Queue(store).AcknowledgeAsync("7", Host, offer.Request);
        Assert.Equal(4, (await Stored())["Version"]!.GetValue<int>());
        Assert.Equal((Host, new RelayMessageQueue.Receipt(offer.Request, "delivered-to-host")),
            await Queue(store).AcceptHostlessAsync("7", Sender, offer));

        // An unfenced host-less binding is not custody a retry can trust.
        var stored = (await store.Inner.ReadAsync(name, default))!; var document = await Stored(); document["Version"] = 3;
        await store.Inner.WriteAsync(name, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(document), stored.ETag, default);
        await Code("unavailable", () => Queue(store).BoundAsync("7", offer));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conditional_writes_retain_racing_accepts_and_reject_a_conflicting_write(bool duplicate)
    {
        var store = new RaceStore(); var first = Offer(); var second = duplicate ? first : Offer();
        await Task.WhenAll(Queue(store).AcceptAsync("7", Host, first), Queue(store).AcceptAsync("7", Host, second));
        Assert.Equal(duplicate ? 1 : 2, store.Inner.Writes);
        Assert.Equal(1, store.RejectedWrites);
        if (!duplicate)
        {
            await Queue(store).AcknowledgeAsync("7", Host, (await Queue(store).PendingAsync("7", Host))[0].Message.Request);
            Assert.Single(await Queue(store).PendingAsync("7", Host));
        }
    }

    [Fact]
    public async Task Document_bound_never_evicts_accepted_messages_and_cancellation_does_not_accept()
    {
        var store = new Store(); var offer = Offer() with { Capsule = new byte[RelayMessageQueue.MaxCapsuleBytes] };
        for (var i = 0; i < 8; i++) { await Queue(store).AcceptAsync("7", Host, offer with { Request = Guid.NewGuid(), Session = i.ToString() }); }
        await Code("queue-bound", () => Queue(store).AcceptAsync("7", Host, offer));
        Assert.Equal(8, (await Queue(store).PendingAsync("7", Host)).Count);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Queue(store).AcceptAsync("7", Host, offer, cts.Token));
        Assert.Equal(8, store.Inner.Writes);
    }

    static async Task Code(string code, Func<Task> operation) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<RelayQueueException>(operation)).Code);

    [Theory]
    [InlineData("\"Version\":2", "\"Version\":4")]
    [InlineData("\"TargetHost\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"", "\"TargetHost\":\"invalid\"")]
    [InlineData("\"State\":\"queued\"", "\"State\":\"unknown\"")]
    [InlineData("\"Capsule\":\"AQID\"", "\"Capsule\":\"AQQD\"")]
    [InlineData("\"Entries\":[", "\"Entries\":[null,")]
    public async Task Invalid_stored_schema_or_bindings_are_unavailable_not_an_empty_queue(string from, string to)
    {
        var store = new Store(); await Queue(store).AcceptAsync("7", Host, Offer());
        var name = Assert.Single(store.Inner.Names); var before = (await store.ReadAsync(name, default))!;
        var json = System.Text.Encoding.UTF8.GetString(before.Body);
        Assert.Contains(from, json);
        await store.Inner.WriteAsync(name, System.Text.Encoding.UTF8.GetBytes(json.Replace(from, to)), before.ETag, default);
        await Code("unavailable", () => Queue(store).PendingAsync("7", Host));
        await Code("unavailable", () => Queue(store).AcceptAsync("7", Host, Offer()));
        Assert.Equal(2, store.Inner.Writes);
    }

    [Fact]
    public async Task Reconnect_forwarding_waits_for_the_host_lane_commit_and_recovers_a_lost_ack_without_duplicate_writes()
    {
        var store = new Store(); var first = Offer(); var second = Offer();
        await Queue(store).AcceptAsync("7", Host, first);
        await Queue(store).AcceptAsync("7", Host, second);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lane = new Dictionary<Guid, byte[]>(); var order = new List<Guid>();
        var forwarding = Queue(store).ForwardAsync("7", Host, async (delivery, ct) =>
        {
            entered.SetResult(); await commit.Task.WaitAsync(ct);
            lane.Add(delivery.Message.Request, delivery.Message.Capsule);
            order.Add(delivery.Message.Request);
            store.FailWrite = true; // Host committed, but relay acknowledgement cannot commit.
            return true;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("queued", (await Queue(store).LookupAsync("7", Host, Sender, "principal", first.Request))!.State);
        Assert.Empty(lane);
        commit.SetResult();
        await Code("unavailable", () => forwarding);
        Assert.Single(lane);
        store.FailWrite = false;
        Assert.Equal(2, await Queue(store).ForwardAsync("7", Host, (delivery, _) =>
        {
            if (lane.TryAdd(delivery.Message.Request, delivery.Message.Capsule)) { order.Add(delivery.Message.Request); }
            return Task.FromResult(true);
        }));
        Assert.Equal(new[] { first.Request, second.Request }, order);
        Assert.Empty(await Queue(store).PendingAsync("7", Host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_restart_before_or_after_its_lane_commit_reoffers_the_same_bytes_without_duplicating_or_dropping(bool committed)
    {
        var store = new Store(); var first = Offer(); var second = Offer(); var other = Offer("session-b");
        foreach (var offer in new[] { first, second, other }) { await Queue(store).AcceptAsync("7", Host, offer); }
        // The fake host lane dedupes by request id, as the durable host journal does; a reoffer must carry identical bytes.
        var lane = new Dictionary<Guid, byte[]>(); var order = new List<Guid>(); var offered = new List<Guid>();
        Task<bool> Commit(RelayMessageQueue.Delivery delivery)
        {
            offered.Add(delivery.Message.Request);
            if (lane.TryGetValue(delivery.Message.Request, out var saved)) { Assert.Equal(saved, delivery.Message.Capsule); }
            else { lane.Add(delivery.Message.Request, delivery.Message.Capsule.ToArray()); order.Add(delivery.Message.Request); }
            return Task.FromResult(true);
        }
        using (var crash = new CancellationTokenSource())
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Queue(store).ForwardAsync("7", Host, async (delivery, ct) =>
            {
                if (committed) { await Commit(delivery); }
                crash.Cancel(); // The host process dies inside its first lane write, before any relay ACK.
                ct.ThrowIfCancellationRequested();
                return true;
            }, crash.Token));
        }
        foreach (var offer in new[] { first, second, other })
        { Assert.Equal("queued", (await Queue(store).LookupAsync("7", Host, Sender, "principal", offer.Request))!.State); }
        var late = Offer(); await Queue(store).AcceptAsync("7", Host, late);
        Assert.Equal(4, await Queue(store).ForwardAsync("7", Host, (delivery, _) => Commit(delivery)));
        Assert.Equal(new[] { first.Request, other.Request, second.Request, late.Request }, order);
        Assert.Equal(committed ? 2 : 1, offered.Count(r => r == first.Request));
        Assert.All(new[] { second, other, late }, o => Assert.Single(offered, o.Request));
        Assert.All(lane.Values, capsule => Assert.Equal(new byte[] { 1, 2, 3 }, capsule));
        foreach (var offer in new[] { first, second, other, late })
        { Assert.Equal("delivered-to-host", (await Queue(store).LookupAsync("7", Host, Sender, "principal", offer.Request))!.State); }
        var before = offered.Count;
        Assert.Equal(0, await Queue(store).ForwardAsync("7", Host, (delivery, _) => Commit(delivery)));
        Assert.Equal(before, offered.Count);
    }

    [Fact]
    public async Task An_unconfirmed_host_does_not_block_another_session_or_advance_its_own_session()
    {
        var store = new Store(); var first = Offer(); var second = Offer(); var other = Offer("session-b");
        foreach (var offer in new[] { first, second, other }) { await Queue(store).AcceptAsync("7", Host, offer); }
        var seen = new List<Guid>();
        Assert.Equal(1, await Queue(store).ForwardAsync("7", Host, (delivery, _) =>
        {
            seen.Add(delivery.Message.Request);
            return Task.FromResult(delivery.Message.Session == "session-b");
        }));
        Assert.Equal(new[] { first.Request, other.Request }, seen);
        Assert.Equal(first.Request, Assert.Single(await Queue(store).PendingAsync("7", Host)).Message.Request);
    }

    [Fact]
    public async Task A_pending_confirmation_times_out_without_blocking_another_session_or_retiring_its_head()
    {
        var store = new Store(); var clock = new FakeTimeProvider();
        var queue = new RelayMessageQueue(store, NullLogger<RelayMessageQueue>.Instance, clock);
        var first = Offer(); var second = Offer(); var other = Offer("session-b");
        foreach (var offer in new[] { first, second, other }) { await queue.AcceptAsync("7", Host, offer); }
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<Guid>(); CancellationToken confirmationToken = default;
        var forwarding = queue.ForwardAsync("7", Host, (delivery, token) =>
        {
            seen.Add(delivery.Message.Request); confirmationToken = delivery.Message.Request == first.Request ? token : confirmationToken;
            return delivery.Message.Request == first.Request ? confirmation.Task : Task.FromResult(true);
        });
        try
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(1, await forwarding.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(confirmationToken.IsCancellationRequested);
            confirmation.SetResult(true);
            Assert.Equal(new[] { first.Request, other.Request }, seen);
            Assert.Equal(first.Request, Assert.Single(await queue.PendingAsync("7", Host)).Message.Request);
        }
        finally { confirmation.TrySetResult(false); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Near_limit_admission_reserves_small_capsule_retirement_growth(int capsuleBytes)
    {
        var store = new Store(); var clock = new FakeTimeProvider();
        var queue = new RelayMessageQueue(store, NullLogger<RelayMessageQueue>.Instance, clock);
        var small = Offer() with { Capsule = new byte[capsuleBytes] };
        await queue.AcceptAsync("7", Host, small);
        var name = Assert.Single(store.Inner.Names); var initial = (await store.ReadAsync(name, default))!.Body.Length;
        var filler = Offer() with { Capsule = new byte[RelayMessageQueue.MaxCapsuleBytes] };
        for (var i = 0; i < 8; i++) { await queue.AcceptAsync("7", Host, filler with { Request = Guid.NewGuid() }); }
        var length = (await store.ReadAsync(name, default))!.Body.Length;
        var entryBytes = (length - initial) / 8;
        filler = filler with { Capsule = new byte[3 * ((RelayMessageQueue.MaxDocumentBytes - length - entryBytes + Convert.ToBase64String(filler.Capsule).Length) / 4)] };
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, filler));
        var noTimestampRoom = filler with { Capsule = new byte[filler.Capsule.Length - 9] };
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, noTimestampRoom));
        filler = filler with { Capsule = new byte[filler.Capsule.Length - 33] };
        await queue.AcceptAsync("7", Host, filler);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal("delivered-to-host", (await queue.AcknowledgeAsync("7", Host, small.Request)).State);
        Assert.True((await store.ReadAsync(name, default))!.Body.Length <= RelayMessageQueue.MaxDocumentBytes);
    }

    class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool FailWrite;
        public int RejectedWrites;
        public virtual Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Inner.ReadAsync(name, ct); }
        public async Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var result = FailWrite ? throw new IOException("private storage path") : await Inner.WriteAsync(name, body, etag, ct);
            if (result is null) { Interlocked.Increment(ref RejectedWrites); }
            return result;
        }
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new NotSupportedException();
    }
    sealed class RaceStore : Store
    {
        readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads;
        public override async Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        {
            var snapshot = await base.ReadAsync(name, ct);
            if (!name.StartsWith("messages/v2/", StringComparison.Ordinal)) { return snapshot; }
            if (Interlocked.Increment(ref reads) == 2) { release.SetResult(); }
            await release.Task.WaitAsync(ct);
            return snapshot;
        }
    }
}
