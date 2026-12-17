using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Outcome = AgentBridge.Relay.SubjectCustodyRegistry.Outcome;
using Subject = AgentBridge.Relay.SubjectCustodyRegistry.Subject;

namespace AgentBridge.Transport.Tests;

// #6865: subject custody. One current seat per class-qualified subject, revision CAS, expiry reads unknown.
public sealed class SubjectCustodyRegistryTests
{
    const string Account = "account-a", SeatA = "11111111-1111-4111-8111-111111111111", SeatB = "22222222-2222-4222-8222-222222222222";
    const string Reviewer = "33333333-3333-4333-8333-333333333333", Closed = "44444444-4444-4444-8444-444444444444";
    static readonly Subject Pr = Subject.Work("pr", "github", "danswett/agent-bridge", 6865)!;
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 12, 17, 0, 0, TimeSpan.Zero));
    readonly SubjectCustodyRegistry custody;

    public SubjectCustodyRegistryTests() => custody = new(clock, (account, roleId) => account != Account ? null : roleId switch
    {
        SeatA or SeatB => ("builder", true),
        Reviewer => ("reviewer", true),
        Closed => ("builder", false),
        _ => null,
    });

    [Fact]
    public void Two_seats_claiming_one_subject_cannot_both_win()
    {
        var outcomes = new string?[64];
        Parallel.For(0, outcomes.Length, i => outcomes[i] = custody.Assign(Account, "builder", Pr, i % 2 == 0 ? SeatA : SeatB, 0));
        Assert.Single(outcomes, o => o is null);
        Assert.All(outcomes.Where(o => o is not null), o => Assert.Contains(o, new[] { "held", "stale" }));
        var (outcome, record) = custody.Resolve(Account, "builder", Pr);
        Assert.Equal((Outcome.Assigned, 1L), (outcome, record!.Revision));
    }

    [Fact]
    public void A_stale_revision_is_refused_and_expiry_is_unknown_not_unowned()
    {
        Assert.Null(custody.Assign(Account, "builder", Pr, SeatA, 0));
        Assert.Equal("held", custody.Assign(Account, "builder", Pr, SeatB, 1));
        clock.Advance(SubjectCustodyRegistry.Lease);
        Assert.Equal(Outcome.Unknown, custody.Resolve(Account, "builder", Pr).Outcome);
        Assert.Equal("stale", custody.Renew(Account, "builder", Pr, SeatA, 1));
        // Reassigning after expiry needs the record's current revision; an older one is stale.
        Assert.Equal("stale", custody.Assign(Account, "builder", Pr, SeatB, 0));
        Assert.Null(custody.Assign(Account, "builder", Pr, SeatB, 1));
        var (outcome, record) = custody.Resolve(Account, "builder", Pr);
        Assert.Equal((Outcome.Assigned, SeatB, 2L), (outcome, record!.RoleId, record.Revision));
    }

    [Fact]
    public void A_release_proves_no_match_and_keeps_its_former_seat()
    {
        Assert.Equal(Outcome.NoMatch, custody.Resolve(Account, "builder", Pr).Outcome);
        Assert.Null(custody.Assign(Account, "builder", Pr, SeatA, 0));
        clock.Advance(TimeSpan.FromSeconds(50));
        Assert.Null(custody.Renew(Account, "builder", Pr, SeatA, 1));
        clock.Advance(TimeSpan.FromSeconds(50));
        Assert.Equal(Outcome.Assigned, custody.Resolve(Account, "builder", Pr).Outcome);
        Assert.Equal("stale", custody.Release(Account, "builder", Pr, SeatB, 1));
        Assert.Null(custody.Release(Account, "builder", Pr, SeatA, 1));
        var (outcome, record) = custody.Resolve(Account, "builder", Pr);
        Assert.Equal((Outcome.NoMatch, SeatA, 2L), (outcome, record!.RoleId, record.Revision));
        Assert.Equal("stale", custody.Renew(Account, "builder", Pr, SeatA, 1));
        Assert.Null(custody.Assign(Account, "builder", Pr, SeatB, 2));
    }

    [Fact]
    public void Only_an_open_seat_of_the_same_class_in_the_same_account_takes_custody()
    {
        Assert.Equal("seat", custody.Assign(Account, "builder", Pr, Reviewer, 0));
        Assert.Equal("seat", custody.Assign(Account, "builder", Pr, Closed, 0));
        Assert.Equal("seat", custody.Assign(Account, "builder", Pr, "55555555-5555-4555-8555-555555555555", 0));
        Assert.Equal("seat", custody.Assign("account-b", "builder", Pr, SeatA, 0));
        // A class qualifies the subject: the reviewer seat owns the same PR for its own class.
        Assert.Null(custody.Assign(Account, "reviewer", Pr, Reviewer, 0));
        Assert.Null(custody.Assign(Account, "builder", Pr, SeatA, 0));
        Assert.Equal(2, custody.List(Account).Count);
        Assert.Empty(custody.List("account-b"));
    }

    [Fact]
    public void Subjects_are_exact_typed_keys()
    {
        Assert.Null(Subject.Work("pr", "github", "danswett/agent-bridge", 0));
        Assert.Null(Subject.Work("commit", "github", "danswett/agent-bridge", 1));
        Assert.Null(Subject.Work("pr", "gitlab", "danswett/agent-bridge", 1));
        Assert.Null(Subject.Work("pr", "github", "has space", 1));
        Assert.Null(Subject.Lane("", "roster"));
        var lane = Subject.Lane("slipgates", "roster")!;
        Assert.Null(custody.Assign(Account, "builder", lane, SeatA, 0));
        Assert.Equal(Outcome.NoMatch, custody.Resolve(Account, "builder", Subject.Work("issue", "github", "danswett/agent-bridge", 6865)!).Outcome);
        Assert.Equal(Outcome.Assigned, custody.Resolve(Account, "builder", Subject.Lane("slipgates", "roster")!).Outcome);
        Assert.Equal("bad-request", custody.Assign(Account, "builder", lane, "not-a-uuid", 1));
        Assert.Equal("bad-request", custody.Assign(Account, "not a class", lane, SeatA, 1));
    }
}
