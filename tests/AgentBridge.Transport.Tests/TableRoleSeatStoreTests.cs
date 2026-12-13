using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// Build step 2 of roster-seats-phase1.md: the durable seat store on the account fence.
public sealed class TableRoleSeatStoreTests
{
    const string Account = "account-a", Seat = "11111111-1111-4111-8111-111111111111";
    const string A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", B = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    const string ActA = "cccccccc-cccc-4ccc-8ccc-cccccccccccc", ActB = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    readonly RoleSeatTestTable table = new();
    readonly TableRoleSeatStore store;

    public TableRoleSeatStoreTests() => store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));

    static string SeatId(int i) => $"{i:x8}-1111-4111-8111-111111111111";

    async Task Open(string roleId = Seat) => Assert.Null((await store.OpenAsync(Account, roleId, "builder")).Error);

    [Fact]
    public async Task Two_claimants_of_one_epoch_cannot_both_win_across_replicas()
    {
        await Open();
        // Two replicas on one store: B's claim commits between A's read and A's submit, so A re-decides against B's binding.
        table.BeforeSubmit = async () => Assert.Null((await store.ClaimAsync(Account, Seat, 0, B, ActB, "host-b")).Error);
        var a = await store.ClaimAsync(Account, Seat, 0, A, ActA, "host-a");
        Assert.Equal("held", a.Error);
        var (error, holder) = await store.ActiveHolderAsync(Account, Seat);
        Assert.Equal((null, B, 1), (error, holder!.HolderSessionId, holder.HolderEpoch));
        Assert.Equal("held", (await store.ClaimAsync(Account, Seat, 1, A, ActA, "host-a")).Error);
        Assert.Equal("stale", (await store.ClaimAsync(Account, Seat, 0, B, ActB, "host-b")).Error);
    }

    [Fact]
    public async Task Expiry_is_committed_once_as_an_epoch_advance_and_never_revived()
    {
        await Open();
        Assert.Null((await store.ClaimAsync(Account, Seat, 0, A, ActA, "host-a")).Error);
        table.Now += RoleSeatRegistry.Lease;
        var submits = table.Submits;
        var read = Assert.Single((await store.ReadAsync(Account)).Seats!);
        Assert.Equal((2, null), (read.HolderEpoch, read.Holder));
        Assert.Equal(submits + 1, table.Submits);
        // Idempotent: the next read finds nothing to expire and writes nothing.
        Assert.Equal(2, Assert.Single((await store.ReadAsync(Account)).Seats!).HolderEpoch);
        Assert.Equal(submits + 1, table.Submits);
        // A store clock that moves back cannot revive it: the removal is stored.
        table.Now -= TimeSpan.FromSeconds(30);
        Assert.Null((await store.ActiveHolderAsync(Account, Seat)).Holder);
        Assert.Equal("stale", (await store.RenewAsync(Account, Seat, 1, A, ActA)).Error);
        Assert.Null((await store.ClaimAsync(Account, Seat, 2, B, ActB, "host-b")).Error);
    }

    [Fact]
    public async Task Expiry_writes_are_bounded_per_transaction_and_the_rest_follow()
    {
        for (var i = 1; i <= 20; i++)
        {
            await Open(SeatId(i));
            Assert.Null((await store.ClaimAsync(Account, SeatId(i), 0, A, ActA, "host-a")).Error);
        }
        table.Now += RoleSeatRegistry.Lease;
        // Every reader sees all twenty vacated at once; each transaction stores at most eight of them.
        Assert.All((await store.ReadAsync(Account)).Seats!, s => Assert.Equal((2, null), (s.HolderEpoch, s.Holder)));
        int Stored() => table.Rows.Values.Count(r => r.RowKey.StartsWith("S~", StringComparison.Ordinal) && r.GetInt32("holderEpoch") == 2);
        Assert.Equal(TableRoleSeatStore.MaxExpiriesPerWrite, Stored());
        // Store time moving backwards before the rest are written cannot revive them: the fence keeps the time it decided at.
        table.Now -= TimeSpan.FromSeconds(30);
        Assert.Null((await store.ActiveHolderAsync(Account, SeatId(20))).Holder);
        Assert.Equal("stale", (await store.RenewAsync(Account, SeatId(20), 1, A, ActA)).Error);
        Assert.Null((await store.KillAsync(Account, 1)).Error);
        Assert.Null((await store.UnkillAsync(Account)).Error);
        Assert.All((await store.ReadAsync(Account)).Seats!, s => Assert.Equal((2, null), (s.HolderEpoch, s.Holder)));
        await store.ReadAsync(Account);
        await store.ReadAsync(Account);
        Assert.Equal(20, Stored());
        var submits = table.Submits;
        await store.ReadAsync(Account);
        Assert.Equal(submits, table.Submits);
    }

    [Fact]
    public async Task Renewal_never_shortens_and_release_or_end_removes_only_the_exact_binding()
    {
        await Open();
        Assert.Null((await store.ClaimAsync(Account, Seat, 0, A, ActA, "host-a")).Error);
        var first = (await store.ActiveHolderAsync(Account, Seat)).Holder!.ExpiresAt;
        table.Now -= TimeSpan.FromSeconds(10);
        Assert.Null((await store.RenewAsync(Account, Seat, 1, A, ActA)).Error);
        Assert.Equal(first, (await store.ActiveHolderAsync(Account, Seat)).Holder!.ExpiresAt);
        // An old or foreign report never ends the current holder.
        Assert.Equal("stale", (await store.ReleaseAsync(Account, Seat, 1, A, ActB)).Error);
        Assert.Equal("stale", (await store.ReleaseAsync(Account, Seat, 0, A, ActA)).Error);
        Assert.Null((await store.ReleaseAsync(Account, Seat, 1, A, ActA)).Error);
        Assert.Null((await store.ActiveHolderAsync(Account, Seat)).Holder);
        Assert.Equal("stale", (await store.RenewAsync(Account, Seat, 1, A, ActA)).Error);
        Assert.Equal("stale", (await store.ClaimAsync(Account, Seat, 1, A, ActA, "host-a")).Error);
        Assert.Null((await store.ClaimAsync(Account, Seat, 2, A, ActA, "host-a")).Error);
    }

    [Fact]
    public async Task Revoking_a_host_vacates_only_its_seats()
    {
        await Open(SeatId(1));
        await Open(SeatId(2));
        Assert.Null((await store.ClaimAsync(Account, SeatId(1), 0, A, ActA, "host-a")).Error);
        Assert.Null((await store.ClaimAsync(Account, SeatId(2), 0, B, ActB, "host-b")).Error);
        Assert.Null((await store.RevokeHostAsync(Account, "host-a")).Error);
        Assert.Null((await store.ActiveHolderAsync(Account, SeatId(1))).Holder);
        Assert.Equal(B, (await store.ActiveHolderAsync(Account, SeatId(2))).Holder!.HolderSessionId);
        Assert.Equal("stale", (await store.RenewAsync(Account, SeatId(1), 1, A, ActA)).Error);
    }

    [Fact]
    public async Task A_kill_applies_once_per_epoch_and_an_old_retry_cannot_undo_an_unkill()
    {
        await Open();
        Assert.Null((await store.ClaimAsync(Account, Seat, 0, A, ActA, "host-a")).Error);
        Assert.Null((await store.KillAsync(Account, 5)).Error);
        Assert.Null((await store.ActiveHolderAsync(Account, Seat)).Holder);
        Assert.Equal("killed", (await store.ClaimAsync(Account, Seat, 2, B, ActB, "host-b")).Error);
        Assert.Null((await store.UnkillAsync(Account)).Error);
        Assert.Null((await store.ClaimAsync(Account, Seat, 2, B, ActB, "host-b")).Error);
        // A delayed retry of kill epoch 5 is a no-op; only a newer epoch kills again.
        Assert.Null((await store.KillAsync(Account, 5)).Error);
        Assert.Equal(B, (await store.ActiveHolderAsync(Account, Seat)).Holder!.HolderSessionId);
        Assert.Null((await store.KillAsync(Account, 6)).Error);
        Assert.Null((await store.ActiveHolderAsync(Account, Seat)).Holder);
        Assert.Equal(4, Assert.Single((await store.ReadAsync(Account)).Seats!).HolderEpoch);
    }

    [Fact]
    public async Task Seats_are_bounded_closing_is_final_and_accounts_and_hosts_stay_hidden()
    {
        for (var i = 1; i <= TableRoleSeatStore.MaxSeats; i++) { await Open(SeatId(i)); }
        Assert.Equal("too-many", (await store.OpenAsync(Account, SeatId(TableRoleSeatStore.MaxSeats + 1), "builder")).Error);
        Assert.Equal("conflict", (await store.OpenAsync(Account, SeatId(1), "reviewer")).Error);
        Assert.Null((await store.CloseAsync(Account, SeatId(1), final: true)).Error);
        Assert.Equal("closed", (await store.ClaimAsync(Account, SeatId(1), 0, A, ActA, "host-a")).Error);
        Assert.Equal("closed", (await store.OpenAsync(Account, SeatId(1), "builder")).Error);
        Assert.Empty((await store.ReadAsync("account-b")).Seats!);
        Assert.Null((await store.ClaimAsync(Account, SeatId(2), 0, A, ActA, "host-a")).Error);
        // The binding a reader gets carries no host device.
        Assert.DoesNotContain("host-a", System.Text.Json.JsonSerializer.Serialize((await store.ReadAsync(Account)).Seats));
    }

    [Fact]
    public async Task A_store_fault_refuses_rather_than_guessing()
    {
        await Open();
        table.Lost = true;
        Assert.Equal("unknown", (await store.ClaimAsync(Account, Seat, 0, A, ActA, "host-a")).Error);
    }

    // Near the epoch ceiling a claim is refused rather than taken, so the last holder's removal always fits and is stored.
    [Fact]
    public async Task The_epoch_ceiling_closes_a_seat_without_ever_blocking_a_removal()
    {
        var fence = new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]);
        var near = new TableRoleSeatStore(fence);
        await near.OpenAsync(Account, Seat, "builder");
        var key = (fence.Partition(Account), "S~" + Seat);
        table.Rows[key] = new Azure.Data.Tables.TableEntity(table.Rows[key]) { ["holderEpoch"] = int.MaxValue - 2, ETag = table.Rows[key].ETag };
        Assert.Null((await near.ClaimAsync(Account, Seat, int.MaxValue - 2, A, ActA, "host-a")).Error);
        table.Now += RoleSeatRegistry.Lease;
        // Expiry advances to the ceiling and is stored; no further claim is possible.
        Assert.Equal((int.MaxValue, null), (Assert.Single((await near.ReadAsync(Account)).Seats!) is var s ? (s.HolderEpoch, s.Holder) : default));
        Assert.Equal(int.MaxValue, table.Rows[key].GetInt32("holderEpoch"));
        Assert.Equal("closed", (await near.ClaimAsync(Account, Seat, int.MaxValue, A, ActA, "host-a")).Error);
        Assert.Equal("stale", (await near.ClaimAsync(Account, Seat, int.MaxValue - 1, A, ActA, "host-a")).Error);
    }
}