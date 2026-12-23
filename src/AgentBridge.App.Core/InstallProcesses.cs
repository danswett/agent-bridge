using System.Diagnostics;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// U4 N3a of #6367 (no-restart-update-architecture.md section 5 steps 3-6): this installation's launcher and host
// processes, told apart by their images and parents rather than by name, for the root observer's adapters. A pair is a
// host (agent-bridge-host) whose parent is the launcher (agent-bridge-hostw) beside it, both by pid and exact start; the
// same image run by any other readable program (an agent's MCP server, a session console, a CLI verb) is a helper, not a
// host. A
// launcher passes 75 up as Switch only when it is a slot hostw (root\slots\<slot>) the root alias (root\agent-bridge-hostw)
// started. Only full image paths count, by their exact file names. Anything that cannot be read (a process of this
// session whose image or start is unknown), or more than one pair in one folder (profiles side by side), names no pair:
// the switch then fails safe through its health gate. Only this session's processes are looked at. No caller yet.
public sealed class InstallProcesses(string root, Func<IReadOnlyList<int>> hosts, Func<int, IReadOnlyList<PeerProcess>> chain,
    Func<IReadOnlyList<int>>? launchers = null)
{
    static readonly string Launcher = OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw",
        Host = OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host";
    readonly string root = Path.GetFullPath(root);

    // This session's processes: every agent-bridge-host in it, every agent-bridge-hostw apart, and each one's ancestry
    // (itself first) as the OS reports it.
    public static InstallProcesses ForThisMachine(string root) => new(root, () => Running(Host), pid => Chain(ProcessChain.Read(pid)), () => Running(Launcher));

    // An ancestry read in part (the walk stopped at a process it could not read: Linux hidepid, say) ends in an unreadable
    // entry, so what sits above what was read is unknown, never absent: no root alias known missing, no host taken for a
    // helper (#9650 IFRH6).
    internal static IReadOnlyList<PeerProcess> Chain(ProcessAncestry ancestry) =>
        ancestry is { Complete: false, Processes: [_, ..] read } ? [.. read, new PeerProcess(0, null, null)] : ancestry.Processes;

    static IReadOnlyList<int> Running(string image)
    {
        using var self = Process.GetCurrentProcess();
        var found = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(image));
        try
        {
            var ours = new List<int>();
            foreach (var p in found)
            {
                try { if (p.SessionId == self.SessionId) { ours.Add(p.Id); } }
                // One that has gone, or cannot be asked: counted, so its doubt names no pair.
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { ours.Add(p.Id); }
            }
            return ours;
        }
        finally { foreach (var p in found) { p.Dispose(); } }
    }

    // The one pair running from this folder (root-relative, as a slot's RelativePath), or null. Given a launcher (a profile's,
    // by its record: #9651 IFXbZ), only the pair under that exact process (pid and start) counts.
    public UpdateTransaction.Pair? PairIn(string relativeFolder, (int Pid, long Started)? under = null)
    {
        var folder = Path.GetFullPath(Path.Combine(root, relativeFolder));
        UpdateTransaction.Pair? found = null;
        var doubt = false;
        // Hosts only: a launcher that cannot be read is no doubt about a host's pair.
        foreach (var pid in hosts())
        {
            var ancestry = chain(pid);
            // A host whose image cannot be told might be this folder's: doubt, not a miss.
            if (ancestry is not [var host, ..] || host.Id != pid || !Full(host.Image)) { doubt = true; continue; }
            if (!Is(host.Image, folder, Host)) { continue; }
            // Its parent says what it is: the launcher beside it (the serving host); any other readable program that is no
            // launcher (a helper the host's image also runs as: an agent's MCP server, a session console, a CLI verb),
            // skipped; anything else, doubt.
            if (ancestry is not [_, { } parent, ..] || !Full(parent.Image)) { doubt = true; continue; }
            if (!Named(parent.Image!, Launcher)) { continue; }
            if (ancestry is not [{ StartedAt: { } hostStarted }, { StartedAt: { } launcherStarted } launcher, ..] || !Is(launcher.Image, folder, Launcher))
            {
                doubt = true;
                continue;
            }
            if (under is { } only && (launcher.Id != only.Pid || launcherStarted.UtcTicks != only.Started)) { continue; }
            if (found is not null) { return null; }
            found = new(host.Id, hostStarted.UtcTicks, launcher.Id, launcherStarted.UtcTicks);
        }
        return doubt ? null : found;
    }

    // Every host and launcher of this session: what In and RootAliasMayRun look through.
    IEnumerable<int> All() => hosts().Concat(launchers?.Invoke() ?? []);

    // Every launcher and serving host (one a launcher started) running from this folder (root-relative), each by pid and
    // exact start; helpers running the host's image (an agent's MCP server, a session console) are not among them. Null
    // when any process of this session might be one of them but cannot be told (its image, parent or start unknown).
    public IReadOnlyList<PeerProcess>? In(string relativeFolder)
    {
        var folder = Path.GetFullPath(Path.Combine(root, relativeFolder));
        var found = new List<PeerProcess>();
        foreach (var pid in All())
        {
            var ancestry = chain(pid);
            if (ancestry is not [var self, ..] || self.Id != pid || !Full(self.Image)) { return null; }
            var host = Is(self.Image, folder, Host);
            if (!host && !Is(self.Image, folder, Launcher)) { continue; }
            if (host)
            {
                if (ancestry is not [_, { } parent, ..] || !Full(parent.Image)) { return null; }
                if (!Named(parent.Image!, Launcher)) { continue; }
            }
            if (self.StartedAt is null) { return null; }
            found.Add(self);
        }
        return found;
    }

    // The root alias that started this launcher (its parent, by exact start), or none; not Known when that cannot be told
    // (the launcher's own entry, its parent's image, or a root alias parent's start unreadable). The launcher is that exact
    // process: one whose id now names another (a different start) is not told, so no other launcher's alias is named.
    public (bool Known, PeerProcess? Alias) RootAliasAbove(PeerProcess launcher) => chain(launcher.Id) switch
    {
        [{ } self, ..] when self.Id != launcher.Id || self.StartedAt is null || self.StartedAt != launcher.StartedAt => (false, null),
        [_] => (true, null),
        [_, { } parent, ..] when !Full(parent.Image) => (false, null),
        [_, { } parent, ..] when Is(parent.Image, root, Launcher) => parent.StartedAt is null ? (false, null) : (true, parent),
        [_, _, ..] => (true, null),
        _ => (false, null),
    };

    // Whether the root alias (root\agent-bridge-hostw) runs, or might: a process that cannot be told counts. control names
    // the update's own processes that run the root image too (the watchdog, the observer), by pid and exact start: no alias.
    public bool RootAliasMayRun(Func<int, long, bool>? control = null) => All().Any(pid =>
        chain(pid) is not [var self, ..] || self.Id != pid || !Full(self.Image)
        || (Is(self.Image, root, Launcher) && !(self.StartedAt is { } started && control?.Invoke(self.Id, started.UtcTicks) == true)));

    // Whether the recorded launcher, that exact process, is a slot hostw started by the root alias.
    public bool LauncherPassesSwitch(UpdateTransaction.Pair pair) =>
        chain(pair.LauncherPid) is [{ StartedAt: { } started } launcher, { } parent, ..]
        && launcher.Id == pair.LauncherPid && started.UtcTicks == pair.LauncherStarted
        && launcher.Image is { } image && Full(image) && Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(image))) is { } slots
        && Same(slots, Path.Combine(root, "slots")) && Is(launcher.Image, Path.GetDirectoryName(Path.GetFullPath(image))!, Launcher)
        && Is(parent.Image, root, Launcher);

    // A full path, never a bare name a failed read falls back to (which would resolve against this process's folder).
    static bool Full(string? image) => image is not null && Path.IsPathFullyQualified(image);

    static bool Is(string? image, string folder, string name) => Full(image)
        && Same(Path.GetDirectoryName(Path.GetFullPath(image!)), folder) && Named(image!, name);

    static bool Named(string image, string name) =>
        string.Equals(Path.GetFileName(image), name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
