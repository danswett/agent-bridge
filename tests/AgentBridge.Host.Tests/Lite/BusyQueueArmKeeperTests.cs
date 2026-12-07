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

    // D2b-3 (#3856): the session ending stops the keeper and releases the slot, so a timer does not run for a session that is gone.
    [Fact]
    public async Task A_session_that_ends_stops_the_keeper_releases_the_slot_and_the_arm_is_not_kept_again()
    {
        var s = new BusyQueueStore(clock); var r = Guid.NewGuid().ToString(); var kept = 0; var ended = false;
        s.TryBegin(r, "agent:m/a", "sess1"); s.KeysWent(r, "agent:m/a"); s.Settle(r, BusyQueueStore.Unconfirmed, "noRow", held: true, "agent:m/a");
        var keeping = new BusyQueueArmKeeper(s, clock).KeepAsync(r, () => kept++, default, () => ended, "agent:m/a");
        for (var i = 0; i < 2; i++) { clock.Advance(BusyQueueArmKeeper.Every); await Task.WhenAny(keeping, Task.Delay(5)); }
        Assert.False(keeping.IsCompleted);
        ended = true;
        var before = kept;
        clock.Advance(BusyQueueArmKeeper.Every);
        await keeping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(before, kept);
        var rec = s.Get(r, "agent:m/a")!;
        Assert.Equal((BusyQueueStore.Unconfirmed, "sessionEnded", false), (rec.State, rec.Reason, rec.Held));
        Assert.False(s.SlotHeld("sess1"));
    }

    // The watcher may settle the record delivered between the keeper's held check and its session-end settle; the delivered result stands.
    [Fact]
    public async Task A_send_the_watcher_settles_delivered_just_before_the_session_ends_stays_delivered()
    {
        var s = new BusyQueueStore(clock); var r = Guid.NewGuid().ToString();
        s.TryBegin(r, "agent:m/a", "sess1"); s.KeysWent(r, "agent:m/a"); s.Settle(r, BusyQueueStore.Unconfirmed, "noRow", held: true, "agent:m/a");
        await new BusyQueueArmKeeper(s, clock).KeepAsync(r, () => { }, default, () =>
        {
            s.Settle(r, BusyQueueStore.Delivered, null, held: false, "agent:m/a");
            return true;
        }, "agent:m/a").WaitAsync(TimeSpan.FromSeconds(5));
        var rec = s.Get(r, "agent:m/a")!;
        Assert.Equal((BusyQueueStore.Delivered, (string?)null, false), (rec.State, rec.Reason, rec.Held));
    }
}
