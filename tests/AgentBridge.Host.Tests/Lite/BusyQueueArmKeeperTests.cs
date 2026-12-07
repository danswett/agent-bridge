using Microsoft.Extensions.Time.Testing;
using AgentBridge.Host.Lite;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class BusyQueueArmKeeperTests
{
    readonly FakeTimeProvider clock = new();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Only_the_held_peers_arm_is_kept_each_minute_despite_callback_failure_until_delivery_or_release(bool failing, bool otherPeer)
    {
        var s = new BusyQueueStore(clock); var r = Guid.NewGuid().ToString(); var kept = 0;
        await new BusyQueueArmKeeper(s, clock).KeepAsync(r, () => kept++);
        Assert.Equal(0, kept);
        s.TryBegin(r, "agent:m/a", "sess1"); s.KeysWent(r, "agent:m/a"); s.Settle(r, BusyQueueStore.Unconfirmed, "noRow", held: true, "agent:m/a");
        if (otherPeer) { s.TryBegin(r, "agent:m/b", "sess2"); }
        var keeping = new BusyQueueArmKeeper(s, clock).KeepAsync(r, () =>
        {
            kept++;
            if (failing) { throw new InvalidOperationException("arm gone"); }
        }, principal: "agent:m/a");
        for (var i = 0; i < 5; i++) { clock.Advance(BusyQueueArmKeeper.Every); await Task.WhenAny(keeping, Task.Delay(5)); }
        Assert.True(kept >= 5);
        Assert.False(keeping.IsCompleted);
        if (failing) { s.Release(r, "agent:m/a"); }
        else { s.Settle(r, BusyQueueStore.Delivered, null, held: false, "agent:m/a"); }
        clock.Advance(BusyQueueArmKeeper.Every);
        await keeping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(otherPeer, s.SlotHeld("sess2"));
    }
}
