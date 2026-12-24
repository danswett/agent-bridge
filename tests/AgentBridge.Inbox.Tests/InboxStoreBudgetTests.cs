using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using Microsoft.Data.Sqlite;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// a2b: §4 capacity. Fixtures lower the caps; they never run against a live bridge.
public sealed partial class InboxStoreTests
{
    static string Big(int kib) => new('x', kib * 1024);

    static void Settle(InboxStore s, Envelope e)
    {
        Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
        Assert.True(s.AckOutcome(e.Fields.OperationId, e.Fingerprint, 2));
    }

    [Fact]
    public async Task Every_writer_waits_for_the_host_wide_mutex()
    {
        using var s = Open();
        var a = E(1);
        s.Admit(a);
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var mutex = new Mutex(false, InboxStore.HostMutexName(Path.GetFullPath(root) + Path.DirectorySeparatorChar)); // any spelling of the root
            mutex.WaitOne();
            held.Set();
            release.Wait();
            mutex.ReleaseMutex();
        });
        holder.Start();
        held.Wait();
        var id = a.Fields.OperationId;
        using var started = new CountdownEvent(3);
        Task Start(Action write) => Task.Factory.StartNew(() => { started.Signal(); write(); }, TaskCreationOptions.LongRunning);
        var writers = new[] { Start(() => s.Admit(E(2))), Start(() => s.Transition(id, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted))),
            Start(() => s.AckOutcome(id, a.Fingerprint, 2)) };
        var all = Task.WhenAll(writers);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        await Task.Delay(300);
        Assert.All(writers, w => Assert.False(w.IsCompleted));
        release.Set();
        await all.WaitAsync(TimeSpan.FromSeconds(10));
        holder.Join();
    }

    [Fact]
    public async Task A_blocked_reader_backpressures_admission_and_progress_waits_for_the_retried_checkpoint_without_loss()
    {
        var limits = StoreLimits.Default with { Wal = (1L << 20) - InboxStore.AdmissionWal + (192L << 10), WalBackpressure = 1L << 20, CheckpointAbove = 256L << 10 };
        using var s = Open(limits: limits);
        s.Admit(E(1));
        using var reader = new SqliteConnection($"Data Source={Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single()};Pooling=False");
        reader.Open();
        var snapshot = reader.BeginTransaction(deferred: true);
        using (var c = reader.CreateCommand()) { (c.Transaction, c.CommandText) = (snapshot, "SELECT count(*) FROM operations"); c.ExecuteScalar(); }
        var (sent, refused) = (new List<Envelope>(), "ok");
        for (var seq = 2L; refused == "ok" && seq < 40; seq++)
        {
            sent.Add(E(seq, Big(96)));
            refused = R(s, sent[^1]);
        }
        Assert.Equal("backpressure: wal", refused);
        sent.RemoveAt(sent.Count - 1);
        Assert.True(s.CheckpointBusy > 0);
        var progress = Task.Run(() => sent.ForEach(e =>
        {
            Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
            Assert.Null(s.Transition(e.Fields.OperationId, 2, new Receipt(S.ProviderAdmitted).Move(S.Processed)));
            s.AckOutcome(e.Fields.OperationId, e.Fingerprint, 3);
        }));
        Assert.True(SpinWait.SpinUntil(() => s.WalWaits > 0 || progress.IsCompleted, 20_000) && !progress.IsCompleted);
        snapshot.Rollback();
        reader.Close();
        await progress.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.InRange(s.PeakWal, 1, limits.Wal);
        Assert.All(sent, e => Assert.True(s.Outcome(e.Fields.OperationId)!.Value.Acked));
    }

    [Fact]
    // #9483: the host WAL counts every store, but a writer truncates only its own; another store's WAL over the cap must end the wait in
    // bounded time even though this store's own checkpoint keeps succeeding.
    public async Task Progress_gives_up_in_bounded_time_when_another_stores_wal_holds_the_host_cap()
    {
        var limits = StoreLimits.Default with { Wal = 1L << 20 };
        using var s = Open(limits: limits);
        var e = E(1);
        Assert.Equal("ok", R(s, e));
        var mine = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        using var other = Open("other", StoreLimits.Default with { CheckpointAbove = 64L << 20 });
        long OtherWal() => Directory.GetFiles(root, "inbox.db-wal", SearchOption.AllDirectories).Where(f => f != mine + "-wal").Sum(f => new FileInfo(f).Length);
        for (var seq = 1L; OtherWal() <= limits.Wal; seq++) { Assert.Equal("ok", R(other, E(seq, Big(96), session: $"s{seq}", account: "other"))); }
        s.ProgressWaitMs = 500;
        var wait = Task.Run(() => s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
        var refused = await Assert.ThrowsAsync<StoreBackpressureException>(() => wait.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal("backpressure: wal-wait", refused.Message);
        Assert.True(s.WalWaits > 0 && s.CheckpointBusy == 0);
    }

    [Fact]
    public void Protected_answer_bytes_are_reserved_against_the_host_caps_before_ordinary_work()
    {
        using var s = Open(limits: StoreLimits.Default with { Payload = 1L << 20 });
        Assert.Equal(["ok", "backpressure: payload", "ok", "ok", "backpressure: payload"], new[] { R(s, E(1, Big(256))), R(s, E(2, Big(256))),
            R(s, E(2, Big(250), Verb.Answer)), R(s, E(3, Big(250), Verb.Answer)), R(s, E(4, "x", session: "other")) });
    }

    [Fact]
    // §4: the session's 2 MiB holds live work only. Acknowledged answers leave it without using up its protected reserve: after many
    // sequential questions, ordinary work still cannot take the two maximum answers' room, and questions keep cycling on a full session.
    public void The_session_ceiling_counts_live_work_and_protects_answers_after_acked_ones_and_cancels_carry_no_body()
    {
        using var s = Open();
        var seq = 1L;
        Assert.Equal(["cancel-body", "ok"], new[] { R(s, E(seq, "x", Verb.CancelTurn)), R(s, E(seq++, "", Verb.CancelTurn)) });
        for (var i = 0; i < 12; i++, seq++)
        {
            var answer = E(seq, Big(256), Verb.Answer);
            Assert.Equal("ok", R(s, answer));
            Settle(s, answer);
        }
        while (R(s, E(seq, Big(256))) == "ok") { seq++; }
        while (R(s, E(seq, "x")) == "ok") { seq++; }
        Assert.Equal("backpressure: session", R(s, E(seq, "x")));
        var (first, second) = (E(seq, Big(256), Verb.Answer), E(seq + 1, Big(256), Verb.Answer));
        Assert.Equal(["ok", "ok", "backpressure: protected"], new[] { R(s, first), R(s, second), R(s, E(seq + 2, Big(256), Verb.Answer)) });
        Settle(s, first);
        Settle(s, second);
        seq += 2;
        for (var i = 0; i < 12; i++, seq++)
        {
            var answer = E(seq, Big(256), Verb.Answer);
            Assert.Equal("ok", R(s, answer));
            Settle(s, answer);
        }
        Assert.Equal("backpressure: session", R(s, E(seq, "x")));
    }
    [Fact]
    public void Settled_ordinary_mail_no_one_acks_never_wedges_its_session_but_live_mail_still_backpressures()
    {
        using var s = Open();
        var seq = 1L;
        for (; seq <= 100; seq++)
        {
            var e = E(seq);
            Assert.Equal("ok", R(s, e));
            Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
            Assert.Null(s.Transition(e.Fields.OperationId, 2, new Receipt(S.ProviderAdmitted).Move(S.Processed)));
        }
        var (live, refused) = (0, "ok");
        for (; (refused = R(s, E(seq))) == "ok"; seq++) { live++; }
        Assert.Equal("backpressure: session", refused);
        Assert.InRange(live, 2, 99);
    }

    [Fact]
    // A steer settled at its turn's end stays provider-admitted (never claimed ingested) but is final: its body goes, it leaves the session's
    // quota, it can be acknowledged and collected, so a session steered many times never refuses ordinary mail.
    public void Settled_steers_release_their_body_and_quota_and_can_be_acknowledged_and_collected()
    {
        using var s = Open();
        var steered = new List<Envelope>();
        for (var seq = 1L; seq <= 100; seq++)
        {
            var e = E(seq);
            steered.Add(e);
            Assert.Equal("ok", R(s, e));
            Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
            Assert.Null(s.Transition(e.Fields.OperationId, 2, new Receipt(S.ProviderAdmitted, false, AgentBridge.Inbox.Host.InboxHost.SteerSettled)));
            Assert.Null(s.Load(e.Fields.OperationId));
        }
        Assert.Equal("illegal-transition", s.Transition(steered[0].Fields.OperationId, 3, new Receipt(S.ProviderAdmitted).Move(S.Processed)));
        Assert.Equal(100, s.AckSettled("ls", Verb.Append));
        now += InboxStore.Retention;
        Assert.Equal(100, s.Collect());
    }

    [Fact]
    // #8442: likewise a turn its idle settled without the prompt response: runtime-ingested, idle-settled, final, so it leaves the quota.
    public void Idle_settled_turns_release_their_body_and_quota()
    {
        using var s = Open();
        for (var seq = 1L; seq <= 100; seq++)
        {
            var e = E(seq);
            Assert.Equal("ok", R(s, e));
            Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
            Assert.Null(s.Transition(e.Fields.OperationId, 2, new Receipt(S.ProviderAdmitted).Move(S.RuntimeIngested, Receipt.IdleSettled)));
            Assert.Null(s.Load(e.Fields.OperationId));
        }
    }

    [Fact]
    public void Settled_mail_growing_host_metadata_raises_one_alarm_before_the_cap_backpressures()
    {
        using var s = Open(limits: StoreLimits.Default with { Metadata = 40 * InboxStore.MetaPerOp });
        var alarms = new List<string>();
        s.Alarm = alarms.Add;
        var (seq, refused) = (1L, "ok");
        for (var e = E(seq); (refused = R(s, e)) == "ok"; e = E(++seq))
        {
            Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
            Assert.Null(s.Transition(e.Fields.OperationId, 2, new Receipt(S.ProviderAdmitted).Move(S.Processed)));
        }
        Assert.Equal("backpressure: metadata", refused);
        Assert.Single(alarms);
        Assert.Contains("of its cap", alarms[0]);
    }

    [Fact]
    public void Metadata_reservations_cover_worst_case_rows_and_revisions_are_bounded()
    {
        var (name, reason, n) = (new string('n', InboxStore.MaxNameBytes), new string('r', InboxStore.MaxReasonBytes), 24);
        var agent = new Origin(OriginKind.Agent, name, name);
        using (var s = Open()) { s.Admit(E(1, origin: agent)); }
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        var before = new FileInfo(file).Length;
        long charged;
        using (var s = Open())
        {
            for (var i = 0; i < n; i++)
            {
                var e = E(i + 2, session: name, origin: agent);
                Assert.Equal("ok", R(s, e));
                var id = e.Fields.OperationId;
                for (var revision = 2; revision < InboxStore.MaxRevisions; revision++) { Assert.Null(s.Transition(id, revision - 1, new Receipt(S.Queued, true, reason))); }
                Assert.Equal("revision-limit", s.Transition(id, InboxStore.MaxRevisions - 1, new Receipt(S.Queued, true, reason)));
                Assert.Null(s.Transition(id, InboxStore.MaxRevisions - 1, new Receipt(S.Processed, false, reason)));
                Assert.Equal("illegal-transition", s.Transition(id, InboxStore.MaxRevisions, new Receipt(S.Processed, false, reason)));
            }
            charged = s.Usage().Metadata - InboxStore.MetaPerOp; // #8568: the settled rows' real-size charge still covers their pages
        }
        Assert.InRange(new FileInfo(file).Length - before, 1, charged);
    }

    // #8568: the real-size charge covers the pages of short settled mail too, the common case it reprices.
    [Fact]
    public void The_real_size_charge_covers_the_pages_short_settled_mail_writes()
    {
        using (var s = Open()) { s.Admit(E(1)); }
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        var before = new FileInfo(file).Length;
        long charged;
        using (var s = Open(limits: StoreLimits.Default with { Wal = 1L << 30, WalBackpressure = 1L << 30, CheckpointAbove = 1L << 30, SessionBytes = 64L << 20 }))
        {
            for (var i = 0; i < 600; i++)
            {
                var e = E(i + 2, session: $"s{i % 7}");
                Assert.Equal("ok", R(s, e));
                Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
                Assert.Null(s.Transition(e.Fields.OperationId, 2, new Receipt(S.ProviderAdmitted).Move(S.Processed)));
            }
            charged = s.Usage().Metadata - InboxStore.MetaPerOp;
            s.Pragma("wal_checkpoint(TRUNCATE)");
        }
        Assert.InRange(new FileInfo(file).Length - before, 1, charged);
    }

    [Fact]
    public void Db_admission_charges_wal_resident_pages_and_outstanding_reservations()
    {
        var limits = StoreLimits.Default with { Db = InboxStore.BootstrapDb + (992L << 10) }; // the same headroom above the bootstrap charge as before
        using var s = Open(limits: limits);
        var n = 0;
        while (n < 40 && R(s, E(n + 1, Big(64))) == "ok") { n++; }
        s.Pragma("wal_checkpoint(TRUNCATE)");
        var u = s.Usage();
        Assert.True(n > 0 && u.Db <= limits.Db && u.ReservedPayload + u.ReservedMetadata > 0, $"{n} {u}");
    }

    [Fact]
    public void Db_admission_charges_page_rounded_bodies_and_split_pages()
    {
        var limits = StoreLimits.Default with { Db = 8_442_657 };
        using var s = Open(limits: limits);
        var (name, agent) = (new string('n', InboxStore.MaxNameBytes - 3), new Origin(OriginKind.Agent, new string('h', InboxStore.MaxNameBytes), null));
        for (var i = 0; i < 12; i++)
        {
            var e = E(i + 1, Big(256), session: $"{i:D3}{name}", origin: agent);
            for (var k = InboxStore.MaxEnvelopeBytes; R(s, e = Envelope.Create(e.Fields with { CorrelationId = new string('c', k) }, agent)) == "field-too-long"; k -= 8) { }
        }
        Assert.InRange(s.Usage().Db, 1, limits.Db);
    }

    [Fact]
    public void Receipt_history_growth_stays_reserved_so_it_cannot_take_promised_answer_capacity()
    {
        var limits = StoreLimits.Default with { Db = InboxStore.BootstrapDb + (992L << 10) }; // the same headroom above the bootstrap charge as before
        using var s = Open(limits: limits);
        var (name, reason) = (new string('n', InboxStore.MaxNameBytes), new string('r', InboxStore.MaxReasonBytes));
        var agent = new Origin(OriginKind.Agent, name, name);
        var ops = Enumerable.Range(1, 24).Select(i => E(i, session: name, origin: agent)).TakeWhile(e => R(s, e) == "ok").ToList();
        Assert.NotEmpty(ops);
        foreach (var id in ops.Select(e => e.Fields.OperationId))
        {
            for (var revision = 1; revision < InboxStore.MaxRevisions; revision++)
            {
                Assert.Null(s.Transition(id, revision, revision + 1 < InboxStore.MaxRevisions ? new Receipt(S.Queued, true, reason) : new Receipt(S.Processed, false, reason)));
            }
        }
        var answer = E(1, Big(256), Verb.Answer, session: name);
        Assert.Equal("ok", R(s, Envelope.Create(answer.Fields with { StreamId = Guid.NewGuid() }, Person)));
        Assert.InRange(s.Usage().Db, 1, limits.Db);
    }

    [Fact]
    public void Acking_a_cancel_leaves_the_charged_db_unchanged_so_answers_stay_admissible()
    {
        var limits = StoreLimits.Default with { Db = InboxStore.BootstrapDb + (992L << 10) }; // the same headroom above the bootstrap charge as before
        using var s = Open(limits: limits);
        var cancels = new[] { E(1, "", Verb.CancelTurn), E(2, "", Verb.CancelTurn) };
        Assert.All(cancels, c => Assert.Equal("ok", R(s, c)));
        var seq = 3;
        while (R(s, E(seq)) == "ok") { seq++; }
        Assert.InRange(seq, 4, 120);
        var before = s.Usage().Db;
        foreach (var c in cancels)
        {
            Assert.Null(s.Transition(c.Fields.OperationId, 1, new Receipt(S.CancelRequested).Move(S.Cancelled)));
            Assert.True(s.AckOutcome(c.Fields.OperationId, c.Fingerprint, 2));
        }
        Assert.InRange(s.Usage().Db, 1, before);
        Assert.Equal("ok", R(s, E(seq, "a", Verb.Answer)));
    }

    [Fact]
    public void Transitions_never_raise_the_charged_db_even_when_receipt_pages_split_in_many_stores()
    {
        var reason = new string('r', InboxStore.MaxReasonBytes);
        var stores = Enumerable.Range(0, 32).Select(i => Open($"a{i}")).ToList();
        try
        {
            var first = stores.Select((s, i) => { var e = E(1, account: $"a{i}"); Assert.Equal("ok", R(s, e)); return e.Fields.OperationId; }).ToList();
            for (var to = 2; to < InboxStore.MaxRevisions; to++)
            {
                var before = stores[0].Usage().Db;
                for (var i = 0; i < stores.Count; i++) { Assert.Null(stores[i].Transition(first[i], to - 1, new Receipt(S.Queued, true, reason))); }
                Assert.InRange(stores[0].Usage().Db, 1, before);
            }
        }
        finally { stores.ForEach(s => s.Dispose()); }
    }

    [Fact]
    public void Freed_body_pages_absorb_restored_reservations_in_the_db_check()
    {
        using var s = Open();
        var appends = Enumerable.Range(1, 4).Select(i => E(i, Big(256))).ToList();
        Assert.All(appends, e => Assert.Equal("ok", R(s, e)));
        appends.ForEach(e => Settle(s, e));
        var (append, small, answer) = (E(5), E(6, new string('a', 4064), Verb.Answer), E(7, Big(256), Verb.Answer));
        Assert.Equal(["ok", "ok", "ok"], new[] { R(s, append), R(s, small), R(s, answer) });
        foreach (var (e, next) in new[] { (append, new Receipt(S.Queued, true, "r")), (small, new(S.Withdrawn)), (answer, new(S.Withdrawn)) })
        {
            var before = s.Usage().Db;
            Assert.Null(s.Transition(e.Fields.OperationId, 1, next));
            Assert.InRange(s.Usage().Db, 1, before);
        }
        Assert.Equal("ok", R(s, E(8, "", Verb.CancelTurn)));
    }

    [Fact]
    public void Acking_protected_progress_never_raises_the_charged_metadata_past_the_cap()
    {
        var limits = StoreLimits.Default with { Metadata = 9 * InboxStore.MetaPerOp };
        using var s = Open(limits: limits);
        var answer = E(2, "a", Verb.Answer);
        Assert.Equal(["ok", "ok"], new[] { R(s, E(1)), R(s, answer) });
        Settle(s, answer);
        var u = s.Usage();
        Assert.True(u.Metadata + u.ReservedMetadata <= limits.Metadata, u.ToString());
        Assert.Equal(["backpressure: metadata", "ok"], new[] { R(s, E(3)), R(s, E(3, "b", Verb.Answer)) });
    }

    [Fact]
    public void An_empty_cancel_stores_no_body_so_ordinary_work_cannot_strand_it()
    {
        using var s = Open(limits: StoreLimits.Default with { Payload = 2 * (InboxStore.MaxPayloadBytes + 28) + 30 });
        var cancel = E(2, "", Verb.CancelTurn);
        Assert.Equal(["ok", "ok"], new[] { R(s, E(1)), R(s, cancel) });
        Assert.Equal(0, s.Load(cancel.Fields.OperationId)!.Fields.Payload.Length);
    }

    [Fact]
    public void Worst_case_admissions_and_progress_stay_within_their_wal_reservations()
    {
        using var s = Open(limits: StoreLimits.Default with { Wal = 1L << 30, WalBackpressure = 1L << 30, CheckpointAbove = 1L << 30 });
        var wal = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single() + "-wal";
        long Grow(Action write) { var before = File.Exists(wal) ? new FileInfo(wal).Length : 0; write(); return new FileInfo(wal).Length - before; }
        var (name, reason) = (new string('n', InboxStore.MaxNameBytes - 3), new string('r', InboxStore.MaxReasonBytes));
        var agent = new Origin(OriginKind.Agent, name + "nnn", name + "nnn");
        for (var i = 0; i < 6; i++)
        {
            var e = E(i + 1, Big(256), session: $"{i:D3}{name}", origin: agent);
            Assert.InRange(Grow(() =>
            {
                for (var k = InboxStore.MaxEnvelopeBytes; R(s, e = Envelope.Create(e.Fields with { CorrelationId = new string('c', k) }, agent)) != "ok"; k -= 8) { }
            }), 1, InboxStore.AdmissionWal);
            var id = e.Fields.OperationId;
            for (var revision = 1; revision < InboxStore.MaxRevisions; revision++)
            {
                var next = revision + 1 < InboxStore.MaxRevisions ? new Receipt(S.Queued, true, reason) : new Receipt(S.Processed, false, reason);
                Assert.InRange(Grow(() => Assert.Null(s.Transition(id, revision, next))), 1, InboxStore.ProgressWal);
            }
            Assert.InRange(Grow(() => Assert.True(s.AckOutcome(id, e.Fingerprint, InboxStore.MaxRevisions))), 1, InboxStore.ProgressWal);
        }
    }

    // F1 (98fd571f): one full migration batch of worst-case rows (largest envelope) stays inside the maintenance WAL reservation.
    [Fact]
    public void A_worst_case_migration_batch_stays_within_the_maintenance_wal_reservation()
    {
        var loose = StoreLimits.Default with { Wal = 1L << 30, WalBackpressure = 1L << 30, CheckpointAbove = 1L << 30, SessionBytes = 64L << 20 };
        using (var s = Open(limits: loose))
        {
            var k = InboxStore.MaxEnvelopeBytes;
            for (var i = 0; i < InboxStore.MigrationBatch; i++)
            {
                var e = E(i + 1, session: $"s{i % 4}");
                while (R(s, Envelope.Create(e.Fields with { CorrelationId = new string('c', k) }, e.Origin)) is not "ok" and var why)
                { Assert.Equal("field-too-long", why); k -= 8; }
            }
        }
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE keeper_submissions; UPDATE operations SET meta_bytes = 1; PRAGMA user_version=1;";
            cmd.ExecuteNonQuery();
        } // the last connection closing checkpoints and removes the WAL
        Assert.False(File.Exists(file + "-wal") && new FileInfo(file + "-wal").Length > 0);
        using var migrated = Open(limits: loose);
        Assert.Equal(((object)6L, InboxStore.MigrationBatch * InboxStore.MetaPerOp), (migrated.Pragma("user_version"), migrated.Usage().Metadata));
        Assert.InRange(new FileInfo(file + "-wal").Length, 1, InboxStore.MaintenanceWal);
    }

    [Fact]
    public void Opening_a_new_account_store_reserves_its_bootstrap_growth_under_the_host_gate_first()
    {
        using (var a = Open("A")) { a.Admit(E(1, account: "A")); }
        var db = new FileInfo(Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single()).Length;
        var tight = StoreLimits.Default with { Db = db + InboxStore.BootstrapDb - 1 };
        Assert.Equal("backpressure: db", Assert.Throws<StoreBackpressureException>(() => Open("B", tight)).Message);
        Assert.Equal("backpressure: shm", Assert.Throws<StoreBackpressureException>(() => Open("B", StoreLimits.Default with { Shm = 0 })).Message);
        Assert.Single(Directory.GetDirectories(root));
        long baseline;
        using (var a = Open("A", tight)) { baseline = a.Usage().Db; }
        using var c = Open("C");
        var u = c.Usage();
        Assert.True(u.Db - baseline <= InboxStore.BootstrapDb && u.Wal <= InboxStore.BootstrapWal && u.Shm <= InboxStore.ShmPerStore, u.ToString());
    }
}
