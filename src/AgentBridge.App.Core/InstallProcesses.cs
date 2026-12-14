using System.Diagnostics;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// U4 N3a of #6367 (no-restart-update-architecture.md section 5 steps 3-6): this installation's launcher and host
// processes, told apart by their images and parents rather than by name, for the root observer's adapters. A pair is a
// host (agent-bridge-host) whose parent is the launcher (agent-bridge-hostw) beside it, both by pid and exact start. A
// launcher passes 75 up as Switch only when it is a slot hostw (root\slots\<slot>) the root alias (root\agent-bridge-hostw)
// started. Anything that cannot be read, or more than one pair in one folder (profiles side by side), names no pair:
// the switch then fails safe through its health gate. No caller yet.
public sealed class InstallProcesses(string root, Func<IReadOnlyList<int>> hosts, Func<int, IReadOnlyList<PeerProcess>> chain)
{
    const string Launcher = "agent-bridge-hostw", Host = "agent-bridge-host";
    readonly string root = Path.GetFullPath(root);

    // This machine's processes: every agent-bridge-host, and each one's ancestry (itself first) as the OS reports it.
    public static InstallProcesses ForThisMachine(string root) => new(root, Running, ProcessChain.Of);

    static IReadOnlyList<int> Running()
    {
        var found = Process.GetProcessesByName(Host);
        try { return [.. found.Select(p => p.Id)]; }
        finally { foreach (var p in found) { p.Dispose(); } }
    }

    // The one pair running from this folder (root-relative, as a slot's RelativePath), or null.
    public UpdateTransaction.Pair? PairIn(string relativeFolder)
    {
        var folder = Path.GetFullPath(Path.Combine(root, relativeFolder));
        UpdateTransaction.Pair? found = null;
        foreach (var pid in hosts())
        {
            if (chain(pid) is not [{ StartedAt: { } hostStarted } host, { StartedAt: { } launcherStarted } launcher, ..]
                || host.Id != pid || !Is(host.Image, folder, Host) || !Is(launcher.Image, folder, Launcher))
            {
                continue;
            }
            if (found is not null) { return null; }
            found = new(host.Id, hostStarted.UtcTicks, launcher.Id, launcherStarted.UtcTicks);
        }
        return found;
    }

    // Whether the recorded launcher, that exact process, is a slot hostw started by the root alias.
    public bool LauncherPassesSwitch(UpdateTransaction.Pair pair) =>
        chain(pair.LauncherPid) is [{ StartedAt: { } started } launcher, { } parent, ..]
        && launcher.Id == pair.LauncherPid && started.UtcTicks == pair.LauncherStarted
        && launcher.Image is { } image && Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(image))) is { } slots
        && Same(slots, Path.Combine(root, "slots")) && Is(launcher.Image, Path.GetDirectoryName(Path.GetFullPath(image))!, Launcher)
        && Is(parent.Image, root, Launcher);

    static bool Is(string? image, string folder, string name) => image is not null
        && Same(Path.GetDirectoryName(Path.GetFullPath(image)), folder)
        && string.Equals(Path.GetFileNameWithoutExtension(image), name, StringComparison.OrdinalIgnoreCase);

    static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
