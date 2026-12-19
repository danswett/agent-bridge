using AgentBridge.Host.Core.Processes;

namespace AgentBridge.Host;

// What else runs from this installation, which an update or a restart asked for from another device must not cut off
// (ManageService's OtherProfileHosts). Velopack ends every process in the package, and another profile's host cannot
// be asked from here: its pipe takes management only from the app.
//
// This file also held the host's own updater for Home Assistant's Install and Check buttons and the gate before its
// install. Both are removed (#8411): the host checks for, downloads and installs nothing itself.
static class HostUpdateGate
{
    // Another profile's host running from this installation, or one that cannot be looked at
    // (not knowing is not permission), as the app's PackageProcesses sees them.
    public static string? OtherHosts() => OtherHosts(AppContext.BaseDirectory, Environment.ProcessId, NativeHostProcesses.Running());

    internal static string? OtherHosts(string appFolder, int ownPid, IEnumerable<NativeHostProcesses.Observed> running)
    {
        foreach (var p in NativeHostProcesses.Serving(appFolder, running))
        {
            if (p.Pid == ownPid) { continue; }
            return p.Image is null ? $"agent-bridge-host (pid {p.Pid}) runs and cannot be looked at"
                : $"another profile's host (pid {p.Pid}) runs from this installation";
        }
        // Only the app waits for keepers to exit after their hosts' update stop (HostManager.KeepersEndedAsync); nothing here would.
        foreach (var p in NativeHostProcesses.Keepers(appFolder, running))
        {
            return $"a headless session's keeper (pid {p.Pid}) runs from this installation";
        }
        return null;
    }
}
