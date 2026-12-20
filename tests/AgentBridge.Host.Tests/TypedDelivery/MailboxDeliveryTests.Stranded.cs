using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class MailboxDeliveryTests
{
    static readonly TimeSpan StrandedAfter = TimeSpan.FromMinutes(2);

    // #7838 (Fable G15): a Copilot reader whose proof closes while its mail is already in the mailbox, with nothing held in the typed
    // lane, was never probed and never rung: reliable mail never expires, so it waited forever. After StrandedAfter unproven the live
    // incarnation is probed once (then every Reprobe), never typed; the hold counts the unread mail; a read proves it and the doorbell rings.
    [Fact]
    public async Task Unread_mail_of_a_reader_whose_proof_closed_is_probed_after_a_bounded_time_and_rung_once_read()
    {
        bound = _ => target;
        var rig = Open();
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig).State);
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, "more words").State);
        string? changed = null; readers.Changed += s => changed = s;
        doors.Close(target);
        Assert.Equal(S, changed); // the close wakes the lane, as a proof does
        Assert.Contains(S, rig.Lane.PendingTargets());
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(time.GetUtcNow() + StrandedAfter, rig.Lane.WakeAt(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(composer.Typed);
        time.Advance(StrandedAfter);
        Assert.True(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal($"[ab:inbox n=0 run: agent-bridge-host inbox read --session-id {FleetSessionId.Short(S)}]", Assert.Single(composer.Typed));
        Assert.Empty(typed); Assert.Empty(rig.Journal.Rings(S));
        Assert.Single(logged, l => l == $"mailbox hold: session={S} reason=reader-unproven held=2");
        Assert.Equal(time.GetUtcNow() + DeliveryLaneScheduler.ProbeWindow, rig.Lane.WakeAt(S));
        doors.Advertise(target); // the read proves the reader
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal((2, 1L, 2L), Doorbell.Parse(composer.Typed[1]) is { } p ? (p.N, p.First, p.Last) : default);
        Assert.Empty(typed);
    }

    // Nothing changes for a session no probe can name: an unproven Claude reader's unread mail is not probed (it has no probe).
    [Fact]
    public async Task Unread_mail_of_a_closed_Claude_reader_is_not_probed()
    {
        agent = AgentKind.Claude; bound = _ => target;
        var rig = Open();
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig).State);
        doors.Close(target);
        time.Advance(StrandedAfter);
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(composer.Typed); Assert.Empty(typed);
    }
}
