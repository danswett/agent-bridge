using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// #8586: a proven target end settles that session's never-dispatched work TargetEnded (as ReferenceInbox.EndTarget), so it stops holding
// live metadata, can be acknowledged and is collected; dispatching (reconciling) work and other sessions' work are left alone.
public sealed partial class InboxStoreTests
{
    Envelope Successor(long seq, string session = "ls")
    {
        var bytes = Encoding.UTF8.GetBytes("hi");
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new(session, AddressMode.SuccessorAllowed, null), stream, 1, seq, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
            bytes, now, null, "corr", null, null), Person);
    }

    [Fact]
    public void Ending_a_session_settles_its_queued_work_target_ended_so_it_can_be_acked_and_collected()
    {
        using var s = Open();
        var (queued, cancel, dispatching, successor, other) = (E(1), E(2, "", Verb.CancelTurn), E(3), Successor(4), E(5, session: "other"));
        foreach (var e in new[] { queued, dispatching, successor, other }) { Assert.Equal(S.Queued, s.Admit(e).Receipt!.State); }
        Assert.Equal(S.CancelRequested, s.Admit(cancel).Receipt!.State);
        Assert.Null(s.Transition(dispatching.Fields.OperationId, 1, new Receipt(S.Queued, true)));

        Assert.Equal(3, s.EndTarget("ls", null, "target-ended:test"));

        foreach (var e in new[] { queued, cancel, successor })
        {
            var o = s.Outcome(e.Fields.OperationId)!.Value;
            Assert.Equal((S.TargetEnded, false, "target-ended:test"), (o.Receipt.State, o.Receipt.Reconciling, o.Receipt.Reason));
            Assert.Null(s.Load(e.Fields.OperationId));
        }
        Assert.Equal((S.Queued, true), (s.Outcome(dispatching.Fields.OperationId)!.Value.Receipt.State, s.Outcome(dispatching.Fields.OperationId)!.Value.Receipt.Reconciling));
        Assert.Equal(S.Queued, s.Outcome(other.Fields.OperationId)!.Value.Receipt.State);
        Assert.Equal(0, s.EndTarget("ls", null, "target-ended:test")); // idempotent

        Assert.Equal(2, s.AckSettled("ls", Verb.Append)); // the queued and successor appends
        now += InboxStore.Retention;
        Assert.True(s.Collect() >= 2);
        Assert.Null(s.Outcome(queued.Fields.OperationId));
        Assert.Null(s.Outcome(successor.Fields.OperationId));
    }

    [Fact]
    public void Ending_one_runtime_epoch_settles_only_work_addressed_to_that_epoch()
    {
        using var s = Open();
        var (exact, successor) = (E(1), Successor(2));
        s.Admit(exact);
        s.Admit(successor);

        Assert.Equal(0, s.EndTarget("ls", Guid.NewGuid(), "target-ended"));
        Assert.Equal(1, s.EndTarget("ls", E1, "target-ended"));

        Assert.Equal(S.TargetEnded, s.Outcome(exact.Fields.OperationId)!.Value.Receipt.State);
        Assert.Equal(S.Queued, s.Outcome(successor.Fields.OperationId)!.Value.Receipt.State); // a successor may still take it
    }
}
