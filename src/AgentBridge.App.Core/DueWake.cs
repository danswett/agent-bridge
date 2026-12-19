namespace AgentBridge.App.Core;

// A view's one due-time wake (#7700): on every change it arms the next wake, then draws. In that
// order, a change that comes due between the two reads of the clock is drawn now; drawn first, it
// could be missed by both (drawn just before, and no longer due just after).
public sealed class DueWake(Func<TimeSpan?> due, Action<TimeSpan?> arm, Action draw)
{
    public void Changed()
    {
        arm(due());
        draw();
    }
}
