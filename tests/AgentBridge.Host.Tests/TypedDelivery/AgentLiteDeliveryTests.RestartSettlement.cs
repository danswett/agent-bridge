using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// #6061 item 2 typed-delivery contract: a restart settlement's unconfirmed stands against a late queued result.
public sealed partial class AgentLiteDeliveryTests
{
    // #6061 item 2: a queued result that lands after a restart settlement marked the send unconfirmed is acked unconfirmed, never queued.
    [Fact]
    public async Task A_late_queued_result_after_restart_settlement_acks_unconfirmed_not_queued()
    {
        var f = BusyClaude(ReplyStage.Queued); var lite = f.Build();
        f.AfterKeys = () =>
        {
            f.AfterKeys = null;
            f.ProcessAt = f.ProcessAt.AddMinutes(1); f.Launch(LaunchProtocol.Ask);
            Assert.Equal(LiteKind.Queued, SendNew(lite).GetAwaiter().GetResult().Outcome);
        };
        Assert.Equal(new LiteDelivery(false, null) { Outcome = LiteKind.Unconfirmed }, await SendNew(lite));
        Assert.Equal(new LiteDelivery(false, null) { Outcome = LiteKind.Queued }, await SendNew(BusyClaude(ReplyStage.Queued).Build()));
    }
}
