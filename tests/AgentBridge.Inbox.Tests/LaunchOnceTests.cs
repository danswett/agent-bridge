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

    // An app update suspends a named keeper's row: its session stays the launch's and inbox-owned, the stopping keeper can never register
    // again, and only the keeper spawned at the resume's nonce takes the row back, re-acked for the same session. A failed load marks it.
    [Fact]
    public async Task A_suspended_launch_is_taken_back_only_by_the_resumed_keeper_and_a_failed_load_marks_it()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = Assert.Single(spawner.Spawned).Nonce;
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(await Keeper(nonce).RegisterAsync());
        Assert.False(store!.Suspend(request, "keeper-1")); // not named yet
        Assert.Null(store.NameSession(request, "keeper-1", session));
        Assert.False(store.Suspend(request, "keeper-2"));
        Assert.True(store.Suspend(request, "keeper-1"));
        Assert.Equal((true, false, session), (store.Launch(request)!.Suspended, store.Launch(request)!.Registered, store.Launch(request)!.Session));
        Assert.Equal((request, session), Assert.Single(store.SuspendedLaunches()));
        Assert.Equal(request, store.LaunchOf(session));
        Assert.Equal("stale-nonce", store.Register(request, nonce, "keeper-1"));
        Assert.Equal(LaunchRow.SuspendedCode, store.NameSession(request, "keeper-1", session));
        Assert.Equal("invalid-keeper", store.Register(request, store.Launch(request)!.Nonce, "*"));
        var resumed = Guid.NewGuid();
        Assert.True(store.Resume(request, resumed));
        Assert.Null(store.Register(request, resumed, "keeper-3"));
        Assert.Null(store.Register(request, resumed, "keeper-3"));
        Assert.Equal("wrong-keeper", store.Register(request, resumed, "keeper-4"));
        Assert.Null(store.NameSession(request, "keeper-3", session));
        Assert.Equal("session-named", store.NameSession(request, "keeper-3", Guid.NewGuid().ToString("D")));
        Assert.False(store.Resume(request, Guid.NewGuid())); // registered again: not suspended
        Assert.True(store.Suspend(request, "keeper-3"));
        var again = Guid.NewGuid();
        Assert.True(store.Resume(request, again));
        Assert.False(store.FailResume(request, resumed));
        Assert.True(store.FailResume(request, again));
        Assert.Equal((true, session), (store.Launch(request)!.ResumeFailed, store.Launch(request)!.Session));
        Assert.Equal(LaunchRow.ResumeFailedCode, store.Register(request, again, "keeper-5"));
        Assert.Empty(store.SuspendedLaunches());
        Assert.False(store.Resume(request, Guid.NewGuid()));
    }

    // Convert to headless: a typed session is adopted as a launch born suspended and inbox-owned, resumed like an update's; a console that does
    // not stop gives the row up and hands the input back. A session any launch holds, or the inbox owns, is never adopted.
    [Fact]
    public async Task A_typed_session_is_adopted_suspended_once_and_undone_only_before_its_resume()
    {
        Restart();
        var session = Guid.NewGuid().ToString("D");
        var adopt = Guid.NewGuid();
        Assert.Equal("bad-session", store!.Adopt(request, adopt, "not-a-session"));
        Assert.Null(store.Adopt(request, adopt, session));
        Assert.Equal((true, session, adopt), (store.Launch(request)!.Suspended, store.Launch(request)!.Session, store.Launch(request)!.Nonce));
        Assert.Equal(InputOwner.Inbox, store.OwnerOf(session));
        Assert.Equal((request, session), Assert.Single(store.SuspendedLaunches()));
        Assert.Equal("known-request", store.Adopt(request, Guid.NewGuid(), Guid.NewGuid().ToString("D")));
        Assert.Equal("session-named-elsewhere", store.Adopt(Guid.NewGuid(), Guid.NewGuid(), session));
        await host.LaunchAsync(request); // a known request: never spawned by a launch, only by its resume
        Assert.Empty(spawner.Spawned);

        Assert.False(store.Unadopt(request, Guid.NewGuid()));
        Assert.True(store.Unadopt(request, adopt));
        Assert.Equal((true, InputOwner.Legacy), (store.Launch(request)!.GivenUp, store.OwnerOf(session)));
        Assert.False(store.Unadopt(request, adopt));
        Assert.Null(store.LaunchOf(session));

        var again = Guid.NewGuid();
        var second = Guid.NewGuid();
        Assert.Null(store.Adopt(again, second, session));
        var resumed = Guid.NewGuid();
        Assert.True(store.Resume(again, resumed));
        Assert.False(store.Unadopt(again, second)); // resumed: the nonce turned over
        Assert.Null(store.Register(again, resumed, "keeper-1"));
        Assert.Null(store.NameSession(again, "keeper-1", session));
        Assert.Equal(again, store.LaunchOf(session));

        var owned = Guid.NewGuid().ToString("D");
        Assert.Null(store.SetOwner(owned, InputOwner.Legacy, InputOwner.Inbox));
        Assert.Equal("session-owned", store.Adopt(Guid.NewGuid(), Guid.NewGuid(), owned));
    }

    // The keeper reconnect (Dec 14): a row a host restart left starting is given up after the grace, never replaced (its spawn parameters are
    // not persisted). Its late original is refused, its request answers host-restarted, and this incarnation's own launch is untouched.
    [Fact]
    public async Task A_row_left_starting_by_a_restart_is_given_up_after_the_grace_and_its_late_original_refused()
    {
        Restart();
        await host.LaunchAsync(request);
        var original = Keeper(spawner.Spawned[0].Nonce);
        var t0 = now;
        Restart().Reattach();
        var mine = Guid.NewGuid();
        await host.LaunchAsync(mine);
        now = t0 + HeadlessLaunch.RegistrationGrace - TimeSpan.FromTicks(1);
        Assert.Equal(0, await host.SweepAsync());
        now = t0 + HeadlessLaunch.RegistrationGrace;
        Assert.Equal(1, await host.SweepAsync());
        Assert.Equal(0, await host.SweepAsync());
        Assert.Equal(2, spawner.Spawned.Count);
        Assert.Equal(("given-up", false, 0), (await original.RegisterAsync(), original.Started, starts));
        Assert.Equal((LaunchStatus.Refused, "host-restarted"), (host.Status(request).Status, host.Status(request).Refused));
        Assert.Equal(LaunchStatus.Starting, host.Status(mine).Status);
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

    // A sweep that fails after a give-up commits resumes on the next call, and gives each row up once.
    [Fact]
    public async Task A_sweep_failing_after_a_give_up_resumes_and_gives_each_row_up_once()
    {
        Restart();
        await host.LaunchAsync(request);
        var second = Guid.NewGuid();
        await host.LaunchAsync(second);
        Restart().Reattach();
        now += HeadlessLaunch.RegistrationGrace;
        store!.Fault = p => { if (p == "after-give-up") { throw new IOException("store failed"); } };
        await Assert.ThrowsAsync<IOException>(() => host.SweepAsync());
        store.Fault = null;
        Assert.Equal(1, await host.SweepAsync());
        Assert.Equal(0, await host.SweepAsync());
        Assert.Equal(("host-restarted", "host-restarted"), (host.Status(request).Refused, host.Status(second).Refused));
        Assert.Equal(2, spawner.Spawned.Count);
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

    // Headless resume (ruling A, Eng's conditions, Dec 15): an ended headless session moves to a new launch in one compare-and-set, born
    // suspended at its nonce; only that keeper registers, it must name the same session, the old launch's late keeper is refused, and a
    // replay of the resume spawns again at a fresh nonce. Every refusal is named.
    [Fact]
    public async Task An_ended_headless_session_moves_to_one_resume_launch_whose_keeper_names_the_same_session()
    {
        Restart();
        var session = Guid.NewGuid().ToString("D");
        await host.LaunchAsync(request);
        var first = Assert.Single(spawner.Spawned).Nonce;
        Assert.Null(store!.Register(request, first, "10:1"));
        Assert.Null(store.NameSession(request, "10:1", session));
        var resume = Guid.NewGuid();
        Assert.Equal("stale-source", store.ResumeEnded(resume, Guid.NewGuid(), session, request, "99:9 " + session));
        Assert.Equal("not-headless", store.ResumeEnded(resume, Guid.NewGuid(), Guid.NewGuid().ToString("D"), request, "10:1 " + session));
        Assert.Equal("bad-session", store.ResumeEnded(resume, Guid.NewGuid(), "typed-session", request, "10:1 " + session));
        Assert.Equal(LaunchStatus.Starting, (await host.ResumeAsync(resume, session, request, "10:1 " + session)).Status);
        var nonce = spawner.Spawned[^1];
        Assert.Equal(resume, nonce.Request);
        Assert.Equal((true, session), (store.Launch(resume)!.Suspended, store.Launch(resume)!.Session));
        Assert.True(store.Launch(request)!.GivenUp);
        Assert.Equal(resume, store.LaunchOf(session));
        Assert.Equal(InputOwner.Inbox, store.OwnerOf(session));
        Assert.Equal(LaunchRow.GiveUpCode, store.Register(request, first, "10:1"));
        // A replay before the keeper registered turns the nonce over: the earlier keeper can never register.
        Assert.Equal(LaunchStatus.Starting, (await host.ResumeAsync(resume, session, request, "10:1 " + session)).Status);
        var again = spawner.Spawned[^1].Nonce;
        Assert.NotEqual(nonce.Nonce, again);
        Assert.Equal("stale-nonce", store.Register(resume, nonce.Nonce, "11:2"));
        Assert.Null(store.Register(resume, again, "12:3"));
        Assert.False(store.FailLoading(resume, "99:9"));
        Assert.Equal("session-named", store.NameSession(resume, "12:3", Guid.NewGuid().ToString("D")));
        Assert.Null(store.NameSession(resume, "12:3", session));
        // Named meanwhile: never marked failed by a stale loading read.
        Assert.False(store.FailLoading(resume, "12:3"));
        Assert.Equal(LaunchStatus.Registered, (await host.ResumeAsync(resume, session, request, "10:1 " + session)).Status);
        Assert.Equal(3, spawner.Spawned.Count);
    }

    [Fact]
    public async Task A_headless_resume_is_refused_for_a_released_or_failed_session_and_takes_over_a_suspended_one()
    {
        Restart();
        var session = Guid.NewGuid().ToString("D");
        await host.LaunchAsync(request);
        Assert.Null(store!.Register(request, spawner.Spawned[0].Nonce, "10:1"));
        Assert.Null(store.NameSession(request, "10:1", session));
        var resume = Guid.NewGuid();
        Assert.Null(store.ResumeEnded(resume, Guid.NewGuid(), session, request, "10:1 " + session));
        // A resume whose keeper never registered (suspended, nothing running for it) is taken over by the next.
        var next = Guid.NewGuid();
        Assert.Null(store.ResumeEnded(next, Guid.NewGuid(), session, resume, "* " + session));
        Assert.True(store.Launch(resume)!.GivenUp);
        var nonce = store.Launch(next)!.Nonce;
        Assert.True(store.FailResume(next, nonce));
        Assert.Equal(LaunchRow.ResumeFailedCode, store.ResumeEnded(Guid.NewGuid(), Guid.NewGuid(), session, next, "! " + session));
        Assert.Null(store.SetOwner(session, InputOwner.Inbox, InputOwner.Legacy));
        Assert.Equal("session-released", store.ResumeEnded(Guid.NewGuid(), Guid.NewGuid(), session, next, "! " + session));
        Assert.Equal("known-request", store.ResumeEnded(next, Guid.NewGuid(), session, next, "! " + session));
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
