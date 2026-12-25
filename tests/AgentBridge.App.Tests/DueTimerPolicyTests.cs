using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.App.Tests;

// The app's due-time timer (#7700): off screen every session update re-arms it, and an update must
// not push back a wake it is already armed for.
public sealed class DueTimerPolicyTests
{
    readonly FakeTimeProvider time = new(Make.T0);
    DateTimeOffset? due;
    DateTimeOffset? firesAt;
    int starts;

    DueTimerPolicy Policy() => new(time, () => due - time.GetUtcNow(), () => firesAt is not null,
        wait => { firesAt = time.GetUtcNow() + wait; starts++; }, () => firesAt = null);

    // Q24 (#9888): an unrelated session updated every 30 ms across a toast's due time restarted the
    // timer's 50 ms minimum wait each time, so the toast never went while the updates kept coming.
    [Fact]
    public void Updates_faster_than_the_minimum_wait_do_not_hold_back_a_due_wake()
    {
        var policy = Policy();
        due = Make.T0 + TimeSpan.FromSeconds(1);
        policy.Arm(force: true);
        DateTimeOffset? fired = null;
        while (fired is null && time.GetUtcNow() < Make.T0 + TimeSpan.FromSeconds(5))
        {
            time.Advance(TimeSpan.FromMilliseconds(30));
            if (firesAt is { } at && time.GetUtcNow() >= at) { fired = time.GetUtcNow(); break; }
            policy.Arm(force: false);
        }
        Assert.NotNull(fired);
        Assert.True(fired <= due + DueTimerPolicy.MinWait + TimeSpan.FromMilliseconds(30), $"fired at {fired - Make.T0}");
    }

    [Fact]
    public void An_update_moves_the_wake_earlier_never_later_and_stops_it_when_nothing_is_due()
    {
        var policy = Policy();
        due = Make.T0 + TimeSpan.FromMinutes(10);
        policy.Arm(force: true);
        due = Make.T0 + TimeSpan.FromMinutes(20);
        policy.Arm(force: false);
        Assert.Equal(Make.T0 + TimeSpan.FromMinutes(10), firesAt);
        Assert.Equal(1, starts);

        due = Make.T0 + TimeSpan.FromMinutes(5);
        policy.Arm(force: false);
        Assert.Equal(Make.T0 + TimeSpan.FromMinutes(5), firesAt);

        due = null;
        policy.Arm(force: false);
        Assert.Null(firesAt);
    }

    // The tick, a resume from sleep and a wall clock change recalculate: the wait counted so far may be wrong.
    [Fact]
    public void A_forced_rearm_takes_the_new_due_time_even_when_later()
    {
        var policy = Policy();
        due = Make.T0 + TimeSpan.FromMinutes(5);
        policy.Arm(force: true);
        due = Make.T0 + TimeSpan.FromMinutes(20);
        policy.Arm(force: true);
        Assert.Equal(Make.T0 + TimeSpan.FromMinutes(20), firesAt);
    }
}
