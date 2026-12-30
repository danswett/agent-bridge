using AgentBridge.Host;
using AgentBridge.Protocol;
using System.Linq;
using Xunit;

public sealed partial class MailboxDeliveryTests
{
    // TypedDelivery contract, Chief S54 (Fable got full typed messages one per turn): the lane's ring gates (Dispatch Live, Pump RingReady)
    // take Claude Code like Copilot, so a proven Claude reader's mail is filed and rung once for both messages, never typed. Codex is never
    // rung: the same two messages stay on the typed route, one per turn, with no doorbell.
    [Theory, InlineData(AgentKind.Claude), InlineData(AgentKind.Codex)]
    public async Task A_proven_Claude_reader_gets_one_doorbell_and_a_Codex_session_is_still_typed(AgentKind kind)
    {
        agent = kind;
        var rig = Open();
        var rings = kind == AgentKind.Claude;
        Assert.Equal(rings ? DeliveryOfferState.Queued : DeliveryOfferState.Pending, Offer(rig).State);
        Assert.Equal(rings ? DeliveryOfferState.Queued : DeliveryOfferState.Pending, Offer(rig).State);
        Assert.Equal(rings ? 0 : 2, rig.Journal.PendingRecords(S).Count());
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        if (rings)
        {
            Assert.Contains("n=2 seq=m1-m2", Assert.Single(composer.Typed));
            Assert.Empty(typed);
        }
        else
        {
            Assert.Empty(rig.Journal.Mailbox(S));
            Assert.Empty(composer.Typed);
            Assert.Single(typed);
        }
    }
    // #8536: a Claude Code session whose reader is unproven (its MCP disconnected, so it never read its inbox) was typed every message in
    // full, the route behind the #8504 cut-offs. It is now probed like Copilot: its agent mail is held, never typed (owner HOLD), the probe
    // names the CLI read, which needs no MCP, and once that read proves the reader its mail is filed and rung, never typed.
    [Fact]
    public async Task An_unproven_Claude_incarnation_is_probed_and_holds_its_mail_until_its_read_then_rings()
    {
        agent = AgentKind.Claude;
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Assert.Equal(DeliveryOfferState.Pending, Offer(rig).State);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(Doorbell.Probe(S), Assert.Single(composer.Typed));
        Assert.Empty(typed);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(typed);
        Assert.Contains($"mailbox hold: session={S} reason=reader-unproven held=1", logged);
        doors.Advertise(target);
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, "other words").State); // proven: filed, not typed
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S)); // the held head (this rig has no queue store to migrate it)
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.NotNull(Doorbell.Parse(composer.Typed[^1]));
        Assert.Empty(typed);
    }
}
