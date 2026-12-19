using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// #8586 B: mail no keeper ever takes and no end is proven for still frees its row. Queued work older than the backstop settles Expired;
// dispatching (reconciling) work, cancels and younger mail are left alone.
public sealed partial class InboxStoreTests
{
    [Fact]
    public void Queued_mail_past_the_backstop_settles_expired_and_is_collected()
    {
        using var s = Open();
        var (old, dispatching, cancel) = (E(1), E(2), E(3, "", Verb.CancelTurn));
        s.Admit(old);
        s.Admit(dispatching);
        s.Admit(cancel);
        Assert.Null(s.Transition(dispatching.Fields.OperationId, 1, new Receipt(S.Queued, true)));
        now += InboxStore.Backstop - TimeSpan.FromMinutes(1);
        var young = E(4);
        s.Admit(young);

        Assert.Equal(0, s.ExpireStale()); // nothing is a week old yet
        now += TimeSpan.FromMinutes(1);
        Assert.Equal(1, s.ExpireStale());

        var o = s.Outcome(old.Fields.OperationId)!.Value;
        Assert.Equal((S.Expired, false), (o.Receipt.State, o.Receipt.Reconciling));
        Assert.StartsWith("expired:", o.Receipt.Reason);
        Assert.Null(s.Load(old.Fields.OperationId));
        Assert.Equal((S.Queued, true), (s.Outcome(dispatching.Fields.OperationId)!.Value.Receipt.State, s.Outcome(dispatching.Fields.OperationId)!.Value.Receipt.Reconciling));
        Assert.Equal(S.CancelRequested, s.Outcome(cancel.Fields.OperationId)!.Value.Receipt.State);
        Assert.Equal(S.Queued, s.Outcome(young.Fields.OperationId)!.Value.Receipt.State);
        Assert.Equal(0, s.ExpireStale()); // idempotent

        Assert.True(s.AckAllSettled() >= 1);
        now += InboxStore.Retention;
        Assert.True(s.Collect() >= 1);
        Assert.Null(s.Outcome(old.Fields.OperationId));
    }
}
