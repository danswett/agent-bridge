using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class CycleRelayoutTests
{
    // #7529: HOME's runs got shorter each time; each relayout re-cycled and handed the guard (3 in 10 s) its next failure.
    [Fact]
    public void A_relayout_followed_by_a_cycle_stops_relayouts_for_the_run_and_says_so_once()
    {
        var time = new FakeTimeProvider(); var relayout = new CycleRelayout(time);
        Assert.Equal(CycleRelayoutStep.Relayout, relayout.Cycled());
        relayout.Relaid();
        time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Equal(CycleRelayoutStep.Stopped, relayout.Cycled());
        Assert.True(relayout.Stopped);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(CycleRelayoutStep.Skip, relayout.Cycled());
        Assert.Equal(1, relayout.Count);
    }

    [Fact]
    public void Cycles_well_apart_each_get_a_relayout_up_to_the_limit()
    {
        var time = new FakeTimeProvider(); var relayout = new CycleRelayout(time);
        for (var i = 0; i < CycleRelayout.Limit; i++)
        {
            Assert.Equal(CycleRelayoutStep.Relayout, relayout.Cycled());
            relayout.Relaid();
            time.Advance(CycleRelayout.Echo + TimeSpan.FromSeconds(1));
        }
        Assert.Equal(CycleRelayoutStep.Skip, relayout.Cycled());
        Assert.False(relayout.Stopped);
    }

    [Fact]
    public void A_cycle_before_the_queued_relayout_runs_asks_for_nothing_more()
    {
        var relayout = new CycleRelayout(new FakeTimeProvider());
        Assert.Equal(CycleRelayoutStep.Relayout, relayout.Cycled());
        Assert.Equal(CycleRelayoutStep.Skip, relayout.Cycled());
        Assert.False(relayout.Stopped);
        Assert.Equal(1, relayout.Count);
    }
}
