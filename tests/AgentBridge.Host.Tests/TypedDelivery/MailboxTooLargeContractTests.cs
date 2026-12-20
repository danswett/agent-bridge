using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// Owner P0 (R7 item 2): the person's queued reply too large to verify in the target's visible composer was refused tooLargeToVerify
// while the app showed it queued. A proven reader's mailbox now takes it and the doorbell rings; with no proven reader it is refused once.
public sealed partial class MailboxDeliveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TypedDelivery_An_owner_reply_too_large_to_verify_is_filed_for_a_proven_reader_and_refused_once_without_one(bool proven)
    {
        // The payload store protects each owner reply with DPAPI.
        if (!OperatingSystem.IsWindows()) { return; }
        var queues = Path.Combine(folder, "queue");
        Directory.CreateDirectory(queues);
        bound = _ => target;
        var rig = Open(queue: new DeliveryQueueStore(queues));
        if (!proven) { doors.Close(target); }
        fit = t => t.Length <= 8;
        var sender = new DeliverySender("me", Owner: true);
        var id = Guid.NewGuid();
        var item = new DeliveryQueueItem(id, S, S, sender, "owner words too long to type", "account",
            new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow()) { Owner = new("me", Local: true) };
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(id, S, sender, item.Body, () => current, durable: item).State);
        Assert.Empty(rig.Journal.Mailbox(S));
        for (var pass = 0; pass < 4 && rig.Lane.HasPending(S); pass++) { await rig.Lane.DeliverNextAsync(S); }
        var status = rig.Lane.Query(id, S, sender);
        Assert.Empty(typed);
        if (proven)
        {
            Assert.Equal((DeliveryOfferState.Queued, "Mailbox: queued."), (status.State, status.Reason));
            Assert.Equal(("owner", "mailboxed"), (Assert.Single(rig.Journal.Mailbox(S)).Class, rig.Journal.Mailbox(S)[0].State));
            Assert.Equal(Doorbell.Format(new(0, 1, 1, 1, S)), Assert.Single(composer.Typed));
        }
        else
        {
            Assert.Equal((DeliveryOfferState.Refused, "tooLargeToVerify"), (status.State, status.Code));
            Assert.Empty(rig.Journal.Mailbox(S));
            Assert.Empty(composer.Typed);
        }
        Assert.False(rig.Lane.HasPending(S));
    }
}
