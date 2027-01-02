using AgentBridge.Protocol;

namespace AgentBridge.HostLauncher;

// Starts the host again after it crashed (#106), a few times, sooner rather than later, then
// gives up and says so. Task Scheduler's restart-on-failure was meant to do this, but it acts only
// when the task fails to launch, never when its process exits with an error: on 2026-10-30 a
// shadow host crashed (#103's cause) and its task sat Ready, 0xE0434352, for hours, the machine
// dark on every phone.
//
// The exit-code contract: everything the host does on purpose ends with a small code (0 stopped,
// whether by the app, host.stop, an update or an uninstall; 2 usage; 3 another host has the
// profile; 4 refused; HostLauncherContract.Restart for host.restart, which is started again at
// once), and so does whatever ended it on purpose (-1 from the app's Process.Kill when a stop is
// not obeyed, 1 from Task Manager, Ctrl+C or log-off's 0xC000013A, SIGTERM or SIGKILL). None of
// those is restarted as a crash. Only a crash is: an unhandled .NET exception (0xE0434352, or
// SIGABRT off Windows) or another fatal fault, including one on the way out of a restart, before
// the host could say so (#239's review).
public sealed class HostSupervisor
{
    // Each well under the app's 20 s start timeout, so a Start pressed during one gets the host it
    // brings up rather than a refusal, and one launcher never outlasts the app's wait for it.
    public static readonly IReadOnlyList<TimeSpan> DefaultBackoff = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(12)];

    // Runs the host once, to its end: its exit code.
    public required Func<CancellationToken, Task<int>> RunHost { get; init; }
    public Action<string> Log { get; init; } = _ => { };
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }
    public IReadOnlyList<TimeSpan> Backoff { get; init; } = DefaultBackoff;
    // A host that ran this long before crashing has its attempts back: a crash a day is not a loop.
    public TimeSpan Healthy { get; init; } = TimeSpan.FromMinutes(10);
    public bool Windows { get; init; } = OperatingSystem.IsWindows();
    // Whether the app has stopped the host on purpose (HostLauncherContract.StopMarker), and
    // forgetting such a stop: a launcher starting is itself a start on purpose.
    public Func<bool> Stopped { get; init; } = () => false;
    public Action ClearStopped { get; init; } = () => { };
    // Before each start of the host, ahead of the look for a stop: the launcher makes itself
    // findable by the app (its record, #420).
    public Action BeforeStart { get; init; } = () => { };
    // The host's process ended, with its exit code and whether that is a crash: told for the host's own record of its
    // switches (#8398, LauncherExits), and nothing else. It cannot change what this does next.
    public Action<int, bool>? Exited { get; init; }
    // Started by the stable root launcher (HostLauncherContract.StableEntryVariable): host.restart
    // is passed up as HostLauncherContract.Switch rather than started again from this folder; and,
    // for the launcher started after a switch, a stop marker is left standing.
    public bool PassesUpRestart { get; init; }
    public bool ResumesSwitch { get; init; }

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        if (!ResumesSwitch) { ClearStopped(); }
        var crashes = 0;
        while (true)
        {
            BeforeStart();
            // A Stop that came once this launcher had cleared the last one, and found it neither by
            // its pipe nor its record, not yet made: the app writes the marker before it looks for
            // the launcher, and this looks for the marker only once findable, so either the app
            // finds this launcher or this sees the stop (#420's review).
            if (Stopped()) { return Stop(0); }
            var started = Time.GetTimestamp();
            var code = await RunHost(ct);
            try { Exited?.Invoke(code, IsCrash(code, Windows)); }
            catch (Exception e) when (e is not OutOfMemoryException) { Log($"switch: not measured: {e.GetType().Name}"); }
            // A Stop from the app while the host was ending, crashing or starting, or while this
            // waited to start it again, which the host's pipe could not hear (#106's review): it is
            // looked for just before every start after the first, so none follows a stop.
            if (Stopped()) { return code == AgentBridge.Local.HostLauncherContract.Restart || IsCrash(code, Windows) ? Stop(code) : code; }
            // host.restart, the host fully stopped: its replacement, at once and still watched.
            if (code == AgentBridge.Local.HostLauncherContract.Restart)
            {
                if (PassesUpRestart)
                {
                    Log("the host restarted; handing its replacement to the stable launcher, which starts the active slot's");
                    return AgentBridge.Local.HostLauncherContract.Switch;
                }
                crashes = 0;
                continue;
            }
            if (!IsCrash(code, Windows)) { return code; }
            if (Time.GetElapsedTime(started) >= Healthy) { crashes = 0; }
            if (crashes == Backoff.Count)
            {
                Log($"the host crashed (exit code {Describe(code)}) {crashes + 1} times in a row; not starting it again: start it from the {Product.App} once the cause is fixed");
                return code;
            }
            var wait = Backoff[crashes++];
            Log($"the host crashed (exit code {Describe(code)}); starting it again in {wait.TotalSeconds:0} s (attempt {crashes} of {Backoff.Count})");
            await (Delay ?? ((d, c) => Task.Delay(d, Time, c)))(wait, ct);
            if (Stopped()) { return Stop(code); }
        }
    }

    int Stop(int code)
    {
        Log($"the host was stopped from the {Product.App}; not starting it again");
        return code;
    }

    public static bool IsCrash(int code, bool windows)
    {
        if (!windows)
        {
            // 128 + the fatal signal: SIGILL, SIGTRAP, SIGABRT (an unhandled .NET exception), SIGBUS,
            // SIGFPE, SIGSEGV, SIGSYS. Not SIGINT, SIGKILL or SIGTERM, which someone sent.
            return code is 132 or 133 or 134 or 135 or 136 or 139 or 159;
        }
        // An NTSTATUS error or warning, or an exception code: 0xE0434352 for an unhandled .NET
        // exception, 0xC0000005, 0xC00000FD, 0xC0000409 and the like. Not -1 (TerminateProcess from
        // Process.Kill) or 0xC000013A (ended by Ctrl+C, closing or logging off).
        return unchecked((uint)code) >= 0x80000000u && code != -1 && unchecked((uint)code) != 0xC000013Au;
    }

    static string Describe(int code) => code < 0 ? $"0x{unchecked((uint)code):X8}" : code.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
