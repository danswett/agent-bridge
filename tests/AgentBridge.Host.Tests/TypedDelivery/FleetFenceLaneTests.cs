using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Host.Tests;

// Relay A on the lane: a queued fleet-target message is authorized again just before keys go. A sender dropped from the
// serving-host roster while it waited types nothing and is never reported delivered. Removal a readable roster proves drops it, so an
// authorized message behind it still goes; an unavailable roster only holds it.
public sealed partial class AgentLiteDeliveryTests
{
    [Theory, InlineData(false), InlineData(true)]
    public async Task Restart_never_switches_a_fleet_only_offer_to_a_new_ordinary_grant(bool fleetOnly)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-fleet-recovery-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var key = AgentBridge.Transport.P256KeyPair.Generate();
            var world = new World(); var (signed, host) = FleetTargetGateTests.Serving(world);
            var f = new Fixture(folder, key) { Status = SessionStatus.Working };
            if (fleetOnly) { f.Launch(LaunchProtocol.AllowAll); } else { f.LaunchGranted(); }
            var targets = new FleetTargets(f.ProcessOf, (started, process) => process.StartedAt == started.StartedAt);
            targets.Launched(Target, new(new(f.ProcessId, f.ProcessAt), 1, 0));
            using (var first = DurableComposition(f, folder))
            {
                var deliver = f.Build(composition: first, fleet: new FleetTargetGate(targets, () => signed));
                Assert.Equal(LiteKind.Queued, (await deliver.DeliverAsync(Envelope("hi", sender: host), "hi", default)).Outcome);
                Assert.Empty(f.Typed);
            }
            world.Remove("-H", "P", "H", "H"); Assert.All(world.Feed(signed, "-H"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
            f = new Fixture(folder, key) { AllowAllTargets = true, AllowAllTargetSessions = [Target] };
            Assert.NotNull(f.Launches.Capture(Target));
            using var reopened = DurableComposition(f, folder);
            await reopened.Screens.RefreshAsync(Target);
            await reopened.Resolve().Scheduler!.DeliverNextAsync(Target);
            Assert.Equal(fleetOnly ? DeliveryOfferState.Dropped : DeliveryOfferState.Delivered,
                reopened.Status(Guid.Parse(Req), Target, new($"{host}/sess-9"))!.State);
            Assert.Equal(fleetOnly ? 0 : 1, f.Typed.Count);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Theory, InlineData("unchanged"), InlineData("unavailable"), InlineData("removed"), InlineData("retired")]
    public async Task A_queued_fleet_message_types_nothing_once_its_sender_leaves_the_roster(string change)
    {
        var world = new World(); var (signed, host) = FleetTargetGateTests.Serving(world);
        var f = new Fixture(); var roster = signed;
        var targets = new FleetTargets(f.ProcessOf, (started, process) => process.StartedAt == started.StartedAt);
        targets.Launched(Target, new(new(f.ProcessId, f.ProcessAt), 1, 0));
        using var lane = Composition(f);
        var deliver = f.Build(composition: lane, fleet: new FleetTargetGate(targets, () => roster));
        Assert.Equal(LiteKind.Pending, (await deliver.DeliverAsync(Envelope("hi", sender: host), "hi", default)).Outcome);
        f.LaunchGranted();
        Assert.Equal(LiteKind.Pending, (await deliver.DeliverAsync(Envelope("next", Guid.NewGuid().ToString()), "next", default)).Outcome);
        if (change == "unavailable") { roster = null; }
        if (change == "removed") { world.Remove("-H", "P", "H", "H"); Assert.All(world.Feed(signed, "-H"), r => Assert.Equal(Verdict.Accepted, r.Verdict)); }
        if (change == "retired") { f.Exists = false; targets.Forget(Target, 1); f.Exists = true; }
        for (var i = 0; i < 3; i++) { await lane.Screens.RefreshAsync(Target); await lane.Resolve().Scheduler!.DeliverNextAsync(Target); }
        Assert.Equal((change == "unchanged", change != "unavailable"), (f.Typed.Any(t => t.Text!.Contains("hi")), f.Typed.Any(t => t.Text!.Contains("next"))));
        var state = lane.Status(Guid.Parse(Req), Target, new($"{host}/sess-9"))!.State;
        Assert.Equal(change != "unchanged", state != DeliveryOfferState.Delivered);
    }
}
