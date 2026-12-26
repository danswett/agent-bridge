using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// A person discards one queued message: the sender reads `discarded` and the rest of the queue is untouched.
public sealed partial class DeliveryLaneSchedulerTests
{
    [Fact]
    public void A_person_discards_one_queued_message_and_its_sender_reads_discarded()
    {
        using var f = new Fake(dispatch: true);
        var agent = new DeliverySender("agent");
        var kept = Guid.NewGuid(); var gone = Guid.NewGuid();
        f.Scheduler.Offer(kept, "target", agent, "kept", () => true);
        f.Scheduler.Offer(gone, "target", agent, "gone", () => true);
        Assert.Equal(QueueActionOutcome.Done, f.Scheduler.Discard("target", gone.ToString("D")).Outcome);
        Assert.Equal([kept.ToString()], f.Scheduler.ReadQueue("target").Messages.Select(m => m.Request));
        var status = f.Scheduler.Query(gone, "target", agent);
        Assert.Equal((DeliveryOfferState.Dropped, "discarded"), (status.State, status.Code));
        Assert.Equal((gone.ToString(), DeliveryNoticeCause.Discarded), Assert.Single(f.Causes));
        Assert.Equal("dropped", f.Records.Last().State);
        Assert.Equal(QueueActionOutcome.Gone, f.Scheduler.Discard("target", gone.ToString("D")).Outcome);
        Assert.Equal(QueueActionOutcome.Gone, f.Scheduler.Discard("other", kept.ToString("D")).Outcome);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(kept, "target", agent).State);
    }
}
