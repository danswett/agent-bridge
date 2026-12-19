using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #7953 P2: mail accepted for a console would be dropped as target-ended once it exits to headless, so the conversion is refused while
    // any waits; counted empty, the session is held, and an offer meanwhile is refused busy with no record, so its retry is admitted after.
    [Fact]
    public async Task A_conversion_to_headless_is_refused_while_console_mail_waits_and_holds_new_mail_off_once_it_proceeds()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Delivered) };
        var agent = new DeliverySender("agent");
        f.Scheduler.Offer(Guid.NewGuid(), "target", agent, "first words", () => true);

        Assert.Equal(("the session still has 1 message(s) waiting for its console; try again once they are delivered", null),
            f.Scheduler.HoldForHeadless("target"));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        var (refusal, hold) = f.Scheduler.HoldForHeadless("target");
        Assert.Null(refusal);
        Assert.NotNull(hold);

        var during = Guid.NewGuid();
        var refused = f.Scheduler.Offer(during, "target", agent, "during", () => true);
        Assert.Equal((DeliveryOfferState.Refused, "busy"), (refused.State, refused.Code));
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(Guid.NewGuid(), "other", agent, "elsewhere", () => true).State);
        hold!.Dispose();
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(during, "target", agent, "during", () => true).State);
    }
}
