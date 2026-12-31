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

    // #9085 S3c: a session the host may not type into (it runs as administrator) still gets its mail filed, but no doorbell is
    // tried: no ring record, no key, no pending work. The sender's receipt names why; once input is accepted it rings as before.
    [Fact]
    public async Task Mail_for_a_target_refusing_input_is_filed_with_no_doorbell_tried_and_the_receipt_names_why()
    {
        var rig = Open();
        refusal = "the session runs as administrator";
        var id = Guid.NewGuid();
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, id: id).State);
        Assert.Single(rig.Journal.Mailbox(S));
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(composer.Typed);
        Assert.Empty(rig.Journal.Rings(S));
        Assert.Equal("Mailbox: queued; no doorbell: the session runs as administrator.", rig.Lane.Query(id, S, new("peer")).Reason);
        refusal = null;
        Assert.True(rig.Lane.HasPending(S));
        Assert.Equal("Mailbox: queued.", rig.Lane.Query(id, S, new("peer")).Reason);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(composer.Typed);
    }

    // Copilot review on #9951: a refusal can be an unreadable integrity check that later reads fine. With nothing pending, the pump
    // re-arms only from WakeAt, so a refused target keeps a bounded recheck or its owed doorbell is never scheduled again.
    [Fact]
    public void A_refused_target_with_owed_mail_keeps_a_bounded_recheck()
    {
        var rig = Open();
        refusal = "the host could not check whether the session runs as administrator";
        Offer(rig);
        Assert.False(rig.Lane.HasPending(S));
        Assert.True(rig.Lane.WakeAt(S) is { } at && at - time.GetUtcNow() <= TimeSpan.FromMinutes(1));
    }

    // Copilot review on #9951: a transient refusal right after a submitted ring must not tell the sender no doorbell was tried.
    [Fact]
    public async Task A_refusal_after_a_submitted_ring_keeps_the_receipt_off_no_doorbell()
    {
        var rig = Open(); var id = Guid.NewGuid();
        Offer(rig, id: id);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Contains(rig.Journal.Rings(S), r => r.Pending);
        refusal = "the host could not check whether the session runs as administrator";
        Assert.Equal("Mailbox: queued.", rig.Lane.Query(id, S, new("peer")).Reason);
    }

    // #9951 r5094148286: a ring the agent sighted (settled) announced the mail it covers, though that mail stays queued until read; a
    // transient refusal afterwards must not tell the sender no doorbell was tried.
    [Fact]
    public async Task A_refusal_after_a_settled_ring_keeps_the_receipt_off_no_doorbell()
    {
        var rig = Open(); var id = Guid.NewGuid();
        Offer(rig, id: id);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.True(rig.Ringer.Sighted(target, composer.Typed[0], ++position));
        Assert.DoesNotContain(rig.Journal.Rings(S), r => r.Pending);
        refusal = "the host could not check whether the session runs as administrator";
        Assert.Equal("Mailbox: queued.", rig.Lane.Query(id, S, new("peer")).Reason);
    }
}