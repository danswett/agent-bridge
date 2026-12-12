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
            using var mutex = new Mutex(false, InboxStore.HostMutexName(Path.GetFullPath(root)));
            mutex.WaitOne();
            held.Set();
            release.Wait();
            mutex.ReleaseMutex();
        });
        holder.Start();
        held.Wait();
        var id = a.Fields.OperationId;
        var writers = new Task[] { Task.Run(() => s.Admit(E(2))), Task.Run(() => s.Transition(id, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted))),
            Task.Run(() => s.AckOutcome(id, a.Fingerprint, 2)) };
        var all = Task.WhenAll(writers);
        Assert.NotSame(all, await Task.WhenAny(all, Task.Delay(300)));
        release.Set();
        await all.WaitAsync(TimeSpan.FromSeconds(10));
        holder.Join();
    }

    [Fact]
    public async Task A_blocked_reader_backpressures_admission_and_progress_waits_for_the_retried_checkpoint_without_loss()
    {
        var limits = StoreLimits.Default with { Wal = 1088L << 10, WalBackpressure = 1L << 20, CheckpointAbove = 256L << 10 };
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
    public void Protected_answer_bytes_are_reserved_against_the_host_caps_before_ordinary_work()
    {
        using var s = Open(limits: StoreLimits.Default with { Payload = 1L << 20 });
        Assert.Equal(["ok", "backpressure: payload", "ok", "ok", "backpressure: payload"], new[] { R(s, E(1, Big(256))), R(s, E(2, Big(256))),
            R(s, E(2, Big(250), Verb.Answer)), R(s, E(3, Big(250), Verb.Answer)), R(s, E(4, "x", session: "other")) });
    }

    [Fact]
    public void The_session_ceiling_counts_progress_and_retained_progress_evidence_and_cancels_carry_no_body()
    {
        using var s = Open();
        var seq = 1L;
        Assert.Equal(["cancel-body", "ok"], new[] { R(s, E(seq, "x", Verb.CancelTurn)), R(s, E(seq++, "", Verb.CancelTurn)) });
        while (R(s, E(seq, Big(256))) == "ok") { seq++; }
        var (cycles, refused) = (0, "ok");
        for (; cycles < 100; cycles++, seq++)
        {
            var answer = E(seq, Big(200), Verb.Answer);
            if ((refused = R(s, answer)) != "ok") { break; }
            Settle(s, answer);
        }
        Assert.Equal("backpressure: session", refused);
        Assert.InRange(cycles, 2, 99);
    }

    [Fact]
    public void Metadata_reservations_cover_worst_case_rows_and_revisions_are_bounded()
    {
        var (name, reason, n) = (new string('n', InboxStore.MaxNameBytes), new string('r', InboxStore.MaxReasonBytes), 24);
        var agent = new Origin(OriginKind.Agent, name, name);
        using (var s = Open()) { s.Admit(E(1, origin: agent)); }
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        var before = new FileInfo(file).Length;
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
        }
        Assert.InRange(new FileInfo(file).Length - before, 1, n * InboxStore.MetaPerOp);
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
        using (Open("A", tight)) { }
        using var c = Open("C");
        var u = c.Usage();
        Assert.True(u.Db - db <= InboxStore.BootstrapDb && u.Wal <= InboxStore.BootstrapWal && u.Shm <= InboxStore.ShmPerStore, u.ToString());
    }
}
