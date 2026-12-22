using AgentBridge.App.Core;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Host.Core.Usage;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Velopack;
using Velopack.Locators;

namespace AgentBridge.App;

public static class Program
{
    internal static RunMarker? Marker { get; private set; }

    internal static void CompleteRun()
    {
        try { Marker?.Complete(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AppLog.Write($"run marker not cleared: {error.GetType().Name}"); }
    }

    // Closing for another profile's update, whose Update.exe may end this process before its quit completes the run.
    internal static void EndingForUpdate()
    {
        try { Marker?.EndingForUpdate(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AppLog.Write($"run marker not marked for the update: {error.GetType().Name}"); }
    }

    // #8272: the stable entry to start once this app has ended, set by the restart for an update (the supervisor, #8401).
    internal static string? RelaunchWith { get; set; }
    // The window was open when the restart was decided: the new start shows it rather than starting in the tray.
    internal static bool RelaunchShown { get; set; }
    // The token IdleRelaunch.Store.Save wrote: only the start that carries it puts the saved words back.
    internal static string? RelaunchToken { get; set; }
    static readonly TimeSpan RelaunchProof = TimeSpan.FromSeconds(30);

    [STAThread]
    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write(e.ExceptionObject as Exception);

        // #3343: a copy of the app outside the installation, handed an update; before Velopack's own.
        if (InPlaceHandoff.Parse(args) is { } handoff) { return InstallHandedOver(handoff); }

        // First: Velopack starts the installed exe with hook arguments on install, update and
        // uninstall, and Run() handles those and exits. The host lives in the app's folder, so
        // it is stopped before an update replaces the folder and started by the new version;
        // uninstall takes away everything the app put outside it.
        // Never applies a downloaded update by itself as the app starts (#516): Velopack's default
        // did, so a release downloaded in the background was installed by the next start of the
        // exe, a second start that only shows the window included, stopping every process in the
        // package (this profile's running app and host, and every other profile's) without a word.
        // A release downloaded waits for Restart to update (AutoUpdater).
        // No host start in the after-update callback (#497, #1167): it was ended by Velopack as soon
        // as the hook exited (1.2.161's run_hook force-stops the package after every hook), and the
        // hook, waiting up to 10 s for that host, took 4-15 s in Velopack's log on one machine (11
        // of 49 killed at its 15 s limit). The restarted app starts the host, once (App.StartHostAsync).
        Lifecycle.SlotLocated(VelopackApp.Build())
            .SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(_ => Lifecycle.RegisterHostPath())
            .OnAfterUpdateFastCallback(_ => Lifecycle.RegisterHostPath())
            .OnBeforeUpdateFastCallback(_ => Lifecycle.BeforeUpdate())
            .OnBeforeUninstallFastCallback(_ => Lifecycle.BeforeUninstall())
            .Run();

        var options = AppOptions.Parse(args);
        CrashLog.Profile = options.Demo ? "demo" : options.Profile;
        if (options.HistoryScrollPreserve) { Paths.DiagnosticRoot = Path.Combine(Path.GetDirectoryName(options.SelfTest!)!, "scroll-preserve-logs"); }
        if (options.LiveListReplay) { Paths.DiagnosticRoot = Path.Combine(Path.GetDirectoryName(options.SelfTest!)!, "live-list-logs"); }
        if (options.WheelNotch) { Paths.DiagnosticRoot = Path.Combine(Path.GetDirectoryName(options.SelfTest!)!, "wheel-notch-logs"); }
        if (options.SelfTest is not null) { SelfTestTrace.Start(); }
        UiCallbacks.Start(survive: options.SelfTest is null);

        // One window per profile: a second start shows the first one's window and leaves.
        using var single = SingleInstance.TryClaim(options);
        if (single is null) { return 0; }

        if (options.SelfTest is null)
        {
            var version = JournalEvents.Version(typeof(Program).Assembly) ?? "0.0.0";
            try
            {
                Marker = RunMarker.Start(Path.Combine(Paths.AppData, "runs", options.Demo ? "demo" : options.Profile), version);
                foreach (var warning in Marker.RecoveryWarnings) { AppLog.Write(warning); }
                if (Marker.EndedForUpdate is { } updated) { AppLog.Write($"last run ({updated}) ended for an update; not offered as a crash"); }
                else if (Marker.StartedAfterUpdate) { AppLog.Write("last run closed for an update; kept recovery reports wait for a later start"); }
                Marker.Reports.Report = outcome => AppLog.Write($"recovery report: {outcome}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write($"run marker not started: {e.GetType().Name}"); }
            AppLog.Write($"app started: {version}");
        }

        // Only an installed app owns the AUMID and the toast activator; a development copy or
        // the demo registers nothing on the machine.
        var installed = !options.Demo && options.IsDefaultProfile && Lifecycle.Installed;
        if (installed)
        {
            Lifecycle.RegisterHostPath();
            _ = ToastActivator.SetCurrentProcessExplicitAppUserModelID(ToastActivator.Aumid);
            ToastActivator.Start();
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(new GuardedSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App(options, single, installed);
        });
        ToastActivator.Stop();
        // #8272: a restart for an update starts the stable entry once this app's lock is let go, so the new start
        // is not turned away as a second one (the lock is why the old app cannot stay up until the new one shows).
        // The new start says it is up by its ready signal; with no sign of it this version is started again, so the
        // person is never left with no app.
        if (RelaunchWith is { } stable)
        {
            single.Dispose();
            List<string> again = ["--profile", options.Profile];
            if (!RelaunchShown) { again.Add("--background"); }
            if (RelaunchToken is { } token) { again.AddRange(["--relaunched", token]); }
            if (!Relaunch(stable, again, options.Profile) && Environment.ProcessPath is { } self)
            {
                AppLog.Write("restart for an update: the new start gave no sign of being up; this version starts again");
                Relaunch(self, again, options.Profile);
            }
        }
        // Slots off, an app that did not confirm the handover, one from before #8955 (#8945 d): the lock let go first, then it starts.
        else if (App.RestartWith is { } restart)
        {
            single.Dispose();
            try
            {
                var start = new System.Diagnostics.ProcessStartInfo(restart) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(restart)! };
                foreach (var a in SettingsViewModel.SlotsOffRestartArguments(options.Profile, options.Background)) { start.ArgumentList.Add(a); }
                System.Diagnostics.Process.Start(start)?.Dispose();
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { AppLog.Write($"slots off: {restart} did not start: {e.Message}"); }
        }
        // Said in the self-test's log: on CI, a run whose result showed no failure once ended with
        // exit code 1, and this tells the app's own code from what happened after it.
        if (options.SelfTest is not null) { AppLog.Write($"self-test: the app ends with exit code {App.ExitCode}"); }
        return App.ExitCode;
    }

    // True once the started app has signalled it is up (SingleInstance.Ready), within RelaunchProof.
    static bool Relaunch(string exe, IReadOnlyList<string> args, string profile)
    {
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, SingleInstance.ReadyName(profile));
        ready.Reset();
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args) { UseShellExecute = false })?.Dispose(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            AppLog.Write($"restart for an update not started: {e.GetType().Name}");
            return false;
        }
        return ready.WaitOne(RelaunchProof);
    }

    // Update.exe's apply, or in place when a held file refuses it; then the app again either way (InPlaceHandoff.Run).
    // What this starts runs in the root: it must not keep the helper folder in use.
    static int InstallHandedOver(InPlaceHandoff handoff)
    {
        System.Diagnostics.Process Start(string exe, IReadOnlyList<string> a) =>
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, a) { WorkingDirectory = handoff.Root, CreateNoWindow = true })!;
        return handoff.Run(LifecycleGuard.Refusal, AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar) + "-staged",
            a => { using var p = Start(Path.Combine(handoff.Root, "Update.exe"), a); p.WaitForExit(); return p.ExitCode; },
            () => InstallBlockers.HeldFiles(handoff.Root), a => Start(Path.Combine(handoff.Root, "current", "AgentBridge.exe"), a).Dispose(), AppLog.Write);
    }
}

// For the self-test only, in the app's log: every exception thrown, caught or not, and the code
// the process ends with. On CI a run once ended with exit code 1 a moment after high contrast was
// turned off, with no crash log and before Main returned; this says what was thrown before it.
static class SelfTestTrace
{
    const int Most = 400;
    static int written;
    [ThreadStatic] static bool writing;

    public static void Start()
    {
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (writing || Interlocked.Increment(ref written) > Most) { return; }
            writing = true;
            try { AppLog.Write($"self-test: thrown on thread {Environment.CurrentManagedThreadId}: {e.Exception.GetType().FullName}: {e.Exception.Message}"); }
            finally { writing = false; }
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => AppLog.Write($"self-test: the process exits with code {Environment.ExitCode}");
    }
}

// The app's single-instance lock, and the signal a second start sends to show the window.
sealed class SingleInstance : IDisposable
{
    readonly Mutex mutex;
    public EventWaitHandle Show { get; }

    SingleInstance(Mutex mutex, EventWaitHandle show)
    {
        this.mutex = mutex;
        Show = show;
    }

    // Set by a started app once its window and tray are up: what a restart for an update waits for (#8272).
    public static string ReadyName(string profile) => $@"Local\AgentBridgeApp.{profile}.ready";

    public static SingleInstance? TryClaim(AppOptions options)
    {
        // The self-test runs beside anything, and claims nothing.
        var name = options.SelfTest is not null ? $"AgentBridgeApp.selftest.{Environment.ProcessId}" : options.Demo ? "AgentBridgeApp.demo" : $"AgentBridgeApp.{options.Profile}";
        var mutex = new Mutex(true, $@"Local\{name}", out var mine);
        if (!mine && options.Handover && options.SelfTest is null) { AppHandover.Confirm(options.Profile); mine = AppHandover.Claim(mutex, AppHandover.Wait); }
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.show");
        if (mine) { return new SingleInstance(mutex, show); }
        if (!options.Background && !options.ToastActivated) { show.Set(); }
        show.Dispose();
        mutex.Dispose();
        return null;
    }

    bool disposed;
    public void Dispose()
    {
        if (disposed) { return; }
        disposed = true;
        try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
        mutex.Dispose();
        Show.Dispose();
    }
    bool disposed;
}

// What installing, updating and uninstalling do beyond Velopack's own copying.
static class Lifecycle
{
    public static bool Installed => new VelopackUpdater(() => false, InlineDispatcher.Instance, "default").InstalledVersion is not null;

    static HostManager Manager() => App.ManagerFor("default");

    // Inside an agent session the hooks do nothing to the host (LifecycleGuard), and say so in
    // the app's log.
    static bool Refused(string what)
    {
        if (LifecycleGuard.Refusal() is not { } why) { return false; }
        AppLog.Write($"{what}: left the host alone: this is running {why}. Installing, updating and uninstalling are for a person.");
        return true;
    }

    public static void RegisterHostPath()
    {
        if (Refused("PATH registration")) { return; }
        SetHostPath(true);
    }

    static void SetHostPath(bool installed)
    {
        try
        {
            if (!VelopackLocator.IsCurrentSet || VelopackLocator.Current.RootAppDir is not { Length: > 0 } root)
            {
                throw new InvalidOperationException("The installation root is unavailable.");
            }
            InstalledHostPath.SetForUser(root, installed, VelopackLocator.Current.IsPortable, AppLog.Write);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or System.Security.SecurityException or System.ComponentModel.Win32Exception
            or DllNotFoundException or EntryPointNotFoundException)
        {
            AppLog.Write($"PATH {(installed ? "registration" : "removal")} failed: {e.GetType().Name}: {e.Message}");
        }
    }

    // Velopack gives each update hook 15 s, and kills one still running then, going on with the
    // update whatever it was doing (https://docs.velopack.io/integrating/hooks). The waits here were 25 s,
    // so a slow stop was killed part-way. Now the hook waits at most HookWait, which leaves the app's
    // own start-up and exit the rest; within it, a usage probe tied to the host (#238) gets
    // HookProbeWait, and the stop itself the remainder.
    static readonly TimeSpan HookWait = TimeSpan.FromSeconds(10);
    static readonly TimeSpan HookProbeWait = TimeSpan.FromSeconds(6);

    // In the old version, before its folder is replaced: the host runs from that folder. Every
    // update the app starts has stopped the host already, waiting for its usage probes however long
    // they took (HostManager.StopAndApplyAsync), so nothing is begun here. One started otherwise
    // finds it running: it is stopped only if its probes are done within HookProbeWait; if not, it
    // is left to Velopack, which ends it with the package (docs/app-windows.md says what that leaves).
    public static void BeforeUpdate()
    {
        // First, while every profile's app is still running: Update.exe ends them all after this hook (even when the host
        // is left alone below), so their runs are not crashes.
        try { AppLog.Write($"update: {RunMarker.MarkLiveRunsForUpdate(Path.Combine(Paths.AppData, "runs"))} running app(s) marked as ending for it"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write($"update: running apps not marked as ending for it: {e.GetType().Name}"); }
        StopForHook("update");
    }

    static void StopForHook(string what)
    {
        if (Refused(what)) { return; }
        try
        {
            var stop = Manager().StopWithinAsync(HookProbeWait);
            if (!stop.Wait(HookWait)) { AppLog.Write($"{what}: the host had not stopped after {HookWait.TotalSeconds:0} s, and Velopack ends it"); }
            else if (stop.Result is { } busy) { AppLog.Write($"{what}: the host was left running, and Velopack ends it: {busy}"); }
        }
        catch (Exception e) { AppLog.Write($"{what}: the host did not stop: {e.GetBaseException().Message}"); }
    }

    // Everything the app put outside its folder: owned hooks, the host stopped, its logon task,
    // the app's Run entry, toast registration and the host's logon marker (#780). The host's profile
    // (key, account, config) stays, like any app's data, so reinstalling picks up where it was;
    // docs/app-windows.md.
    public static void BeforeUninstall()
    {
        if (Refused("uninstall")) { return; }
        SetHostPath(false);
        var manager = Manager();
        // Velopack terminates this callback after 30 seconds; reserve time for registration cleanup.
        // The stop waits for a busy usage probe (#238) only within those 12 s: past them it is not
        // stopped, its hooks are left alone, and Velopack ends it with the package. Not StopWithinAsync:
        // its "not running" is also a host that refused this app or is not answering, whose hooks
        // must stay.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var stopped = false;
        try { manager.StopAsync(stop.Token).GetAwaiter().GetResult(); stopped = true; }
        catch (Exception e) { AppLog.Write($"uninstall: the host did not stop; hooks were left alone: {e.Message}"); }
        if (stopped)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { AppLog.Write($"uninstall: {manager.RemoveOwnedHooksAsync(new CommandRunner(), cleanup.Token).GetAwaiter().GetResult()}"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or OperationCanceledException)
            {
                AppLog.Write($"uninstall: hooks were not fully disconnected: {e.Message}");
            }
        }
        try { manager.SetStartAtSignIn(false); } catch (Exception e) { AppLog.Write($"uninstall: the logon task stays: {e.Message}"); }
        try { new RunKey(Paths.Exe).Set(false); } catch (Exception e) { AppLog.Write($"uninstall: the Run entry stays: {e.Message}"); }
        try { ToastActivator.Unregister(); } catch (Exception e) { AppLog.Write($"uninstall: the toast registration stays: {e.Message}"); }
        try { AgentBridge.Host.Core.Restore.VolatileLogonMarker.RemoveAll(); } catch (Exception e) { AppLog.Write($"uninstall: the host's logon marker stays: {e.Message}"); }
    }

    // D3c: started from a slot, the app's installed identity is the slot's own (SlotVelopackLocator); anywhere else Velopack's.
    internal static VelopackApp SlotLocated(VelopackApp app) =>
        OperatingSystem.IsWindows() && SlotInstall.RunsFromSlot(Environment.ProcessPath) ? app.SetLocator(AgentBridge.Host.SlotVelopackLocator.Create()) : app;
}
