using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #8504 item 2: a typed send cut off part way whose words the host took back out is offered again under a fresh id. The
    // sender is told so, under its own id: not "may have been delivered; not retried", which invites a duplicate resend.
    [Fact]
    public async Task A_cut_off_send_taken_back_out_tells_its_sender_it_was_offered_again_and_under_which_id()
    {
        using var f = new Fake(dispatch: true)
        {
            DispatchResult = new(AnswerOutcome.Unconfirmed, "the input box no longer proves the reserved text; what was typed was taken back out")
            { ResumeHandoff = () => Task.FromResult<string?>(ReplyResult.ResumeCleared) },
        };
        var agent = new DeliverySender("agent"); var first = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", agent, "first words", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.True(f.Scheduler.CanResume("target"));

        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.False(f.Scheduler.CanResume("target"));
        f.DispatchResult = new(AnswerOutcome.Delivered);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        var fresh = Guid.Parse(f.Sent[^1].Id);
        Assert.NotEqual(first, fresh);
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(fresh, "target", agent).State);

        var original = f.Scheduler.Query(first, "target", agent);
        Assert.Equal(DeliveryOfferState.Unconfirmed, original.State);
        Assert.StartsWith($"taken-back-offered-again as {fresh:D}; ", original.Reason);
        Assert.Contains("what was typed was taken back out", original.Reason);
        Assert.Contains((first.ToString("D"), DeliveryNoticeCause.Reoffered), f.Causes);
        Assert.Contains(f.Notices, n => n.Id == first.ToString("D") && n.Reason.Contains($"offered again as {fresh:D}"));
    }

    // #8537 review (CCR r4987201973): while the host may still take a cut-off send back out and offer it again, its sender is
    // told recovery is pending, not "not retried"; once the park lets go without offering it again, it is told unconfirmed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cut_off_send_awaiting_its_take_back_is_told_recovery_pending_until_the_park_lets_go(bool letGo)
    {
        string? next = "composer-unverified";
        using var f = new Fake(dispatch: true)
        {
            DispatchResult = new(AnswerOutcome.Unconfirmed, "the input box no longer proves the reserved text")
            { ResumeHandoff = () => Task.FromResult<string?>(next) },
        };
        var agent = new DeliverySender("agent"); var first = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", agent, "first words", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.Equal((first.ToString("D"), DeliveryNoticeCause.RecoveryPending), Assert.Single(f.Causes));
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Single(f.Causes);
        if (!letGo) { return; }
        next = null;
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal((first.ToString("D"), DeliveryNoticeCause.Unconfirmed), f.Causes[^1]);
    }
}