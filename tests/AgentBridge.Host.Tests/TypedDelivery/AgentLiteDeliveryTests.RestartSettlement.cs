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
    public async Task TypedDelivery_a_late_queued_result_after_restart_settlement_acks_unconfirmed_not_queued()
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

    // #6061 item 2 (review P2): a send that waited the record window before its keys went loses its restart-settled record to the next send's prune;
    // its late queued result still acks unconfirmed, since the store no longer holds it queued.
    [Fact]
    public async Task TypedDelivery_a_late_queued_result_whose_restart_settled_record_was_pruned_acks_unconfirmed()
    {
        var f = BusyClaude(ReplyStage.Queued); var lite = f.Build();
        f.OnWait = _ => { f.OnWait = null; f.Clock.Advance(BusyQueueStore.Window); };
        f.AfterKeys = () =>
        {
            f.AfterKeys = null;
            f.ProcessAt = f.ProcessAt.AddMinutes(1); f.Launch(LaunchProtocol.Ask);
            Assert.Equal(LiteKind.Queued, SendNew(lite).GetAwaiter().GetResult().Outcome);
        };
        Assert.Equal(new LiteDelivery(false, null) { Outcome = LiteKind.Unconfirmed }, await SendNew(lite));
    }
}