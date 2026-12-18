namespace AgentBridge.App.Core;

// The launch's Task Scheduler COM and slot-file reads, off the UI thread so the window never waits on them (#7703 P25).
// In order: the first run's logon task and the stable-entry routes are written before the host is started, so its
// first start still goes through the task. A step that fails is written down and the next still runs, as each did
// on the UI thread.
public static class StartupChores
{
    public static Task RunAsync(Action? setUp, Func<Task>? startHost, Action<string> log) => Task.Run(async () =>
    {
        if (setUp is not null)
        {
            try { setUp(); }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"start-up setup not finished: {e.Message}"); }
        }
        if (startHost is not null) { await startHost(); }
    });
}
