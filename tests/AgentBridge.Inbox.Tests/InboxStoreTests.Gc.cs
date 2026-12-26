using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// §4 result retention and GC (B): final evidence is deleted only once acknowledged AND 24 h past settlement; dedup outlives it.
public sealed partial class InboxStoreTests
{
    [Fact]
    public void A_result_is_collected_only_once_acked_and_a_day_past_settlement_and_its_duplicate_stays_closed()
    {
        var (a, b) = (E(1), E(2));
        var (ia, ib) = (a.Fields.OperationId, b.Fields.OperationId);
        using (var s = Open())
        {
            s.Admit(a);
            s.Admit(b);
            Assert.Null(s.Transition(ia, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
            Assert.Null(s.Transition(ib, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
            Assert.True(s.AckOutcome(ib, b.Fingerprint, 2));
            now += InboxStore.Retention - TimeSpan.FromSeconds(1);
            Assert.Equal(0, s.Collect());
            now += TimeSpan.FromSeconds(1);
            Assert.Equal(1, s.Collect()); // b only: a's result is unacknowledged
            Assert.Null(s.Outcome(ib));
            Assert.Null(s.Sent(ib));
            Assert.Empty(s.History(ib));
            Assert.DoesNotContain(s.Outbox(0), o => o.Op == ib);
            Assert.False(s.AckOutcome(ib, b.Fingerprint, 2)); // not retained: nothing to acknowledge, no operation created
            Assert.Equal("sequence-closed", R(s, b));
            Assert.Null(s.Outcome(ib));
        }
        now += TimeSpan.FromDays(3);
        using (var s = Open())
        {
            Assert.Equal(0, s.Collect()); // an unacknowledged result outlives retention, through a restart
            Assert.Equal((S.Withdrawn, 2L, false), (s.Outcome(ia)!.Value.Receipt.State, s.Outcome(ia)!.Value.Revision, s.Outcome(ia)!.Value.Acked));
            Assert.Equal(S.Withdrawn, s.Admit(a).Receipt!.State);
            Assert.False(s.AckOutcome(ia, new string('0', 64), 2));
            Assert.Equal(0, s.Collect());
            Assert.True(s.AckOutcome(ia, a.Fingerprint, 2)); // the lost ack, replayed
            Assert.Equal(1, s.Collect());
            Assert.Equal("sequence-closed", R(s, a));
            Assert.Equal("ok", R(s, E(3)));
            Assert.Equal(InboxStore.MetaPerOp, s.Usage().Metadata);
            Assert.Single(s.Outbox(0));
        }
    }

    [Fact]
    public void A_live_or_young_acked_result_is_never_collected()
    {
        using var s = Open();
        var (live, young) = (E(1), E(2));
        s.Admit(live);
        s.Admit(young);
        now += TimeSpan.FromDays(2);
        Assert.Null(s.Transition(young.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
        Assert.True(s.AckOutcome(young.Fields.OperationId, young.Fingerprint, 2));
        now += InboxStore.Retention - TimeSpan.FromMinutes(1); // the live one was admitted days ago; the young one settled under a day ago
        Assert.Equal(0, s.Collect());
        Assert.Equal(S.Queued, s.Outcome(live.Fields.OperationId)!.Value.Receipt.State);
        Assert.True(s.Outcome(young.Fields.OperationId)!.Value.Acked);
    }

    // #8568: the host's sweep acknowledges every settled row in its own custody, of any session and verb, so a session's last reply (never
    // followed by another that would ack it) and its cancels stop holding the session's reserve and become collectable after retention.
    [Fact]
    public void The_host_sweep_acks_every_settled_row_of_any_session_and_verb_and_they_are_collected_after_retention()
    {
        using var s = Open();
        var (last, cancel, live) = (E(1, session: "s1"), E(2, text: "", verb: Verb.CancelTurn, session: "s2"), E(3, session: "s3"));
        Assert.All(new[] { last, cancel, live }, e => Assert.Equal("ok", R(s, e)));
        Assert.Null(s.Transition(last.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
        Assert.Null(s.Transition(cancel.Fields.OperationId, 1, new Receipt(S.CancelRequested).Move(S.RejectedStale)));
        var reserved = s.Usage().ReservedMetadata;

        Assert.Equal(2, s.AckAllSettled());
        Assert.Equal(0, s.AckAllSettled()); // idempotent
        Assert.True(s.Outcome(last.Fields.OperationId)!.Value.Acked);
        Assert.True(s.Outcome(cancel.Fields.OperationId)!.Value.Acked);
        Assert.False(s.Outcome(live.Fields.OperationId)!.Value.Acked); // live work is never acknowledged
        Assert.True(s.Usage().ReservedMetadata < reserved); // s1's reserve is let go; s3 keeps its own

        now += InboxStore.Retention;
        Assert.Equal(2, s.Collect());
        Assert.Equal(InboxStore.MetaPerOp, s.Usage().Metadata);
    }

    // #8585 review (GwuvN): a settled steer stays provider-admitted but is final, so the host's sweep acknowledges and collects it too; a
    // steer still dispatching is live and stays.
    [Fact]
    public void The_host_sweep_acks_a_settled_steer_and_leaves_a_live_one()
    {
        using var s = Open();
        var (settled, live) = (E(1, session: "s1"), E(2, session: "s2"));
        Assert.All(new[] { settled, live }, e => Assert.Equal("ok", R(s, e)));
        foreach (var e in new[] { settled, live }) { Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted))); }
        Assert.Null(s.Transition(settled.Fields.OperationId, 2, new Receipt(S.ProviderAdmitted, false, AgentBridge.Inbox.Host.InboxHost.SteerSettled)));

        Assert.Equal(1, s.AckAllSettled());
        Assert.True(s.Outcome(settled.Fields.OperationId)!.Value.Acked);
        Assert.False(s.Outcome(live.Fields.OperationId)!.Value.Acked);
        now += InboxStore.Retention;
        Assert.Equal(1, s.Collect());
    }

    // #8568: a launch's first prompt is only held when the store has room for one new session's append (with the session's protected reserve),
    // so a host at its metadata cap refuses the launch instead of answering Started for a session whose instructions can never arrive.
    [Fact]
    public void Headroom_names_the_component_a_new_sessions_first_append_would_exceed_and_frees_once_gc_has_run()
    {
        var fresh = InboxStore.MetaPerOp + InboxStore.ReserveMetadata;
        using var s = Open(limits: StoreLimits.Default with { Metadata = fresh });
        Assert.Null(s.Headroom(64));
        var first = E(1, session: "s1");
        Assert.Equal("ok", R(s, first));
        Assert.Equal("backpressure: metadata", s.Headroom(64));
        Assert.Equal("backpressure: metadata", R(s, E(2, session: "s2")));
        Assert.Null(s.Transition(first.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
        Assert.Equal(1, s.AckAllSettled());
        Assert.Equal("backpressure: metadata", s.Headroom(64)); // acked, but its evidence stays charged until retention
        now += InboxStore.Retention;
        Assert.Equal(1, s.Collect());
        Assert.Null(s.Headroom(64));
        Assert.Equal("ok", R(s, E(2, session: "s2")));
    }

    // #8585 review: Headroom checks the DB cap Refusal checks (the new session's paged first append, its rows and its protected DB reserve),
    // so a store at its DB cap refuses the hold too, instead of a Started session whose append is refused.
    [Fact]
    public void Headroom_refuses_on_the_db_cap_as_the_first_append_would()
    {
        long db;
        using (var s = Open()) { db = s.Usage().Db; }
        using var tight = Open(limits: StoreLimits.Default with { Db = db + 4096 });
        Assert.Equal("backpressure: db", tight.Headroom(64));
        Assert.Equal("backpressure: db", R(tight, E(1, session: "s1")));
    }

    // #8585 review: room for one new session is not room for two; prompts held together are summed, so neither can claim the other's room.
    [Fact]
    public void Headroom_sums_every_prompt_so_two_new_sessions_cannot_share_one_sessions_room()
    {
        var one = InboxStore.MetaPerOp + InboxStore.ReserveMetadata;
        using var s = Open(limits: StoreLimits.Default with { Metadata = one });
        Assert.Null(s.Headroom(64));
        Assert.Equal("backpressure: metadata", s.Headroom(64, 64));
    }

    // Every GC transaction (each batch and each vacuum step) stays inside the maintenance WAL reservation in the worst layout: largest envelopes,
    // every revision with the longest reason, written round-robin so each operation's history and outbox rows are spread across the pages every
    // other operation wrote, and a third of the results left unacknowledged so the vacuum steps must move live pages. Measured per transaction
    // with no checkpoint in between, so WAL growth is exactly the frames each wrote.
    [Fact]
    public void Every_gc_transaction_stays_inside_the_maintenance_wal_reservation_with_interleaved_rows()
    {
        var loose = StoreLimits.Default with { Wal = 1L << 30, WalBackpressure = 1L << 30, CheckpointAbove = 1L << 30, SessionBytes = 64L << 20 };
        using var s = Open(limits: loose);
        var (reason, k, n) = (new string('r', InboxStore.MaxReasonBytes), InboxStore.MaxEnvelopeBytes, 12 * InboxStore.GcBatch);
        var ops = new List<Envelope>();
        for (var i = 0; i < n; i++)
        {
            var e = E(i + 1, session: $"s{i % 4}");
            while (R(s, e = Envelope.Create(e.Fields with { CorrelationId = new string('c', k) }, e.Origin)) is not "ok" and var why)
            { Assert.Equal("field-too-long", why); k -= 8; }
            ops.Add(e);
        }
        for (var revision = 1; revision < InboxStore.MaxRevisions; revision++)
        {
            var next = revision + 1 < InboxStore.MaxRevisions ? new Receipt(S.Queued, true, reason) : new Receipt(S.Processed, false, reason);
            foreach (var e in ops) { Assert.Null(s.Transition(e.Fields.OperationId, revision, next)); }
        }
        for (var i = 0; i < n; i++) { if (i % 3 != 2) { Assert.True(s.AckOutcome(ops[i].Fields.OperationId, ops[i].Fingerprint, InboxStore.MaxRevisions)); } }
        now += InboxStore.Retention;
        s.Pragma("wal_checkpoint(TRUNCATE)");
        var wal = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single() + "-wal";
        var (last, steps) = (0L, new List<(string Point, long Bytes)>());
        s.Fault = point => { var size = new FileInfo(wal).Length; steps.Add((point, size - last)); last = size; };
        var collected = s.Collect();
        s.Fault = null;
        Assert.Equal(n - n / 3, collected);
        Assert.Equal(collected / InboxStore.GcBatch, steps.Count(x => x.Point == "gc-batch"));
        Assert.Contains(steps, x => x.Point == "gc-vacuum" && x.Bytes > 0);
        Assert.All(steps, x => Assert.InRange(x.Bytes, 0, InboxStore.MaintenanceWal));
        Assert.InRange(s.Usage().Metadata, 1, n / 3 * InboxStore.MetaPerOp - 1); // real size: the names here are short
        Assert.Equal(n / 3 * InboxStore.MaxRevisions, s.Outbox(0).Count);
    }

    // #6696: the store's disk is bounded and flat. It writes only the db, its WAL and SHM, each within its cap, and no audit export or
    // GC/migration scratch file (§4 caps those at 8 and 32 MiB; the store has neither). A second identical cycle reuses the first's pages.
    [Fact]
    public void Repeated_fill_and_collect_cycles_leave_only_the_db_wal_and_shm_within_their_caps_and_do_not_grow()
    {
        var sizes = new List<long>();
        for (var cycle = 0; cycle < 2; cycle++)
        {
            using (var s = Open())
            {
                var ops = Enumerable.Range(1, 4 * InboxStore.GcBatch).Select(i => E(cycle * 10_000 + i, session: $"s{i % 4}"))
                    .Select(e => Envelope.Create(e.Fields with { CorrelationId = new string('c', 512) }, e.Origin)).ToList();
                Assert.All(ops, e => Assert.Equal("ok", R(s, e)));
                foreach (var e in ops)
                {
                    Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
                    Assert.True(s.AckOutcome(e.Fields.OperationId, e.Fingerprint, 2));
                }
                now += InboxStore.Retention;
                Assert.Equal(ops.Count, s.Collect());
                var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
                Assert.True(files.All(f => Path.GetFileName(f) is "inbox.db" or "inbox.db-wal" or "inbox.db-shm"), string.Join(", ", files));
                long Size(string suffix) => files.Where(f => f.EndsWith("inbox.db" + suffix, StringComparison.Ordinal)).Sum(f => new FileInfo(f).Length);
                Assert.True(Size("") <= StoreLimits.Default.Db && Size("-wal") <= StoreLimits.Default.Wal && Size("-shm") <= StoreLimits.Default.Shm,
                    $"db={Size("")} wal={Size("-wal")} shm={Size("-shm")}");
                s.Pragma("wal_checkpoint(TRUNCATE)");
                sizes.Add(new FileInfo(Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single()).Length);
            }
        }
        Assert.True(sizes[1] <= sizes[0], string.Join(" -> ", sizes));
    }

    // #8568: a settled row is charged at its real size. Worst-case strings and twelve longest-reason revisions price within the short names of
    // MetaPerOp; a short settled message prices far under it; a live one keeps the worst case.
    [Fact]
    public void A_settled_operation_is_charged_its_real_row_size_and_a_live_one_the_worst_case()
    {
        using var s = Open();
        var (settled, live) = (E(1), E(2));
        Assert.Equal("ok", R(s, settled));
        Assert.Equal("ok", R(s, live));
        Assert.Equal(2 * InboxStore.MetaPerOp, s.Usage().Metadata);
        Assert.Null(s.Transition(settled.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
        Assert.InRange(s.Usage().Metadata - InboxStore.MetaPerOp, 1, InboxStore.MetaPerOp / 4);
    }

    // Rows settled before the real-size charge still hold MetaPerOp; the sweep reprices them, and never a live row.
    [Fact]
    public void The_sweep_reprices_rows_settled_at_the_worst_case_and_leaves_live_rows_alone()
    {
        using var s = Open();
        var ops = Enumerable.Range(1, InboxStore.MigrationBatch + 3).Select(i => E(i)).ToList();
        Assert.All(ops, e => Assert.Equal("ok", R(s, e)));
        foreach (var e in ops.Skip(1)) { Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn))); }
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False"))
        {
            raw.Open();
            using var c = raw.CreateCommand();
            c.CommandText = $"UPDATE operations SET meta_bytes = {InboxStore.MetaPerOp}";
            c.ExecuteNonQuery();
        }
        Assert.Equal(ops.Count * InboxStore.MetaPerOp, s.Usage().Metadata);
        Assert.Equal(0, s.Collect());
        var after = s.Usage().Metadata - InboxStore.MetaPerOp; // the live first row keeps the worst case
        Assert.InRange(after, 1, (ops.Count - 1) * InboxStore.MetaPerOp / 4);
        Assert.Equal(0, s.Collect());
        Assert.Equal(after + InboxStore.MetaPerOp, s.Usage().Metadata); // repricing settles once
    }

    // #8593 review (Hgf6K): a full batch of settled rows whose real size is not below what they hold is never matched again, so the sweep ends.
    [Fact]
    public async Task The_sweep_ends_when_a_batch_of_settled_rows_cannot_be_repriced_lower()
    {
        using var s = Open();
        var ops = Enumerable.Range(1, InboxStore.MigrationBatch + 1).Select(i => E(i)).ToList();
        Assert.All(ops, e => Assert.Equal("ok", R(s, e)));
        foreach (var e in ops) { Assert.Null(s.Transition(e.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn))); }
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False"))
        {
            raw.Open();
            using var c = raw.CreateCommand();
            c.CommandText = $"UPDATE receipts SET reason = '{new string('r', (int)InboxStore.MetaPerOp)}'; UPDATE operations SET meta_bytes = {InboxStore.MetaPerOp}";
            c.ExecuteNonQuery();
        }
        var sweep = Task.Run(s.Collect);
        Assert.Same(sweep, await Task.WhenAny(sweep, Task.Delay(TimeSpan.FromSeconds(30))));
        await sweep;
        Assert.Equal(ops.Count * InboxStore.MetaPerOp, s.Usage().Metadata);
    }

    // #8593 review (G8UX5): a settled steer stays provider-admitted but is final, so settling it charges its real size and the sweep
    // reprices one settled at the worst case, as any other final row.
    [Fact]
    public void A_settled_steer_is_charged_its_real_size_when_it_settles_and_by_the_sweep()
    {
        using var s = Open();
        var steer = E(1);
        Assert.Equal("ok", R(s, steer));
        Assert.Null(s.Transition(steer.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted)));
        Assert.Equal(InboxStore.MetaPerOp, s.Usage().Metadata);
        Assert.Null(s.Transition(steer.Fields.OperationId, 2, new Receipt(S.ProviderAdmitted, false, AgentBridge.Inbox.Host.InboxHost.SteerSettled)));
        var real = s.Usage().Metadata;
        Assert.InRange(real, 1, InboxStore.MetaPerOp / 4);
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False"))
        {
            raw.Open();
            using var c = raw.CreateCommand();
            c.CommandText = $"UPDATE operations SET meta_bytes = {InboxStore.MetaPerOp}";
            c.ExecuteNonQuery();
        }
        Assert.Equal(0, s.Collect());
        Assert.Equal(real, s.Usage().Metadata);
    }

    // #8568 item 4: the person's clear-ended deletes an ended session's operations (live ones too, past one GC batch) and its ownership row, and
    // leaves a live session and every stream's dedup alone.
    [Fact]
    public void Clearing_ended_sessions_deletes_their_rows_and_ownership_and_keeps_dedup_and_live_sessions()
    {
        using var s = Open();
        var ended = Enumerable.Range(1, InboxStore.GcBatch + 2).Select(i => E(i, session: "s1")).ToList();
        var live = E(ended.Count + 1, session: "s2");
        Assert.All(ended.Append(live), e => Assert.Equal("ok", R(s, e)));
        Assert.Null(s.Transition(ended[0].Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
        Assert.Null(s.SetOwner("s1", InputOwner.Legacy, InputOwner.Inbox));
        Assert.Null(s.SetOwner("s3", InputOwner.Legacy, InputOwner.Inbox));
        Assert.Equal(new (string, int)[] { ("s1", ended.Count), ("s2", 1), ("s3", 0) }, s.HeldSessions());

        Assert.Equal(ended.Count, s.ClearSessions([("s1", s.OpsOf("s1")), ("s3", [])], _ => true));
        Assert.Equal(new (string, int)[] { ("s2", 1) }, s.HeldSessions());
        Assert.Equal(InputOwner.Legacy, s.OwnerOf("s1"));
        Assert.Equal(InboxStore.MetaPerOp, s.Usage().Metadata);
        Assert.Equal(S.Queued, s.Outcome(live.Fields.OperationId)!.Value.Receipt.State);
        Assert.Equal("sequence-closed", R(s, ended[^1]));
    }

    // #8593 P1-1: work admitted while clear-ended runs was never previewed, so it is never deleted; a session that comes back keeps the rest.
    [Fact]
    public void Clearing_a_session_keeps_work_admitted_after_the_preview()
    {
        using var s = Open();
        var held = Enumerable.Range(1, InboxStore.GcBatch + 2).Select(i => E(i, session: "s1")).ToList();
        Assert.All(held, e => Assert.Equal("ok", R(s, e)));
        Envelope? late = E(held.Count + 1, session: "s1");
        var id = late.Fields.OperationId;
        s.Fault = point => { if (point == "gc-batch" && late is { } e) { late = null; Assert.Equal("ok", R(s, e)); } };
        Assert.Equal(InboxStore.GcBatch, s.ClearSessions([("s1", s.OpsOf("s1"))], _ => late is not null));
        Assert.Equal(S.Queued, s.Outcome(id)!.Value.Receipt.State);
        Assert.Equal(new (string, int)[] { ("s1", 3) }, s.HeldSessions());
    }
}