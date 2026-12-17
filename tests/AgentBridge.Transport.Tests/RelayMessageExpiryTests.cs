using AgentBridge.Relay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageExpiryTests
{
    const string Host = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Sender = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    readonly FakeTimeProvider clock = new();
    readonly Store store = new();
    RelayMessageQueue Queue(TimeSpan? ttl = null, TimeSpan? retention = null, TimeSpan? binding = null) =>
        new(store, NullLogger<RelayMessageQueue>.Instance, clock, messageTtl: ttl, receiptRetention: retention, requestBindingLifetime: binding);
    static RelayMessageQueue.Offer Offer() => new(Guid.NewGuid(), Sender, "principal", "session", [1]);
    Task<RelayMessageQueue.Receipt?> Lookup(RelayMessageQueue queue, Guid request) =>
        queue.LookupAsync("7", Host, Sender, "principal", request);

    [Fact]
    public async Task Expiry_commits_a_sender_scoped_failure_and_reopening_or_retry_cannot_revive_it()
    {
        var offer = Offer(); var queue = Queue(Ttl);
        await queue.AcceptAsync("7", Host, offer);
        clock.Advance(Ttl - TimeSpan.FromTicks(1));
        Assert.Equal("queued", (await Lookup(queue, offer.Request))!.State);
        clock.Advance(TimeSpan.FromTicks(1));
        var receipt = await Lookup(queue, offer.Request);
        Assert.Equal("failed", receipt!.State);
        Assert.Equal("expired", receipt.Reason);
        Assert.Equal(receipt, await Lookup(Queue(), offer.Request));
        Assert.Equal(receipt, await Queue().AcceptAsync("7", Host, offer));
        Assert.Equal(receipt, await Queue().AcknowledgeAsync("7", Host, offer.Request));
        Assert.Empty(await Queue().PendingAsync("7", Host));
        Assert.Null(await queue.LookupAsync("7", Host, Host, "principal", offer.Request));
        await Code("request-conflict", () => queue.AcceptAsync("7", Host, offer with { Capsule = [2] }));
        Assert.Equal(2, store.Inner.Writes);
    }

    [Fact]
    public async Task Failed_expiry_commit_is_unavailable_not_an_uncommitted_receipt_or_silent_drop()
    {
        var offer = Offer(); var queue = Queue(Ttl);
        await queue.AcceptAsync("7", Host, offer);
        clock.Advance(Ttl);
        store.FailWrite = true;
        await Code("unavailable", () => Lookup(queue, offer.Request));
        Assert.Equal("queued", (await Lookup(Queue(), offer.Request))!.State);
        store.FailWrite = false;
        Assert.Equal("expired", (await Lookup(queue, offer.Request))!.Reason);
        Assert.Empty(await Queue().PendingAsync("7", Host));
    }

    [Fact]
    public async Task Expiry_retries_a_conditional_conflict_without_losing_a_concurrent_accept()
    {
        var first = Offer(); var second = Offer(); var queue = Queue(Ttl);
        await queue.AcceptAsync("7", Host, first);
        clock.Advance(Ttl);
        store.BeforeWrite = () => Queue().AcceptAsync("7", Host, second);
        Assert.Equal("expired", (await Lookup(queue, first.Request))!.Reason);
        Assert.Equal(second.Request, Assert.Single(await Queue().PendingAsync("7", Host)).Message.Request);
        Assert.Equal(3, store.Inner.Writes);
    }

    [Fact]
    public async Task A_late_acknowledgement_cannot_turn_an_expired_entry_into_delivery()
    {
        var offer = Offer(); var queue = Queue(Ttl);
        await queue.AcceptAsync("7", Host, offer);
        clock.Advance(Ttl);
        var receipt = await queue.AcknowledgeAsync("7", Host, offer.Request);
        Assert.Equal("failed", receipt.State);
        Assert.Equal("expired", receipt.Reason);
        Assert.Equal(receipt, await Lookup(Queue(), offer.Request));
    }

    [Fact]
    public async Task Busy_or_offline_stays_queued_until_TTL_and_expired_entries_are_never_offered()
    {
        var offer = Offer(); var queue = Queue(Ttl);
        await queue.AcceptAsync("7", Host, offer);
        Assert.Equal(0, await queue.ForwardAsync("7", Host, (_, _) => Task.FromResult(false)));
        Assert.Equal("queued", (await Lookup(queue, offer.Request))!.State);
        Assert.Equal(1, store.Inner.Writes);
        clock.Advance(Ttl);
        Assert.Equal(0, await queue.ForwardAsync("7", Host, (_, _) =>
            throw new InvalidOperationException("Expired capsule was offered")));
        Assert.Equal("expired", (await Lookup(queue, offer.Request))!.Reason);
    }

    [Fact]
    public async Task Expiry_reports_no_committed_ack_even_if_a_host_write_completed()
    {
        var offer = Offer(); var queue = Queue(Ttl);
        await queue.AcceptAsync("7", Host, offer);
        Assert.Equal(0, await queue.ForwardAsync("7", Host, (_, _) =>
        {
            clock.Advance(Ttl);
            return Task.FromResult(true);
        }));
        Assert.Equal("expired", (await Lookup(queue, offer.Request))!.Reason);
    }

    [Fact]
    public async Task Slow_confirmation_cannot_offer_another_expired_head_from_the_same_snapshot()
    {
        var queue = Queue(Ttl); var seen = 0;
        await queue.AcceptAsync("7", Host, Offer());
        await queue.AcceptAsync("7", Host, Offer() with { Session = "other" });
        Assert.Equal(0, await queue.ForwardAsync("7", Host, (_, _) =>
        {
            seen++;
            clock.Advance(Ttl);
            return Task.FromResult(false);
        }));
        Assert.Equal(1, seen);
        Assert.Empty(await Queue().PendingAsync("7", Host));
    }

    [Fact]
    public async Task Expiring_a_head_releases_the_next_unexpired_entry_without_evicting_it()
    {
        var first = Offer(); var second = Offer(); var queue = Queue(Ttl);
        await queue.AcceptAsync("7", Host, first);
        clock.Advance(Ttl / 2);
        await queue.AcceptAsync("7", Host, second);
        clock.Advance(Ttl / 2);
        Assert.Equal(second.Request, Assert.Single(await queue.PendingAsync("7", Host)).Message.Request);
        Assert.Equal("expired", (await Lookup(Queue(), first.Request))!.Reason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Expiry_of_a_tiny_capsule_fits_the_existing_document_retirement_reservation(int size)
    {
        var queue = Queue(Ttl); var small = Offer() with { Capsule = new byte[size] };
        await queue.AcceptAsync("7", Host, small);
        var name = Assert.Single(store.Inner.Names);
        var initial = (await store.ReadAsync(name, default))!.Body.Length;
        clock.Advance(Ttl / 2);
        var filler = Offer() with { Capsule = new byte[RelayMessageQueue.MaxCapsuleBytes] };
        for (var i = 0; i < 8; i++) { await queue.AcceptAsync("7", Host, filler with { Request = Guid.NewGuid() }); }
        var length = (await store.ReadAsync(name, default))!.Body.Length;
        var entryBytes = (length - initial) / 8;
        filler = filler with { Capsule = new byte[3 * ((RelayMessageQueue.MaxDocumentBytes - length - entryBytes - 10 * RelayMessageQueue.OutcomeReserve +
            Convert.ToBase64String(filler.Capsule).Length) / 4)] };
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, filler));
        var noTimestampRoom = filler with { Capsule = new byte[filler.Capsule.Length - 9] };
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, noTimestampRoom));
        filler = filler with { Capsule = new byte[filler.Capsule.Length - 33] };
        await queue.AcceptAsync("7", Host, filler);
        clock.Advance(Ttl / 2);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal("expired", (await Lookup(queue, small.Request))!.Reason);
        Assert.Equal("queued", (await Lookup(Queue(), filler.Request))!.State);
        Assert.True((await store.ReadAsync(name, default))!.Body.Length <= RelayMessageQueue.MaxDocumentBytes);
    }

    [Fact]
    public async Task Exhausted_expiry_contention_reports_unavailable_and_preserves_custody()
    {
        var queue = Queue(Ttl); var offer = Offer();
        await queue.AcceptAsync("7", Host, offer);
        clock.Advance(Ttl);
        store.RejectWrite = true;
        await Code("unavailable", () => Lookup(queue, offer.Request));
        Assert.Equal("queued", (await Lookup(Queue(), offer.Request))!.State);
        Assert.Equal(1, store.Inner.Writes);
    }

    [Fact]
    public async Task Unset_TTL_never_expires_or_purges_and_does_not_change_storage()
    {
        var offer = Offer(); var queue = Queue();
        await queue.AcceptAsync("7", Host, offer);
        clock.Advance(TimeSpan.FromDays(3650));
        Assert.Equal(offer.Request, Assert.Single(await Queue().PendingAsync("7", Host)).Message.Request);
        Assert.Equal("queued", (await Lookup(Queue(), offer.Request))!.State);
        Assert.Equal(1, store.Inner.Writes);
        await queue.AcknowledgeAsync("7", Host, offer.Request);
        clock.Advance(TimeSpan.FromDays(3650));
        Assert.Equal("delivered-to-host", (await Lookup(Queue(Ttl), offer.Request))!.State);
        Assert.Equal(2, store.Inner.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retention_starts_at_terminal_commit_and_keeps_authorized_expired_retention_tombstones(bool expired)
    {
        var offer = Offer(); var queue = Queue(expired ? Ttl : null, Ttl);
        await queue.AcceptAsync("7", Host, offer);
        clock.Advance(Ttl * 2);
        var terminal = expired ? await Lookup(queue, offer.Request)
            : await queue.AcknowledgeAsync("7", Host, offer.Request);
        clock.Advance(Ttl - TimeSpan.FromTicks(1));
        Assert.Equal(terminal, await Lookup(queue, offer.Request));
        clock.Advance(TimeSpan.FromTicks(1));
        var tombstone = await Lookup(queue, offer.Request);
        Assert.Equal("expired-retention", tombstone!.State);
        Assert.Equal(tombstone, await Lookup(Queue(), offer.Request));
        Assert.Equal(tombstone, await Queue().AcceptAsync("7", Host, offer));
        Assert.Equal(tombstone, await Queue().AcknowledgeAsync("7", Host, offer.Request));
        Assert.Empty(await queue.PendingAsync("7", Host));
        Assert.Null(await queue.LookupAsync("7", Host, Host, "principal", offer.Request));
        Assert.Null(await queue.LookupAsync("7", Host, Sender, "other", offer.Request));
        await Code("request-conflict", () => queue.AcceptAsync("7", Host, offer with { Capsule = [2] }));
        var next = Offer(); await queue.AcceptAsync("7", Host, next);
        Assert.Equal(next.Request, Assert.Single(await queue.PendingAsync("7", Host)).Message.Request);
    }

    [Fact]
    public async Task Retention_does_not_remove_queued_messages_or_report_an_uncommitted_tombstone()
    {
        var first = Offer(); var next = Offer(); var queue = Queue(retention: Ttl);
        await queue.AcceptAsync("7", Host, first);
        await queue.AcknowledgeAsync("7", Host, first.Request);
        await queue.AcceptAsync("7", Host, next);
        clock.Advance(Ttl);
        store.RejectWrite = true;
        await Code("unavailable", () => Lookup(queue, first.Request));
        Assert.Equal("delivered-to-host", (await Lookup(Queue(), first.Request))!.State);
        Assert.Equal(next.Request, Assert.Single(await Queue().PendingAsync("7", Host)).Message.Request);
        store.RejectWrite = false;
        var concurrent = Offer() with { Session = "other" };
        store.BeforeWrite = () => Queue().AcceptAsync("7", Host, concurrent);
        Assert.Equal("expired-retention", (await Lookup(queue, first.Request))!.State);
        Assert.Equal(new[] { next.Request, concurrent.Request },
            (await Queue().PendingAsync("7", Host)).Select(d => d.Message.Request));
    }

    // #7847: once its request is older than the binding lifetime, an elapsed receipt's tombstone is deleted, and the id is free: a
    // retry under it is a new message. Before then the tombstone stands.
    [Fact]
    public async Task A_tombstone_past_the_request_binding_lifetime_is_deleted_and_its_id_is_free()
    {
        var offer = Offer(); var queue = Queue(Ttl, Ttl, Ttl * 3);
        await queue.AcceptAsync("7", Host, offer);
        await queue.AcknowledgeAsync("7", Host, offer.Request);
        clock.Advance(Ttl * 3 - TimeSpan.FromTicks(1));
        Assert.Equal("expired-retention", (await Lookup(queue, offer.Request))!.State);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Null(await Lookup(queue, offer.Request));
        Assert.Null(await Lookup(Queue(), offer.Request));
        Assert.Equal("queued", (await queue.AcceptAsync("7", Host, offer with { Capsule = [2] })).State);
    }

    // #7847: acknowledged messages' bindings filled the one account document, and every put was refused queue-bound for good. With a
    // binding lifetime the mailbox takes new messages again once those bindings lapse.
    [Fact]
    public async Task A_mailbox_full_of_acknowledged_bindings_admits_again_once_they_lapse()
    {
        var queue = Queue(Ttl, Ttl, Ttl * 2);
        var admitted = 0;
        try
        {
            for (; admitted < 4096; admitted++)
            {
                var offer = Offer();
                await queue.AcceptAsync("7", Host, offer);
                await queue.AcknowledgeAsync("7", Host, offer.Request);
            }
        }
        catch (RelayQueueException e) when (e.Code == "queue-bound") { }
        Assert.InRange(admitted, 1, 4095);
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, Offer()));
        clock.Advance(Ttl * 2);
        Assert.Equal("queued", (await queue.AcceptAsync("7", Host, Offer())).State);
    }

    [Fact]
    public void A_binding_lifetime_must_be_positive_and_needs_a_receipt_retention()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(Ttl, Ttl, TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => Queue(Ttl, binding: Ttl));
        var on = new RelayMessageOptions { Enabled = true, MessageTtl = Ttl, ReceiptRetention = Ttl };
        Assert.Throws<InvalidOperationException>(on.Validate);
        Assert.Throws<InvalidOperationException>(() => new RelayMessageOptions { Enabled = true, MessageTtl = Ttl, RequestBindingLifetime = Ttl * 2 }.Validate());
        on.RequestBindingLifetime = Ttl * 2 - TimeSpan.FromTicks(1);
        Assert.Throws<InvalidOperationException>(on.Validate);
        on.RequestBindingLifetime = Ttl * 2;
        on.Validate();
        new RelayMessageOptions().Validate();
    }

    // The queue the relay builds from its options (RelayApp, for ingress and sockets) applies the configured policy.
    [Fact]
    public async Task The_queue_built_from_the_options_applies_their_policy()
    {
        var options = new RelayMessageOptions { MessageTtl = Ttl, ReceiptRetention = Ttl, RequestBindingLifetime = Ttl * 2, TargetCount = 1 };
        var queue = options.Queue(store, NullLogger<RelayMessageQueue>.Instance, clock);
        var offer = Offer();
        await queue.AcceptAsync("7", Host, offer);
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, Offer() with { Session = "other" }));
        clock.Advance(Ttl);
        Assert.Equal("expired", (await Lookup(queue, offer.Request))!.Reason);
        clock.Advance(Ttl);
        Assert.Null(await Lookup(queue, offer.Request));
    }

    [Fact]
    public void Nonpositive_TTL_is_rejected_not_silently_disabled()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(TimeSpan.FromTicks(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(retention: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(retention: TimeSpan.FromTicks(-1)));
        Assert.Empty(store.Inner.Names);
    }

    static async Task Code(string code, Func<Task> operation) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<RelayQueueException>(operation)).Code);

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool FailWrite, RejectWrite;
        public Func<Task>? BeforeWrite;
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => Inner.ReadAsync(name, ct);
        public async Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct)
        {
            if (FailWrite) { throw new IOException("Storage unavailable"); }
            if (RejectWrite) { return null; }
            if (BeforeWrite is { } before) { BeforeWrite = null; await before(); }
            return await Inner.WriteAsync(name, body, etag, ct);
        }
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new NotSupportedException();
    }
}

// A store-and-forward policy long enough that nothing expires within a test, for relays started with messages on (#7847).
static class MessagePolicy
{
    public static void Set(RelayMessageOptions messages)
    {
        messages.MessageTtl = TimeSpan.FromDays(1);
        messages.ReceiptRetention = TimeSpan.FromDays(1);
        messages.RequestBindingLifetime = TimeSpan.FromDays(3);
    }
}
