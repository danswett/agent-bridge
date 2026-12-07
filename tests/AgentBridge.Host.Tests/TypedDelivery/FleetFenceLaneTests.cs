using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using Xunit;

namespace AgentBridge.Host.Tests;

// Relay A on the lane: a queued fleet-target message is authorized again just before keys go. A sender dropped from the
// serving-host roster while it waited types nothing and is never reported delivered.
public sealed partial class AgentLiteDeliveryTests
{
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_queued_fleet_message_types_nothing_once_its_sender_leaves_the_roster(bool dropped)
    {
        var (signed, host) = FleetTargetGateTests.Serving(new World());
        var f = new Fixture(); var roster = signed;
        var targets = new FleetTargets(f.ProcessOf, (started, process) => process.StartedAt == started.StartedAt);
        targets.Launched(Target, new(new(f.ProcessId, f.ProcessAt), 1, 0));
        using var lane = Composition(f);
        var deliver = f.Build(composition: lane, fleet: new FleetTargetGate(targets, () => roster));
        Assert.Equal(LiteKind.Pending, (await deliver.DeliverAsync(Envelope("hi", sender: host), "hi", default)).Outcome);
        if (dropped) { roster = null; }
        await lane.Screens.RefreshAsync(Target);
        await lane.Resolve().Scheduler!.DeliverNextAsync(Target);
        Assert.Equal(dropped ? 0 : 1, f.Typed.Count);
        var state = lane.Status(Guid.Parse(Req), Target, new($"{host}/sess-9"))!.State;
        Assert.Equal(dropped, state != DeliveryOfferState.Delivered);
    }
}
