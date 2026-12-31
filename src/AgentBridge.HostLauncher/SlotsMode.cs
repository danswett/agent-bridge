using System.Runtime.InteropServices;
using AgentBridge.App.Core;
using AgentBridge.Protocol;

namespace AgentBridge.HostLauncher;

// `agent-bridge-hostw slots on|off|status` (C6, docs/design/update-coordinator.md): Settings' "Install updates beside
// running sessions" from a terminal. On and off are HostManager's own, so the preconditions are the switch's: the
// person-only guard (LifecycleGuard), the install lock and no recorded update. Here, not in the host, because hostw
// joins its parent's console, so the terminal gets the exit code. Exit 0 done, 4 refused (as #67's host guard), 2 usage, 1 failed, 3 off
// but a running host was not restarted onto current (hostw may not restart hosts: it moves at its next restart).
internal static class SlotsMode
{
    internal static bool Requested(string[] args) => args.Length > 0 && args[0] == "slots";

    internal static Task<int> RunAsync(string[] args, Action<string> log)
    {
        UseParentConsole();
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("slots: only an installed Windows app uses slots");
            return Task.FromResult(1);
        }
        HostManager manager;
        try
        {
            var folder = AppContext.BaseDirectory;
            // The root's stable copy is no payload: it speaks for the installation whose current is beside it.
            if (SlotEntry.RootForPayload(folder) is null && File.Exists(Path.Combine(folder, "Update.exe"))) { folder = Path.Combine(folder, "current"); }
            manager = new HostManager(new InstallLayout(folder, AgentBridge.Transport.ProfileFolders.DefaultRoot, "default"),
                new WindowsLogonTasks(), new SystemProcesses()) { Log = log };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine($"slots: the installation cannot be read ({e.Message})");
            return Task.FromResult(1);
        }
        return RunAsync(args, manager, Console.Out, Console.Error);
    }

    // guard: null is the person-only LifecycleGuard; tests name their own.
    internal static async Task<int> RunAsync(string[] args, HostManager manager, TextWriter output, TextWriter error, Func<string?>? guard = null)
    {
        try
        {
            switch (args)
            {
                case ["slots", "status"]:
                    return Status(manager, output, error);
                case ["slots", "on"]:
                    await manager.ActivateSlotsAsync(guard).ConfigureAwait(false);
                    output.WriteLine("slots: on. The next update installs beside running hosts and sessions, which move at their next start.");
                    return 0;
                case ["slots", "off"]:
                    var (restarted, notRestarted, _) = await manager.DeactivateSlotsAsync(guard).ConfigureAwait(false);
                    output.WriteLine($"slots: off. Updates replace the installed app again; {restarted} host(s) restarted onto current.");
                    // #8860: an older host in current\ admits only current\AgentBridge.exe; an app still in a slot is refused.
                    output.WriteLine($"If {Product.Name} is open, quit {Product.Name} and start it from the Start menu before you update, so it runs from current.");
                    if (notRestarted.Count == 0) { return 0; }
                    error.WriteLine($"slots: {notRestarted.Count} running host(s) were NOT restarted and still run from their slot until they restart (Restart in the app moves them now):");
                    foreach (var why in notRestarted) { error.WriteLine($"  {why}"); }
                    return 3;
                default:
                    error.WriteLine("usage: agent-bridge-hostw slots on|off|status");
                    return 2;
            }
        }
        catch (HostRefusedException e)
        {
            error.WriteLine($"slots: refused: {e.Message}");
            return 4;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or System.Text.Json.JsonException)
        {
            error.WriteLine($"slots: failed: {e.Message}");
            return 1;
        }
    }

    static int Status(HostManager manager, TextWriter output, TextWriter error)
    {
        if (SlotEntry.RootForPayload(manager.Layout.AppFolder) is not { } root)
        {
            error.WriteLine("slots: this copy of the app is not an installation that uses slots");
            return 1;
        }
        output.WriteLine($"slots: {(SlotActivation.IsOn(root) ? "on" : "off")}");
        output.WriteLine($"install root: {root}");
        string active;
        try
        {
            using var snapshot = new SlotPointer(root).Read();
            active = snapshot is null ? "none (legacy current)" : snapshot.Target.Slot.Version;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        { active = $"unreadable ({e.Message})"; }
        output.WriteLine($"active slot: {active}");
        return 0;
    }

    // hostw is a WinExe: a person's terminal sees its lines only once it joins that console. Redirected output (a pipe,
    // which also makes PowerShell wait for the exit code) is kept as it is.
    static void UseParentConsole()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        if (GetStdHandle(StdOutput) is 0 or -1) { AttachConsole(AttachParent); }
        if (GetStdHandle(StdError) is 0 or -1) { Console.SetError(Console.Out); }
    }

    const int StdOutput = -11;
    const int StdError = -12;
    const uint AttachParent = unchecked((uint)-1);
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll")] static extern nint GetStdHandle(int handle);
}
