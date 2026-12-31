using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// HostCli: this host's own program beside it, run by a person outside any agent session, as
// `agent-bridge-host migrate` and `rollback` are. It may restart the host, which they must to
// hand the hook spool over and back (docs/migration.md), and nothing else the app may.
// UpdateObserver: this installation's own root launcher (root\agent-bridge-hostw.exe beside Update.exe), outside any agent
// session, which runs only its update modes (no-restart-update-architecture.md section 5 step 3). It may ask this host for
// host.restart for a switch, bound to the installation's pending transaction (SwitchBaseline), and nothing else.
public enum CallerKind { App, Agent, Other, HostCli, UpdateObserver }

// Who a local connection is, for what it may do: the Agent Bridge app, something running
// inside an agent session, or anything else of the same user. Description says which, for a
// person and the log ("inside the copilot session 1a2b3c4d (pid 4120)").
public sealed record Caller(CallerKind Kind, string Description);

public interface ICallerGuard
{
    // fresh asks again now; otherwise a classification of this connection a few seconds old
    // will do. Managing the host always asks afresh; the session ops, of which an attachment
    // upload sends thousands in a row, do not.
    Caller Classify(IProtocolChannel channel, bool fresh = false);
    bool IsUpdateReporter(IProtocolChannel channel) => false;
}

// Design §6.3 invariant 13: no session launched by the bridge, nor any agent process, may stop
// or restart its host, sign it in or change its settings through the local pipe. On 2026-10-15
// an agent ran `agent-ha-bridge restart`; the new daemon then took that agent for an
// unaccounted process, held discovery, and every resumable session vanished from the phone.
//
// A connection is an agent's when its process, or any process it descends from, is one the host
// knows to be an agent's (KnownProcess, matched by id and start time so a reused id does not
// count) or is an agent CLI by name (AgentAncestry). It is the app when, failing that, its
// ancestry was read in full and its own executable is AppExecutable beside this host, which is
// how the app ships (docs/app-windows.md), or, in an installation, that of a folder the slot
// pointer names (IsAppImage). Anything else is Other: a person's script, say, which
// may still read and answer as before, but not manage the host. So is one whose ancestry could
// not be read in full: an agent may sit above what was read (fails closed).
//
// This is a safety rail, not a security boundary. Every process here runs as the same user, who
// can read the device key and config.json, write config.json directly, end the host with Task
// Manager, copy any executable to the app's name, or start one detached from the agent so that it
// descends from nothing. What it stops is an agent following an instruction, or making a
// mistake, through the obvious door: the agent-ha-bridge incident, not an attacker.
public sealed class CallerGuard(Func<IReadOnlyList<KnownProcess>> known, string? appImage, IReadOnlyList<string>? agentNames = null, TimeProvider? time = null,
    Func<IProtocolChannel, ProcessAncestry>? ancestryOf = null, string? hostImage = null, Func<PeerProcess?>? desktopShell = null,
    Func<IReadOnlyList<string>?>? namedApps = null, Func<int, uint?>? sessionOf = null, Func<int?>? scheduler = null, string? observerImage = null) : ICallerGuard
{
    // The desktop shell (GetShellWindow's process), for callers that require it (desktopShell).
    public static PeerProcess? DesktopShell()
    {
        if (!OperatingSystem.IsWindows() || GetWindowThreadProcessId(GetShellWindow(), out var id) == 0 || id == 0) { return null; }
        return ProcessChain.Read((int)id).Processes.FirstOrDefault(p => p.Id == id);
    }

    // The Windows app's executable as it ships: AgentBridge.App.csproj's AssemblyName, which
    // build/pack-app.ps1 packs beside the host. Not the project's name.
    public const string AppExecutable = "AgentBridge.exe";

    // The stable stdio shim an agent's MCP entry runs (src/AgentBridge.McpShim's AssemblyName).
    public const string McpShimExecutable = "agent-bridge-mcp.exe";

    // How long a connection's classification stands for the session ops. Each one lists every
    // agent process (nine scans), and a 100 MiB attachment is some nine thousand chunks.
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(5);

    readonly IReadOnlyList<string> names = agentNames ?? AgentAncestry.AgentNames;
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<IProtocolChannel, Seen> seen = new();

    sealed record Seen(Caller Caller, DateTimeOffset At);

    // LocalServer has already checked the peer's account and elevation. Reporting updater
    // state needs the canonical app's own image, not its incidental parents or person authority.
    public bool IsUpdateReporter(IProtocolChannel channel) =>
        channel is LocalChannel && Ancestry(channel).Processes.FirstOrDefault()?.Image is { } image
        && Path.IsPathFullyQualified(image) && IsAppImage(image);

    ProcessAncestry Ancestry(IProtocolChannel channel) =>
        ancestryOf?.Invoke(channel) ?? (channel as LocalChannel)?.Peer?.Ancestry ?? ProcessAncestry.Unknown;

    // In an installation, only the apps of the folders it names (SlotLayout.NamedEntries, #8254): after a slot switch the
    // host runs on from the payload it started in while the app starts from the new slot (#8338), and a folder nothing
    // names is no app's, even the one beside this host. Outside one (namedApps absent or null), the app beside this host.
    bool IsAppImage(string? image) => image is not null
        && (namedApps?.Invoke() is { } named ? named.Any(app => Same(image, app)) : Same(image, appImage));

    // Always case-insensitive, as Windows paths are, wherever the host runs. Named entries are spelled from the
    // installation root's final path, the spelling a caller's image is reported in. Only GetFullPath on the caller's side:
    // an app started through an 8.3 (short-name) spelling is reported in that spelling and does not match. Not expected in
    // normal use, where the launcher starts the app by its long name.
    static bool Same(string image, string? app) => app is not null
        && string.Equals(Path.GetFullPath(image), Path.GetFullPath(app), StringComparison.OrdinalIgnoreCase);

    public Caller Classify(IProtocolChannel channel, bool fresh = false)
    {
        var now = clock.GetUtcNow();
        if (!fresh && seen.TryGetValue(channel, out var last) && now - last.At < MaxAge) { return last.Caller; }
        var caller = Classify(Ancestry(channel));
        seen.AddOrUpdate(channel, new Seen(caller, now));
        return caller;
    }

    public Caller Classify(IReadOnlyList<PeerProcess> chain) => Classify(new ProcessAncestry(chain, chain.Count > 0));

    public Caller Classify(ProcessAncestry ancestry)
    {
        var chain = ancestry.Processes;
        // Not knowing who it is counts against it, as for PeerPolicy: it could be an agent.
        if (chain.Count == 0) { return new Caller(CallerKind.Other, "a process the host could not trace"); }
        if (AgentAncestry.Find(chain, known(), names) is { } found) { return Inside(chain, found.At, found.Which); }
        var self = chain[0];
        if (!ancestry.Complete)
        {
            return new Caller(CallerKind.Other, $"{(AgentAncestry.FileName(self.Image) is { Length: > 0 } partial ? partial : "a process")} (pid {self.Id}), whose ancestry could not be read in full");
        }
        if (IsAppImage(self.Image))
        {
            return new Caller(CallerKind.App, $"the {Product.App}");
        }
        if (hostImage is not null && self.Image is { } program && string.Equals(Path.GetFullPath(program), Path.GetFullPath(hostImage), StringComparison.OrdinalIgnoreCase))
        {
            // The MCP shim (#7455) starts the host's server only for an agent above it; with none, it is nobody's command line.
            if (chain.Count >= 2 && string.Equals(AgentAncestry.FileName(chain[1].Image), McpShimExecutable, StringComparison.OrdinalIgnoreCase))
            { return new Caller(CallerKind.Other, $"the MCP shim (pid {chain[1].Id}) outside an agent session"); }
            // Shell image/console inheritance cannot distinguish a person from a script, so where it
            // matters the parent must be this desktop's own shell instance (id and start time).
            if (desktopShell is not null && (chain.Count < 2 || desktopShell() is not { StartedAt: not null } shell
                || chain[1].Id != shell.Id || chain[1].StartedAt != shell.StartedAt))
            { return new Caller(CallerKind.Other, "host command line was not started directly from the desktop"); }
            if (desktopShell is null && NoPerson(chain) is { } why) { return new Caller(CallerKind.Other, $"host command line with no person present ({why})"); }
            return new Caller(CallerKind.HostCli, $"agent-bridge-host's command line (pid {self.Id})");
        }
        if (observerImage is not null && self.Image is { } observer && Path.IsPathFullyQualified(observer)
            && string.Equals(Path.GetFullPath(observer), Path.GetFullPath(observerImage), StringComparison.OrdinalIgnoreCase))
        {
            return new Caller(CallerKind.UpdateObserver, $"this installation's update observer (pid {self.Id})");
        }
        return new Caller(CallerKind.Other, $"{(AgentAncestry.FileName(self.Image) is { Length: > 0 } file ? file : "a process")} (pid {self.Id}), which is not the {Product.App} beside this host");
    }

    static Caller Inside(IReadOnlyList<PeerProcess> chain, PeerProcess at, string which) =>
        new(CallerKind.Agent, at == chain[0] ? $"{which} (pid {at.Id})" : $"pid {chain[0].Id}, inside {which} (pid {at.Id})");

    // #8599: what a person starts a terminal from, and what starts programs with nobody there. The
    // nearest of either above the caller decides; a chain that names neither, or a svchost that is
    // not the Task Scheduler (DcomLaunch starts packaged apps), is a person's: never refuse one.
    // An ssh login is a person's too (owner, 2026-12-19), though Windows OpenSSH runs it in session 0.
    static readonly HashSet<string> PersonSide = new(["explorer.exe", "sihost.exe", "RuntimeBroker.exe", "WindowsTerminal.exe", "OpenConsole.exe", "conhost.exe", "sshd.exe"], StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> Unattended = new(["taskhostw.exe", "taskeng.exe", "WmiPrvSE.exe", "services.exe", "wininit.exe"], StringComparer.OrdinalIgnoreCase);

    string? NoPerson(IReadOnlyList<PeerProcess> chain)
    {
        if (sessionOf is null) { return null; }
        var tasks = scheduler?.Invoke();
        string? why = null;
        foreach (var process in chain.Skip(1))
        {
            var file = AgentAncestry.FileName(process.Image);
            if (file is null) { continue; }
            if (PersonSide.Contains(file)) { break; }
            if (Unattended.Contains(file)) { why = $"started by {file}, pid {process.Id}"; break; }
            // Any svchost ends the walk: only the Task Scheduler's is nobody; above every svchost sit services and wininit.
            if (file.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (tasks is { } pid && process.Id == pid) { why = $"started by the Task Scheduler, pid {pid}"; }
                break;
            }
        }
        // Session 0 has no desktop. A caller whose session cannot be read has most likely gone, ssh or not.
        if (sessionOf(chain[0].Id) is not { } session) { return "its session could not be read"; }
        if (session == 0 && !UnderSsh(chain)) { return "session 0"; }
        return why;
    }

    // #8813: a console opened inside an ssh login sits between the caller and sshd, so look past the
    // nearest launcher for sshd. Anything unattended, any svchost, a parent that cannot be read (or only by name), or an
    // sshd.exe that is not the one Windows OpenSSH installs, first, means it is not a login's.
    static readonly string Sshd = (OperatingSystem.IsWindows() ? Environment.SystemDirectory : @"C:\Windows\System32") + @"\OpenSSH\sshd.exe";

    static bool UnderSsh(IReadOnlyList<PeerProcess> chain)
    {
        foreach (var process in chain.Skip(1))
        {
            if (AgentAncestry.FileName(process.Image) is not { Length: > 0 } file) { return false; }
            // A parent whose image query failed keeps only its snapshot name (ProcessChain.Windows): that is unreadable too.
            if (!WindowsRooted(process.Image!)) { return false; }
            if (file.Equals("sshd.exe", StringComparison.OrdinalIgnoreCase)) { return string.Equals(process.Image, Sshd, StringComparison.OrdinalIgnoreCase); }
            if (Unattended.Contains(file) || file.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase)) { return false; }
        }
        return false;
    }

    // Images are Windows paths; Path.IsPathFullyQualified rejects "C:\..." on Linux, where the tests also run.
    static bool WindowsRooted(string image) =>
        OperatingSystem.IsWindows()
            ? Path.IsPathFullyQualified(image)
            : image.Length >= 3 && char.IsAsciiLetter(image[0]) && image[1] == ':' && image[2] is '\\' or '/';

    // The Terminal Services session a process runs in, or null when it cannot be read.
    public static uint? SessionOf(int pid) =>
        OperatingSystem.IsWindows() && ProcessIdToSessionId((uint)pid, out var session) ? session : null;

    // The process the Task Scheduler service runs in, or null when the SCM will not say (fails open).
    public static int? SchedulerProcess()
    {
        if (!OperatingSystem.IsWindows()) { return null; }
        var manager = OpenSCManagerW(null, null, 0x0001);
        if (manager == IntPtr.Zero) { return null; }
        try
        {
            var service = OpenServiceW(manager, "Schedule", 0x0004);
            if (service == IntPtr.Zero) { return null; }
            try
            {
                var status = new uint[9];
                return QueryServiceStatusEx(service, 0, status, 36, out _) && status[1] == 4 && status[7] != 0 ? (int)status[7] : null;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    // SC_STATUS_PROCESS_INFO: SERVICE_STATUS_PROCESS, nine DWORDs; [1] is the state (4 running), [7] the process id.
    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    static extern bool QueryServiceStatusEx(IntPtr service, int level, uint[] buffer, uint size, out uint needed);

    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    static extern bool CloseServiceHandle(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetShellWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}

public static class KnownAgents
{
    // Every process the host knows to be an agent's: its live sessions' own processes first, so
    // a match names the session; then what its launches started; then every agent CLI running,
    // whichever runtime it is in.
    public static IReadOnlyList<KnownProcess> Of(ISessionSource sessions, ISessionLauncher? launcher, IProcessInspector inspector)
    {
        var known = new List<KnownProcess>();
        foreach (var s in sessions.Snapshot())
        {
            if (sessions.ProcessOf(s.Id) is { } p) { known.Add(new KnownProcess(p.Id, p.StartedAt, $"the {Name(s.Agent)} session {s.Id[..Math.Min(8, s.Id.Length)]}")); }
        }
        foreach (var l in launcher?.LaunchedProcesses() ?? []) { known.Add(new KnownProcess(l.ProcessId, l.StartedAt, "a session this host launched")); }
        known.AddRange(Running(inspector));
        return known;
    }

    public static IReadOnlyList<KnownProcess> Running(IProcessInspector inspector) =>
        [.. new[] { AgentKind.Copilot, AgentKind.Claude, AgentKind.Codex }.SelectMany(k => inspector.GetAgentProcesses(k).Select(p => new KnownProcess(p.Id, p.StartedAt, $"a {Name(k)} process")))];


    static string Name(AgentKind kind) => kind.ToString().ToLowerInvariant();
}

// Every connection is the same caller. Tests use it; nothing else should.
public sealed class FixedCallerGuard(Caller caller) : ICallerGuard
{
    public Caller Classify(IProtocolChannel channel, bool fresh = false) => caller;
}
