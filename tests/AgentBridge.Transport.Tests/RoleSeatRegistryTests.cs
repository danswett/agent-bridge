using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

// #5764 (Eng ruling A): the Phase 1 role seat registry. One active holder per seat, a holder-epoch CAS, expiry; no succession.
public sealed class RoleSeatRegistryTests
{
    const string Account = "account-a", Seat = "11111111-1111-4111-8111-111111111111", Other = "22222222-2222-4222-8222-222222222222";
    const string A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", B = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    const string ActA = "cccccccc-cccc-4ccc-8ccc-cccccccccccc", ActB = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 12, 17, 0, 0, TimeSpan.Zero));
    readonly RoleSeatRegistry seats;

    public RoleSeatRegistryTests()
    {
        seats = new(clock);
        Assert.Null(seats.Open(Account, Seat, "builder"));
    }

    [Fact]
    public void Two_claimants_of_one_epoch_cannot_both_win()
    {
        var outcomes = new string?[64];
        Parallel.For(0, outcomes.Length, i => outcomes[i] = seats.Claim(Account, Seat, 0, i % 2 == 0 ? A : B, i % 2 == 0 ? ActA : ActB));
        // Exactly one claim binds; every other one is refused, held by the winner or stale on the advanced epoch.
        Assert.Single(outcomes, o => o is null);
        Assert.All(outcomes.Where(o => o is not null), o => Assert.Contains(o, new[] { "held", "stale" }));
        Assert.Equal(1, seats.Read(Account, Seat)!.HolderEpoch);
        Assert.NotNull(seats.ActiveHolder(Account, Seat));
    }

    [Fact]
    public void A_stale_epoch_is_refused_even_after_the_holder_expires()
    {
        Assert.Null(seats.Claim(Account, Seat, 0, A, ActA));
        Assert.Equal("held", seats.Claim(Account, Seat, 1, B, ActB));
        clock.Advance(RoleSeatRegistry.Lease);
        Assert.Null(seats.ActiveHolder(Account, Seat));
        // The expired holder's epoch is still the seat's: a claim that read an older one is stale; one that read it wins.
        Assert.Equal("stale", seats.Claim(Account, Seat, 0, B, ActB));
        Assert.Null(seats.Claim(Account, Seat, 1, B, ActB));
        Assert.Equal((2, B), (seats.Read(Account, Seat)!.HolderEpoch, seats.Read(Account, Seat)!.Holder!.HolderSessionId));
        // The old holder can neither renew nor release its fenced binding.
        Assert.Equal("stale", seats.Renew(Account, Seat, 1, A, ActA));
        Assert.Equal("stale", seats.Release(Account, Seat, 1, A, ActA));
    }

    [Fact]
    public void Only_the_holder_renews_and_releasing_fences_its_epoch()
    {
        Assert.Null(seats.Claim(Account, Seat, 0, A, ActA));
        clock.Advance(TimeSpan.FromSeconds(50));
        Assert.Equal("stale", seats.Renew(Account, Seat, 1, A, ActB));
        Assert.Null(seats.Renew(Account, Seat, 1, A, ActA));
        clock.Advance(TimeSpan.FromSeconds(50));
        Assert.Equal(A, seats.ActiveHolder(Account, Seat)!.HolderSessionId);
        // The same holder and activation may re-claim at its own epoch; the epoch advances and it stays the holder.
        Assert.Null(seats.Claim(Account, Seat, 1, A, ActA));
        Assert.Equal(2, seats.Read(Account, Seat)!.HolderEpoch);
        Assert.Null(seats.Release(Account, Seat, 2, A, ActA));
        var released = seats.Read(Account, Seat)!;
        Assert.Equal((3, null), (released.HolderEpoch, released.Holder));
        Assert.Null(seats.ActiveHolder(Account, Seat));
        Assert.Equal("stale", seats.Renew(Account, Seat, 2, A, ActA));
        Assert.Null(seats.Claim(Account, Seat, 3, B, ActB));
    }

    [Fact]
    public void Seats_of_one_class_and_accounts_are_independent()
    {
        Assert.Null(seats.Open(Account, Other, "builder"));
        Assert.Null(seats.Claim(Account, Seat, 0, A, ActA));
        Assert.Null(seats.Claim(Account, Other, 0, B, ActB));
        Assert.Equal([Seat, Other], seats.List(Account, "builder").Select(s => s.RoleId));
        Assert.Null(seats.Read("account-b", Seat));
        Assert.Empty(seats.List("account-b"));
        Assert.Equal("bad-request", seats.Claim("account-b", Seat, 0, A, ActA));
    }

    [Fact]
    public void Closing_stops_new_claims_and_a_seat_keeps_its_class()
    {
        Assert.Equal("conflict", seats.Open(Account, Seat, "reviewer"));
        Assert.Null(seats.Open(Account, Seat, "builder"));
        Assert.Null(seats.Close(Account, Seat, final: false));
        Assert.Equal("closed", seats.Claim(Account, Seat, 0, A, ActA));
        Assert.Null(seats.ActiveHolder(Account, Seat));
        Assert.Null(seats.Close(Account, Seat, final: true));
        Assert.Equal("closed", seats.Close(Account, Seat, final: false));
        Assert.Equal("closed", seats.Open(Account, Seat, "builder"));
    }

    [Theory]
    [InlineData("11111111-1111-1111-8111-111111111111", "builder")]
    [InlineData("11111111-1111-4111-8111-11111111111A", "builder")]
    [InlineData("33333333-3333-4333-8333-333333333333", "not a class")]
    public void Malformed_ids_and_classes_are_refused(string roleId, string roleClass)
    {
        Assert.Equal("bad-request", seats.Open(Account, roleId, roleClass));
        Assert.Equal("bad-request", seats.Claim(Account, Seat, 0, "not-a-uuid", ActA));
        Assert.Equal("bad-request", seats.Claim(Account, Seat, -1, A, ActA));
        Assert.Equal("bad-request", seats.Open("", Seat, "builder"));
    }

    sealed class Wall(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // A clock moved backwards after expiry cannot revive the expired holder, for routing or renewal.
    [Fact]
    public void A_clock_moved_backwards_cannot_revive_an_expired_holder()
    {
        var wall = new Wall(clock.GetUtcNow());
        var registry = new RoleSeatRegistry(wall);
        Assert.Null(registry.Open(Account, Seat, "builder"));
        Assert.Null(registry.Claim(Account, Seat, 0, A, ActA));
        wall.Now += RoleSeatRegistry.Lease + TimeSpan.FromSeconds(1);
        Assert.Null(registry.ActiveHolder(Account, Seat));
        wall.Now -= TimeSpan.FromSeconds(31);
        Assert.Null(registry.ActiveHolder(Account, Seat));
        Assert.Equal("stale", registry.Renew(Account, Seat, 1, A, ActA));
        // A fresh claim at the seat's epoch still works.
        Assert.Null(registry.Claim(Account, Seat, 1, B, ActB));
        Assert.Equal(2, registry.ActiveHolder(Account, Seat)!.HolderEpoch);
    }
}