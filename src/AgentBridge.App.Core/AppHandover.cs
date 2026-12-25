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
    // The old app closes only once the new one confirms it took over (Q12): an app from before #8955 ignores --handover and
    // never does. Within the UI thread's hang watchdog (15 s), as this app waits on it.
    public static readonly TimeSpan ConfirmWait = TimeSpan.FromSeconds(10);
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    public static string Ack(string profile) => $@"Local\AgentBridgeApp.{profile}.handover";

    // Null once the new app has confirmed and this one is closing (or, if it did not, this one is closing and main's
    // restart starts it once this one has let go); else why not (this app stays open). start gives whether the app it
    // started confirmed within a time.
    public static string? Start(string exe, string profile, Func<ProcessStartInfo, Func<TimeSpan, bool>?> start, Func<bool> close, Func<bool> closeThenStart, TimeSpan? wait = null)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var a in new[] { "--profile", profile, Argument }) { info.ArgumentList.Add(a); }
        Func<TimeSpan, bool>? confirmed;
        try { confirmed = start(info); }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException) { return $"it did not start: {e.Message}"; }
        // Q12's P2: an app that left, or is alive but never confirmed, starts under main's restart once this one let go of its lock.
        if (confirmed?.Invoke(wait ?? ConfirmWait) != true) { return closeThenStart() ? null : "it did not confirm and this app could not close"; }
        // Confirmed but this one cannot close: the new one gives up after Wait and shows this window.
        return close() ? null : "it could not close";
    }

    // The old app's side: starts the new one with its confirmation waiting, and gives whether it confirmed within a time.
    public static Func<TimeSpan, bool>? StartConfirmed(ProcessStartInfo info, string profile)
    {
        var ack = new EventWaitHandle(false, EventResetMode.ManualReset, Ack(profile));
        ack.Reset();
        Process? started;
        try { started = Process.Start(info); }
        catch { ack.Dispose(); throw; }
        return t => { using (ack) using (started) { return Confirmed(ack, () => started?.HasExited ?? true, t); } };
    }

    // Whether ack is set within wait; an app that has left is not waited for.
    public static bool Confirmed(WaitHandle ack, Func<bool> left, TimeSpan wait)
    {
        var clock = Stopwatch.StartNew();
        return Confirmed(ack, left, wait, () => clock.Elapsed);
    }

    // The same, against a given clock (tests drive it); internal so the clock is no public API (#9503).
    internal static bool Confirmed(WaitHandle ack, Func<bool> left, TimeSpan wait, Func<TimeSpan> elapsed)
    {
        while (true)
        {
            // #8974 (1): one reading per pass, so the rest waited for is never negative (WaitOne throws, and -1 ms waits forever).
            var rest = wait - elapsed();
            if (rest <= TimeSpan.Zero) { break; }
            if (ack.WaitOne(rest < Poll ? rest : Poll)) { return true; }
            if (left()) { break; }
        }
        return ack.WaitOne(0);
    }

    // The new app's side, before it waits for the old one's lock.
    public static void Confirm(string profile)
    {
        if (OperatingSystem.IsWindows() && EventWaitHandle.TryOpenExisting(Ack(profile), out var ack)) { using (ack) { ack.Set(); } }
    }
    // The new app's side: the old one's lock, once it lets go within wait. An old one that ended without letting go leaves it abandoned, which is taken.
    public static bool Claim(Mutex mutex, TimeSpan wait)
    {
        try { return mutex.WaitOne(wait); }
        catch (AbandonedMutexException) { return true; }
    }
}