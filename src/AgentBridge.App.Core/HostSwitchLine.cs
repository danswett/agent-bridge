using AgentBridge.Local;

namespace AgentBridge.App.Core;

// The host's measured switch (#8398), told on the UI thread each time the host's status changes: news or not, and its
// line once in this app's log too, only for a switch this app saw end (one over before it started is in the host's log
// already). The line is written on the pool behind the caller, one at a time: a log that never answers holds up nothing,
// Stop and Quit included (Q8, 7860552919). A line the process ends before is lost, and nothing waits for it.
public sealed class HostSwitchLine(Action<string> log, DateTimeOffset appStarted)
{
    readonly Lock gate = new();
    (DateTimeOffset? At, bool Final) seen;
    Task tail = Task.CompletedTask;

    public Task Flushed { get { lock (gate) { return tail; } } }

    public bool Heard(SwitchStatus? last)
    {
        lock (gate)
        {
            if (last is null || (last.At, last.Final) == seen) { return false; }
            seen = (last.At, last.Final);
            if (last.Final && last.At >= appStarted)
            {
                var line = last.Line;
                tail = tail.ContinueWith(_ =>
                {
                    try { log(line); }
                    catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
            return true;
        }
    }
}
