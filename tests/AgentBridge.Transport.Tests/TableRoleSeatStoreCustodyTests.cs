using AgentBridge.Relay;
using Xunit;
using static AgentBridge.Relay.SubjectCustodyRegistry;

namespace AgentBridge.Transport.Tests;

// #6865 slice 2: subject custody on the seat table, bound to the seat's active binding under the account fence.
public sealed class TableRoleSeatStoreCustodyTests
{
    const string Account = "account-a", SeatA = "11111111-1111-4111-8111-111111111111", SeatB = "22222222-2222-4222-8222-222222222222";
    const string A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", B = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    const string ActA = "cccccccc-cccc-4ccc-8ccc-cccccccccccc", ActB = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    static readonly Subject Pr = Subject.Work("pr", "github", "danswett/agent-bridge", 6865)!;
    readonly RoleSeatTestTable table = new();
    readonly TableRoleSeatStore store;

    public TableRoleSeatStoreCustodyTests() => store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));

    // Opens both builder seats and binds A to SeatA and B to SeatB (epoch 1 each).
    async Task Held()
    {
        foreach (var seat in new[] { SeatA, SeatB }) { Assert.Null((await store.OpenAsync(Account, seat, "builder")).Error); }
        Assert.Null((await store.ClaimAsync(Account, SeatA, 0, A, ActA, "host-a")).Error);
        Assert.Null((await store.ClaimAsync(Account, SeatB, 0, B, ActB, "host-b")).Error);
    }

    Task<TableRoleSeatStore.CustodyResult> AssignA(long revision, int epoch = 1, string session = A) =>
        store.AssignCustodyAsync(Account, "builder", Pr, SeatA, epoch, session, ActA, revision);

    [Fact]
    public async Task Two_claimants_cannot_both_win_and_a_stale_revision_is_refused()
    {
        await Held();
        // Across replicas: B's assignment commits between A's read and A's submit, so A re-decides against it.
        table.BeforeSubmit = async () =>
        {
            table.BeforeSubmit = null;
            Assert.Null((await store.AssignCustodyAsync(Account, "builder", Pr, SeatB, 1, B, ActB, 0)).Error);
        };
        Assert.Equal("held", (await AssignA(0)).Error);
        var resolved = await store.ResolveCustodyAsync(Account, "builder", Pr);
        Assert.Equal((Outcome.Assigned, SeatB, 1L), (resolved.Outcome, resolved.Custody!.RoleId, resolved.Custody.Revision));
        Assert.Equal("stale", (await store.AssignCustodyAsync(Account, "builder", Pr, SeatB, 1, B, ActB, 0)).Error);
    }

    [Fact]
    public async Task Expiry_reads_unknown_never_unowned_and_a_release_proves_no_match()
    {
        await Held();
        Assert.Null((await AssignA(0)).Error);
        Assert.Null((await store.RenewCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 1)).Error);
        table.Now += SubjectCustodyRegistry.Lease;
        Assert.Equal(Outcome.Unknown, (await store.ResolveCustodyAsync(Account, "builder", Pr)).Outcome);
        Assert.Equal("stale", (await store.RenewCustodyAsync(Account, "builder", Pr, SeatA, 2, A, ActA, 1)).Error); // the seat lapsed too
        Assert.Null((await store.ClaimAsync(Account, SeatA, 2, A, ActA, "host-a")).Error);
        Assert.Equal("stale", (await store.RenewCustodyAsync(Account, "builder", Pr, SeatA, 3, A, ActA, 1)).Error); // expired is never revived
        Assert.Null((await AssignA(1, epoch: 3)).Error);
        Assert.Null((await store.ReleaseCustodyAsync(Account, "builder", Pr, SeatA, 3, A, ActA, 2)).Error);
        var released = await store.ResolveCustodyAsync(Account, "builder", Pr);
        Assert.Equal((Outcome.NoMatch, CustodyState.Released, 3L, SeatA), (released.Outcome, released.Custody!.State, released.Custody.Revision, released.Custody.RoleId));
        Assert.Equal(Outcome.NoMatch, (await store.ResolveCustodyAsync(Account, "builder", Subject.Lane("roster", "seats")!)).Outcome);
        Assert.Single((await store.ListCustodyAsync(Account)).Records!);
        Assert.Empty((await store.ListCustodyAsync("account-b")).Records!);
    }

    // Review (sonnet, #7170 P2): the bound refuses only a new record and evicts nothing; records at the bound still renew and release.
    [Fact]
    public async Task At_the_bound_only_a_new_record_is_refused_and_existing_ones_still_renew_and_release()
    {
        await Held();
        for (var i = 1; i < TableRoleSeatStore.MaxCustody; i++)
        { Assert.Null((await store.AssignCustodyAsync(Account, "builder", Subject.Lane("n", $"k{i}")!, SeatA, 1, A, ActA, 0)).Error); }
        Assert.Null((await AssignA(0)).Error);
        Assert.Equal("too-many", (await store.AssignCustodyAsync(Account, "builder", Subject.Lane("n", "one-more")!, SeatA, 1, A, ActA, 0)).Error);
        Assert.Equal("stale", (await store.RenewCustodyAsync(Account, "builder", Subject.Lane("n", "absent")!, SeatA, 1, A, ActA, 1)).Error);
        Assert.Equal(TableRoleSeatStore.MaxCustody, (await store.ListCustodyAsync(Account)).Records!.Count);
        Assert.Null((await store.RenewCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 1)).Error);
        Assert.Null((await store.ReleaseCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 1)).Error);
    }

    // roster-seat-index.md S.load: each seat's distinct assigned, unexpired custody, in the seat read's own view. Released records
    // never count; an expired unreleased one makes that seat's count unknown; an unreadable custody row makes every count unknown.
    [Fact]
    public async Task A_seat_read_counts_each_seats_assigned_custody_and_says_unknown_rather_than_zero()
    {
        await Held();
        Assert.Null((await AssignA(0)).Error);
        Assert.Null((await store.AssignCustodyAsync(Account, "builder", Subject.Lane("n", "a2")!, SeatA, 1, A, ActA, 0)).Error);
        Assert.Null((await store.AssignCustodyAsync(Account, "builder", Subject.Lane("n", "a3")!, SeatA, 1, A, ActA, 0)).Error);
        Assert.Null((await store.ReleaseCustodyAsync(Account, "builder", Subject.Lane("n", "a3")!, SeatA, 1, A, ActA, 1)).Error);
        Assert.Null((await store.AssignCustodyAsync(Account, "builder", Subject.Lane("n", "b1")!, SeatB, 1, B, ActB, 0)).Error);

        var read = await store.ReadAsync(Account);
        Assert.Equal(2, read.Loads![SeatA]);
        Assert.Equal(1, read.Loads[SeatB]);

        table.Now += SubjectCustodyRegistry.Lease;
        Assert.Null((await store.ReadAsync(Account)).Loads![SeatA]);

        var partition = new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]).Partition(Account);
        table.Rows[(partition, "C~builder~bad")] = new Azure.Data.Tables.TableEntity(partition, "C~builder~bad") { ["state"] = "Assigned" };
        Assert.All((await store.ReadAsync(Account)).Loads!.Values, n => Assert.Null(n));
    }

    // Self-review: a seat read that sees custody expire (its seat binding still live) commits that, as custody operations do.
    [Fact]
    public async Task A_custody_expiry_a_seat_read_sees_stays_expired_when_store_time_runs_backwards()
    {
        await Held();
        Assert.Null((await AssignA(0)).Error);
        table.Now += TimeSpan.FromSeconds(30);
        Assert.Null((await store.RenewAsync(Account, SeatA, 1, A, ActA)).Error);
        Assert.Null((await store.RenewAsync(Account, SeatB, 1, B, ActB)).Error); // no seat lapses at the read, so only custody expiry is seen
        table.Now += TimeSpan.FromSeconds(30);
        Assert.Null((await store.ReadAsync(Account)).Loads![SeatA]);

        table.Now -= TimeSpan.FromSeconds(5);
        var reopened = new TableRoleSeatStore(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        Assert.Null((await reopened.ReadAsync(Account)).Loads![SeatA]);
        Assert.Equal("stale", (await reopened.RenewCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 1)).Error);
    }

    // Copilot review (#7231): an unreadable custody row met first still lets the read commit a later row's expiry.
    [Fact]
    public async Task An_unreadable_custody_row_does_not_hide_a_later_expiry_from_the_fence()
    {
        await Held();
        Assert.Null((await AssignA(0)).Error);
        table.Now += TimeSpan.FromSeconds(30);
        Assert.Null((await store.RenewAsync(Account, SeatA, 1, A, ActA)).Error);
        Assert.Null((await store.RenewAsync(Account, SeatB, 1, B, ActB)).Error);
        table.Now += TimeSpan.FromSeconds(30);

        var partition = new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]).Partition(Account);
        var custody = table.Rows.Single(r => r.Key.Partition == partition && r.Key.Row.StartsWith("C~", StringComparison.Ordinal));
        table.Rows.Remove(custody.Key);
        table.Rows[(partition, "C~builder~bad")] = new Azure.Data.Tables.TableEntity(partition, "C~builder~bad") { ["state"] = "Assigned" };
        table.Rows[custody.Key] = custody.Value; // the scan meets the unreadable row first
        Assert.All((await store.ReadAsync(Account)).Loads!.Values, n => Assert.Null(n));

        table.Rows.Remove((partition, "C~builder~bad"));
        table.Now -= TimeSpan.FromSeconds(5);
        var reopened = new TableRoleSeatStore(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        Assert.Null((await reopened.ReadAsync(Account)).Loads![SeatA]);
    }

    // Review (gpt, #7215 P1): a read-only answer is one view. A read that a writer keeps racing (committing between the fence and
    // the rows, as between Azure pages) is decided again and then refused busy, never returned as a complete list or a no-match.
    [Fact]
    public async Task A_read_a_writer_keeps_racing_is_refused_busy_never_answered_from_a_mixed_view()
    {
        await Held();
        var n = 0;
        table.BeforeQuery = async () =>
        {
            table.BeforeQuery = null;
            Assert.Null((await store.AssignCustodyAsync(Account, "builder", Subject.Lane("race", $"k{++n}")!, SeatA, 1, A, ActA, 0)).Error);
            table.BeforeQuery = Racing;
        };
        async Task Racing()
        {
            table.BeforeQuery = null;
            Assert.Null((await store.AssignCustodyAsync(Account, "builder", Subject.Lane("race", $"k{++n}")!, SeatA, 1, A, ActA, 0)).Error);
            table.BeforeQuery = Racing;
        }
        Assert.Equal("busy", (await store.ListCustodyAsync(Account)).Error);
        Assert.Equal("busy", (await store.ResolveCustodyAsync(Account, "builder", Pr)).Error);
        table.BeforeQuery = null;
        Assert.Equal(n, (await store.ListCustodyAsync(Account)).Records!.Count);
        Assert.Equal(Outcome.NoMatch, (await store.ResolveCustodyAsync(Account, "builder", Pr)).Outcome);
    }

    // Review (gpt and sonnet, #7170 P1 on 68998aff): a seat binding that lapses before its custody is fenced by the custody refusal
    // that sees it, so store time running backwards cannot let the lapsed binding renew custody again.
    [Fact]
    public async Task A_lapsed_seat_binding_seen_by_custody_stays_lapsed_when_store_time_runs_backwards()
    {
        await Held();
        table.Now += TimeSpan.FromSeconds(10);
        Assert.Null((await AssignA(0)).Error);
        table.Now += TimeSpan.FromSeconds(50);
        Assert.Equal("stale", (await store.RenewCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 1)).Error);

        table.Now -= TimeSpan.FromSeconds(5);
        var reopened = new TableRoleSeatStore(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        Assert.Equal("stale", (await reopened.RenewCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 1)).Error);
        Assert.Equal("stale", (await store.ReleaseCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 1)).Error);
        Assert.Equal(1L, (await reopened.ResolveCustodyAsync(Account, "builder", Pr)).Custody!.Revision);
    }

    // Review (gpt, #7170 P1): an expiry a read observes is committed, so store time running backwards afterwards, with no seat
    // change in between and through another store instance, never makes the same revision assigned or renewable again.
    [Fact]
    public async Task An_observed_expiry_is_durable_even_when_store_time_later_runs_backwards()
    {
        await Held();
        Assert.Null((await AssignA(0)).Error);
        table.Now += SubjectCustodyRegistry.Lease;
        Assert.Equal(Outcome.Unknown, (await store.ResolveCustodyAsync(Account, "builder", Pr)).Outcome);

        table.Now -= SubjectCustodyRegistry.Lease / 2;
        var reopened = new TableRoleSeatStore(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        Assert.Equal(Outcome.Unknown, (await reopened.ResolveCustodyAsync(Account, "builder", Pr)).Outcome);
        Assert.Equal("stale", (await reopened.RenewCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 1)).Error);
        Assert.Equal(1L, (await reopened.ResolveCustodyAsync(Account, "builder", Pr)).Custody!.Revision);
    }

    [Fact]
    public async Task Only_the_seats_current_binding_of_its_class_may_change_custody()
    {
        await Held();
        Assert.Equal("stale", (await AssignA(0, epoch: 2)).Error);
        Assert.Equal("stale", (await AssignA(0, session: B)).Error);
        Assert.Equal("stale", (await store.AssignCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 0, hostDevice: "host-b")).Error);
        Assert.Equal("seat", (await store.AssignCustodyAsync(Account, "reviewer", Pr, SeatA, 1, A, ActA, 0)).Error);
        Assert.Null((await AssignA(0)).Error);
        // The holder leaves: the old binding can no longer renew or release, even with the right revision.
        Assert.Null((await store.ReleaseAsync(Account, SeatA, 1, A, ActA)).Error);
        Assert.Equal("stale", (await store.ReleaseCustodyAsync(Account, "builder", Pr, SeatA, 1, A, ActA, 1)).Error);
        Assert.Null((await store.CloseAsync(Account, SeatB, final: false)).Error);
        Assert.Equal("seat", (await store.AssignCustodyAsync(Account, "builder", Subject.Lane("roster", "seats")!, SeatB, 1, B, ActB, 0)).Error);
        Assert.Null((await store.KillAsync(Account, "host-a", 1)).Error);
        Assert.Equal("killed", (await AssignA(1)).Error);
    }

    [Fact]
    public async Task An_unreadable_custody_row_answers_unavailable_never_no_custody()
    {
        await Held();
        Assert.Null((await AssignA(0)).Error);
        var row = table.Rows.Single(r => r.Key.Row.StartsWith("C~", StringComparison.Ordinal)).Value;
        row["subject"] = "not json";
        Assert.Equal("unavailable", (await store.ResolveCustodyAsync(Account, "builder", Pr)).Error);
        Assert.Equal("unavailable", (await AssignA(1)).Error);
        row["subject"] = """["pr","github","danswett/agent-bridge","6865",null,null]""";
        Assert.Equal(Outcome.Assigned, (await store.ResolveCustodyAsync(Account, "builder", Pr)).Outcome);
        row["state"] = "2"; // an undefined state is not ownership
        Assert.Equal("unavailable", (await store.ResolveCustodyAsync(Account, "builder", Pr)).Error);
    }

    // A hand-made subject its factory would refuse is never committed, so every stored row reads back.
    [Fact]
    public async Task A_subject_its_factory_would_refuse_is_a_bad_request_and_nothing_is_written()
    {
        await Held();
        var writes = table.Submits;
        foreach (var bad in new[] { Pr with { Number = 0 }, Pr with { Kind = "lane" }, Pr with { Repository = "has space" } })
        {
            Assert.Equal("bad-request", (await store.AssignCustodyAsync(Account, "builder", bad, SeatA, 1, A, ActA, 0)).Error);
            Assert.Equal("bad-request", (await store.ResolveCustodyAsync(Account, "builder", bad)).Error);
        }
        Assert.Equal(writes, table.Submits);
    }
}
