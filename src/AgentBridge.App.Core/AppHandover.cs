using System.ComponentModel;
using System.Diagnostics;

namespace AgentBridge.App.Core;

// #8945 (d): slots off moves this profile's app onto current. The new app is started while this one still has its
// window, so a start that fails is said there and this app stays; this one closes only once it has started. The new
// one, started with --handover, waits for this one's single-instance lock rather than showing it and leaving.
public static class AppHandover
{
    public const string Argument = "--handover";
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // Null once the new app has started and this one is closing; else why not (this app stays open).
    public static string? Start(string exe, string profile, Func<ProcessStartInfo, IDisposable?> start, Func<bool> close)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var a in new[] { "--profile", profile, Argument }) { info.ArgumentList.Add(a); }
        try { start(info)?.Dispose(); }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException) { return $"it did not start: {e.Message}"; }
        // Started but this one cannot close: the new one gives up after Wait and shows this window.
        return close() ? null : "it could not close";
    }

    // The new app's side: the old one's lock, once it lets go within wait. An old one that ended without letting go leaves it abandoned, which is taken.
    public static bool Claim(Mutex mutex, TimeSpan wait)
    {
        try { return mutex.WaitOne(wait); }
        catch (AbandonedMutexException) { return true; }
    }
}