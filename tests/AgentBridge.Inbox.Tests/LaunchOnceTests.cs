using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using Microsoft.Data.Sqlite;
using Xunit;

// f2 launch once (§7.6, §7 table rows f): one started runtime per request ID across registration crashes, host reattach and late originals.
public sealed class LaunchOnceTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "launch-once-tests", Guid.NewGuid().ToString("N"));
    readonly Spawner spawner = new();
    readonly Guid request = Guid.NewGuid();
    DateTimeOffset now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    HeadlessLaunch host = null!;
    InboxStore? store;
    int starts;

    public void Dispose()
    {
        store?.Dispose();
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }

    // A host incarnation: the previous one's store is gone (disposed without completing anything), the keepers it spawned survive.
    HeadlessLaunch Restart()
    {
        store?.Dispose();
        store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);
        return host = new HeadlessLaunch(store, spawner, () => now);
    }

    // The keeper registers with whichever host is current, as its pipe would after a reattach.
    KeeperLaunch Keeper(Guid nonce, string identity = "keeper-1") =>
        new(request, nonce, identity, (r, n, k, _) => Task.FromResult(host.Register(r, n, k)), _ => { starts++; return Task.CompletedTask; });

    [Fact]
    public async Task A_crash_after_the_registration_commit_is_acked_on_retry_after_reattach_and_starts_once()
    {
        Restart();
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(request)).Status);
        var keeper = Keeper(Assert.Single(spawner.Spawned).Nonce);
        store!.Fault = p => { if (p == "after-register") { throw new IOException("crash before ack"); } };
        await Assert.ThrowsAsync<IOException>(() => keeper.RegisterAsync());
        Assert.False(keeper.Started);
        Restart().Reattach();
        Assert.Null(await keeper.RegisterAsync());
        Assert.Null(await keeper.RegisterAsync()); // a replayed ack is not a new start
        Assert.Equal((true, 1), (keeper.Started, starts));
        var nonce = spawner.Spawned[0].Nonce;
        Assert.Equal(("stale-nonce", "wrong-keeper"), (host.Register(request, Guid.NewGuid(), "keeper-1"), host.Register(request, nonce, "keeper-2")));
        // #7424 (#7228 P3): the row joins the keeper and its session with a space, so a keeper identity with one is never registered.
        Assert.Equal("invalid-keeper", store.Register(request, nonce, "keeper 1"));
        // #7424 (#7313 P3): a store folder is the account's 32 hex digits, nothing else.
        Assert.True(InboxStore.IsStoreFolder("0123456789abcdef0123456789abcdef"));
        Assert.False(InboxStore.IsStoreFolder("0123456789abcdef0123456789abcde"));
        Assert.False(InboxStore.IsStoreFolder("0123456789abcdef0123456789abcdeg"));
        now += HeadlessLaunch.RegistrationGrace;
        Assert.Equal(0, await host.SweepAsync());
        Assert.Equal(LaunchStatus.Registered, (await host.LaunchAsync(request)).Status);
        Assert.Single(spawner.Spawned);
    }

    [Fact]
    public async Task A_late_original_loses_to_one_replacement_spawned_after_the_grace_under_the_same_request()
    {
        Restart();
        await host.LaunchAsync(request);
        var original = Keeper(spawner.Spawned[0].Nonce);
        var t0 = now;
        Restart().Reattach();
        var mine = Guid.NewGuid();
        await host.LaunchAsync(mine); // this incarnation's own launch is never replaced
        now = t0 + HeadlessLaunch.RegistrationGrace - TimeSpan.FromTicks(1);
        Assert.Equal(0, await host.SweepAsync());
        now = t0 + HeadlessLaunch.RegistrationGrace;
        Assert.Equal(1, await host.SweepAsync());
        var (replacedRequest, fresh) = spawner.Spawned[2];
        Assert.Equal((request, 3), (replacedRequest, spawner.Spawned.Count));
        now += TimeSpan.FromSeconds(15); // the replacement takes a nonzero startup; it is not replaced again meanwhile
        Assert.Equal(0, await host.SweepAsync());
        Assert.Equal("stale-nonce", await original.RegisterAsync());
        var replacement = Keeper(fresh, "keeper-2");
        Assert.Null(await replacement.RegisterAsync());
        Assert.Equal("stale-nonce", await original.RegisterAsync());
        Assert.Equal((false, true, 1), (original.Started, replacement.Started, starts));
        Assert.True(now - t0 <= TimeSpan.FromSeconds(30)); // inside the §7 reattach/reconcile/dispatch allocation
    }

    [Fact]
    public async Task A_registration_before_the_grace_is_adopted_a_failed_spawn_keeps_one_row_and_launches_are_bounded()
    {
        Restart();
        spawner.Fail = true;
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(request)).Status);
        spawner.Fail = false;
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(request)).Status);
        Assert.Single(spawner.Spawned);
        Restart().Reattach();
        Assert.Null(await Keeper(spawner.Spawned[0].Nonce).RegisterAsync()); // registers before the grace ends
        now += HeadlessLaunch.RegistrationGrace;
        Assert.Equal((0, 1), (await host.SweepAsync(), spawner.Spawned.Count));
        for (var i = 1; i < InboxStore.MaxLaunches; i++) { Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(Guid.NewGuid())).Status); }
        Assert.Equal(new LaunchReply(LaunchStatus.Refused, "backpressure: launches"), await host.LaunchAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task A_sweep_failing_after_its_replacement_commit_resumes_and_spawns_that_replacement_once()
    {
        Restart();
        await host.LaunchAsync(request);
        Restart().Reattach();
        now += HeadlessLaunch.RegistrationGrace;
        store!.Fault = p => { if (p == "after-replace") { throw new IOException("store failed"); } };
        await Assert.ThrowsAsync<IOException>(() => host.SweepAsync());
        store.Fault = null;
        spawner.Fail = true; // then its spawn fails: the candidate stays, same nonce
        Assert.Equal((1, 0, 2), (spawner.Spawned.Count, await host.SweepAsync(), spawner.Spawned.Count));
        spawner.Fail = false;
        Assert.Equal((1, 0), (await host.SweepAsync(), await host.SweepAsync()));
        Assert.Equal((3, spawner.Spawned[1].Nonce), (spawner.Spawned.Count, spawner.Spawned[2].Nonce));
        Assert.Null(await Keeper(spawner.Spawned[2].Nonce).RegisterAsync());
        Assert.Equal((request, 1), (spawner.Spawned[2].Request, starts));
    }

    // The v2-to-v3 migration charges the larger bootstrap; a store it would push over the DB cap stays version 2, unopened.
    [Fact]
    public void A_migration_past_the_db_cap_is_refused_and_the_store_stays_version_2()
    {
        Restart();
        var db = store!.Usage().Db;
        store.Dispose();
        store = null;
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        object? Sql(string text)
        {
            using var c = new SqliteConnection($"Data Source={file};Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = text;
            return cmd.ExecuteScalar();
        }
        Sql("DROP TABLE launches; PRAGMA user_version=2;");
        var tight = StoreLimits.Default with { Db = db - 1 };
        Assert.Equal("backpressure: migration", Assert.Throws<StoreBackpressureException>(() => OperatingSystem.IsWindows()
            ? InboxStore.Open(root, "acct", () => now, tight) : InboxStore.Open(root, "acct", () => now, (key, _) => key, tight)).Message);
        Assert.Equal(2L, Sql("PRAGMA user_version"));
    }

    // New launch custody backpressures at the admission threshold: a pinned reader holding the WAL there refuses it with no row and no spawn.
    [Fact]
    public async Task A_new_launch_under_wal_pressure_is_refused_with_no_row_and_no_spawn()
    {
        Restart();
        store!.Dispose();
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        var limits = StoreLimits.Default with { WalBackpressure = 256L << 10 };
        store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now, limits) : InboxStore.Open(root, "acct", () => now, (key, _) => key, limits);
        host = new HeadlessLaunch(store, spawner, () => now);
        using (var reader = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            reader.Open();
            using var snapshot = reader.BeginTransaction(deferred: true);
            using (var q = reader.CreateCommand()) { (q.Transaction, q.CommandText) = (snapshot, "SELECT count(*) FROM operations"); q.ExecuteScalar(); }
            using (var w = new SqliteConnection($"Data Source={file};Pooling=False"))
            { w.Open(); using var cmd = w.CreateCommand(); cmd.CommandText = "CREATE TABLE pad(x BLOB); INSERT INTO pad VALUES(randomblob(300000));"; cmd.ExecuteNonQuery(); }
            Assert.Equal(new LaunchReply(LaunchStatus.Refused, "backpressure: wal"), await host.LaunchAsync(request));
            Assert.Equal((0, (LaunchRow?)null), (spawner.Spawned.Count, store.Launch(request)));
        }
        Assert.True(SpinWait.SpinUntil(() => store.Usage().Wal < limits.WalBackpressure - InboxStore.LaunchWal, 5_000)); // the retried checkpoint
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(request)).Status);
        Assert.Single(spawner.Spawned);
    }

    // The v2-to-v3 step takes the maintenance WAL reservation like a migration batch: a pinned reader blocking the checkpoint refuses it.
    [Fact]
    public void A_migration_without_maintenance_wal_headroom_is_refused_and_the_store_stays_version_2()
    {
        Restart();
        store!.Dispose();
        store = null;
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        object? Sql(SqliteConnection c, string text) { using var cmd = c.CreateCommand(); cmd.CommandText = text; return cmd.ExecuteScalar(); }
        using (var c = new SqliteConnection($"Data Source={file};Pooling=False")) { c.Open(); Sql(c, "DROP TABLE launches; PRAGMA user_version=2;"); }
        var limits = StoreLimits.Default with { WalBackpressure = InboxStore.MaintenanceWal + (256L << 10) };
        InboxStore Open() => OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now, limits) : InboxStore.Open(root, "acct", () => now, (key, _) => key, limits);
        using (var reader = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            reader.Open();
            using var snapshot = reader.BeginTransaction(deferred: true);
            using (var q = reader.CreateCommand()) { (q.Transaction, q.CommandText) = (snapshot, "SELECT count(*) FROM operations"); q.ExecuteScalar(); }
            using (var w = new SqliteConnection($"Data Source={file};Pooling=False")) { w.Open(); Sql(w, "CREATE TABLE pad(x BLOB); INSERT INTO pad VALUES(randomblob(600000));"); }
            Assert.Equal("backpressure: migration", Assert.Throws<StoreBackpressureException>(Open).Message);
            using var check = new SqliteConnection($"Data Source={file};Pooling=False");
            check.Open();
            Assert.Equal((2L, 0L), ((long)Sql(check, "PRAGMA user_version")!, (long)Sql(check, "SELECT count(*) FROM sqlite_schema WHERE name = 'launches'")!));
        }
        using var migrated = Open();
        Assert.Equal((object)6L, migrated.Pragma("user_version"));
    }

    // The keeper reconnect (MESSAGING and LANE-NATIVE, Dec 14): a row still starting at a host restart is given up, never replaced, since its
    // spawn parameters are not persisted. The row stays, so the request never starts again, and a late original is refused.
    [Fact]
    public async Task A_row_given_up_after_a_restart_refuses_its_request_its_late_original_and_a_second_give_up()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = spawner.Spawned[0].Nonce;
        Restart().Reattach();
        Assert.True(store!.GiveUpStarting(request, nonce));
        Assert.False(store.GiveUpStarting(request, nonce));
        Assert.Equal((LaunchStatus.Refused, "host-restarted"), ((await host.LaunchAsync(request)).Status, host.Status(request).Refused));
        Assert.Single(spawner.Spawned);
        Assert.Equal(("given-up", "given-up"), (host.Register(request, nonce, "keeper-1"), host.CommitSession(request, "keeper-1", Guid.NewGuid().ToString("D"))));
        Assert.Empty(store.StartingLaunches());
        Restart().Reattach(); // persisted: a later incarnation neither sweeps it nor forgets it
        Assert.Equal("host-restarted", host.Status(request).Refused);
    }

    [Fact]
    public async Task A_registration_or_a_replaced_nonce_wins_over_a_give_up()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = spawner.Spawned[0].Nonce;
        Assert.False(store!.GiveUpStarting(request, Guid.NewGuid()));
        Assert.Null(host.Register(request, nonce, "keeper-1"));
        Assert.False(store.GiveUpStarting(request, nonce));
        Assert.Equal(LaunchStatus.Registered, host.Status(request).Status);
        var other = Guid.NewGuid();
        await host.LaunchAsync(other);
        var old = spawner.Spawned[1].Nonce;
        Assert.True(store.ReplaceNonce(other, old, Guid.NewGuid()));
        Assert.False(store.GiveUpStarting(other, old));
        Assert.Equal(LaunchStatus.Starting, host.Status(other).Status);
    }

    // A replacement whose spawn failed keeps its candidate; a give-up of its fresh nonce meanwhile stops the next sweep from spawning it.
    [Fact]
    public async Task A_sweep_retry_never_spawns_a_given_up_row()
    {
        Restart();
        await host.LaunchAsync(request);
        Restart().Reattach();
        now += HeadlessLaunch.RegistrationGrace;
        spawner.Fail = true;
        Assert.Equal(0, await host.SweepAsync());
        var (_, fresh) = spawner.Spawned[1];
        Assert.True(store!.GiveUpStarting(request, fresh));
        spawner.Fail = false;
        Assert.Equal(0, await host.SweepAsync());
        Assert.Equal(2, spawner.Spawned.Count);
    }

    sealed class Spawner : IKeeperSpawner
    {
        public readonly List<(Guid Request, Guid Nonce)> Spawned = [];
        public bool Fail;
        public Task SpawnAsync(Guid requestId, Guid nonce, CancellationToken ct)
        {
            Spawned.Add((requestId, nonce));
            return Fail ? throw new IOException("spawn failed") : Task.CompletedTask;
        }
    }
}
