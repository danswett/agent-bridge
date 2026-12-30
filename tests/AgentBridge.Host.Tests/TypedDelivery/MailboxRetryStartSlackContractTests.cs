using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// outcome_guard (#4791) for #8927/#9648: a retry of filed mail carries the sender's live process as a restarted host re-estimates its
// start. Within SessionProcess.StartSlack it is the same offer and is answered from the mailbox; beyond it the UUID is another offer's.
public sealed partial class MailboxDeliveryTests
{
    [Theory, InlineData(400, true), InlineData(2000, false)]
    public void A_retry_of_filed_mail_after_a_restart_is_the_same_offer_only_within_start_slack(int shiftMs, bool same)
    {
        mode = MessageDeliverySettings.All;
        var rig = Open();
        var sender = new DeliverySender("peer", Owner: false);
        var id = Guid.NewGuid();
        var started = new DateTimeOffset(target.StartedAt, TimeSpan.Zero);
        var item = new DeliveryQueueItem(id, S, S, sender, "private words", "account", new(42, started), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(id, S, sender, item.Body, () => true, durable: item).State);
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        rig = Open(from: rig, sub: "restarted");
        var retry = item with { Process = new(42, started.AddMilliseconds(shiftMs)) };
        var status = rig.Lane.Offer(id, S, sender, retry.Body, () => true, durable: retry);
        if (same) { Assert.NotEqual(DeliveryOfferState.Refused, status.State); }
        else { Assert.Equal((DeliveryOfferState.Refused, "requestReused"), (status.State, status.Code)); }
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        Assert.Empty(typed); Assert.Empty(composer.Typed);
    }
}
