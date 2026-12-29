namespace AgentBridge.Host;

public enum ConsoleSignal { ControlC, ControlBreak, Close, Logoff, Shutdown }

// #970 1a-i path 2: a person's Ctrl+C or Ctrl+Break at the host's console is a local Stop, announced before the host stops
// with the app's Stop's one bounded try. Closing the console, logging off and shutting down are not: they keep their own
// purposes or none, and never announce Stop.
public static class ConsoleStop
{
    public static async Task StopAsync(ConsoleSignal signal, LifecycleCoordinator? lifecycle, Func<Task<IDisposable?>> prepare, Action stop, Action<string> log)
    {
        try
        {
            if (await prepare() is null) { return; }
            if (signal is ConsoleSignal.ControlC or ConsoleSignal.ControlBreak && lifecycle is not null && !await lifecycle.AnnounceStopAsync())
            {
                log("stopping without the relay hearing it: the stop announce was not accepted");
            }
            stop();
        }
        catch (Exception ex) { log($"the host could not prepare to stop: {ex}"); }
    }
}
