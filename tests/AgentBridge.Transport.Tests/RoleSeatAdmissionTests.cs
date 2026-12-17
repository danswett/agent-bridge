using System.Diagnostics;
using AgentBridge.Relay;
using Xunit;
using Xunit.Abstractions;

namespace AgentBridge.Transport.Tests;

// #6866 slice 1, Eng ruling S1: a role-addressed send is admitted by an F-ordered transaction, or refused.
public sealed class RoleSeatAdmissionTests(ITestOutputHelper output)
{
    const string Account = "account-a", Seat = "11111111-1111-4111-8111-111111111111";
    const string A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", ActA = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    readonly RoleSeatTestTable table = new();
    TableRoleSeatStore? store;
    TableRoleSeatStore Store => store ??= new(new RoleSeatFence(table, new byte[32]));

    async Task Held()
    {
        Assert.Null((await Store.OpenAsync(Account, Seat, "builder")).Error);
        Assert.Null((await Store.ClaimAsync(Account, Seat, 0, A, ActA, "host-a")).Error);
    }

    [Fact]
    public async Task An_admission_commits_one_transaction_and_names_the_holder()
    {
        await Held();
        var submits = table.Submits;
        var (error, holder) = await Store.AdmitAsync(Account, Seat);
        Assert.Equal((null, A, 1), (error, holder!.HolderSessionId, holder.HolderEpoch));
        Assert.Equal(submits + 1, table.Submits);
    }

    [Fact]
    public async Task An_end_that_commits_first_refuses_the_admission_racing_it()
    {
        await Held();
        // The holder's session ends between the admission's read and its commit: the admission re-decides and refuses.
        table.BeforeSubmit = async () => Assert.Null((await Store.ReleaseAsync(Account, Seat, 1, A, ActA)).Error);
        Assert.Equal(("no-holder", null), await Store.AdmitAsync(Account, Seat));
    }

    [Fact]
    public async Task Killed_closed_expired_and_unknown_seats_refuse()
    {
        Assert.Equal("bad-request", (await Store.AdmitAsync(Account, Seat)).Error);
        await Held();
        table.Now += RoleSeatRegistry.Lease;
        Assert.Equal("no-holder", (await Store.AdmitAsync(Account, Seat)).Error);
        Assert.Null((await Store.ClaimAsync(Account, Seat, 2, A, ActA, "host-a")).Error);
        Assert.Null((await Store.KillAsync(Account, "host-a", 1)).Error);
        Assert.Equal("killed", (await Store.AdmitAsync(Account, Seat)).Error);
        Assert.Null((await Store.UnkillAsync(Account)).Error);
        Assert.Null((await Store.CloseAsync(Account, Seat, final: false)).Error);
        Assert.Equal("closed", (await Store.AdmitAsync(Account, Seat)).Error);
    }

    [Fact]
    public async Task A_busy_or_unknown_store_refuses_and_never_names_a_holder()
    {
        await Held();
        // Every attempt loses its race: busy after the one re-decide.
        var rearm = 1;
        Func<Task>? lose = null;
        lose = async () => { await Store.RenewAsync(Account, Seat, 1, A, ActA); if (rearm-- > 0) { table.BeforeSubmit = lose; } };
        table.BeforeSubmit = lose;
        Assert.Equal(("busy", null), await Store.AdmitAsync(Account, Seat));
        table.BeforeSubmit = null;
        table.Lost = true;
        Assert.Equal(("unknown", null), await Store.AdmitAsync(Account, Seat));
    }

    // Eng condition 3: the per-send admission cost. Store round trips are counted exactly; CPU time is measured on the
    // in-memory table, so it excludes network latency (one Table transaction plus two reads per admission in production).
    [Fact]
    public async Task Measures_the_per_send_admission_cost()
    {
        await Held();
        int gets = 0, queries = 0, submits = table.Submits;
        var counting = new CountingTable(table, () => gets++, () => queries++);
        var measured = new TableRoleSeatStore(new RoleSeatFence(counting, new byte[32]));
        const int sends = 1000;
        for (var i = 0; i < 50; i++) { await measured.AdmitAsync(Account, Seat); }
        (gets, queries, submits) = (0, 0, table.Submits);
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < sends; i++)
        {
            if (i % 50 == 0) { Assert.Null((await measured.RenewAsync(Account, Seat, 1, A, ActA)).Error); }
            Assert.Null((await measured.AdmitAsync(Account, Seat)).Error);
        }
        timer.Stop();
        var renewals = sends / 50;
        Assert.Equal((sends + renewals, sends + renewals, sends + renewals), (gets, queries, table.Submits - submits));
        output.WriteLine($"admission per send: 1 F read + 1 seat-row query + 1 F-ordered transaction; {timer.Elapsed.TotalMilliseconds * 1000 / (sends + renewals):F1} us CPU each on the in-memory table");
    }

    sealed class CountingTable(RoleSeatTestTable inner, Action get, Action query) : ISessionLogTable
    {
        public Task<(Azure.Data.Tables.TableEntity? Row, DateTimeOffset Now)> GetAsync(string partition, string row, CancellationToken ct) { get(); return inner.GetAsync(partition, row, ct); }
        public Task<IReadOnlyList<Azure.Data.Tables.TableEntity>> QueryAsync(string partition, string prefix, CancellationToken ct) { query(); return inner.QueryAsync(partition, prefix, ct); }
        public Task SubmitAsync(IReadOnlyList<Azure.Data.Tables.TableTransactionAction> actions, CancellationToken ct) => inner.SubmitAsync(actions, ct);
    }
}
