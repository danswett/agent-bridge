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
    public async Task TypedDelivery_A_proven_Claude_reader_gets_one_doorbell_and_a_Codex_session_is_still_typed(AgentKind kind)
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
}
