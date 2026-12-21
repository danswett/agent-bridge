using AgentBridge.Inbox.Update;
using Xunit;

// f-u4 (§6): one relay connection per logical host, handed from supervisor to successor under an exclusive lease.
public sealed class TransportOwnerTests
{
    readonly Leases leases = new();
    readonly Generations generations = new();

    sealed class Leases : ITransportLeases
    {
        public TransportLease? Current { get; private set; }
        public bool Commit(TransportLease? expected, TransportLease next) { if (Current != expected) { return false; } Current = next; return true; }
    }

    sealed class Generations : IUpdateGenerations
    {
        public UpdateGeneration? Current { get; private set; }
        public bool Commit(UpdateGeneration? expected, UpdateGeneration next) { if (Current != expected) { return false; } Current = next; return true; }
    }

    // Unless a test sets it, the relay has acknowledged whatever epoch the lease is at.
    sealed class Acks(Leases leases) : IRelayEpochAcks
    {
        public long? Set;
        public long Acknowledged => Set ?? leases.Current?.Epoch ?? 0;
    }

    readonly Acks acks;
    public TransportOwnerTests() => acks = new(leases);

    TransportOwner Owner() => new(leases, generations, acks);

    // docs/design/inbox-supervisor-delegation.md §4: the handoff completes only when the relay has acknowledged the new epoch.
    [Fact]
    public void A_successor_may_not_connect_until_the_relay_acknowledges_its_epoch_and_a_passed_epoch_never_connects()
    {
        var first = Owner().Claim("sup-1")!;
        acks.Set = 0;
        Assert.False(Owner().MayConnect("sup-1", first.Epoch)); // no epoch notice reached the relay yet
        acks.Set = 1;
        Assert.True(Owner().Offer("sup-1", first.Epoch, "sup-2"));
        var next = Owner().Accept("sup-2", first.Epoch)!;
        Assert.Equal((false, false), (Owner().MayConnect("sup-2", next.Epoch), Owner().MayConnect("sup-1", first.Epoch)));
        acks.Set = next.Epoch;
        Assert.True(Owner().MayConnect("sup-2", next.Epoch));
        acks.Set = next.Epoch + 1; // the host revoked it by raising the epoch with no successor
        Assert.False(Owner().MayConnect("sup-2", next.Epoch));
    }

    [Fact]
    public void A_handoff_never_lets_two_supervisors_connect_and_fences_the_old_one_for_good()
    {
        var first = Owner().Claim("sup-1")!;
        Assert.Null(Owner().Claim("sup-2")); // owned: only Accept moves it
        Assert.True(Owner().MayConnect("sup-1", first.Epoch));
        Assert.True(Owner().Offer("sup-1", first.Epoch, "sup-2"));
        Assert.Equal((false, false), (Owner().MayConnect("sup-1", first.Epoch), Owner().MayConnect("sup-2", first.Epoch))); // the gap: nobody
        Assert.Null(Owner().Accept("sup-3", first.Epoch)); // not the named successor
        var next = Owner().Accept("sup-2", first.Epoch)!;
        Assert.Equal(("sup-2", 2L), (next.Owner, next.Epoch));
        Assert.Equal((true, false, false), (Owner().MayConnect("sup-2", 2), Owner().MayConnect("sup-1", 1), Owner().MayConnect("sup-1", 2)));
        Assert.Null(Owner().Accept("sup-2", first.Epoch)); // a replayed accept changes nothing
        Assert.False(Owner().Withdraw("sup-1", first.Epoch)); // nor can the old owner take it back
    }

    [Fact]
    public void A_handoff_that_cannot_complete_is_withdrawn_and_the_holder_keeps_the_lease()
    {
        var lease = Owner().Claim("sup-1")!;
        Assert.True(Owner().Offer("sup-1", lease.Epoch, "sup-2"));
        Assert.False(Owner().Withdraw("sup-2", lease.Epoch)); // only the holder
        Assert.True(Owner().Withdraw("sup-1", lease.Epoch));
        Assert.Equal((true, (TransportLease?)null), (Owner().MayConnect("sup-1", lease.Epoch), Owner().Accept("sup-2", lease.Epoch)));
        Assert.False(Owner().Offer("sup-1", lease.Epoch + 1, "sup-2")); // a stale or future epoch offers nothing
        Assert.False(Owner().Offer("sup-1", lease.Epoch, "sup-1"));
        Assert.False(Owner().Offer("sup-1", lease.Epoch, " "));
    }

    // §6: the supervisor is upgraded only with the host Running and no update generation open; the host update never waits on it.
    [Theory]
    [InlineData(UpdatePhase.Quiescing, false)]
    [InlineData(UpdatePhase.Stopped, false)]
    [InlineData(UpdatePhase.Starting, false)]
    [InlineData(UpdatePhase.Closed, true)]
    public void A_handoff_is_offered_only_with_no_update_generation_open(UpdatePhase phase, bool offered)
    {
        var lease = Owner().Claim("sup-1")!;
        var now = DateTimeOffset.UnixEpoch;
        Assert.True(generations.Commit(null, new UpdateGeneration("acct", "dev-1", 1, now, now.AddMinutes(2), phase)));
        Assert.Equal(offered, Owner().Offer("sup-1", lease.Epoch, "sup-2"));
        Assert.Equal(!offered, Owner().MayConnect("sup-1", lease.Epoch));
    }

    // An update opening after the offer cancels the handoff at accept: the holder keeps the lease; an unknown phase counts as in flight.
    [Theory]
    [InlineData(UpdatePhase.Stopped)]
    [InlineData((UpdatePhase)99)]
    public void An_update_in_flight_at_accept_cancels_the_handoff_and_the_holder_keeps_the_lease(UpdatePhase phase)
    {
        var lease = Owner().Claim("sup-1")!;
        Assert.True(Owner().Offer("sup-1", lease.Epoch, "sup-2"));
        var now = DateTimeOffset.UnixEpoch;
        Assert.True(generations.Commit(null, new UpdateGeneration("acct", "dev-1", 1, now, now.AddMinutes(2), phase)));
        Assert.Null(Owner().Accept("sup-2", lease.Epoch));
        Assert.Equal((true, false), (Owner().MayConnect("sup-1", lease.Epoch), Owner().MayConnect("sup-2", lease.Epoch + 1)));
        Assert.False(Owner().Offer("sup-1", lease.Epoch, "sup-2"));
    }

    // The epoch alone fences a returning owner id: after A -> B -> A, the stale A at epoch 1 can neither connect, nor accept or withdraw
    // an offer, while A at epoch 3 holds; while offered, a stale epoch neither accepts nor withdraws.
    [Fact]
    public void The_epoch_alone_fences_a_returning_owner_id_and_a_stale_epoch_while_offered()
    {
        var a1 = Owner().Claim("sup-a")!;
        Assert.True(Owner().Offer("sup-a", a1.Epoch, "sup-b"));
        var b2 = Owner().Accept("sup-b", a1.Epoch)!;
        Assert.True(Owner().Offer("sup-b", b2.Epoch, "sup-a"));
        Assert.Null(Owner().Accept("sup-a", a1.Epoch)); // offered to sup-a, but at epoch 2, not 1
        var a3 = Owner().Accept("sup-a", b2.Epoch)!;
        Assert.Equal(("sup-a", 3L), (a3.Owner, a3.Epoch));
        Assert.Equal((false, true), (Owner().MayConnect("sup-a", a1.Epoch), Owner().MayConnect("sup-a", a3.Epoch)));
        Assert.False(Owner().Offer("sup-a", a1.Epoch, "sup-b"));
        Assert.True(Owner().Offer("sup-a", a3.Epoch, "sup-b"));
        Assert.Null(Owner().Accept("sup-b", a1.Epoch));
        Assert.False(Owner().Withdraw("sup-a", a1.Epoch));
        Assert.True(Owner().Withdraw("sup-a", a3.Epoch));
        Assert.Equal(a3, leases.Current);
    }

    // A handoff withdrawn while an update is open restores the holder, so the lease is served through the update.
    [Fact]
    public void A_handoff_withdrawn_during_an_update_lets_the_holder_reconnect()
    {
        var lease = Owner().Claim("sup-1")!;
        Assert.True(Owner().Offer("sup-1", lease.Epoch, "sup-2"));
        var now = DateTimeOffset.UnixEpoch;
        Assert.True(generations.Commit(null, new UpdateGeneration("acct", "dev-1", 1, now, now.AddMinutes(2), UpdatePhase.Stopped)));
        Assert.True(Owner().Withdraw("sup-1", lease.Epoch));
        Assert.True(Owner().MayConnect("sup-1", lease.Epoch));
    }
}
