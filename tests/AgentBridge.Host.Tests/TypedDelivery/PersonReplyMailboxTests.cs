using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class PersonReplyMailboxTests
{
    [Fact]
    public async Task TypedDelivery_An_expired_typed_route_does_not_prevent_mail_on_the_first_delayed_retry()
    {
        var service = Service();
        var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "please rebase" };
        mode = MessageDeliverySettings.Off;
        await Reply(service, "phone", data);
        time.Advance(TimeSpan.FromHours(25));
        mode = MessageDeliverySettings.All;

        var retry = Assert.IsType<ReplyResult>(await Reply(service, "phone", data));
        Assert.Equal(ReplyStage.Mailboxed, retry.Stage);
        Assert.Single(replier.Typed);
        Assert.Single(Mail());
    }

    // A retry answered from mail filed before a restart sent nothing new: an agent that drove the session since keeps it.
    [Fact]
    public async Task TypedDelivery_A_mailbox_retry_after_a_restart_does_not_take_the_session_back_from_an_agent()
    {
        var data = new { id = S, request = Guid.NewGuid().ToString("D"), text = "please rebase" };
        var first = Assert.IsType<ReplyResult>(await Reply(Service(), "phone", data));
        lane.Dispose();
        lane = Lane();
        var drivers = new SessionDrivers();
        drivers.For(S).ArmDriver(SessionDrivers.Agent, time.GetUtcNow(), "agent:other/x");

        Assert.Equal(first, await Reply(Service(drivers: drivers), "phone", data));
        Assert.Equal(DriverKind.Agent, drivers.Shown(S).Kind);
    }

    [Fact]
    public async Task TypedDelivery_A_repeat_with_other_words_is_refused_not_answered_from_the_first()
    {
        var service = Service();
        var request = Guid.NewGuid().ToString("D");
        await Reply(service, "phone", new { id = S, request, text = "please rebase" });

        Assert.Equal(AnswerOutcome.Refused, Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request, text = "please merge" })).Outcome);
        Assert.Single(Mail());
        Assert.True(journal!.MailboxBody(Guid.Parse(request), "please rebase"));
        Assert.Empty(replier.Typed);
    }

    // The reader's proof ends between the look and the offer: the lane queues the words to type, never reported as mail.
    [Fact]
    public async Task TypedDelivery_A_route_that_turns_typed_before_the_offer_is_not_reported_mailboxed()
    {
        var calls = 0;
        var service = Service(() => { if (++calls == 2) { doors.Close(target); } return "account"; });
        var result = Assert.IsType<ReplyResult>(await Reply(service, "phone", new { id = S, request = Guid.NewGuid().ToString("D"), text = "hi" }));

        Assert.Equal((AnswerOutcome.Unconfirmed, (ReplyStage?)null), (result.Outcome, result.Stage));
        Assert.Empty(Mail());
    }
}
