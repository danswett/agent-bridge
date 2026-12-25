namespace AgentBridge.App.Core;

// When the app's due-time timer next fires (#7700). A change that may have brought NextDue
// earlier re-arms it only if that is earlier than it is armed for: off screen every session update
// says so, and restarting the timer on each one would push an already-due toast back by the
// minimum wait every time, for as long as the updates keep coming.
public sealed class DueTimerPolicy(TimeProvider time, Func<TimeSpan?> nextDue, Func<bool> armed, Action<TimeSpan> start, Action stop)
{
    // A timer that fires a moment early finds nothing due yet, and waits a little, not a busy loop.
    public static readonly TimeSpan MinWait = TimeSpan.FromMilliseconds(50);

    // On the timer's monotonic clock, as its wait is.
    long firesAt;

    // force: the tick, a resume from sleep or a wall clock change, after which the wait counted so far
    // may be wrong, so the timer is armed afresh.
    public void Arm(bool force)
    {
        if (nextDue() is not { } wait)
        {
            stop();
            return;
        }
        if (wait < MinWait) { wait = MinWait; }
        var now = time.GetTimestamp();
        if (!force && armed() && time.GetElapsedTime(now, firesAt) <= wait) { return; }
        stop();
        firesAt = now + (long)(wait.TotalSeconds * time.TimestampFrequency);
        start(wait);
    }
}
