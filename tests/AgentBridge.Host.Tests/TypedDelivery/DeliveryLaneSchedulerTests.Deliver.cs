using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// A person delivers a queued message now: it and those queued before it go urgent; later arrivals stay put.
public sealed partial class DeliveryLaneSchedulerTests
{
    [Fact]
    public async Task Deliver_now_moves_the_named_message_and_those_queued_before_it_but_not_later_arrivals()
    {
        using var f = new Fake(dispatch: true);
        var agent = new DeliverySender("agent");
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid();
        f.Scheduler.Offer(a, "target", agent, "a", () => true);
        f.Scheduler.Offer(b, "target", agent, "b", () => true);
        f.Scheduler.Offer(c, "target", agent, "c", () => true);
        Assert.Equal(QueueActionOutcome.Done, f.Scheduler.Promote("target", b.ToString("D"), through: true).Outcome);
        Assert.Equal([("urgent", a.ToString()), ("urgent", b.ToString()), ("normal", c.ToString())],
            f.Scheduler.ReadQueue("target").Messages.Select(m => (m.Priority, m.Request)));
        Assert.Equal([a.ToString(), b.ToString()], f.Records.Where(r => r.State == "promoted").Select(r => r.Header.Id));
        Assert.All(f.Records.Where(r => r.State == "promoted"), r => Assert.Equal("delivered now by the person", r.Reason));
        Assert.Equal(QueueActionOutcome.Gone, f.Scheduler.Promote("target", Guid.NewGuid().ToString("D"), through: true).Outcome);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal([a.ToString(), b.ToString()], f.Sent.Take(2).Select(h => h.Id));
        Assert.Equal([c.ToString()], f.Scheduler.ReadQueue("target").Messages.Select(m => m.Request));
    }

    [Fact]
    public void Deliver_now_after_a_topic_replacement_promotes_only_what_the_queue_showed_up_to_the_choice()
    {
        using var f = new Fake(dispatch: true);
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var a2 = Guid.NewGuid();
        f.Scheduler.Offer(a, "target", Quality, "ci v1", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        f.Scheduler.Offer(b, "target", Sre, "sre", () => true);
        f.Scheduler.Offer(a2, "target", Quality, "ci v2", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        var shown = f.Scheduler.ReadQueue("target").Messages.Select(m => m.Request).ToArray();
        Assert.Equal([a2.ToString(), b.ToString()], shown);
        Assert.Equal(QueueActionOutcome.Done, f.Scheduler.Promote("target", b.ToString("D"), through: true).Outcome);
        Assert.Equal(shown, f.Records.Where(r => r.State == "promoted").Select(r => r.Header.Id));
    }
}
