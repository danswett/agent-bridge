namespace AgentBridge.App.Core;

// A view's one due-time wake (#7700): on every change it arms the next wake, then draws. In that
// order, a change that comes due between the two reads of the clock is drawn now; drawn first, it
// could be missed by both (drawn just before, and no longer due just after).
public sealed class DueWake(Func<TimeSpan?> due, Action<TimeSpan?> arm, Action draw)
{
    bool shown = true;

    // #7700: while the window is minimised or hidden in the tray nothing is armed; shown again, it
    // draws at once and arms what is left.
    public bool Shown
    {
        get => shown;
        set { if (shown != value) { shown = value; Changed(); } }
    }

    public void Changed()
    {
        arm(shown ? due() : null);
        draw();
    }
}
