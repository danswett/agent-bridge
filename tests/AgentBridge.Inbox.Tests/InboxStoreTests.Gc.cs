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

    // One full GC batch of worst-case rows (largest envelope, every revision with the longest reason), then its vacuum step, stays inside the
    // maintenance WAL reservation; more than a batch is collected across batches, and the store's metadata and outbox are released.
    [Fact]
    public void Collection_runs_in_batches_inside_the_maintenance_wal_reservation()
    {
        var loose = StoreLimits.Default with { Wal = 1L << 30, WalBackpressure = 1L << 30, CheckpointAbove = 1L << 30, SessionBytes = 64L << 20 };
        using var s = Open(limits: loose);
        var reason = new string('r', InboxStore.MaxReasonBytes);
        var k = InboxStore.MaxEnvelopeBytes;
        void Settle(int i, bool worst)
        {
            var e = E(i + 1, session: $"s{i % 4}");
            if (worst)
            {
                while (R(s, e = Envelope.Create(e.Fields with { CorrelationId = new string('c', k) }, e.Origin)) is not "ok" and var why)
                { Assert.Equal("field-too-long", why); k -= 8; }
            }
            else { Assert.Equal("ok", R(s, e)); }
            var id = e.Fields.OperationId;
            for (var revision = 1; revision < InboxStore.MaxRevisions; revision++)
            {
                var next = revision + 1 < InboxStore.MaxRevisions ? new Receipt(S.Queued, true, reason) : new Receipt(S.Processed, false, reason);
                Assert.Null(s.Transition(id, revision, next));
            }
            Assert.True(s.AckOutcome(id, e.Fingerprint, InboxStore.MaxRevisions));
        }
        for (var i = 0; i < InboxStore.MigrationBatch; i++) { Settle(i, true); }
        now += InboxStore.Retention;
        s.Pragma("wal_checkpoint(TRUNCATE)");
        var wal = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single() + "-wal";
        Assert.Equal(InboxStore.MigrationBatch, s.Collect());
        Assert.InRange(new FileInfo(wal).Length, 1, InboxStore.MaintenanceWal);

        var more = 2 * InboxStore.MigrationBatch + 3;
        for (var i = 0; i < more; i++) { Settle(InboxStore.MigrationBatch + i, false); }
        now += InboxStore.Retention;
        Assert.Equal(more, s.Collect());
        Assert.Equal((0L, 0), (s.Usage().Metadata, s.Outbox(0).Count));
    }
}
