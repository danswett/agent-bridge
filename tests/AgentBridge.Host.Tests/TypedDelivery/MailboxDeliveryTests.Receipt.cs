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

    // #8822 review: a ring in flight withholds the width reason only from queued mail; expired mail keeps its history.
    [Fact]
    public async Task An_expired_receipt_names_the_width_refusal_while_another_ring_is_pending()
    {
        var rig = Open(); var id = Guid.NewGuid(); composer.Fit = false;
        Offer(rig, id: id, priority: "fyi");
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        time.Advance(TimeSpan.FromMinutes(31)); Assert.Equal(1, rig.Store.Expire(S));
        Offer(rig); composer.Fit = true; composer.RefuseEnter = true; time.Advance(DeliveryLaneScheduler.Reprobe);
        await rig.Lane.DeliverNextAsync(S);
        Assert.Contains(rig.Journal.Rings(S), r => r.Pending);
        Assert.Equal("Mailbox: expired; not rung, console too narrow.", rig.Lane.Query(id, S, new("peer")).Reason);
    }
}
