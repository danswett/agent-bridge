using AgentBridge.Inbox.Store;
using AgentBridge.Inbox.Update;
using Microsoft.Data.Sqlite;
using Xunit;

// f-u5 (§6): the transport-owner lease lives in the account store, so a handoff offered before a restart is still the one accepted after it,
// and an owner fenced by its successor's epoch stays fenced.
public sealed class TransportLeaseStoreTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "transport-lease-tests", Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    InboxStore Open() => OperatingSystem.IsWindows()
        ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);

    // The relay has acknowledged whatever epoch the lease is at (TransportOwnerTests covers the acknowledgement itself).
    sealed class Acked(ITransportLeases leases) : IRelayEpochAcks { public long Acknowledged => leases.Current?.Epoch ?? 0; }

    static TransportOwner Owner(InboxStore store) => new(store, store, new Acked(store));

    object? Sql(string text)
    {
        using var c = new SqliteConnection($"Data Source={Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single()};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = text;
        return cmd.ExecuteScalar();
    }

    [Fact]
    public void A_handoff_offered_before_a_restart_is_accepted_after_it_and_the_old_owner_stays_fenced()
    {
        using (var a = Open())
        {
            Assert.Equal(new TransportLease("sup-a", 1, LeaseState.Held), Owner(a).Claim("sup-a"));
            Assert.True(Owner(a).Offer("sup-a", 1, "sup-b"));
        }
        using (var b = Open())
        {
            Assert.Equal(new TransportLease("sup-a", 1, LeaseState.Offered, "sup-b"), ((ITransportLeases)b).Current);
            Assert.False(Owner(b).MayConnect("sup-a", 1)); // offered: nobody connects
            Assert.Equal(new TransportLease("sup-b", 2, LeaseState.Held), Owner(b).Accept("sup-b", 1));
        }
        using var later = Open();
        Assert.Equal((false, true, (TransportLease?)null), (Owner(later).MayConnect("sup-a", 1), Owner(later).MayConnect("sup-b", 2), Owner(later).Claim("sup-a")));
    }

    [Fact]
    public void Commit_is_a_compare_and_set_and_refuses_a_lease_the_owner_could_not_make()
    {
        using var s = Open();
        ITransportLeases leases = s;
        var held = new TransportLease("sup-a", 1, LeaseState.Held);
        Assert.True(leases.Commit(null, held));
        Assert.False(leases.Commit(null, held with { Epoch = 9 })); // stale: the lease is no longer empty
        var name = new string('n', InboxStore.MaxNameBytes + 1);
        foreach (var bad in new[]
        {
            held with { Owner = name }, held with { Owner = " " }, held with { Epoch = 0 }, held with { State = (LeaseState)7 },
            held with { State = LeaseState.Offered }, held with { Successor = "sup-b" }, held with { State = LeaseState.Offered, Successor = name },
        })
        { Assert.False(leases.Commit(held, bad), bad.ToString()); }
        Assert.Equal(held, leases.Current);
        var offered = held with { State = LeaseState.Offered, Successor = "sup-b" };
        Assert.True(leases.Commit(held, offered));
        Assert.True(leases.Commit(offered, held));
        Assert.Equal(held, leases.Current);
    }

    [Fact]
    public void A_version_5_store_gains_the_lease_in_place()
    {
        using (Open()) { }
        Sql("DROP TABLE transport_lease; PRAGMA user_version=5;");
        using var migrated = Open();
        Assert.Equal(((object)6L, (TransportLease?)null), (migrated.Pragma("user_version"), ((ITransportLeases)migrated).Current));
        Assert.NotNull(Owner(migrated).Claim("sup-a"));
    }
}
