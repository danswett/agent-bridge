using System.Text.Json;
using AgentBridge.Relay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageHandlersTests
{
    const string Host = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Sender = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    static RelayMessageQueue Queue(IRosterStore store, FakeTimeProvider? clock = null, TimeSpan? ttl = null) =>
        new(store, NullLogger<RelayMessageQueue>.Instance, clock, messageTtl: ttl);
    static RelayMessageHandlers Handler(IRosterStore store, Peer peer, FakeTimeProvider? clock = null, TimeSpan? ttl = null) =>
        new(Queue(store, clock, ttl), peer, NullLogger<RelayMessageHandlers>.Instance, clock);
    static Task Put(RelayMessageHandlers handler, Guid request, string session = "a", string host = Host) =>
        handler.HandleAsync(JsonSerializer.SerializeToElement(new { t = "message-put", request, host,
            session, principal = "principal", capsule = "AQID", account = "8", senderHost = Host }));
    static Task Subscribe(RelayMessageHandlers handler) =>
        handler.HandleAsync(JsonSerializer.SerializeToElement(new { t = "message-subscribe" }));
    static Task Ack(RelayMessageHandlers handler, Guid request, string session = "a") =>
        handler.HandleAsync(JsonSerializer.SerializeToElement(new { t = "message-ack", request, host = Host, session }));
    static string? State(Peer peer) => peer.Replies.Last().GetProperty("state").GetString();
    static string? Error(Peer peer) => peer.Replies.Last().GetProperty("error").GetString();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expired_retry_or_ack_reports_the_receipt_reason(bool acknowledge)
    {
        var store = new Store(); var clock = new FakeTimeProvider(); var ttl = TimeSpan.FromMinutes(10);
        var sender = new Peer(Sender); var handler = Handler(store, sender, clock, ttl);
        var request = Guid.NewGuid(); await Put(handler, request);
        Assert.False(Assert.Single(sender.Replies).TryGetProperty("reason", out _));
        clock.Advance(ttl);
        var peer = acknowledge ? new Peer(Host) : sender;
        if (acknowledge) { await Ack(Handler(store, peer, clock, ttl), request); }
        else { await Put(handler, request); }
        Assert.Equal("failed", State(peer)); Assert.Null(Error(peer));
        Assert.Equal("expired", peer.Replies.Last().GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_head_expiring_during_an_earlier_send_or_approval_is_not_offered(bool duringApproval)
    {
        var store = new Store(); var clock = new FakeTimeProvider(); var ttl = TimeSpan.FromSeconds(2);
        var sender = Handler(store, new Peer(Sender), clock, ttl); var first = Guid.NewGuid();
        await Put(sender, first); await Put(sender, Guid.NewGuid(), "b");
        var host = new Peer(Host); var approvals = 0;
        async Task Expire() { await Task.Yield(); clock.Advance(ttl); }
        if (duringApproval) { host.OnApproval = () => ++approvals == 4 ? Expire() : Task.CompletedTask; }
        else { host.OnSend = Expire; }
        await Subscribe(Handler(store, host, clock, ttl));
        Assert.Equal(first, Assert.Single(host.Deliveries).GetProperty("request").GetGuid());
        Assert.Empty(await Queue(store, clock, ttl).PendingAsync("7", Host));
    }

    [Fact]
    public async Task Results_identify_normalized_mailboxes_when_one_request_has_different_outcomes()
    {
        var store = new Store(); var peer = new Peer(Sender); var handler = Handler(store, peer);
        var request = Guid.NewGuid();
        await Put(handler, request, host: Host.ToUpperInvariant());
        await Put(handler, request, host: Sender.ToUpperInvariant());
        await Queue(store).AcknowledgeAsync("7", Host, request);
        await Put(handler, request, host: Host.ToUpperInvariant());
        await Put(handler, request, "changed", Sender.ToUpperInvariant());
        store.FailRead = true; await Put(handler, request, host: Host.ToUpperInvariant());
        Assert.All(peer.Replies, reply => Assert.Equal(request, reply.GetProperty("request").GetGuid()));
        Assert.Equal(new (string?, string?, string?)[]
        {
            (Host, "queued", null), (Sender, "queued", null), (Host, "delivered-to-host", null),
            (Sender, null, "request-conflict"), (Host, null, "unavailable")
        }, peer.Replies.Select(reply => (reply.GetProperty("host").GetString(),
            reply.GetProperty("state").GetString(), reply.GetProperty("error").GetString())));
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "!", true, Host, "bad-request")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "AQID", false, Host, "not-approved")]
    [InlineData("not-a-host", "AQID", true, null, "bad-request")]
    [InlineData(null, "AQID", true, null, "bad-request")]
    public async Task Failed_results_only_echo_validated_normalized_target_hosts(
        string? host, string capsule, bool approved, string? expectedHost, string error)
    {
        var store = new Store(); var peer = new Peer(Sender) { Approved = approved }; var request = Guid.NewGuid();
        await Handler(store, peer).HandleAsync(JsonSerializer.SerializeToElement(new
            { t = "message-put", request, host, session = "a", principal = "principal", capsule }));
        var reply = Assert.Single(peer.Replies);
        Assert.Equal(expectedHost, reply.GetProperty("host").GetString());
        Assert.Equal(request, reply.GetProperty("request").GetGuid());
        Assert.Equal(error, Error(peer)); Assert.Null(State(peer)); Assert.Empty(store.Inner.Names);
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", Host, "delivered-to-host", null)]
    [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", Sender, null, "not-target")]
    public async Task Ack_results_identify_the_normalized_target_on_success_and_refusal(
        string host, string expectedHost, string? state, string? error)
    {
        var store = new Store(); var request = Guid.NewGuid();
        await Put(Handler(store, new Peer(Sender)), request);
        var peer = new Peer(Host);
        await Handler(store, peer).HandleAsync(JsonSerializer.SerializeToElement(new
            { t = "message-ack", request, host, session = "a" }));
        Assert.Equal(expectedHost, Assert.Single(peer.Replies).GetProperty("host").GetString());
        Assert.Equal(request, peer.Replies[0].GetProperty("request").GetGuid());
        Assert.Equal(state, State(peer)); Assert.Equal(error, Error(peer));
    }

    [Fact]
    public async Task Accept_is_committed_before_result_and_reopened_subscription_recovers_authenticated_binding()
    {
        var store = new Store(); var sender = new Peer(Sender); var request = Guid.NewGuid();
        sender.OnSend = async () => Assert.Single(await Queue(store).PendingAsync("7", Host));
        await Put(Handler(store, sender), request);
        Assert.Equal("queued", State(sender));
        Assert.NotNull(await Queue(store).LookupAsync("7", Host, Sender, "principal", request));
        Assert.Null(await Queue(store).LookupAsync("8", Host, Host, "principal", request));
        var host = new Peer(Host); await Subscribe(Handler(store, host));
        Assert.Equal(request, Assert.Single(host.Deliveries).GetProperty("request").GetGuid());
        Assert.Equal("AQID", host.Deliveries[0].GetProperty("capsule").GetString());
    }

    [Fact]
    public async Task Failed_commit_never_accepts_and_identical_retry_keeps_one_receipt()
    {
        var store = new Store { Fail = true }; var peer = new Peer(Sender); var handler = Handler(store, peer);
        var request = Guid.NewGuid(); await Put(handler, request);
        Assert.Equal("unavailable", Error(peer)); Assert.Null(State(peer));
        store.Fail = false; await Put(handler, request); await Put(handler, request);
        Assert.Equal("queued", State(peer)); Assert.Equal(1, store.Inner.Writes);
        await Put(handler, request, "changed");
        Assert.Equal("request-conflict", Error(peer));
    }

    [Fact]
    public async Task Racing_puts_keep_both_accepts_and_exhausted_CAS_never_accepts()
    {
        var store = new Store { Race = true }; var a = new Peer(Sender); var b = new Peer(Sender);
        await Task.WhenAll(Put(Handler(store, a), Guid.NewGuid(), "a"), Put(Handler(store, b), Guid.NewGuid(), "b"));
        Assert.Equal("queued", State(a)); Assert.Equal("queued", State(b));
        Assert.Equal(2, (await Queue(store).PendingAsync("7", Host)).Count);
        store.Conflict = true; await Put(Handler(store, a), Guid.NewGuid());
        Assert.Equal("unavailable", Error(a)); Assert.Null(State(a));
    }

    [Fact]
    public async Task Lost_ack_reoffers_with_bounded_backoff_and_FIFO_does_not_block_another_session()
    {
        var store = new Store(); var sender = Handler(store, new Peer(Sender)); var clock = new FakeTimeProvider();
        var first = Guid.NewGuid(); var second = Guid.NewGuid(); var other = Guid.NewGuid();
        await Put(sender, first); await Put(sender, second); await Put(sender, other, "b");
        var host = new Peer(Host); var handler = Handler(store, host, clock); await Subscribe(handler);
        Assert.Equal(new[] { first, other }, host.Deliveries.Select(d => d.GetProperty("request").GetGuid()));
        clock.Advance(TimeSpan.FromSeconds(2)); await handler.ReconcileAsync();
        Assert.Equal(4, host.Deliveries.Count);
        clock.Advance(TimeSpan.FromSeconds(2)); await handler.ReconcileAsync();
        Assert.Equal(4, host.Deliveries.Count);
        await Ack(handler, other, "b"); await Ack(handler, first);
        await handler.ReconcileAsync();
        Assert.Equal(second, host.Deliveries.Last().GetProperty("request").GetGuid());
        for (var i = 0; i < 6; i++) { clock.Advance(TimeSpan.FromSeconds(30)); await handler.ReconcileAsync(); }
        Assert.Equal(7, host.Deliveries.Count(d => d.GetProperty("request").GetGuid() == second));
        var reconnect = new Peer(Host); await Subscribe(Handler(store, reconnect, clock));
        Assert.Equal(second, Assert.Single(reconnect.Deliveries).GetProperty("request").GetGuid());
    }

    [Fact]
    public async Task Connected_replica_B_periodically_discovers_replica_A_accept_without_notification_or_reconnect()
    {
        var store = new Store(); var clock = new FakeTimeProvider(); var host = new Peer(Host);
        using var lifetime = new CancellationTokenSource();
        var b = Handler(store, host, clock); await Subscribe(b);
        var worker = b.RunAsync(lifetime.Token);
        try
        {
            Assert.False(worker.IsCompleted);
            var request = Guid.NewGuid(); await Put(Handler(store, new Peer(Sender)), request);
            Assert.Empty(host.Deliveries);
            clock.Advance(TimeSpan.FromSeconds(2));
            await host.Offered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(request, Assert.Single(host.Deliveries).GetProperty("request").GetGuid());
        }
        finally { lifetime.Cancel(); await worker; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transient_approval_failure_skips_the_tick_and_periodic_reconciliation_recovers(bool timeout)
    {
        var store = new Store(); var clock = new FakeTimeProvider(); var host = new Peer(Host);
        var handler = Handler(store, host, clock); await Subscribe(handler);
        var request = Guid.NewGuid(); await Put(Handler(store, new Peer(Sender)), request);
        var reads = store.Reads; var checks = 0;
        Exception failure = timeout ? new TimeoutException() : new IOException();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnApproval = () =>
        {
            if (++checks == 1) { attempted.SetResult(); throw failure; }
            if (checks == 2) { Assert.Equal(reads, store.Reads); Assert.Empty(host.Deliveries); }
            return Task.CompletedTask;
        };
        var worker = handler.RunAsync();
        try
        {
            clock.Advance(TimeSpan.FromSeconds(2)); await attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(2)); await host.Offered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(request, Assert.Single(host.Deliveries).GetProperty("request").GetGuid());
            Assert.False(worker.IsCompleted);
        }
        finally { host.Lifetime.Cancel(); await worker; }
        Assert.True(worker.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_approval_is_bounded_and_later_reconciliation_recovers(bool beforeOffer)
    {
        var store = new Store(); var clock = new FakeTimeProvider(); var host = new Peer(Host);
        var handler = Handler(store, host, clock); await Subscribe(handler);
        var request = Guid.NewGuid(); await Put(Handler(store, new Peer(Sender)), request);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0; var reads = store.Reads;
        host.OnApproval = () =>
        {
            if (++checks != (beforeOffer ? 2 : 1)) { return Task.CompletedTask; }
            attempted.SetResult(); return pending.Task;
        };
        var tick = handler.ReconcileAsync();
        try
        {
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(tick.IsCompleted); Assert.Empty(host.Deliveries);
            clock.Advance(TimeSpan.FromSeconds(5));
            await tick.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(host.ApprovalToken.IsCancellationRequested);
            Assert.Empty(host.Deliveries);
            if (!beforeOffer) { Assert.Equal(reads, store.Reads); }
            host.OnApproval = null;
            await handler.ReconcileAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(request, Assert.Single(host.Deliveries).GetProperty("request").GetGuid());
        }
        finally { pending.TrySetResult(true); await tick.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Cancellation_ends_pending_approval_without_delivery_or_a_later_revival(
        bool beforeOffer, bool disconnect)
    {
        var store = new Store(); var clock = new FakeTimeProvider(); var host = new Peer(Host);
        var handler = Handler(store, host, clock); await Subscribe(handler);
        await Put(Handler(store, new Peer(Sender)), Guid.NewGuid());
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        host.OnApproval = () =>
        {
            if (++checks != (beforeOffer ? 2 : 1)) { return Task.CompletedTask; }
            attempted.SetResult(); return pending.Task;
        };
        using var lifetime = new CancellationTokenSource();
        var worker = handler.RunAsync(lifetime.Token);
        using var releaseDisconnect = new ManualResetEventSlim();
        // Pause between the inner reconciliation link and the outer worker link.
        using var pauseDisconnect = host.Disconnected.Register(() => releaseDisconnect.Wait(TimeSpan.FromSeconds(5)));
        Task? cancellation = null;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (disconnect) { cancellation = Task.Run(() => host.Lifetime.Cancel()); } else { lifetime.Cancel(); }
            await worker.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(worker.IsCompletedSuccessfully); Assert.Empty(host.Deliveries);
            pending.SetResult();
            await worker;
            Assert.Empty(host.Deliveries);
        }
        finally
        {
            releaseDisconnect.Set();
            if (cancellation is not null) { await cancellation; }
            lifetime.Cancel(); pending.TrySetResult();
            await worker.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Cancellation_during_a_synchronous_offer_approval_never_hands_off_the_capsule()
    {
        var store = new Store(); var host = new Peer(Host); var handler = Handler(store, host);
        await Subscribe(handler); await Put(Handler(store, new Peer(Sender)), Guid.NewGuid());
        using var lifetime = new CancellationTokenSource();
        var checks = 0;
        host.OnApproval = () =>
        {
            if (++checks == 2) { lifetime.Cancel(); }
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.ReconcileAsync(lifetime.Token));
        Assert.Empty(host.Deliveries);
    }

    [Fact]
    public async Task Unexpected_approval_failure_still_faults_the_periodic_worker()
    {
        var clock = new FakeTimeProvider(); var host = new Peer(Host); var handler = Handler(new Store(), host, clock);
        await Subscribe(handler); host.OnApproval = () => throw new InvalidOperationException();
        var worker = handler.RunAsync(); clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Only_approved_target_socket_can_ack_exact_session_and_failed_ack_commit_keeps_ciphertext()
    {
        var store = new Store(); var request = Guid.NewGuid();
        await Put(Handler(store, new Peer(Sender)), request);
        foreach (var peer in new[] { new Peer(Sender), new Peer(Host) { Kind = "app" }, new Peer(Host) { Approved = false } })
        { await Ack(Handler(store, peer), request); Assert.NotNull(Error(peer)); }
        var host = new Peer(Host); var handler = Handler(store, host);
        await Ack(handler, request, "wrong"); Assert.Equal("request-conflict", Error(host));
        store.Fail = true; await Ack(handler, request); Assert.Equal("unavailable", Error(host));
        Assert.Equal("AQID", Convert.ToBase64String(Assert.Single(await Queue(store).PendingAsync("7", Host)).Message.Capsule));
        store.Fail = false; await Ack(handler, request); await Ack(handler, request);
        Assert.Equal("delivered-to-host", State(host)); Assert.Empty(await Queue(store).PendingAsync("7", Host));
        await Put(Handler(store, new Peer(Sender)), request);
        Assert.Equal(2, store.Inner.Writes);
    }

    [Fact]
    public async Task Approval_is_rechecked_before_forwarding_and_disconnect_stops_periodic_reconciliation()
    {
        var store = new Store(); var host = new Peer(Host); var handler = Handler(store, host, new FakeTimeProvider());
        await Subscribe(handler); Assert.Empty(host.Deliveries);
        await Put(Handler(store, new Peer(Sender)), Guid.NewGuid());
        host.Approved = false; await handler.ReconcileAsync(); Assert.Empty(host.Deliveries);
        await Subscribe(handler); Assert.Equal("not-approved", Error(host));
        var worker = handler.RunAsync(); Assert.False(worker.IsCompleted);
        host.Lifetime.Cancel(); await worker;
        host.Approved = true; await handler.ReconcileAsync(); Assert.Empty(host.Deliveries);
    }

    [Fact]
    public async Task With_a_resolver_put_queues_only_the_resolved_target_and_unresolved_targets_queue_nothing()
    {
        var store = new Store(); var peer = new Peer(Sender);
        var roster = new RelayMessageTargetResolverTests.FakeRoster(new("7", Host, "a"), new("7", Host, "b"),
            new("7", Sender, "b"), new("8", Sender, "c"));
        var handler = new RelayMessageHandlers(Queue(store), peer, NullLogger<RelayMessageHandlers>.Instance,
            targets: RelayMessageTargetResolverTests.Resolver(roster));
        Task Send(object? host, string session, object? account = null) => handler.HandleAsync(
            JsonSerializer.SerializeToElement(new { t = "message-put", request = Guid.NewGuid(), host, session,
                principal = "principal", capsule = "AQID", account }));
        await Send(Sender, "a"); await Send(null, "b"); await Send(null, "c"); await Send(Host, "a", "8");
        await Send(123, "a"); await Send(null, "a", 8);
        roster.Fail = true; await Send(Host, "a"); store.FailRead = true; await Send("not-a-host", "a"); await Send(Host, "a\n");
        store.FailRead = false;
        Assert.Equal(new (string?, string?)[]
        {
            (Sender, "target-unknown"), (null, "target-ambiguous"), (null, "target-other-account"),
            (Host, "target-other-account"), (null, "bad-request"), (null, "bad-request"), (Host, "unavailable"), (null, "bad-request"), (Host, "bad-request")
        }, peer.Replies.Select(reply => (reply.GetProperty("host").GetString(), reply.GetProperty("error").GetString())));
        Assert.Empty(store.Inner.Names);
        roster.Fail = false; await Send(null, "a");
        Assert.Equal((Host, "queued"), (peer.Replies.Last().GetProperty("host").GetString(), State(peer)));
        Assert.Equal("a", Assert.Single(await Queue(store).PendingAsync("7", Host)).Message.Session);
    }

    [Fact]
    public async Task A_hostless_put_retried_after_its_session_moves_or_ends_returns_the_original_host_and_receipt()
    {
        const string Moved = "cccccccccccccccccccccccccccccccc";
        var store = new Store(); var peer = new Peer(Sender); var request = Guid.NewGuid();
        var roster = new RelayMessageTargetResolverTests.FakeRoster(new RelayMessageTargetEntry("7", Host, "a"));
        Task Send(string capsule = "AQID", Guid? id = null) => new RelayMessageHandlers(Queue(store), peer, NullLogger<RelayMessageHandlers>.Instance,
            targets: RelayMessageTargetResolverTests.Resolver(roster)).HandleAsync(JsonSerializer.SerializeToElement(
            new { t = "message-put", request = id ?? request, session = "a", principal = "principal", capsule }));
        await Send();
        roster.Entries = [new("7", Moved, "a")]; await Send();
        roster.Entries = []; await Send();
        Assert.All(peer.Replies, reply => Assert.Equal((Host, "queued", null),
            (reply.GetProperty("host").GetString(), reply.GetProperty("state").GetString(), reply.GetProperty("error").GetString())));
        await Send("CQ=="); await Send("");
        Assert.Equal(["request-conflict", "bad-request"], peer.Replies.Skip(3).Select(r => r.GetProperty("error").GetString()));
        Assert.Single(await Queue(store).PendingAsync("7", Host));
        Assert.Empty(await Queue(store).PendingAsync("7", Moved));
        roster.Entries = [new("8", Moved, "a")]; await Send();
        Assert.Equal((Host, "queued", null), (peer.Replies.Last().GetProperty("host").GetString(), State(peer), Error(peer)));
        await store.Inner.WriteAsync("messages/v1/" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("7\n" + Moved))), [1], null, default);
        roster.Entries = [new("7", Moved, "a")]; await Send(id: Guid.NewGuid());
        Assert.Equal((Moved, "migration-required"),
            (peer.Replies.Last().GetProperty("host").GetString(), Error(peer)));
    }

    [Fact]
    public async Task A_named_put_retried_after_its_session_leaves_the_roster_returns_its_existing_receipt()
    {
        var store = new Store(); var peer = new Peer(Sender); var request = Guid.NewGuid();
        var roster = new RelayMessageTargetResolverTests.FakeRoster(new RelayMessageTargetEntry("7", Host, "a"));
        Task Send(string capsule = "AQID", string session = "a") => new RelayMessageHandlers(Queue(store), peer, NullLogger<RelayMessageHandlers>.Instance,
            targets: RelayMessageTargetResolverTests.Resolver(roster)).HandleAsync(JsonSerializer.SerializeToElement(
            new { t = "message-put", request, host = Host, session, principal = "principal", capsule }));
        await Send(); await Queue(store).AcknowledgeAsync("7", Host, request);
        roster.Entries = []; await Send(); roster.Entries = [new("8", Host, "a")]; await Send();
        roster.Fail = true; await Send(); await Send("CQ=="); roster.Fail = false; roster.Entries = []; await Send(session: "b");
        Assert.Equal(new (string?, string?)[] { ("queued", null), ("delivered-to-host", null), ("delivered-to-host", null),
            ("delivered-to-host", null), (null, "request-conflict"), (null, "request-conflict") },
            peer.Replies.Select(r => (r.GetProperty("state").GetString(), r.GetProperty("error").GetString())));
    }

    sealed class Peer(string device) : IRelayMessagePeer
    {
        public string Account => "7";
        public string Device => device;
        public string Kind { get; init; } = "host";
        public bool Approved = true;
        public readonly CancellationTokenSource Lifetime = new();
        public CancellationToken Disconnected => Lifetime.Token;
        public CancellationToken ApprovalToken;
        public readonly List<JsonElement> Replies = [], Deliveries = [];
        public readonly TaskCompletionSource Offered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<Task>? OnSend, OnApproval;
        public async Task<bool> ApprovedAsync(CancellationToken ct)
        { ApprovalToken = ct; if (OnApproval is not null) { await OnApproval(); } return Approved; }
        public async Task SendAsync(object control, CancellationToken ct)
        {
            if (OnSend is not null) { await OnSend(); }
            var json = JsonSerializer.SerializeToElement(control);
            if (json.GetProperty("t").GetString() == "message-deliver") { Deliveries.Add(json); Offered.TrySetResult(); }
            else { Replies.Add(json); }
        }
    }

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool Fail, FailRead, Conflict, Race;
        public int Reads;
        int reads;
        readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        {
            Reads++;
            if (FailRead) { throw new IOException(); }
            var snapshot = await Inner.ReadAsync(name, ct);
            if (Race && Interlocked.Increment(ref reads) <= 2)
            { if (reads == 2) { release.TrySetResult(); } await release.Task.WaitAsync(ct); }
            return snapshot;
        }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) =>
            Fail ? throw new IOException() : Conflict ? Task.FromResult<string?>(null) : Inner.WriteAsync(name, body, etag, ct);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new NotSupportedException();
    }
}
