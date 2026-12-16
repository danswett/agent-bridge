using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #7798: a reserved send whose handoff proves no key went is offered again under a fresh id, never left a dead unconfirmed.
    [Fact]
    public async Task A_reserved_send_that_typed_nothing_is_offered_again_and_delivered()
    {
        using var f = new Fake(dispatch: true)
        { DispatchResult = new(AnswerOutcome.Refused, "the screen changed before typing") { KeyDisposition = ReplyKeyDisposition.NoKeysSent } };
        var agent = new DeliverySender("agent"); var first = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", agent, "first words", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.False(f.Scheduler.CanResume("target"));
        var original = f.Scheduler.Query(first, "target", agent);
        Assert.Equal(DeliveryOfferState.Unconfirmed, original.State);
        Assert.Contains("nothing-typed-offered-again; the screen changed before typing", original.Reason);
        Assert.DoesNotContain(f.Causes, c => c.Cause == DeliveryNoticeCause.Unconfirmed);

        f.DispatchResult = new(AnswerOutcome.Delivered);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(2, f.Dispatches);
        Assert.Equal(2, f.Sent.Count);
        Assert.NotEqual(first.ToString("D"), f.Sent[1].Id);
        Assert.Contains("first words", f.LastFrame);
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(Guid.Parse(f.Sent[1].Id), "target", agent).State);
        Assert.Equal(LaneResult.Waiting, await f.Next());
    }

    [Fact]
    public async Task A_send_that_keeps_typing_nothing_is_offered_again_at_most_three_times()
    {
        using var f = new Fake(dispatch: true)
        { DispatchResult = new(AnswerOutcome.Unconfirmed, "refused before keys") { KeyDisposition = ReplyKeyDisposition.NoKeysSent } };
        var agent = new DeliverySender("agent");
        f.Scheduler.Offer(Guid.NewGuid(), "target", agent, "first", () => true);
        for (var i = 0; i < 3; i++) { Assert.Equal(LaneResult.HandedOff, await f.Next()); }
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.Equal(4, f.Dispatches);
        Assert.False(f.Scheduler.CanResume("target"));
        var last = Guid.Parse(f.Sent[^1].Id);
        Assert.Equal("refused before keys", f.Scheduler.Query(last, "target", agent).Reason);
        Assert.Equal((f.Sent[^1].Id, DeliveryNoticeCause.Unconfirmed), Assert.Single(f.Causes, c => c.Cause == DeliveryNoticeCause.Unconfirmed));
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(4, f.Dispatches);
    }
}
