using AgentBridge.Relay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageBoundsTests
{
    const string Host = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Sender = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    readonly Store store = new();
    readonly FakeTimeProvider clock = new();
    RelayMessageQueue Queue(RelayMessageBounds? bounds = null, TimeSpan? ttl = null) =>
        new(store, NullLogger<RelayMessageQueue>.Instance, clock, messageTtl: ttl, bounds: bounds);
    static RelayMessageQueue.Offer Offer(string sender = Sender) =>
        new(Guid.NewGuid(), sender, "principal", Guid.NewGuid().ToString(), [1, 2]);

    [Theory]
    [InlineData("sender-count")]
    [InlineData("sender-bytes")]
    [InlineData("target-count")]
    [InlineData("target-bytes")]
    public async Task Each_bound_refuses_only_the_new_offer_and_preserves_accepted_custody(string bound)
    {
        var limits = bound switch
        {
            "sender-count" => new RelayMessageBounds(SenderCount: 1),
            "sender-bytes" => new RelayMessageBounds(SenderBytes: 3),
            "target-count" => new RelayMessageBounds(TargetCount: 1),
            _ => new RelayMessageBounds(TargetBytes: 3)
        };
        var first = Offer(); var queue = Queue(limits);
        await queue.AcceptAsync("7", Host, first);
        var next = Offer(bound.StartsWith("sender") ? Sender.ToUpperInvariant() : Host) with { Principal = "other" };
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, next));
        Assert.Equal(first.Request, Assert.Single(await Queue().PendingAsync("7", Host)).Message.Request);
        Assert.Equal("queued", (await queue.AcceptAsync("7", Host, first)).State);
        await Code("request-conflict", () => queue.AcceptAsync("7", Host, first with { Capsule = [3] }));
        Assert.Null(await queue.LookupAsync("7", Host, next.SenderHost, next.Principal, next.Request));
        Assert.Equal(1, store.Inner.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sender_share_reserves_count_or_bytes_for_another_host(bool bytes)
    {
        var queue = Queue(bytes ? new(TargetBytes: 8, SenderSharePercent: 50)
            : new(TargetCount: 4, SenderSharePercent: 50));
        await queue.AcceptAsync("7", Host, Offer());
        await queue.AcceptAsync("7", Host, Offer());
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, Offer() with { Principal = "other" }));
        await queue.AcceptAsync("7", Host, Offer(Host));
        await queue.AcceptAsync("7", Host, Offer(Host));
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, Offer("cccccccccccccccccccccccccccccccc")));
        Assert.Equal(4, (await queue.PendingAsync("7", Host)).Count);
    }

    [Fact]
    public async Task Sender_limits_span_sessions_but_mailboxes_and_accounts_are_independent()
    {
        var queue = Queue(new(SenderCount: 1));
        await queue.AcceptAsync("7", Host, Offer());
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, Offer()));
        await queue.AcceptAsync("7", Sender, Offer());
        await queue.AcceptAsync("8", Host, Offer());
        await queue.AcceptAsync("7", Host, Offer(Host));
        Assert.Equal(4, store.Inner.Writes);
    }

    [Fact]
    public async Task Host_ack_and_TTL_release_quota_without_removing_their_receipts()
    {
        var queue = Queue(new(TargetCount: 1, TargetBytes: 2), TimeSpan.FromMinutes(1));
        var first = Offer(); await queue.AcceptAsync("7", Host, first);
        Assert.Equal(0, await queue.ForwardAsync("7", Host, (_, _) => Task.FromResult(false)));
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, Offer()));
        await queue.AcknowledgeAsync("7", Host, first.Request);
        var second = Offer(); await queue.AcceptAsync("7", Host, second);
        clock.Advance(TimeSpan.FromMinutes(1));
        var third = Offer(); await queue.AcceptAsync("7", Host, third);
        Assert.Equal(third.Request, Assert.Single(await queue.PendingAsync("7", Host)).Message.Request);
        Assert.Equal("delivered-to-host", (await queue.LookupAsync("7", Host, Sender, "principal", first.Request))!.State);
        Assert.Equal("expired", (await queue.LookupAsync("7", Host, Sender, "principal", second.Request))!.Reason);
    }

    [Fact]
    public async Task A_CAS_retry_rechecks_quota_against_the_concurrently_accepted_entry()
    {
        var queue = Queue(new(TargetCount: 1)); var winner = Offer();
        store.BeforeWrite = () => queue.AcceptAsync("7", Host, winner);
        await Code("queue-bound", () => queue.AcceptAsync("7", Host, Offer()));
        Assert.Equal(winner.Request, Assert.Single(await queue.PendingAsync("7", Host)).Message.Request);
        Assert.Equal(1, store.Inner.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Account_ceiling_spans_mailboxes_and_preserves_receipts_and_other_accounts(bool bytes)
    {
        var limits = bytes ? new RelayMessageBounds(AccountBytes: 4) : new RelayMessageBounds(AccountCount: 2);
        var first = Offer(); var second = Offer(Host); var refused = Offer();
        await Queue(limits).AcceptAsync("7", Host, first);
        await Queue(limits).AcceptAsync("7", Sender, second);
        await Code("account-bound", () => Queue(limits).AcceptAsync("7", Sender.ToUpperInvariant(), refused));
        Assert.Equal("queued", (await Queue(limits).AcceptAsync("7", Host, first)).State);
        await Code("request-conflict", () => Queue(limits).AcceptAsync("7", Host, first with { Capsule = [9] }));
        Assert.Equal(first.Request, Assert.Single(await Queue(limits).PendingAsync("7", Host)).Message.Request);
        Assert.Equal(second.Request, Assert.Single(await Queue(limits).PendingAsync("7", Sender)).Message.Request);
        Assert.Null(await Queue(limits).LookupAsync("7", Sender, refused.SenderHost, refused.Principal, refused.Request));
        await Queue(limits).AcceptAsync("8", Host, refused);
        await Queue(limits).AcknowledgeAsync("7", Host, first.Request);
        await Queue(limits).AcceptAsync("7", Sender, refused);
        Assert.Equal("delivered-to-host", (await Queue(limits).LookupAsync("7", Host, Sender, "principal", first.Request))!.State);
        Assert.Null(await Queue(limits).LookupAsync("7", Sender, Sender, "principal", first.Request));
    }

    [Fact]
    public async Task Account_CAS_rechecks_a_different_mailbox_winner_before_accepting()
    {
        var limits = new RelayMessageBounds(AccountCount: 1); var winner = Offer();
        store.BeforeWrite = () => Queue(limits).AcceptAsync("7", Sender, winner);
        await Code("account-bound", () => Queue(limits).AcceptAsync("7", Host, Offer()));
        Assert.Empty(await Queue(limits).PendingAsync("7", Host));
        Assert.Equal(winner.Request, Assert.Single(await Queue(limits).PendingAsync("7", Sender)).Message.Request);
        Assert.Equal(1, store.Inner.Writes);
    }

    [Fact]
    public async Task Shared_account_storage_keeps_request_session_and_lookup_scoped_to_the_target_mailbox()
    {
        var limits = new RelayMessageBounds(AccountCount: 2); var offer = Offer();
        await Queue(limits).AcceptAsync("7", Host, offer);
        await Queue(limits).AcceptAsync("7", Sender, offer);
        await Queue(limits).AcknowledgeAsync("7", Host, offer.Request);
        Assert.Equal("queued", (await Queue().LookupAsync("7", Sender, Sender, "principal", offer.Request))!.State);
        Assert.Equal(offer.Request, Assert.Single(await Queue().PendingAsync("7", Sender)).Message.Request);
        Assert.Empty(await Queue().PendingAsync("7", Host));
        Assert.Null(await Queue().LookupAsync("7", Sender, Host, "principal", offer.Request));
        Assert.Null(await Queue().LookupAsync("7", Sender, Sender, "other", offer.Request));
        Assert.Equal("delivered-to-host", (await Queue().AcceptAsync("7", Host, offer)).State);
    }

    [Fact]
    public async Task Account_TTL_releases_other_mailboxes_only_after_the_expiry_commit()
    {
        var limits = new RelayMessageBounds(AccountCount: 1, AccountBytes: 2); var first = Offer();
        var queue = Queue(limits, TimeSpan.FromMinutes(1));
        await queue.AcceptAsync("7", Host, first);
        clock.Advance(TimeSpan.FromMinutes(1));
        store.RejectWrite = true;
        await Code("unavailable", () => queue.AcceptAsync("7", Sender, Offer()));
        Assert.Equal(first.Request, Assert.Single(await Queue(limits).PendingAsync("7", Host)).Message.Request);
        store.RejectWrite = false;
        var next = Offer(); await queue.AcceptAsync("7", Sender, next);
        Assert.Equal("expired", (await Queue(limits).LookupAsync("7", Host, Sender, "principal", first.Request))!.Reason);
        Assert.Equal(next.Request, Assert.Single(await Queue(limits).PendingAsync("7", Sender)).Message.Request);
    }

    [Fact]
    public async Task Unset_or_empty_bounds_leave_admission_and_receipt_lifetimes_unchanged()
    {
        var first = Offer(); await Queue().AcceptAsync("7", Host, first);
        await Queue().AcknowledgeAsync("7", Host, first.Request);
        clock.Advance(TimeSpan.FromDays(3650));
        var second = Offer(); var third = Offer();
        await Queue(new()).AcceptAsync("7", Host, second);
        await Queue().AcceptAsync("7", Host, third);
        Assert.Equal(2, (await Queue().PendingAsync("7", Host)).Count);
        Assert.Equal("delivered-to-host", (await Queue(new()).AcceptAsync("7", Host, first)).State);
        Assert.Equal(4, store.Inner.Writes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Nonpositive_bounds_are_invalid_not_silently_disabled(int value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(new(SenderCount: value)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(new(SenderBytes: value)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(new(TargetCount: value)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(new(TargetBytes: value)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(new(AccountCount: value)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(new(AccountBytes: value)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void Fairness_requires_a_proper_share_and_a_target_bound(int value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Queue(new(TargetCount: 4, SenderSharePercent: value)));
        Assert.Throws<ArgumentException>(() => Queue(new(SenderSharePercent: 50)));
    }

    static async Task Code(string code, Func<Task> operation) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<RelayQueueException>(operation)).Code);

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public Func<Task>? BeforeWrite;
        public bool RejectWrite;
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => Inner.ReadAsync(name, ct);
        public async Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct)
        {
            if (RejectWrite) { return null; }
            if (BeforeWrite is { } before) { BeforeWrite = null; await before(); }
            return await Inner.WriteAsync(name, body, etag, ct);
        }
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new NotSupportedException();
    }
}
