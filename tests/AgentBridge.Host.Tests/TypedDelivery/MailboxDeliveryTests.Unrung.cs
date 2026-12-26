using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class MailboxDeliveryTests
{
    // #10113 (owner P1): filed mail whose doorbell no pass can ring is never silent. The session's queueDeferral says why at once, and the
    // sender's receipt too unless a turn is running; a box that is not busy and stays unready (unreadable, or holding text) for StuckAfter is
    // logged, flagged and shown as mailboxStuck. A busy turn is never stuck, a ring ends it all, and nothing is dropped.
    [Theory]
    [InlineData("unreadable")]
    [InlineData("draft")]
    public async Task Mail_a_doorbell_cannot_ring_says_why_and_is_flagged_stuck_after_ten_minutes_but_a_busy_turn_never_is(string why)
    {
        var rig = Open(); var id = Guid.NewGuid();
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, id: id).State);
        box = (false, true);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(("busy", 1), (rig.Lane.ReadDeferral(S)?.Reason, rig.Lane.ReadDeferral(S)?.PendingCount));
        Assert.Equal("Mailbox: queued.", rig.Lane.Query(id, S, new("peer")).Reason); // a running turn is the normal wait
        time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Null(rig.Lane.ReadStuck(S));

        box = why == "draft" ? (true, false) : (null, null);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        var since = time.GetUtcNow();
        Assert.Equal(why == "draft" ? "composerNotEmpty" : "other", rig.Lane.ReadDeferral(S)?.Reason);
        Assert.Equal(why == "draft" ? "Mailbox: queued; not rung, its input box holds text." : "Mailbox: queued; not rung, its screen cannot be read.",
            rig.Lane.Query(id, S, new("peer")).Reason);
        time.Advance(DeliveryLaneScheduler.StuckAfter - TimeSpan.FromSeconds(1));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Null(rig.Lane.ReadStuck(S));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S)); // hands the flag over outside the lock
        Assert.Single(logged, l => l.StartsWith($"typed stuck: session={S} reason=doorbell-unrung pending=1 ", StringComparison.Ordinal));
        Assert.Contains("doorbell", Assert.Single(flags).Text);
        Assert.Equal(new MailboxStuck("doorbell-unrung", 1, since), rig.Lane.ReadStuck(S));
        Assert.Empty(composer.Typed);

        box = (true, true);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(composer.Typed);
        Assert.Null(rig.Lane.ReadDeferral(S));
        Assert.Null(rig.Lane.ReadStuck(S));
        Assert.Equal("Mailbox: queued.", rig.Lane.Query(id, S, new("peer")).Reason);
    }

    // #10113 (host logs: "doorbell refused: reason=width" for every send to a narrow window): mail whose pointer the box is too narrow
    // for is a doorbell-width deferral at once and, after StuckAfter, logged, flagged and mailboxStuck; still queued, never dropped.
    [Fact]
    public async Task Mail_too_wide_to_ring_is_a_width_deferral_and_is_flagged_stuck_after_ten_minutes()
    {
        var rig = Open(); var id = Guid.NewGuid(); composer.Fit = false;
        Offer(rig, id: id);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        var since = time.GetUtcNow();
        Assert.Equal(("doorbell-width", 1), (rig.Lane.ReadDeferral(S)?.Reason, rig.Lane.ReadDeferral(S)?.PendingCount));
        time.Advance(DeliveryLaneScheduler.StuckAfter);
        var later = Guid.NewGuid();
        Offer(rig, "later words", id: later);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal("Mailbox: queued; not rung, console too narrow.", rig.Lane.Query(later, S, new("peer")).Reason);
        Assert.Single(logged, l => l.StartsWith($"typed stuck: session={S} reason=doorbell-unrung pending=2 ", StringComparison.Ordinal));
        Assert.Contains("doorbell-width", Assert.Single(flags).Text);
        Assert.Equal(new MailboxStuck("doorbell-unrung", 2, since), rig.Lane.ReadStuck(S));

        composer.Fit = true; time.Advance(DeliveryLaneScheduler.Reprobe);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Null(rig.Lane.ReadDeferral(S));
        Assert.Null(rig.Lane.ReadStuck(S));
    }
}
