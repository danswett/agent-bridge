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
    // An app from before #8955 ignores --handover: it finds this one's lock, shows this window and leaves within this.
    public static readonly TimeSpan LeftAtOnce = TimeSpan.FromSeconds(3);

    // Null once the new app has started (or, if it left at once, will start once this one has closed) and this one is
    // closing; else why not (this app stays open). start gives whether the app it started has left within a time.
    public static string? Start(string exe, string profile, Func<ProcessStartInfo, Func<TimeSpan, bool>?> start, Func<bool> close, Func<bool> closeThenStart)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var a in new[] { "--profile", profile, Argument }) { info.ArgumentList.Add(a); }
        Func<TimeSpan, bool>? left;
        try { left = start(info); }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException) { return $"it did not start: {e.Message}"; }
        // Q12's P2: main's restart once this one has let go of its lock (Program), which an older app starts under.
        if (left?.Invoke(LeftAtOnce) == true) { return closeThenStart() ? null : "it left at once and this app could not close"; }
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