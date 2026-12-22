using AgentBridge.Host;
using Xunit;

public sealed partial class MailboxDeliveryTests
{
    // TypedDelivery contract, #6669 slice 1 (#8822): the sender's receipt tells accepted-but-never-rung mail from mail that was rung.
    [Fact]
    public async Task A_sender_receipt_says_not_rung_while_the_console_is_too_narrow_for_the_pointer()
    {
        var rig = Open(); var id = Guid.NewGuid(); composer.Fit = false;
        Offer(rig, id: id);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal("Mailbox: queued; not rung, console too narrow.", rig.Lane.Query(id, S, new("peer")).Reason);
        composer.Fit = true; time.Advance(DeliveryLaneScheduler.Reprobe);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal("Mailbox: queued.", rig.Lane.Query(id, S, new("peer")).Reason);
    }

    // #8822 review: expired mail no ring announced keeps "not rung" even while a later ring for other mail is in flight.
    [Fact]
    public async Task An_expired_receipt_keeps_not_rung_while_another_ring_is_pending()
    {
        var rig = Open(); var id = Guid.NewGuid(); composer.Fit = false;
        Offer(rig, id: id, priority: "fyi");
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        time.Advance(TimeSpan.FromDays(1)); Assert.Equal(1, rig.Store.Expire(S));
        Offer(rig, "later words"); composer.Fit = true; time.Advance(DeliveryLaneScheduler.Reprobe);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Contains(rig.Journal.Rings(S), r => r.Pending);
        Assert.Equal("Mailbox: expired; not rung, console too narrow.", rig.Lane.Query(id, S, new("peer")).Reason);
    }
}
