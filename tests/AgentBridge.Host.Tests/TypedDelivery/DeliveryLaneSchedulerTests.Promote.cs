using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// A person promotes a queued message: it jumps older work and stays urgent across a restart.
public sealed partial class DeliveryLaneSchedulerTests
{
    [Fact]
    public async Task A_person_promotes_a_queued_message_ahead_of_older_work_and_it_stays_urgent_after_restart()
    {
        using var original = new Fake(dispatch: true);
        var agent = new DeliverySender("agent");
        var older = Guid.NewGuid(); var promoted = Guid.NewGuid();
        original.Scheduler.Offer(older, "target", agent, "older", () => true);
        original.Scheduler.Offer(promoted, "target", agent, "promoted", () => true);
        Assert.Equal(QueueActionOutcome.Done, original.Scheduler.Promote("target", promoted.ToString("D")).Outcome);
        Assert.Equal(QueueActionOutcome.Done, original.Scheduler.Promote("target", promoted.ToString("D")).Outcome);
        Assert.Equal(QueueActionOutcome.Gone, original.Scheduler.Promote("other", older.ToString("D")).Outcome);
        Assert.Equal(("promoted", "urgent"), (original.Records.Last().State, original.Records.Last().Header.Priority));
        Assert.Equal(DeliveryOfferState.Pending, original.Scheduler.Query(promoted, "target", agent).State);
        using var f = new Fake(original.Records, dispatch: true);
        f.Scheduler.Restore([Saved(older, "older", agent), Saved(promoted, "promoted", agent)], _ => (() => true, () => false));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal([promoted.ToString(), older.ToString()], f.Sent.Select(h => h.Id));
        Assert.DoesNotContain(f.Records, r => r.State == "demoted");
        original.Scheduler.Offer(Guid.NewGuid(), "target", agent, "newer", () => true);
        Assert.Equal(LaneResult.HandedOff, await original.Next());
        Assert.Equal(promoted.ToString(), original.Sent[0].Id);
    }
}
