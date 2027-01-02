using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// #6527 slice b (epic #8397): the update supervisor's hands on this machine, the real IHostProcesses and the running hosts
// its look observes. Nothing in the product makes one yet (slice c calls the look at launcher start and after an apply).
//
// The supervisor is the launcher now, so it starts agent-bridge-host itself, as the launcher's unwatched start does: no job
// (a supervisor that restarts into a newer launcher must not take the hosts with it) and no stop-marker check (a marker
// left from an earlier Stop would end a good host before its proof, and count that against its release; a profile a
// person stopped is left out of the look's profiles instead). Every process is named by pid and exact start (HostStart).
public sealed class SupervisorHosts(string root, SupervisorHosts.Machine machine, Action<string> log) : IHostProcesses
{
    // The operating system, apart, so each guard here is tested without a process. Runs: true for that exact process,
    // false when it has gone (or the pid is another's), null when it cannot be looked at. Kill: true once that exact
    // process is gone. Start: the started process, or null. ElsewhereSession: true only when that process provably runs in
    // another Windows session than this one, so another user's (an installation is one user's, under LocalAppData).
    public sealed record Machine(Func<IEnumerable<NativeHostProcesses.Observed>> Running, Func<int, long, bool?> Runs, Func<int, long, bool> Kill,
        Func<ProcessStartInfo, (int Pid, long Started)?> Start, Func<string, CancellationToken, Task<IClientChannel>> Connect, Func<int, bool> ElsewhereSession);

    // host.handover is not on main yet (#10796): its name and answer ({ "leaving": true, "withinMs": int }) are taken from
    // that PR's local-pipe.md row. Once it lands this is HostUpdateOps.HandOver.
    internal const string HandOverOp = "host.handover";
    static readonly string HostImage = OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host";
    static readonly TimeSpan PipeWait = TimeSpan.FromSeconds(2), EndWait = TimeSpan.FromSeconds(2);
    readonly string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    readonly System.Collections.Concurrent.ConcurrentDictionary<(int, long), IDisposable> leases = new();

    public static SupervisorHosts ForThisMachine(string root, Action<string> log) => new(root, new(NativeHostProcesses.Running, Runs, Kill, Launch,
        async (profile, ct) => await LocalClient.ConnectAsync(LocalEndpoint.For(Path.Combine(ProfileFolders.DefaultRoot, profile)), PipeWait, ct), ElsewhereSession), log);

    // This installation's serving hosts (serve, from current\ or a slot), as the look's observation names them. Helpers
    // running the host's image (mcp, keepers, CLI verbs) and other installations' hosts are not among them. Null when a
    // host of this installation, or a host in this Windows session whose image cannot be read (which may be one), cannot be
    // read whole: not knowing is not "no host", which would start a second one. One in another session is another user's.
    public IReadOnlyList<HostSeen>? Running()
    {
        // Only leases taken before the list was read: a host started while it is read may not be in it yet.
        var pinned = leases.Keys.ToArray();
        var hosts = new List<HostSeen>();
        foreach (var p in machine.Running())
        {
            if (machine.ElsewhereSession(p.Pid)) { continue; }
            if (p.Image is not { } image || !Path.IsPathFullyQualified(image)) { return null; }
            if (!Named(image, HostImage) || UpdateOwner.RootOf(Path.GetDirectoryName(image)!) is not { } of || !Same(of, root)) { continue; }
            if (NativeHostProcesses.Verb(p.CommandLine) is { } verb && verb != "serve") { continue; }
            if (p.StartedAt is not { } at || PackageProcesses.Profile(p.CommandLine, "host", out _) is not { } profile) { return null; }
            var folder = InstallStateFile.FolderOf(Path.GetDirectoryName(image)!);
            var version = folder?.Split('/') is ["slots", var name] ? VersionRef.FromFolderName(name)?.Version : null;
            hosts.Add(new(profile, p.Pid, HostStart.Of(at.UtcDateTime), version, folder));
        }
        // A whole list is the one sure sight of a started host gone by itself (StartHost asks Alive of nothing): its lease goes.
        foreach (var (pid, started) in pinned.Where(k => !hosts.Any(h => h.Pid == k.Item1 && h.Started == k.Item2))) { Release(pid, started); }
        return hosts;
    }

    public bool Alive(int pid, long started) => machine.Runs(pid, started) is not false || !Release(pid, started);

    public bool End(int pid, long started) => machine.Kill(pid, started) && Release(pid, started);

    // A started host's payload lease (InstallStateFile.Pin), let go once that host is gone.
    internal int Leased => leases.Count;

    bool Release(int pid, long started)
    {
        if (leases.TryRemove((pid, started), out var lease)) { lease.Dispose(); }
        return true;
    }

    // Only from a version folder of this installation (slots\<version>-<sha256>, which is all VersionRef.Valid admits: never
    // current\, never a path that leaves the root), never through a link anywhere on its path, and only while its payload
    // passes a launch's own check, its files held until the host is seen gone (InstallStateFile.Pin).
    public HostSeen? Start(string profile, VersionRef version)
    {
        if (!ProfileFolders.IsValidProfile(profile) || !version.Valid) { log($"supervisor: no host is started for '{profile}' from {version.Folder}: not a profile and version folder of this installation"); return null; }
        var folder = Path.Combine(root, version.Folder.Replace('/', Path.DirectorySeparatorChar));
        var exe = Path.Combine(folder, HostImage);
        try
        {
            SlotVerification.NoLinks(exe);
            if (!File.Exists(exe)) { log($"supervisor: no host is started from {version.Folder}: its host is missing"); return null; }
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { log($"supervisor: no host is started from {version.Folder} ({e.Message})"); return null; }
        if (InstallStateFile.Pin(root, version) is not { } lease) { log($"supervisor: no host is started from {version.Folder}: it no longer passes its verification"); return null; }
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder };
        foreach (var a in new[] { "serve", "--profile", profile }) { info.ArgumentList.Add(a); }
        HostEnvironment.Scrub(info.Environment);
        if (machine.Start(info) is not { } started) { lease.Dispose(); return null; }
        leases[started] = lease;
        return new(profile, started.Pid, started.Started, version.Version, version.Folder);
    }

    // The pipe's host.proof, else (a host that cannot be reached, or one from before the op) the proof file. Either counts
    // only from that exact process of that profile: the pipe may already be a newer host's, the file an earlier one's.
    public async Task<Proof?> ReadProof(HostSeen host, CancellationToken ct)
    {
        try
        {
            await using var channel = await machine.Connect(host.Profile, ct).ConfigureAwait(false);
            if (await SaidBy(channel, host, ct).ConfigureAwait(false) is { } said) { return said.ToProof(); }
        }
        catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested) { }
        return InstallStateFile.ReadProof(root, host) is { } file && Reconcile.SameProfile(file.Profile, host.Profile) ? file.ToProof() : null;
    }

    // Asked on one connection, so of one process: only once that process has proved it is this host is it told to leave,
    // never a newer host that took the profile's pipe. A host without the op ("unknown op"), one the pipe refuses the
    // supervisor (until #8405 admits it), and one that does not say it is leaving all throw: HostSwitcher ends it at 3 s.
    public async Task AskHandOver(HostSeen host, CancellationToken ct)
    {
        await using var channel = await machine.Connect(host.Profile, ct).ConfigureAwait(false);
        if (await SaidBy(channel, host, ct).ConfigureAwait(false) is null) { throw new InvalidOperationException($"the host on {host.Profile}'s pipe is not pid {host.Pid}; it was not asked"); }
        var answer = await channel.CallAsync(HandOverOp, null, PipeWait, ct).ConfigureAwait(false);
        if (!(answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("leaving", out var leaving) && leaving.ValueKind == JsonValueKind.True))
        { throw new InvalidOperationException($"pid {host.Pid} did not say it is leaving"); }
    }

    static async Task<HostProof?> SaidBy(IClientChannel channel, HostSeen host, CancellationToken ct)
    {
        var said = await channel.CallAsync<HostProof>(HostUpdateOps.Proof, null, PipeWait, ct).ConfigureAwait(false);
        return said.Names(host) && Reconcile.SameProfile(said.Profile, host.Profile)
            ? said with { Unresolved = [.. (said.Unresolved ?? []).OfType<string>().Take(HostProof.MostUnresolved)] } : null;
    }

    // Process.SessionId is readable for any process on Windows (ProcessIdToSessionId). Off Windows it is a terminal
    // session, not a user's, so nothing is provably elsewhere and an unreadable host stays unknown.
    internal static bool ElsewhereSession(int pid)
    {
        if (!OperatingSystem.IsWindows()) { return false; }
        try { using var self = Process.GetCurrentProcess(); using var p = Process.GetProcessById(pid); return p.SessionId != self.SessionId; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }

    internal static bool? Runs(int pid, long started)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return SystemProcessInspector.Identify(p) is not { } seen ? false : seen.StartedAt is { } at ? HostStart.Same(HostStart.Of(at.UtcDateTime), started) : null;
        }
        catch (ArgumentException) { return false; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { return null; }
    }

    // The handle first, then the start through it, so the process checked is the one ended (SystemProcesses.Adopt). Its
    // full access is refused by a process this user cannot end (an elevated one, a service) that took the pid since: a
    // query-limited look says first that the host is gone.
    internal static bool Kill(int pid, long started)
    {
        if (Runs(pid, started) == false) { return true; }
        try
        {
            using var p = Process.GetProcessById(pid);
            _ = p.SafeHandle;
            if (p.HasExited || !HostStart.Same(HostStart.Of(p.StartTime), started)) { return true; }
            p.Kill(entireProcessTree: false);
            return p.WaitForExit(EndWait);
        }
        catch (ArgumentException) { return true; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { return false; }
    }

    static (int, long)? Launch(ProcessStartInfo info)
    {
        try
        {
            using var p = ProcessLaunch.Start(info);
            return p is null ? null : (p.Id, HostStart.Of(p.StartTime));
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or IOException) { return null; }
    }

    static bool Named(string image, string name) =>
        string.Equals(Path.GetFileName(image), name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    static bool Same(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), b,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
