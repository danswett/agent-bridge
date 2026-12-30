using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #6850 review: an owner's normal reply offered again under a fresh id, after a handoff that typed nothing or a cut-off paste
    // taken back out, stays normal; it must not turn urgent and steer the running turn the owner chose to wait for.
    [Theory]
    [InlineData("nothing-typed")]
    [InlineData("taken-back")]
    public async Task An_owner_normal_reply_offered_again_stays_normal(string path)
    {
        using var f = new Fake(dispatch: true)
        {
            DispatchResult = path == "nothing-typed"
                ? new(AnswerOutcome.Refused, "the screen changed before typing") { KeyDisposition = ReplyKeyDisposition.NoKeysSent }
                : new(AnswerOutcome.Unconfirmed, "what was typed was taken back out") { ResumeHandoff = () => Task.FromResult<string?>(ReplyResult.ResumeCleared) },
        };
        var owner = new DeliverySender("me", Owner: true); var first = Guid.NewGuid();
        Assert.Equal("normal", f.Scheduler.Offer(first, "target", owner, "owner words", () => true, priority: new DeliveryPriorityRequest()).Priority);
        if (path == "taken-back") { Assert.Equal(LaneResult.Unconfirmed, await f.Next()); }
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        f.DispatchResult = new(AnswerOutcome.Delivered);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        var fresh = Guid.Parse(f.Sent[^1].Id);
        Assert.NotEqual(first, fresh);
        Assert.Equal(("normal", true), (f.Sent[^1].Priority, f.LastRequireIdle));
        Assert.Equal("normal", f.Scheduler.Query(fresh, "target", owner).Priority);
    }
}
