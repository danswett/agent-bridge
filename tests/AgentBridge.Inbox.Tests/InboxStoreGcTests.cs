using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// §4 GC: acked AND 24 h past settlement, never one without the other; bounded batches; the watermark outlives the rows.
public sealed partial class InboxStoreTests
{
    [Fact]
    public void Collect_deletes_only_acked_results_past_retention_and_keeps_their_sequences_closed()
    {
        var t = now;
        using var s = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => t) : InboxStore.Open(root, "acct", () => t, (key, _) => key);
        var acked = Enumerable.Range(1, InboxStore.CollectBatch + 8).Select(i => E(i)).ToArray();
        var (unacked, live) = (E(acked.Length + 1), E(acked.Length + 2));
        foreach (var e in acked.Append(unacked).Append(live)) { Assert.Equal("ok", R(s, e)); }
        foreach (var e in acked) { Settle(s, e); }
        Assert.Null(s.Transition(unacked.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
        var before = s.Usage().Metadata;

        t = now + InboxStore.Retention - TimeSpan.FromTicks(1);
        Assert.Equal(0, s.Collect());
        t = now + InboxStore.Retention;
        Assert.Equal([InboxStore.CollectBatch, 8, 0], new[] { s.Collect(), s.Collect(), s.Collect() });

        Assert.All(acked, e => Assert.Equal((null, null, (Envelope?)null), (s.Outcome(e.Fields.OperationId), s.Sent(e.Fields.OperationId), s.Load(e.Fields.OperationId))));
        Assert.Empty(s.History(acked[0].Fields.OperationId));
        Assert.Equal(S.Withdrawn, s.Outcome(unacked.Fields.OperationId)!.Value.Receipt.State);
        Assert.Equal(S.Queued, s.Outcome(live.Fields.OperationId)!.Value.Receipt.State);
        Assert.Equal(before - acked.Length * InboxStore.MetaPerOp, s.Usage().Metadata);
        Assert.Equal("sequence-closed", R(s, E(1)));
    }
}