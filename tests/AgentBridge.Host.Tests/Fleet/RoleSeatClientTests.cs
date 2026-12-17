using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #6866 step 4b: the host's seat client, against a relay serving roleSeatsV1 and against a scripted fake with fake time.
public sealed class RoleSeatClientTests
{
    const string Session = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", Activation = "cccccccc-cccc-4ccc-8ccc-cccccccccccc", Role = "SG Quality Lead";

    static async Task Publish(Device host)
    {
        var now = DateTimeOffset.UtcNow;
        await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(new
        {
            v = 1, machine = host.Id, epoch = "0123456789abcdef", seq = 1, at = now, truncated = false,
            sessions = new[] { new { id = "aaaaaaaaaaaaaaaa", node = "agent_bridge_aaaaaaaaaaaaaaaa", sessionId = Session, name = "quality", state = "idle", since = now } },
        }));
    }

    [Fact]
    public async Task Without_a_relay_offering_seats_every_call_is_unavailable()
    {
        using var client = new RoleSeatClient();
        Assert.Equal("unavailable", (await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        Assert.Equal("unavailable", (await client.ReadAsync(Role)).Error);
    }

    // The host opens the seat (it did not exist) and claims it; claiming again is the same binding; a session the host does not
    // publish cannot take it; an end that arrives during a claim waits for it and ends what it bound; and another host publishing
    // the same session cannot adopt the binding.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_launched_session_claims_renews_and_ends_its_catalog_seat()
    {
        await using var relay = await TestRelay.StartWithSeatsAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "desk", "host");
        await using var other = await relay.ConnectAsync(token, "laptop", "host");
        await Publish(host);
        await Publish(other);
        using var client = new RoleSeatClient();
        client.Attach(host.Relay);

        var claim = await client.ClaimAsync(Role, "builder", Session, Activation);
        Assert.Equal((null, RoleSeatId.For(Role), 1), (claim.Error, claim.RoleId, claim.Epoch));
        Assert.Equal(1, (await client.ClaimAsync(Role, "builder", Session, Activation)).Epoch);
        await client.RenewAllAsync();
        var holder = await client.ReadAsync(Role);
        Assert.Equal((null, Session, 1), (holder.Error, holder.HolderSessionId, holder.Epoch));
        Assert.Equal("not-allowed", (await client.ClaimAsync(Role, "builder", "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb", Activation)).Error);
        Assert.Null(await client.EndAsync(Role, Session));
        var ended = await client.ReadAsync(Role);
        Assert.Equal((null, (string?)null, 2), (ended.Error, ended.HolderSessionId, ended.Epoch));

        var racing = client.ClaimAsync(Role, "builder", Session, Activation);
        Assert.Null(await client.EndAsync(Role, Session));
        Assert.Null((await racing).Error);
        Assert.Null((await client.ReadAsync(Role)).HolderSessionId);

        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        using var foreign = new RoleSeatClient();
        foreign.Attach(other.Relay);
        Assert.Equal("stale", (await foreign.ClaimAsync(Role, "builder", Session, Activation)).Error);
    }

    // Scripted relay replies; a renewal can be held, left unanswered, or answered from a queue or a default.
    sealed class FakeRelay
    {
        public readonly Queue<string?> Renewals = new(), Ends = new();
        public readonly List<string> Sent = [];
        public string? RenewDefault, FirstUnheld, EndReply;
        public Task? HoldRenew, HoldReview;
        public bool RenewUnanswered;
        public int RenewsDone;

        public async Task<JsonElement?> Send(Func<long, object> message, CancellationToken ct)
        {
            var m = JsonSerializer.SerializeToElement(message(1));
            var t = m.GetProperty("t").GetString()!;
            Sent.Add(t);
            if (t.StartsWith("review-", StringComparison.Ordinal) && HoldReview is { } review) { await review; }
            if (t == "seat-renew")
            {
                if (HoldRenew is { } hold) { await hold; }
                else { FirstUnheld ??= m.GetProperty("roleId").GetString(); }
                Interlocked.Increment(ref RenewsDone);
                if (RenewUnanswered) { return null; }
            }
            if (t == "seat-end" && EndReply is { } raw) { return JsonDocument.Parse(raw).RootElement; }
            return JsonSerializer.SerializeToElement<object>(t switch
            {
                "seat-read" => new { error = (string?)null, seat = new { holderEpoch = 0, binding = new { state = "noHolder" } } },
                "seat-claim" => new { error = (string?)null, seat = new { holderEpoch = 1 } },
                "seat-renew" => new { error = Renewals.Count > 0 ? Renewals.Dequeue() : RenewDefault },
                "seat-end" => new { error = Ends.Count > 0 ? Ends.Dequeue() : null },
                _ => new { error = (string?)null },
            });
        }

        public async Task Settle(int renewals)
        {
            for (var i = 0; i < 500 && Volatile.Read(ref RenewsDone) < renewals; i++) { await Task.Delay(10); }
            Assert.True(Volatile.Read(ref RenewsDone) >= renewals);
        }
    }

    static (FakeTimeProvider Time, FakeRelay Relay, RoleSeatClient Client) Fake()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var relay = new FakeRelay();
        return (time, relay, new RoleSeatClient(time, null, relay.Send));
    }

    // S4a-2: the review consumer's coordinator is the session this host holds a seat for, and only while that binding is live.
    [Fact]
    public async Task The_held_session_is_the_live_binding_only()
    {
        var (time, relay, client) = Fake();
        using var _ = client;
        Assert.Null(client.HeldSession(Role));
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        Assert.Equal(Session, client.HeldSession(Role));
        Assert.Null(client.HeldSession("SG Engineering Lead"));
        // Unconfirmed end: the binding is kept (ending) but no longer held.
        relay.Ends.Enqueue("unavailable");
        Assert.Equal("unavailable", await client.EndAsync(Role, Session));
        Assert.Null(client.HeldSession(Role));
        Assert.Null(await client.EndAsync(Role, Session));
        // A renewal stuck in flight keeps the binding, but a whole lease past it is not held.
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        var hold = new TaskCompletionSource();
        relay.HoldRenew = hold.Task;
        time.Advance(RoleSeatClient.RenewEvery);
        await relay.Settle(0);
        Assert.Equal(Session, client.HeldSession(Role));
        time.Advance(RoleSeatClient.Lease + TimeSpan.FromSeconds(1));
        Assert.Null(client.HeldSession(Role));
        hold.SetResult();
    }

    // S4a-2: review requests in flight, however many or slow, never hold up a seat renewal.
    [Fact]
    public async Task Slow_review_requests_never_queue_a_seat_renewal()
    {
        var (_, relay, client) = Fake();
        using var _ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        var hold = new TaskCompletionSource();
        relay.HoldReview = hold.Task;
        var reviews = Enumerable.Range(0, 3).Select(_ => client.ReviewRequestAsync(id => new { t = "review-read", id })).ToList();
        var renew = client.RenewAllAsync();
        Assert.Same(renew, await Task.WhenAny(renew, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal(1, relay.Sent.Count(t => t == "review-read"));          // one review request at a time
        hold.SetResult();
        await Task.WhenAll(reviews);
        Assert.Equal(3, relay.Sent.Count(t => t == "review-read"));
    }

    // Readers (#7046 at 174cca7e): a renewal refused not-allowed (the registry not yet republished after a reconnect) keeps the
    // binding and retries; only a whole lease without a renewal, or a final refusal, gives it up. The client's own 20 s timer
    // also renews as fake time advances.
    [Fact]
    public async Task A_not_allowed_renewal_is_retried_until_a_whole_lease_passes_and_a_final_refusal_drops_at_once()
    {
        var (time, relay, client) = Fake();
        using var _ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        int Renews() => relay.Sent.Count(t => t == "seat-renew");
        relay.RenewDefault = "not-allowed";
        await client.RenewAllAsync();
        time.Advance(TimeSpan.FromSeconds(40));
        await client.RenewAllAsync();
        var kept = Renews();
        await client.RenewAllAsync();
        Assert.Equal(kept + 1, Renews());
        time.Advance(TimeSpan.FromSeconds(21));
        await client.RenewAllAsync();
        var dropped = Renews();
        await client.RenewAllAsync();
        Assert.Equal(dropped, Renews());

        relay.RenewDefault = null;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.Renewals.Enqueue("stale");
        await client.RenewAllAsync();
        var stale = Renews();
        await client.RenewAllAsync();
        Assert.Equal(stale, Renews());
    }

    // An end the relay did not confirm keeps the binding, unrenewed, so a retry re-sends seat-end.
    [Fact]
    public async Task An_end_the_relay_did_not_confirm_is_kept_unrenewed_and_retried()
    {
        var (_, relay, client) = Fake();
        using var __ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.Ends.Enqueue("busy");
        Assert.Equal("busy", await client.EndAsync(Role, Session));
        await client.RenewAllAsync();
        Assert.DoesNotContain("seat-renew", relay.Sent);
        Assert.Null(await client.EndAsync(Role, Session));
        Assert.Equal(2, relay.Sent.Count(t => t == "seat-end"));
        Assert.Equal("stale", await client.EndAsync(Role, Session));
    }

    // A malformed reply confirms nothing: claims, reads and ends answer unavailable rather than throw or succeed.
    [Theory]
    [InlineData("""{"error":null}""")]
    [InlineData("{}")]
    [InlineData("""{"error":42}""")]
    [InlineData("[]")]
    public async Task A_malformed_reply_is_unavailable_rather_than_a_throw_or_a_success(string reply)
    {
        using var client = new RoleSeatClient(null, null, (_, _) => Task.FromResult<JsonElement?>(JsonDocument.Parse(reply).RootElement));
        Assert.Equal("unavailable", (await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        Assert.Equal("unavailable", (await client.ReadAsync(Role)).Error);
        var (_, relay, held) = Fake();
        using var __ = held;
        Assert.Null((await held.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.EndReply = reply == """{"error":null}""" ? null : reply;
        if (relay.EndReply is not null) { Assert.Equal("unavailable", await held.EndAsync(Role, Session)); Assert.NotEqual("stale", await held.EndAsync(Role, Session)); }
    }

    // Self-review (gpt): an end refused after a whole lease from the claim keeps the binding for its retry when a renewal may have
    // reached the relay since: one in flight, one sent but unanswered (even if a later one was refused), or one whose unknown
    // outcome came back late.
    [Theory]
    [InlineData("in-flight")]
    [InlineData("unanswered")]
    [InlineData("unanswered-then-refused")]
    [InlineData("unknown-late")]
    public async Task A_possible_renewal_keeps_the_binding_for_the_end_retry(string renewal)
    {
        var (time, relay, client) = Fake();
        using var _ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        var release = new TaskCompletionSource();
        if (renewal is "in-flight" or "unknown-late") { relay.HoldRenew = release.Task; }
        relay.RenewUnanswered = renewal.StartsWith("unanswered", StringComparison.Ordinal);
        time.Advance(TimeSpan.FromSeconds(renewal == "unknown-late" ? 20 : 40));
        if (renewal == "unknown-late")
        {
            time.Advance(TimeSpan.FromSeconds(15));
            (relay.RenewDefault, relay.HoldRenew) = ("unknown", null);
            release.SetResult();
            await relay.Settle(1);
        }
        if (renewal == "unanswered-then-refused") { await client.RenewAllAsync(); relay.RenewUnanswered = false; }
        if (renewal is "unanswered-then-refused" or "unknown-late") { relay.RenewDefault = "not-allowed"; }
        time.Advance(TimeSpan.FromSeconds(renewal == "unknown-late" ? 45 : 21));
        relay.Ends.Enqueue("busy");
        Assert.Equal("busy", await client.EndAsync(Role, Session));
        if (renewal == "in-flight") { relay.HoldRenew = null; release.SetResult(); await client.RenewAllAsync(); }
        Assert.Null(await client.EndAsync(Role, Session));
        Assert.Equal(2, relay.Sent.Count(t => t == "seat-end"));
    }

    // Self-review (gpt): a renewal queued behind the relay's in-flight limit counts from when it was sent, not when it was queued.
    [Fact]
    public async Task A_queued_renewal_counts_from_when_it_was_sent()
    {
        var (time, relay, client) = Fake();
        using var _ = client;
        relay.RenewUnanswered = true;
        string[] roles = ["Role A", "Role B", "Role C"];
        foreach (var role in roles) { Assert.Null((await client.ClaimAsync(role, "builder", Session, Activation)).Error); }
        var release = new TaskCompletionSource();
        relay.HoldRenew = release.Task;
        time.Advance(TimeSpan.FromSeconds(20));
        time.Advance(TimeSpan.FromSeconds(29));
        relay.HoldRenew = null;
        release.SetResult();
        await relay.Settle(3);
        (relay.RenewUnanswered, relay.RenewDefault) = (false, "not-allowed");
        time.Advance(TimeSpan.FromSeconds(31));
        var queued = roles.Single(r => RoleSeatId.For(r) == relay.FirstUnheld);
        relay.Ends.Enqueue("busy");
        Assert.Equal("busy", await client.EndAsync(queued, Session));
        Assert.Null(await client.EndAsync(queued, Session));
    }
}
