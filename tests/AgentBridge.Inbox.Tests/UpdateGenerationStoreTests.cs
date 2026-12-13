using AgentBridge.Inbox.Store;
using AgentBridge.Inbox.Update;
using Microsoft.Data.Sqlite;
using Xunit;
using A = AgentBridge.Inbox.Update.Availability;

// f-u2 (§7.2): the update-generation record lives in the account store, so the supervisor reads what the host committed before it stopped.
public sealed class UpdateGenerationStoreTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "update-generation-tests", Guid.NewGuid().ToString("N"));
    DateTimeOffset now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    InboxStore Open(StoreLimits? limits = null) => OperatingSystem.IsWindows()
        ? InboxStore.Open(root, "acct", () => now, limits) : InboxStore.Open(root, "acct", () => now, (key, _) => key, limits);

    object? Sql(string text)
    {
        using var c = new SqliteConnection($"Data Source={Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single()};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = text;
        return cmd.ExecuteScalar();
    }

    [Fact]
    public void The_record_the_host_commits_before_stopping_is_what_the_supervisor_reads_after_a_restart()
    {
        UpdateGeneration g;
        using (var host = Open()) { g = new UpdateAvailability(host, "acct", "dev-1", () => now, () => false).Begin(TimeSpan.FromSeconds(120))!; }
        now += TimeSpan.FromSeconds(20);
        using (var supervisor = Open())
        {
            Assert.Equal(g, supervisor.Current);
            Assert.Equal(new AvailabilityAnswer(A.Updating, UpdateAvailability.Updating, TimeSpan.FromSeconds(100), 1), new UpdateAvailability(supervisor, "acct", "dev-1", () => now, () => false).Query("acct", "dev-1"));
        }
        using (var host = Open()) { Assert.True(new UpdateAvailability(host, "acct", "dev-1", () => now, () => false).Close()); }
        using var later = Open();
        var availability = new UpdateAvailability(later, "acct", "dev-1", () => now, () => false);
        Assert.Equal((A.Unknown, 2L), (availability.Query("acct", "dev-1").State, availability.Begin(TimeSpan.FromSeconds(60))!.Generation));
    }

    [Fact]
    public void Commit_is_a_compare_and_set_and_refuses_names_over_their_bound()
    {
        using var s = Open();
        var first = new UpdateGeneration("acct", "dev-1", 1, now, now.AddSeconds(120), UpdatePhase.Quiescing);
        Assert.True(s.Commit(null, first));
        Assert.False(s.Commit(null, first with { Generation = 9 })); // stale: the record is no longer empty
        Assert.False(s.Commit(first, first with { DeviceId = new string('d', InboxStore.MaxNameBytes + 1) }));
        Assert.True(s.Commit(first, first with { Phase = UpdatePhase.Stopped }));
        Assert.Equal(UpdatePhase.Stopped, s.Current!.Phase);
    }

    [Fact]
    public void A_version_3_store_gains_the_record_and_waits_for_maintenance_wal_headroom()
    {
        using (Open()) { }
        Sql("DROP TABLE update_generation; PRAGMA user_version=3;");
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        var limits = StoreLimits.Default with { WalBackpressure = InboxStore.MaintenanceWal + (256L << 10) };
        using (var reader = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            reader.Open();
            using var snapshot = reader.BeginTransaction(deferred: true);
            using (var q = reader.CreateCommand()) { (q.Transaction, q.CommandText) = (snapshot, "SELECT count(*) FROM operations"); q.ExecuteScalar(); }
            Sql("CREATE TABLE pad(x BLOB); INSERT INTO pad VALUES(randomblob(600000));");
            Assert.Equal("backpressure: migration", Assert.Throws<StoreBackpressureException>(() => Open(limits)).Message);
            Assert.Equal((3L, 0L), ((long)Sql("PRAGMA user_version")!, (long)Sql("SELECT count(*) FROM sqlite_schema WHERE name = 'update_generation'")!));
        }
        using var migrated = Open(limits);
        Assert.Equal(((object)5L, (UpdateGeneration?)null), (migrated.Pragma("user_version"), migrated.Current));
    }
}
