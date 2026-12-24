using AgentBridge.Inbox.Store;
using Microsoft.Data.Sqlite;
using Xunit;

// r-0 (§6): the shared sessions gate. A session with no record is legacy; ownership moves only by compare-and-set and is bounded.
public sealed class SessionsGateTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "sessions-gate-tests", Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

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

    // #7788: ownership read by path, read-only, for a store Open refuses (another account's, or one it cannot unwrap): it answers the row and
    // writes nothing: no journal, no WAL frame and no change to the file (a read-only WAL reader still maps a -shm index and leaves an empty
    // -wal it may not delete); a store from before the gate owns nothing; a schema newer than this build knows and a store that is not there
    // throw (the caller fails closed).
    [Fact]
    public void A_store_is_read_for_a_sessions_row_by_path_read_only_without_opening_it()
    {
        using (var s = Open()) { Assert.Null(s.SetOwner("s1", InputOwner.Legacy, InputOwner.Inbox)); }
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        string[] Beside() => [.. Directory.GetFiles(Path.GetDirectoryName(file)!).Select(f => Path.GetFileName(f)!).Order()];
        var written = File.GetLastWriteTimeUtc(file);
        Assert.Equal(["inbox.db"], Beside());
        Assert.Equal((true, false), (InboxStore.HasSessionRow(file, "s1"), InboxStore.HasSessionRow(file, "s2")));
        Assert.DoesNotContain(Beside(), f => f.EndsWith("-journal", StringComparison.Ordinal));
        Assert.Equal((0L, written), (File.Exists(file + "-wal") ? new FileInfo(file + "-wal").Length : 0L, File.GetLastWriteTimeUtc(file)));
        Sql("PRAGMA user_version=99");
        Assert.Throws<InvalidDataException>(() => InboxStore.HasSessionRow(file, "s1"));
        Sql("PRAGMA user_version=4");
        Assert.False(InboxStore.HasSessionRow(file, "s1"));
        Assert.Throws<FileNotFoundException>(() => InboxStore.HasSessionRow(Path.Combine(root, "missing.db"), "s1"));
    }

    [Fact]
    public void A_session_without_a_record_is_legacy_and_ownership_moves_only_from_what_was_read_and_survives_a_restart()
    {
        using (var s = Open())
        {
            Assert.Equal(InputOwner.Legacy, s.OwnerOf("s1")); // pre-upgrade or never migrated: never inbox
            Assert.Equal("stale-owner", s.SetOwner("s1", InputOwner.Inbox, InputOwner.Legacy));
            Assert.Null(s.SetOwner("s1", InputOwner.Legacy, InputOwner.Inbox));
            Assert.Equal("stale-owner", s.SetOwner("s1", InputOwner.Legacy, InputOwner.Inbox)); // a second claimant read legacy too late
        }
        using (var s = Open())
        {
            Assert.Equal((InputOwner.Inbox, InputOwner.Legacy), (s.OwnerOf("s1"), s.OwnerOf("s2")));
            Assert.Null(s.SetOwner("s1", InputOwner.Inbox, InputOwner.Legacy));
            Assert.Equal((InputOwner.Legacy, 0L), (s.OwnerOf("s1"), (long)Sql("SELECT count(*) FROM sessions")!)); // legacy keeps no row
        }
    }

    [Fact]
    public void Owned_sessions_are_bounded_and_names_and_owners_are_checked()
    {
        using var s = Open();
        for (var i = 0; i < InboxStore.MaxOwnedSessions; i++) { Assert.Null(s.SetOwner($"s{i}", InputOwner.Legacy, InputOwner.Inbox)); }
        Assert.Equal("backpressure: sessions", s.SetOwner("one-more", InputOwner.Legacy, InputOwner.Inbox));
        Assert.Null(s.SetOwner("s0", InputOwner.Inbox, InputOwner.Legacy));
        Assert.Null(s.SetOwner("one-more", InputOwner.Legacy, InputOwner.Inbox));
        Assert.Equal("field-too-long", s.SetOwner(new string('s', InboxStore.MaxNameBytes + 1), InputOwner.Legacy, InputOwner.Inbox));
        Assert.Equal("field-too-long", s.SetOwner("", InputOwner.Legacy, InputOwner.Inbox));
        Assert.Equal("invalid-owner", s.SetOwner("s9", InputOwner.Legacy, (InputOwner)7));
    }

    [Fact]
    public void A_version_4_store_gains_the_gate_with_every_session_legacy_and_waits_for_maintenance_wal_headroom()
    {
        using (Open()) { }
        Sql("DROP TABLE sessions; PRAGMA user_version=4;");
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        var limits = StoreLimits.Default with { WalBackpressure = InboxStore.MaintenanceWal + (256L << 10) };
        using (var reader = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            reader.Open();
            using var snapshot = reader.BeginTransaction(deferred: true);
            using (var q = reader.CreateCommand()) { (q.Transaction, q.CommandText) = (snapshot, "SELECT count(*) FROM operations"); q.ExecuteScalar(); }
            Sql("CREATE TABLE pad(x BLOB); INSERT INTO pad VALUES(randomblob(600000));");
            Assert.Equal("backpressure: migration", Assert.Throws<StoreBackpressureException>(() => Open(limits)).Message);
            Assert.Equal((4L, 0L), ((long)Sql("PRAGMA user_version")!, (long)Sql("SELECT count(*) FROM sqlite_schema WHERE name = 'sessions'")!));
        }
        using var migrated = Open(limits);
        Assert.Equal(((object)6L, InputOwner.Legacy), (migrated.Pragma("user_version"), migrated.OwnerOf("any")));
    }
}
