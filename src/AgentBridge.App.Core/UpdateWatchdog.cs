using System.ComponentModel;

namespace AgentBridge.App.Core;

public interface IObservedProcess : IDisposable
{
    UpdateObserver.Identity Identity { get; }
    Task WaitForExitAsync(CancellationToken cancel);
}

// The native watchdog's loop: start the observer, say it is ready while holding its handle, and on its exit start
// the next one at once (well inside the 2 s budget). A failed start or publication is retried shortly; until it
// succeeds, readiness names no running observer, so helpers stay refused. It starts no host. Stopping withdraws its
// readiness. If readiness cannot be withdrawn (a few tries), it throws: the watchdog process must then exit, which
// ends its readiness too, since readiness names this exact process.
public static class UpdateWatchdog
{
    public static async Task WatchAsync(UpdateObserver observer, UpdateObserver.Identity self,
        Func<IObservedProcess> start, CancellationToken cancel, TimeSpan? retry = null, string? profile = null)
    {
        var pause = retry ?? TimeSpan.FromMilliseconds(250);
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                IObservedProcess process;
                try { process = start(); }
                catch (Exception e) when (Recoverable(e))
                {
                    if (!await Pause(pause, cancel).ConfigureAwait(false)) { return; }
                    continue;
                }
                using (process)
                {
                    Task exited;
                    try { exited = process.WaitForExitAsync(cancel); }
                    catch (Exception e) when (Recoverable(e)) { exited = Task.FromException(e); }
                    while (!exited.IsCompleted)
                    {
                        try { observer.Ready(self, process.Identity, profile); break; }
                        catch (Exception e) when (Recoverable(e))
                        { await Task.WhenAny(exited, Task.Delay(pause, cancel)).ConfigureAwait(false); }
                    }
                    try
                    {
                        await exited.ConfigureAwait(false);
                        continue;
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
                    catch (Exception e) when (Recoverable(e)) { }
                }
                // An observer whose exit cannot be watched is not supervised: stop saying so, then pause before the
                // next start (the singleton keeps that one waiting while this one may still run).
                if (!await WithdrawAsync(observer, self, pause, cancel).ConfigureAwait(false)) { return; }
                if (!await Pause(pause, cancel).ConfigureAwait(false)) { return; }
            }
        }
        finally { observer.Withdraw(self); }
    }

    // Nothing new starts until readiness is withdrawn; false when cancelled first. Readiness that cannot be withdrawn
    // must not outlive supervision, so after a few tries the failure ends the loop (and the process).
    static async Task<bool> WithdrawAsync(UpdateObserver observer, UpdateObserver.Identity self, TimeSpan pause, CancellationToken cancel)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { observer.Withdraw(self); return true; }
            catch (Exception e) when (Recoverable(e) && attempt < 3)
            {
                if (!await Pause(pause, cancel).ConfigureAwait(false)) { return false; }
            }
        }
    }

    static bool Recoverable(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or Win32Exception;

    static async Task<bool> Pause(TimeSpan pause, CancellationToken cancel)
    {
        try { await Task.Delay(pause, cancel).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
    }
}
