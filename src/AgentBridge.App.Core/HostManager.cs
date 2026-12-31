using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Core.Processes;

namespace AgentBridge.App.Core;

// Where things are: the app's own folder (Velopack's current\, or a build folder), which
// carries the host, its launcher and the injector; and the host's data root and profile.
public sealed record InstallLayout(string AppFolder, string DataRoot, string Profile)
{
    public string ProfileFolder => Path.Combine(DataRoot, Profile);
    public string HostExe => Path.Combine(AppFolder, OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host");
    // Once a slot is active (#6636, D2) the root's stable launcher beside Update.exe, which forwards
    // to the active slot's copy; the payload's own until a root launcher is installed. A missing or
    // damaged root copy after activation throws: there is no fallback to a stale payload.
    public string LauncherExe => OperatingSystem.IsWindows()
        ? SlotEntry.StablePath(AppFolder, "agent-bridge-hostw.exe") ?? Path.Combine(AppFolder, "agent-bridge-hostw.exe")
        : Path.Combine(AppFolder, "agent-bridge-hostw");
    public string AppDataFolder => Path.Combine(DataRoot, "app");
    public string LogFile => Path.Combine(ProfileFolder, "logs", "host.log");
    public IReadOnlyList<string> ServeArguments => ["serve", "--profile", Profile];
}

// The logon task, behind an interface: Task Scheduler in the app, a fake in tests.
public interface ILogonTasks
{
    bool Exists(string name);
    void Register(string name, string xml);
    void Delete(string name);
    // Starts the task's action now.
    void Run(string name);
    // Whether an instance of the task is running; false when there is no such task.
    bool IsRunning(string name);
    // Diagnostic observation: unavailable state must throw rather than look like an ended task.
    bool ObserveRunning(string name) => Exists(name) && IsRunning(name);
    // Ends the task's running instance, if any.
    void Stop(string name);
    // Whether the task would run at sign-in: false when there is no such task or a person disabled it.
    bool IsEnabled(string name) => Exists(name);
    // The task's definition as registered (its XML), or null when there is no such task or it cannot be read.
    string? Xml(string name) => null;
}

// Starting and ending processes, behind an interface for the same reason.
public interface IProcesses
{
    // Starts a program with no window, detached from the app.
    int Start(string path, IReadOnlyList<string> arguments);
    bool IsRunning(int pid);
    void Kill(int pid);
    // When a process started, so a pid given to another since is not taken for it; null when that
    // cannot be read.
    DateTimeOffset? StartedAt(int pid) => null;
    // Takes on a process another run of this app started, if pid is still that process (it
    // started at startedTicks, UTC): from then on IsRunning and Kill ask that process itself.
    bool Adopt(int pid, long startedTicks);
}

public sealed class SystemProcesses : IProcesses
{
    // The processes this started or took on, by handle: whether one runs, and ending it, are asked
    // of the process itself, never of whatever has its pid by then. Kept after they exit, since
    // Windows never gives a pid to another process while a handle to the old one is open: a pid
    // this tracked stays that process's, so a Kill after it exited ends nothing (#420's review).
    // A launcher or two a run of the app, so nothing to speak of.
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, Process> started = new();

    public int Start(string path, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)! };
        foreach (var a in arguments) { start.ArgumentList.Add(a); }
        AgentBridge.Local.HostEnvironment.Scrub(start.Environment);
        var p = Process.Start(start) ?? throw new InvalidOperationException($"{path} did not start");
        started[p.Id] = p;
        return p.Id;
    }

    public bool IsRunning(int pid)
    {
        if (started.TryGetValue(pid, out var mine)) { return !mine.HasExited; }
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    public bool Adopt(int pid, long startedTicks)
    {
        if (started.TryGetValue(pid, out var mine)) { return !mine.HasExited && mine.StartTime.ToUniversalTime().Ticks == startedTicks; }
        Process p;
        try { p = Process.GetProcessById(pid); }
        catch (ArgumentException) { return false; }
        try
        {
            // The handle first, then the start time through it: the process checked is the one kept.
            _ = p.SafeHandle;
            if (!p.HasExited && p.StartTime.ToUniversalTime().Ticks == startedTicks)
            {
                started[pid] = p;
                return true;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        p.Dispose();
        return false;
    }

    public void Kill(int pid)
    {
        if (started.TryGetValue(pid, out var mine))
        {
            try { if (!mine.HasExited) { mine.Kill(entireProcessTree: false); } }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return;
        }
        try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: false); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public DateTimeOffset? StartedAt(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }
}

// The task's definition: a per-user logon trigger, the user's interactive token, least
// privilege (so the host runs unelevated where it can reach the person's consoles), restarted
// when it fails, never stopped for battery or time, and one instance at a time.
public static class LogonTaskXml
{
    public static string Build(string userId, string launcher, IReadOnlyList<string> arguments, string description)
    {
        string X(string s) => SecurityElement.Escape(s) ?? "";
        var args = string.Join(" ", arguments.Select(Quote));
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>{X(description)}</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{X(userId)}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{X(userId)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>true</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>3</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{X(Quote(launcher))}</Command>
                  <Arguments>{X(args)}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    // Windows command-line quoting, for the few plain arguments the host takes.
    public static string Quote(string arg) =>
        arg.Length > 0 && arg.All(c => !char.IsWhiteSpace(c) && c != '"') ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";

    // Ours alone (G3): never agent-ha-bridge's AgentBridgeDaemon*, which the G5 probe looks for,
    // and per user, since the task folder is shared by everyone on the machine.
    public static string TaskName(string profile, string userSid) =>
        $"AgentBridgeHost_{profile}_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userSid)), 0, 4).ToLowerInvariant()}";
}

public enum HostRunState { Unknown, Running, Starting, Stopped, Missing }

// Installs and runs the host for the person at this machine: start at sign-in (the logon
// task), start, stop and restart now, and how it is doing. Everything goes through the host's
// own pipe when the host is there, and through Task Scheduler or a direct start when not.
public sealed partial class HostManager
{
    readonly InstallLayout layout;
    readonly ILogonTasks tasks;
    readonly IProcesses processes;
    readonly Func<CancellationToken, Task<LocalChannel>> connect;
    readonly string userId;
    readonly string userSid;

    public HostManager(InstallLayout layout, ILogonTasks tasks, IProcesses processes, Func<CancellationToken, Task<LocalChannel>>? connect = null, string? userId = null, string? userSid = null)
    {
        this.layout = layout;
        this.tasks = tasks;
        this.processes = processes;
        this.connect = connect ?? (ct => LocalClient.ConnectAsync(LocalEndpoint.For(layout.ProfileFolder), TimeSpan.FromSeconds(1), ct));
        this.userId = userId ?? CurrentUserId();
        this.userSid = userSid ?? CurrentUserSid();
        OtherProfiles = ProfilesBeside;
        PackageHosts = HostsFromApp;
        PackageKeepers = () => KeepersUnderRoot(layout.AppFolder, NativeHostProcesses.Running());
    }

    // Velopack's apply ends every process under the installation root (force_stop_package), not only the app's own folder,
    // so a keeper running from current\ or a sibling slot is ended mid-turn just the same (#10398): count them all. A build
    // folder has no root and keeps its own. A root that can't be read refuses the install: not knowing is not permission.
    internal static IReadOnlyCollection<int> KeepersUnderRoot(string appFolder, IEnumerable<NativeHostProcesses.Observed> running, Func<string, string?>? rootOf = null)
    {
        string scope;
        try { scope = (rootOf ?? SlotEntry.RootForPayload)(appFolder) ?? appFolder; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new HostBusyException($"the installation root above {appFolder} could not be read ({e.Message}), so its headless sessions' keepers could not be counted and nothing was installed; try again");
        }
        return [.. NativeHostProcesses.Keepers(scope, running).Select(p => p.Pid)];
    }

    // A host replaying a large journal answers late: 30 s on one VM (#8992), where 20 s called a slow start a failed one.
    // As long as AutoUpdater.HostStartWait, which bounds the update tick's own start of the host.
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan RecoveryReportTimeout { get; init; } = TimeSpan.FromMinutes(10);
    // The clock every start and stop timeout is measured on; tests step or hold it. The stop's
    // once read the wall clock, so a test holding a host mid-stop raced it: on a busy Arm64
    // runner the stop gave up after its 1 s before the test let the host go (#425).
    public TimeProvider Time { get; init; } = TimeProvider.System;
    // Whether this app runs elevated; tests pretend.
    public Func<bool> Elevated { get; init; } = PeerPolicy.SelfElevated;
    // Where the app's log is: what it could not do that no caller is told (the stop marker
    // written without its lock).
    public Action<string> Log { get; init; } = _ => { };

    public InstallLayout Layout => layout;
    public string TaskName => LogonTaskXml.TaskName(layout.Profile, userSid);
    // The launcher to start or register, or null (said in the log) when the stable entry cannot be resolved.
    string? LauncherPath
    {
        get
        {
            try { return layout.LauncherExe; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Log($"stable-entry failed: {e.GetType().Name}: {e.Message}");
                return null;
            }
        }
    }
    public bool HostInstalled => File.Exists(layout.HostExe) && File.Exists(LauncherPath);
    public bool StartsAtSignIn => tasks.Exists(TaskName);

    // Registered and not disabled in Task Scheduler.
    public bool TaskEnabled => tasks.IsEnabled(TaskName);

    // D3c (update-coordinator.md): before a slot install hands over, every profile's logon task that is on and enabled is
    // registered again through the root alias, so each host keeps starting from the active slot after the switch. None is
    // run, stopped or turned on; one a person disabled is left as it is. Nothing happens until the root alias exists.
    public int RouteSignInThroughStableEntry()
    {
        if (!OperatingSystem.IsWindows() || SlotEntry.StablePath(layout.AppFolder, "agent-bridge-hostw.exe") is null) { return 0; }
        var routed = 0;
        foreach (var owner in ProfileManagers())
        {
            if (owner.TaskEnabled) { owner.SetStartAtSignIn(true); routed++; }
        }
        return routed;
    }

    // #8416: Setup over an existing install replaces the whole root, root alias included, so a logon task D3c routed
    // through it names a missing file. After install, every profile's enabled task that names this install is registered
    // again through LauncherExe (the alias if it exists, current if not). A disabled task and another copy's stay as they are.
    public int RegisterSignInForThisInstall()
    {
        var registered = 0;
        foreach (var owner in ProfileManagers())
        {
            try
            {
                if (owner.TaskEnabled && owner.TaskNamesThisInstall() == true) { owner.SetStartAtSignIn(true); registered++; }
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                Log($"install: the {owner.layout.Profile} logon task was not registered again: {e.Message}");
            }
        }
        return registered;
    }

    // #8416: before uninstall, every profile's logon task that names this install is deleted, another copy's is left.
    // This profile's own task goes even when it cannot be read, as it always did.
    public int RemoveSignInForThisInstall()
    {
        var removed = 0;
        foreach (var owner in ProfileManagers())
        {
            try
            {
                if (!owner.StartsAtSignIn) { continue; }
                if (owner.TaskNamesThisInstall() ?? ReferenceEquals(owner, this)) { owner.SetStartAtSignIn(false); removed++; }
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                Log($"uninstall: the {owner.layout.Profile} logon task stays: {e.Message}");
            }
        }
        return removed;
    }

    // Whether this profile's registered logon task runs a program under this install's root; null when it cannot be read.
    bool? TaskNamesThisInstall()
    {
        string command, root;
        try
        {
            if (tasks.Xml(TaskName) is not { } xml) { return null; }
            var ns = System.Xml.Linq.XNamespace.Get("http://schemas.microsoft.com/windows/2004/02/mit/task");
            if (System.Xml.Linq.XDocument.Parse(xml).Root?.Descendants(ns + "Command").FirstOrDefault()?.Value is not { } value) { return null; }
            command = Path.GetFullPath(value.Trim().Trim('"'));
            root = Path.GetFullPath(SlotEntry.RootForPayload(layout.AppFolder) ?? layout.AppFolder);
        }
        // Task Scheduler's own read can fail too (a COM or Win32 error): that is unreadable, not fatal.
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return null; }
        return command.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // This profile's manager, then one for each other profile on the machine.
    IEnumerable<HostManager> ProfileManagers()
    {
        foreach (var profile in OtherProfiles().Select(Path.GetFileName).Prepend(layout.Profile).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!AgentBridge.Transport.Identity.IsValidProfile(profile)) { continue; }
            yield return string.Equals(profile, layout.Profile, StringComparison.OrdinalIgnoreCase) ? this
                : new HostManager(layout with { Profile = profile! }, tasks, processes, userId: userId, userSid: userSid);
        }
    }

    // #7820 (S3): slot activation turned off cleanly, only by a person (SlotActivation's guard), and refused while an
    // update transaction is recorded. The setting goes off first, so no slot install begins. Then the pointer is removed
    // as the recovery's legacy rollback removes it (its generation kept as the high-water mark), so the root aliases that
    // the logon tasks and the Run entry already go through resolve legacy current again, which a legacy install replaces.
    // The bootstrap ledger and the aliases stay for a later activation: a native install is no longer refused for the
    // ledger alone (SlotLayout.RefusesNativeApply). Each profile's running host is stopped before the pointer goes and
    // started after, through the root alias onto current. Returns how many were restarted and, for each that was not, why:
    // those move at their next restart. OwnStayed: this profile's own running host was not restarted, so it still runs from
    // its slot (#8945 e).
    public async Task<(int Restarted, IReadOnlyList<string> NotRestarted, bool OwnStayed)> DeactivateSlotsAsync(Func<string?>? guard = null, CancellationToken ct = default)
    {
        var restarted = 0;
        var notRestarted = new List<string>();
        var ownStayed = false;
        var stopped = new List<HostManager>();
        await SwitchSlotsAsync(false, guard, async root =>
        {
            // Each running host is stopped while the pointer still names the slot this app runs from: removed first, the host's
            // guard (SlotLayout.NamedEntries) no longer took a slot app for the app, refused its stop, and the host stayed on its
            // slot (#8485). Started again only once the pointer is gone, so the root alias resolves legacy current.
            foreach (var owner in ProfileManagers())
            {
                try
                {
                    // AnswersAsync, not IsRunningAsync: a host that refuses this app's connection is running and reported.
                    if (!await owner.AnswersAsync(ct)) { continue; }
                    // A cancellation inside StopAsync can land after the stop was sent: the host is restarted anyway (a host still
                    // running is left as it is), so it is never left down.
                    try { await owner.StopAsync(ct); }
                    catch (OperationCanceledException) { stopped.Add(owner); throw; }
                    stopped.Add(owner);
                }
                catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
                {
                    notRestarted.Add($"{owner.layout.Profile}: {e.Message}");
                    ownStayed |= owner == this;
                    Log($"slots turned off: the {owner.layout.Profile} host was not restarted onto current ({e.Message})");
                }
            }
            var pointer = new SlotPointer(root);
            if (pointer.Generation() is { } generation) { pointer.RestoreLegacy(generation, Math.Max(generation, pointer.HighWater() ?? 0) + 1); }
        }, async () =>
        {
            // Outside the install lock, and even when the pointer could not be removed or the caller cancelled: a host stopped
            // here is never left down, so the restart ignores ct (#9353).
            foreach (var owner in stopped)
            {
                try { await owner.StartAsync(CancellationToken.None); restarted++; }
                catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
                {
                    notRestarted.Add($"{owner.layout.Profile}: {e.Message}");
                    ownStayed |= owner == this;
                    Log($"slots turned off: the {owner.layout.Profile} host was not restarted onto current ({e.Message})");
                }
            }
        });
        Log("slots turned off: the stable entry runs legacy current again");
        return (restarted, notRestarted, ownStayed);
    }

    // The person-facing switch turning slot installs on (C6): the same person-only guard, install lock and update-record
    // refusals as turning them off. It restarts nothing: the next update installs into a new slot beside the running hosts
    // and headless sessions, which keep running and move at their next start. Already on, it is set again.
    public async Task ActivateSlotsAsync(Func<string?>? guard = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await SwitchSlotsAsync(true, guard, _ => Task.CompletedTask);
        Log("slots turned on: the next update installs beside running hosts and sessions");
    }

    // Resolves the install root (beside current or slots\<version>) and, holding its install lock (as SlotMigration.Activate
    // and the native installs hold it, so no slot is published meanwhile) with no update recorded, sets the activation.
    // `then` runs once the lock is let go, whether or not `after` completed.
    async Task SwitchSlotsAsync(bool on, Func<string?>? guard, Func<string, Task> after, Func<Task>? then = null)
    {
        var verb = on ? "on" : "off";
        var root = SlotEntry.RootForPayload(layout.AppFolder) ?? throw new HostRefusedException("this copy of the app is not an installation that uses slots");
        var packages = Path.Combine(root, "packages");
        SlotPreparation.NoLinks(packages);
        Directory.CreateDirectory(packages);
        var gate = Path.Combine(packages, ".velopack_lock");
        SlotPreparation.NoLinks(gate);
        FileStream held;
        try { held = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) { throw new HostRefusedException($"an install is under way; turn slots {verb} once it is done ({e.Message})"); }
        using (held)
        {
            // A record that cannot be read is an update in an unknown state: refused as one under way.
            try { if (new UpdateTransaction(root).Read() is not null) { throw new HostRefusedException($"an update is under way; turn slots {verb} once it is done"); } }
            catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException)
            { throw new HostRefusedException($"the update record cannot be read, so an update may be under way ({e.Message})"); }
            if (SlotActivation.Set(root, on, guard) is { } refused) { throw new HostRefusedException($"slots are turned {verb} only by a person ({refused})"); }
            try { await after(root); }
            finally { held.Dispose(); if (then is not null) { await then(); } }
        }
    }

    // Whether this installation installs updates into slots; false where the app is not an installation.
    public bool SlotsOn => SlotEntry.RootForPayload(layout.AppFolder) is { } root && SlotActivation.IsOn(root);
    // Where this app must restart once slots are off (#8860), or null where it already runs from current\ or nowhere.
    public string? LegacyAppToMoveTo => SlotEntry.LegacyAppFor(layout.AppFolder);
    // The unattended-start switch (#1624). Null where it is not offered, which refuses like a laptop.
    public IUnattendedStart? Unattended { get; init; }
    // Why this machine cannot start unattended (a laptop), or null; the default asks Windows.
    public Func<string?> LaptopReason { get; init; } = () => OperatingSystem.IsWindows() ? MachineKind.LaptopReasonOnThisMachine() : "unattended start is Windows only";
    public bool StartsUnattended => Unattended?.IsOn ?? false;

    // Turning it on is only ever an approved person's action (#801): approvedBy names who, and a
    // blank one is refused, so nothing in the app turns it on by itself. The logon-trigger task
    // stays either way, so a machine that is switched off is back to start-at-sign-in.
    public void SetStartUnattended(bool on, string? account = null, string? approvedBy = null)
    {
        if (Unattended is not { } unattended) { throw new HostRefusedException("unattended start is not available on this machine"); }
        if (!on) { unattended.Disable(); return; }
        if (string.IsNullOrWhiteSpace(approvedBy)) { throw new HostRefusedException("unattended start is turned on only by an approved person"); }
        if (string.IsNullOrWhiteSpace(account)) { throw new HostRefusedException("name the dedicated standard account the host signs in as"); }
        if (LaptopReason() is { } reason) { throw new HostRefusedException($"unattended start is refused: {reason}"); }
        if (!Elevated()) { throw new HostRefusedException("unattended start needs an elevated app, once, to store the password for Windows"); }
        if (!StartsAtSignIn) { SetStartAtSignIn(true); }
        unattended.Enable(account);
        Log($"unattended start turned on for {account}, approved by {approvedBy}");
    }

    public async Task<string> RemoveOwnedHooksAsync(ICommandRunner commands, CancellationToken ct = default)
    {
        var result = await commands.RunAsync(layout.HostExe, ["hooks", "cleanup", "--profile", layout.Profile], TimeSpan.FromSeconds(10), ct);
        if (!result.Ran) { throw new InvalidOperationException("Hook cleanup could not start; reinstall the app to repair the retained profile."); }
        if (result.TimedOut) { throw new TimeoutException("Hook cleanup timed out; profile data and the private runtime were retained for repair."); }
        if (result.ExitCode != 0) { throw new InvalidOperationException($"Hook cleanup incomplete (exit {result.ExitCode}); reinstall the app and use Settings to repair the retained profile."); }
        return result.Output.Trim();
    }

    public void SetStartAtSignIn(bool on)
    {
        if (on)
        {
            var launcher = LauncherPath;
            if (launcher is null || !File.Exists(layout.HostExe) || !File.Exists(launcher)) { throw new InvalidOperationException($"the host is not beside the app ({layout.HostExe})"); }
            tasks.Register(TaskName, LogonTaskXml.Build(userId, launcher, layout.ServeArguments, $"{Product.Name} host for profile \"{layout.Profile}\": shows this machine's agent sessions to the {Product.App} and the user's devices."));
        }
        else if (tasks.Exists(TaskName)) { tasks.Delete(TaskName); }
    }

    // Whether the host answers on its pipe now.
    internal static bool TpmWaiting(string message) => message == DeviceKeyNotReadyException.StatusDetail
        || message.StartsWith(DeviceKeyNotReadyException.StatusDetail + "; PATH ", StringComparison.Ordinal);

    public async Task<bool> IsRunningAsync(CancellationToken ct = default)
    {
        try
        {
            await using var ch = await connect(ct);
            await ch.HelloAsync(ct);
            return true;
        }
        catch (HostErrorException e) when (TpmWaiting(e.Message)) { return true; }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    // As IsRunningAsync, for stopping: a host that refuses this app's connection (one of them
    // elevated and the other not, LocalRefusedException) is running, and refused, so it and its
    // launcher are left alone rather than taken for a host that is not there and ended by force.
    async Task<bool> AnswersAsync(CancellationToken ct)
    {
        try
        {
            await using var ch = await connect(ct);
            await ch.HelloAsync(ct);
            return true;
        }
        catch (LocalRefusedException e) { throw new HostRefusedException(e.Message); }
        catch (HostErrorException e) when (TpmWaiting(e.Message)) { throw new HostRefusedException(e.Message); }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    // Starts the host if it is not running: through the logon task when there is one, so it
    // runs as it would at sign-in, otherwise through its launcher. Waits until it answers. An
    // elevated app never starts it directly: the host would be elevated too, unable to type
    // into ordinary agent windows and refusing the app once it runs unelevated again. The
    // task always runs it unelevated.
    //
    // One Start or Stop at a time (lifecycle), and a Stop cancels a Start already under way or
    // waiting before it writes its marker: the app's launch-time Start runs unawaited, with Stop
    // still enabled, and Program's callers are separate again. Otherwise a Start waiting on a
    // launcher the Stop then ended started a fresh one, which cleared the Stop's marker as older
    // than itself and started the host after Stop had said it was stopped (#478 review). A Start
    // asked for after a Stop waits for it, then runs: the later one wins either way. Each takes
    // its place in the queue under the same lock as the Stop's token, and SemaphoreSlim serves
    // waiters in the order they queued: a Stop that let go of the lock before it queued let a
    // Start asked for after it go first, report the host started, and then be stopped (#478
    // review, Copilot 4487576706).
    public Task StartAsync(CancellationToken ct = default) => StartAsync(null, ct);

    // A Start asked for before it can run (the launch's, behind its setup, #7703 P25): stopsSeen is Stops when it was
    // asked for, so a Stop since then cancels it, checked under the same lock as one queued in time would be.
    public Task StartAsync(int stopsSeen, CancellationToken ct = default) => StartAsync(null, ct, stopsSeen);

    // The app's own start of a host it found down (#7795): no one asked for it, so a Stop is never
    // undone. Looked at in its turn, under the marker's lock: a Stop queued ahead of it, or an
    // update that owns the installation, refuses it (StoppedWhileStarting) rather than clearing it.
    internal Task StartUnlessStoppedAsync(CancellationToken ct = default) => StartOnceAsync(null, ct, unlessStopped: true);

    async Task StartAsync(UpdateRecovery? update, CancellationToken ct = default, int? stopsSeen = null)
    {
        while (true)
        {
            try { await StartOnceAsync(update, ct, stopsSeen); return; }
            catch (Exception e) when (update?.Stopped is { Marker: not null } stopped && RetryableStartFailure(e))
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, stopped.Cancellation);
                var retry = Task.Delay(TimeSpan.FromSeconds(3), Time, waiting.Token);
                Log($"the host stopped for an update has not started again; recovery will retry: {e.Message}");
                try { await retry; }
                catch (OperationCanceledException) when (stopped.Cancellation.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(StoppedWhileStarting);
                }
            }
        }
    }

    bool RetryableStartFailure(Exception e)
    {
        for (Exception? failure = e; failure is not null; failure = failure.InnerException)
        {
            if (failure is UnauthorizedAccessException or HostRefusedException
                || failure is System.ComponentModel.Win32Exception { NativeErrorCode: 5 or 740 or 1314 }
                || failure.HResult is unchecked((int)0x80070005) or unchecked((int)0x800702E4) or unchecked((int)0x80070522))
            {
                return false;
            }
        }
        return HostInstalled && (!Elevated() || tasks.Exists(TaskName))
            && e is IOException or TimeoutException or COMException or System.ComponentModel.Win32Exception or InvalidOperationException;
    }

    async Task StartOnceAsync(UpdateRecovery? update, CancellationToken ct, int? stopsSeen = null, bool unlessStopped = false)
    {
        CancellationToken stop;
        CancellationTokenSource both;
        Task turn;
        lock (lifecycle)
        {
            if (stopsSeen is { } seen && seen != stops) { throw new OperationCanceledException(StoppedWhileStarting); }
            stop = update?.Stopped?.Cancellation ?? startsCancel.Token;
            both = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
            turn = lifecycle.WaitAsync(both.Token);
        }
        using var linked = both;
        try
        {
            await turn;
            try
            {
                if (update?.Refused == true) { throw new OperationCanceledException("the installation host refused update recovery"); }
                var recoveryMarker = update?.Stopped?.Marker;
                if (update?.Stopped?.Host is { } h)
                {
                    while (processes.IsRunning(h.Pid) && (h.Started is not { } began || processes.StartedAt(h.Pid) is not { } now || now == began))
                    {
                        if (recoveryMarker is { } marker) { CheckRecoveryStop(marker); }
                        await Task.Delay(Poll, both.Token);
                    }
                    both.Token.ThrowIfCancellationRequested();
                }
                await StartNowAsync(both.Token, recoveryMarker, update?.Ownership, unlessStopped);
                Interlocked.Exchange(ref startFailures, 0);
            }
            catch (Exception e) when (e is TimeoutException or InvalidOperationException or IOException or COMException or System.ComponentModel.Win32Exception)
            { Interlocked.Increment(ref startFailures); throw; }
            finally { lifecycle.Release(); }
        }
        // Whatever the cancelled wait ended with: a look at the pipe cancelled mid-way can end in
        // the pipe's own error, not a cancellation.
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException) && stop.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(StoppedWhileStarting);
        }
    }

    // Starts that failed in a row (a stop is not a failure); HostWatch reads it after an update.
    int startFailures;
    public int StartFailures => Volatile.Read(ref startFailures);

    const string StoppedWhileStarting = "a stop was asked for while the host was starting";

    readonly SemaphoreSlim lifecycle = new(1, 1);
    // Cancelled by each Stop, and replaced, so Starts under way or waiting give way to it.
    CancellationTokenSource startsCancel = new();

    async Task StartNowAsync(CancellationToken ct, string? recoveryMarker = null, InstallOwnership? ownership = null, bool unlessStopped = false)
    {
        // Whatever starts it now, a stop asked for earlier is over (#106), unless the app starts it
        // by itself (StartUnlessStoppedAsync).
        string? restore = null, apps = null;
        if (unlessStopped)
        {
            WithStopMarkerLock(() =>
            {
                if (File.Exists(StopMarker) || File.Exists(InstallOwnershipPath)) { throw new OperationCanceledException(StoppedWhileStarting); }
            });
        }
        else if (ownership is { Stopped: false } reserved)
        {
            WithStopMarkerLock(() =>
            {
                if (ReadInstallStopMarker() != reserved.PriorStopMarker) { throw new OperationCanceledException(StoppedWhileStarting); }
                ClearInstallOwnership(reserved.Id);
                File.Delete(StopMarker);
            });
        }
        else if (recoveryMarker is { } marker) { CheckRecoveryStop(marker, clear: true); }
        else
        {
            (restore, apps) = (ReadParticipants(), ReadApps());
            ClearStopped();
        }
        if (!unlessStopped) { ClearSetAsideStops(); }
        await RestoreParticipantsAsync(restore, ct);
        RestoreApps(apps);
        if (await IsRunningAsync(ct)) { return; }
        if (!HostInstalled) { throw new InvalidOperationException($"the host is not beside the app ({layout.HostExe})"); }
        if (tasks.Exists(TaskName)) { await RunTaskAsync(ct); return; }
        if (Elevated()) { throw new InvalidOperationException("this app is running as administrator, so it will not start the host; turn on starting the host at sign-in, or open the app normally"); }
        // A launcher this app (or an earlier run of it) started is still there, between crash
        // restarts: the host it brings up next is waited for, as the task path waits for the task's
        // run, rather than a second launcher started beside it and the first one's pid lost (#106
        // review, #420).
        var adopted = LauncherAlive();
        if (!adopted) { StartLauncher(); }
        await WaitForLauncherAsync(started: !adopted, ct);
    }

    // Starts a launcher unless a stop marker is there, the look and the start under the marker's
    // lock. Start cleared the marker as it began, so one there now is a later Stop's from another
    // process (Program's, or a second app), which this one cannot cancel. Unlocked, that Stop
    // could write its marker after the look but before the launcher existed: the launcher then
    // cleared it as older than itself, the Stop found no launcher recorded yet and said the host
    // was stopped, and the host started (#478 review). Under the lock that Stop either wrote first,
    // and nothing starts, or writes once the launcher exists, which keeps it. Held only while the
    // process is created, and let go as Start returns: the launcher waits for it (2 s) to clear an
    // earlier marker. Not had within 2 s, nothing starts.
    void StartLauncher() => UnlessStopped(() => launcher = processes.Start(LauncherPath
        ?? throw new HostRefusedException("the host's stable launcher could not be resolved, so nothing was started; repair the installation"), layout.ServeArguments));

    // The look for a marker and the start, under the marker's lock, as above.
    void UnlessStopped(Action start) => WithStopMarkerLock(() =>
    {
        if (File.Exists(StopMarker)) { throw new OperationCanceledException(StoppedWhileStarting); }
        start();
    });

    void WithStopMarkerLock(Action action, string operation = "started")
    {
        using var held = HostLauncherContract.LockStopMarker(layout.ProfileFolder, StopMarkerLockWait);
        if (held is null)
        {
            Log($"the host was not {operation}: its stop marker's lock ({HostLauncherContract.StopMarkerLock}) was held for {StopMarkerLockWait.TotalSeconds:0} s");
            throw new InvalidOperationException($"the host was not {operation}: {HostLauncherContract.StopMarkerLock} was held by another process for {StopMarkerLockWait.TotalSeconds:0} s; try again");
        }
        action();
    }

    // Recovery may clear only its own Stop, never a later Stop from another app or process.
    internal Func<string, string> ReadRecoveryMarker { get; set; } = File.ReadAllText;
    void CheckRecoveryStop(string marker, bool clear = false) => WithStopMarkerLock(() =>
    {
        string? current;
        try { current = ReadRecoveryMarker(StopMarker); }
        catch (FileNotFoundException) { current = null; }
        catch (DirectoryNotFoundException) { current = null; }
        if (current is not null && current != marker)
        {
            throw new OperationCanceledException(StoppedWhileStarting);
        }
        if (clear) { ClearInstallOwnership(marker); File.Delete(StopMarker); }
    });

    bool LauncherAlive() => CurrentLauncher() is { } pid && processes.IsRunning(pid);

    // Waits for the host a launcher brings up. One taken on may already have decided to end
    // without starting another (it saw a Stop, or its host ended on purpose), and polling the pipe
    // alone then only ran out the timeout: so once no launcher is left before a host answers, one
    // is started and given the whole timeout of its own, as RunTaskAsync does for the task's run
    // (#478 review, Copilot 4486726168). One this started that ends is a failed start, not retried.
    async Task WaitForLauncherAsync(bool started, CancellationToken ct)
    {
        var deadline = Time.GetUtcNow() + StartTimeout;
        while (!await IsRunningAsync(ct))
        {
            if (!started && !LauncherAlive())
            {
                ct.ThrowIfCancellationRequested();
                StartLauncher();
                started = true;
                deadline = Time.GetUtcNow() + StartTimeout;
            }
            else if (Time.GetUtcNow() > deadline) { throw new TimeoutException("the host did not start; see its log"); }
            await Task.Delay(Poll, ct);
        }
    }

    // The launcher this app started directly (no logon task), which the task cannot end, or one
    // an earlier run of the app started, found by its record.
    int? launcher;

    // That launcher, while it runs; else one found by its record now, as one that had ended may
    // since have been replaced by another (#420's review).
    int? CurrentLauncher()
    {
        if (launcher is not { } pid || !processes.IsRunning(pid)) { launcher = RecordedLauncher(); }
        return launcher;
    }

    // A launcher an earlier run of this app started, by the record it keeps of itself
    // (HostLauncherContract.LauncherRecord): with no logon task, nothing else knows it (#420).
    // Read sharing everything, since the launcher holds it open for writing and deletion.
    int? RecordedLauncher()
    {
        string text;
        try
        {
            using var record = new FileStream(Path.Combine(layout.ProfileFolder, HostLauncherContract.LauncherRecord), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(record);
            text = reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return HostLauncherContract.TryParseLauncher(text, out var pid, out var started) && processes.Adopt(pid, started) ? pid : null;
    }

    // The launcher's stop marker (HostLauncherContract.StopMarker): while it is there, a launcher
    // that is between crash restarts, or whose host has just ended, starts no host (#106).
    string StopMarker => Path.Combine(layout.ProfileFolder, HostLauncherContract.StopMarker);

    // Someone stopped the host (or an update holds it): no launcher, and no start of the app's, runs it until that is cleared.
    internal bool StopMarked => File.Exists(StopMarker);

    // Written under the marker's lock (HostLauncherContract.StopMarkerLock), which a launcher
    // clears an earlier marker under, so its delete never takes this one (#478 review, Copilot
    // 4470090733). A lock not had within 2 s (a launcher holds it only for a look and a delete)
    // is written past, and logged: writing it never starts a host, and only a launcher still in
    // the middle of clearing an earlier marker all that time could then delete it. So the lock is
    // waited for once more, and a marker gone by then is written again under it.
    void MarkStopped()
    {
        if (marked) { return; } // A retry of this Stop must not overwrite a later Stop's marker.
        if (stoppingInstall is { } owner)
        {
            WithStopMarkerLock(() =>
            {
                RequireInstallOwnership(owner);
                stoppingInstall = owner with { Stopped = true };
                WriteInstallOwnership(stoppingInstall);
                File.WriteAllText(StopMarker, owner.Id);
            });
            (marked, stoppedMarker) = (true, owner.Id);
            return;
        }
        marked = true;
        var marker = stoppedMarker = Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(layout.ProfileFolder);
            using var held = HostLauncherContract.LockStopMarker(layout.ProfileFolder, StopMarkerLockWait);
            File.WriteAllText(StopMarker, marker);
            if (held is not null) { return; }
            Log($"the host's stop marker was written without its lock ({HostLauncherContract.StopMarkerLock} was held for {StopMarkerLockWait.TotalSeconds:0} s)");
            using var later = HostLauncherContract.LockStopMarker(layout.ProfileFolder, StopMarkerLockWait);
            if (later is not null && !File.Exists(StopMarker))
            {
                File.WriteAllText(StopMarker, marker);
                Log("the host's stop marker had gone meanwhile, and was written again under its lock");
            }
        }
        // The launcher is still ended below; the marker only spares it being ended by force.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static readonly TimeSpan StopMarkerLockWait = TimeSpan.FromSeconds(2);

    void ClearStopped()
    {
        ClearInstallOwnership();
        // A discarded Stop marker must not authorize recovery retries after a refused stop.
        stoppedMarker = null;
        if (stoppingInstall is { Stopped: true } discarded) { stoppingInstall = discarded with { Stopped = false }; }
        try { File.Delete(StopMarker); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // #10585 (Q34): a Stop a switch recovery set aside and never settled (the launcher counts it, LauncherFiles.Stopped) is
    // over once a person starts the host, as the marker is.
    void ClearSetAsideStops()
    {
        try
        {
            foreach (var aside in Directory.GetFiles(layout.ProfileFolder, $"{HostLauncherContract.StopMarker}.*.clearing")) { File.Delete(aside); }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log($"a stop set aside could not be cleared: {e.Message}"); }
    }

    // The task runs agent-bridge-hostw, which lasts as long as the host it waits for, and is
    // registered IgnoreNew, so sign-in never runs a second host. A Run while the instance of a
    // host just stopped is still on its way out is therefore dropped without a word: on
    // 2026-11-02 a Restart stopped the host, ran the task into that instance, and reported "the
    // host did not start" (#280). So the task is run only once its last instance has ended, waited
    // for up to the start timeout; and while one runs, a host it is still bringing up (a Start
    // pressed during sign-in) is as good as one this started. The host a run starts then gets the
    // whole start timeout of its own, so one run just as the wait ran out is not judged at once.
    // Run once only: a run that brings no host up is a failed start, reported as one, not retried.
    async Task RunTaskAsync(CancellationToken ct)
    {
        var deadline = Time.GetUtcNow() + StartTimeout;
        var ran = false;
        while (true)
        {
            if (!ran && !tasks.IsRunning(TaskName))
            {
                // As the direct path does (UnlessStopped): a marker there now is another process's
                // Stop since this Start cleared it, and the task's run is not started past it. The
                // launcher the run starts comes later, by Task Scheduler, so a Stop just after this
                // can still be cleared by it as older (#478 review: accepted).
                var reconciled = false;
                try { UnlessStopped(() => tasks.Run(TaskName)); }
                catch (COMException e) when (e.HResult == unchecked((int)0x8004131F) && tasks.ObserveRunning(TaskName))
                {
                    reconciled = true;
                }
                ran = true;
                deadline = Time.GetUtcNow() + StartTimeout;
                if (reconciled) { Log("the host's logon task is already running; waiting for its host to answer"); }
            }
            if (await IsRunningAsync(ct)) { return; }
            if (Time.GetUtcNow() > deadline)
            {
                throw new TimeoutException(ran ? "the host did not start; see its log"
                    : RestartFailure($"the host did not start: its logon task's last run had not ended after {StartTimeout.TotalSeconds:0} s", deadline - StartTimeout));
            }
            await Task.Delay(Poll, ct);
        }
    }

    string RestartFailure(string message, DateTimeOffset waitingSince, int? hostPid = null)
    {
        var elapsed = Time.GetUtcNow() - waitingSince;
        // Diagnostics must not replace the original failure when a process or Task Scheduler
        // cannot be inspected. Never open another pipe or stop anything to gather this evidence.
        static string Read(Func<string> read)
        {
            try { return read(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception or COMException or NotSupportedException
                or InvalidCastException or MissingMemberException)
            {
                return $"unknown ({e.GetType().Name})";
            }
        }
        string ProcessState(int? pid) => pid is { } p ? $"pid {p} alive {processes.IsRunning(p)}" : "pid unknown alive unknown";
        var hostState = Read(() =>
        {
            if (hostPid is not null) { return ProcessState(hostPid); }
            // A start may have no answering host from which to learn this profile's pid.
            // Name installation-wide candidates as such rather than guessing their profile.
            var candidates = PackageHosts().Distinct().Select(p => ProcessState(p)).ToArray();
            return candidates.Length == 0 ? ProcessState(null) : $"{string.Join("; ", candidates)} (installation candidates)";
        });
        var launcherState = Read(() => ProcessState(CurrentLauncher()));
        var taskState = Read(() => tasks.ObserveRunning(TaskName).ToString());
        var detail = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{message}; host {hostState}; launcher {launcherState}; task running {taskState}; elapsed wait {elapsed.TotalSeconds:0.###} s");
        Log(detail);
        return detail;
    }

    // An update between the host stopping for it and being applied (Settings' Update and restart,
    // AutoUpdater), which the app quitting must not strand: the stop, and the start after a failed
    // apply, are kept here for Quit to finish. Once quitting, no update stops the host.
    readonly object updating = new();
    Task? updateStop;
    Task? updateRestart;
    sealed record RecoveryStop(string? Marker, (int Pid, DateTimeOffset? Started)? Host, CancellationToken Cancellation);
    sealed class UpdateRecovery
    {
        public RecoveryStop? Stopped; public required InstallOwnership Ownership; public bool Refused;
        // A person's press (#8864): headless turns under way get this long to finish before the host refuses the stop.
        public TimeSpan? TurnWait;
        // Only a person's press goes on past it (Q2, #9043); an unattended install's wait (AutoTurnWait) refuses past it until the host has
        // refused it for turns for an hour (#10714).
        public bool OverTurns;
        public Func<string, Task>? BeforeStop;
        // Every same-account profile that joined (#6497), each with the host generation held, and
        // those asked to stop; one restoration of these is shared by a failed update and Quit.
        public readonly SortedDictionary<string, (string Folder, int Pid, DateTimeOffset? Started)> Joined = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, (string Folder, int Pid, DateTimeOffset? Started)> Left = new(StringComparer.OrdinalIgnoreCase);
        public Task? Restoring;
        public string? Participants => Joined.Count == 0 ? null : string.Join(',', Joined.Keys);
        // Their apps asked to quit (#7004), under Left's lock: started again as their hosts are.
        public readonly SortedSet<string> AppsQuit = new(StringComparer.OrdinalIgnoreCase);
        public string? Apps => AppsQuit.Count == 0 ? null : string.Join(',', AppsQuit);
    }
    UpdateRecovery? updateRecovery;
    bool installing, slotApplying;
    bool restoreUpdateHost;
    bool quitting;
    // Quitting gives up an update's waits for usage probes (never the probes), so Quit can start
    // a host already stopped for the update within its own short wait.
    readonly CancellationTokenSource quit = new();

    public bool UpdateUnderWay { get { lock (updating) { return slotApplying || updateStop is not null; } } }

    // Stops the host, then applies an update, which ends this process into the new version, whose
    // start brings the host back. Should applying throw, or the app begin quitting meanwhile, the
    // host is started again (by Quit, if quitting) and the error rethrown. One at a time: Settings
    // and the automatic updates may both try, and the second is refused (UpdateUnderWayException)
    // before its begin (what the new version announces) is recorded over the first's.
    // preflight: names what already keeps the update from replacing the installation, or null; asked
    // before anything is recorded or stopped, so an update that cannot finish costs no host stop
    // (#1092: a service holding a file made a retry loop that dropped the relay every 3 minutes),
    // and asked again after the stop, before apply, for what took a file during the stop's waits.
    public async Task WaitForInstallationFilesAsync(Func<CancellationToken, string?>? preflight, Action<string>? waiting = null, TimeProvider? time = null, InstallationFiles.Budget? fileBudget = null)
    {
        fileBudget ??= new InstallationFiles.Budget(time ?? Time);
        fileBudget.LockedFiles ??= () => InstallationFiles.LockedImages(layout.AppFolder);
        if (await InstallationFiles.AwaitReleaseAsync(preflight, time ?? Time, quit.Token, waiting, Log, fileBudget) is { } blockers)
        {
            throw new UpdateBlockedException(blockers);
        }
    }

    // Every host stopped for the update has suspended its headless keepers and asked them to end (inbox-contract §7.6); the install goes
    // ahead only once they have exited. One still running past the wait refuses the install whatever the trigger (#10128): the app
    // cannot tell a suspended keeper from one whose host crashed or never got the Stop, and Update.exe ending that one loses a live
    // turn with no resume record. A person's press (#9043) only waits for turns longer; it does not install over a keeper. True when one
    // was waited for (the files and hosts are then looked at again).
    async Task<bool> KeepersEndedAsync(CancellationToken ct)
    {
        var until = Time.GetUtcNow() + KeeperWait;
        var waited = false;
        while (PackageKeepers() is { Count: > 0 } running)
        {
            waited = true;
            if (Time.GetUtcNow() >= until)
            {
                throw new HostBusyException($"a headless session's keeper (pid {running.First()}) did not end for the update within {FormatWait(KeeperWait)}, so nothing was installed; try again");
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), Time, ct);
        }
        return waited;
    }

    internal bool InstallationOwnsProbes()
    {
        var hosts = PackageHosts();
        return hosts.Count > 0 && hosts.All(pid =>
            InstallationProbeOwnership.Profile(layout.DataRoot, layout.AppFolder, pid, processes.StartedAt(pid), Log) is not null);
    }

    // D3c (C3): a slot install replaces nothing the hosts run from, so none is stopped and no installation file is waited
    // for; it is still one install at a time, never alongside a legacy one that owns the installation, nor while quitting.
    void ApplyKeepingHosts(Action begin, Action apply)
    {
        lock (updating)
        {
            if (quitting) { throw new OperationCanceledException("the app is quitting"); }
            if (installing) { throw new UpdateUnderWayException(); }
            WithStopMarkerLock(() => { if (File.Exists(InstallOwnershipPath)) { throw new UpdateUnderWayException(); } begin(); }, operation: "updated");
            installing = slotApplying = true;
        }
        // Reserved above; applied outside the lock, so status reads, Quit and a competing install are answered meanwhile.
        try { apply(); }
        finally { lock (updating) { installing = slotApplying = false; } }
    }

    // Updates may abandon usage probes so they cannot starve the install; ordinary Stop still waits.
    public async Task StopAndApplyAsync(Action begin, Action apply, Func<CancellationToken, string?>? preflight = null, bool waitForFiles = true, InstallationFiles.Budget? fileBudget = null, bool abandonUsageProbes = false,
        bool keepsHostRunning = false, TimeSpan? turnWait = null, bool overTurns = false, Func<string, Task>? beforeStop = null)
    {
        if (keepsHostRunning) { ApplyKeepingHosts(begin, apply); return; }
        fileBudget ??= new InstallationFiles.Budget(Time);
        if (waitForFiles) { await WaitForInstallationFilesAsync(preflight, fileBudget: fileBudget); }
        await CheckInstallationFilesAsync(preflight, fileBudget);
        Task<Dictionary<int, DateTimeOffset?>> stop;
        var recovery = new UpdateRecovery { Ownership = new InstallOwnership(Guid.NewGuid().ToString("N"), userSid,
            Path.GetFullPath(layout.AppFolder), Path.GetFullPath(layout.ProfileFolder), null), TurnWait = turnWait, OverTurns = overTurns, BeforeStop = beforeStop };
        lock (updating)
        {
            if (quitting) { throw new OperationCanceledException("the app is quitting"); }
            if (installing) { throw new UpdateUnderWayException(); }
            WithStopMarkerLock(() =>
            {
                if (File.Exists(InstallOwnershipPath)) { throw new UpdateUnderWayException(); }
                recovery.Ownership = recovery.Ownership with { PriorStopMarker = ReadInstallStopMarker() };
                WriteInstallOwnership(recovery.Ownership);
                try { begin(); }
                catch { if (recovery.Ownership is { } begun) { ClearInstallOwnership(begun.Id); } throw; }
            }, operation: "updated");
            installing = true;
            restoreUpdateHost = restoreUpdateHost && updateRestart is { IsCompleted: false };
            recovery.Stopped = restoreUpdateHost ? updateRecovery?.Stopped : null;
            updateRecovery = recovery;
            updateRestart = null;
            // On the thread pool, so Quit can wait for it from the UI thread.
            // The other profiles' hosts first; same-account ones leave by their own stop before the hand-over.
            var giveUp = quit.Token;
            updateStop = stop = Task.Run(async () =>
            {
                await ReadInstallHostAsync(recovery);
                var own = recovery.Ownership.Host?.Process;
                await OthersDoneAsync(own, giveUp, abandonUsageProbes, recovery);
                var durable = own is { } h && InstallationProbeOwnership.Profile(layout.DataRoot, layout.AppFolder, h.Pid, h.Started, Log) is not null;
                await StopAsync(abandonUsageProbes || durable ? null : ProbeWait, CancellationToken.None, giveUp, own, recovery);
                // Again just before the hand-over: every other host's hold is fresh, and one that
                // let a probe start while this host was waited for is waited for too.
                return await OthersDoneAsync(own, giveUp, abandonUsageProbes, recovery);
            });
        }
        try
        {
            var settled = await stop;
            // The stop waits for probes and other profiles, minutes at most, after the last scan;
            // a process taking an image meanwhile refuses here and the host comes back (#2884 review).
            var reconcileUntil = Time.GetUtcNow() + ProbeWait;
            while (true)
            {
                await CheckInstallationFilesAsync(preflight, fileBudget, fresh: true);
                // Other hosts still require the exact held generation (#3241). Only a freshly
                // reidentified own replacement can be stopped and scanned again.
                var arrived = PackageHosts().Where(p => settled.GetValueOrDefault(p) is not { } began || processes.StartedAt(p) != began)
                    .Select(p => (int?)p).FirstOrDefault();
                if (arrived is null)
                {
                    // Participants leave only once nothing else keeps the update back; the files and
                    // the package are looked at again after any of them stopped.
                    Task<bool> participants;
                    lock (updating)
                    {
                        if (quitting) { throw new OperationCanceledException("the app is quitting"); }
                        // On the thread pool and as the update's stop, so Quit waits for it.
                        updateStop = participants = Task.Run(() => StopParticipantsAsync(recovery, abandonUsageProbes, quit.Token));
                    }
                    // Keepers left by the stopped hosts are waited for here, so the files and hosts are looked at again after.
                    if (!await participants && !await KeepersEndedAsync(quit.Token)) { break; }
                    continue;
                }
                if (!await ReconcileInstallHostAsync(recovery, reconcileUntil, quit.Token, abandonUsageProbes))
                {
                    throw new HostBusyException($"a host running from this installation (pid {arrived}) was not one held before the last file check, so nothing was installed; try again");
                }
                settled = await OthersDoneAsync(recovery.Ownership.Host?.Process, quit.Token, abandonUsageProbes, recovery);
            }
            // Held while applying, so a Quit on another thread waits for it rather than finding the
            // host stopped and starting it under the update.
            lock (updating)
            {
                if (quitting) { throw new OperationCanceledException("the app is quitting"); }
                if (recovery.Ownership is { } owner) { WithStopMarkerLock(() => RecordParticipants(recovery, owner)); }
                apply();
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            if (recovery.Ownership is { } aborted) { AbandonInstallOwnership(aborted.Id); }
            await RestoreLeftAsync(recovery);
            using var bound = new CancellationTokenSource(RecoveryReportTimeout, Time);
            Task? restart;
            lock (updating)
            {
                updateStop = null;
                restart = quitting || recovery.Refused || !restoreUpdateHost ? null : updateRestart = Task.Run(() => StartAsync(recovery));
            }
            if (restart is null) { throw; }
            _ = ObserveUpdateRestartAsync(restart);
            try { await restart.WaitAsync(bound.Token); }
            catch (Exception again) when (again is not (OutOfMemoryException or StackOverflowException))
            {
                // Only a recovery still pending keeps an internal cancellation one; a failed restart is a failure.
                var pending = again is OperationCanceledException && bound.IsCancellationRequested;
                var detail = pending ? "recovery is still waiting and continues while the app runs" : $"the host did not start again: {again.Message}";
                throw new InvalidOperationException($"{e.Message}; {detail}", pending || !ObservedUpdater.InternalCancellation(e) ? e : new AggregateException(e, again));
            }
            throw;
        }
        finally { lock (updating) { installing = false; } }
    }

    async Task ObserveUpdateRestartAsync(Task restart)
    {
        try { await restart; }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { Log($"the host stopped for an update did not start again: {e.Message}"); }
        finally { lock (updating) { if (updateRestart == restart) { updateRestart = null; } } }
    }

    public async Task CheckInstallationFilesAsync(Func<CancellationToken, string?>? preflight, InstallationFiles.Budget budget, bool fresh = false)
    {
        budget.LockedFiles ??= () => InstallationFiles.LockedImages(layout.AppFolder);
        var blockers = await budget.ProbeForInstallAsync(preflight, quit.Token, fresh, Log);
        if (blockers is not null) { throw new UpdateBlockedException(blockers); }
    }

    // The app quitting attempts recovery after an unapplied update's stop finishes. Its caller's
    // bounded wait can end before the old process departs or the replacement answers.
    public void Quit(TimeSpan wait, Action<string> log)
    {
        Task? stop, restart;
        UpdateRecovery? recovery;
        lock (updating)
        {
            quitting = true;
            (stop, restart, recovery) = (updateStop, updateRestart, updateRecovery);
            updateStop = null;
        }
        // Outside the lock: what it ends may take the lock on its way out.
        quit.Cancel();
        if (stop is null && restart is null) { return; }
        try
        {
            var back = Task.Run(async () =>
            {
                if (restart is not null) { await restart; return; }
                // A stop that failed or was refused still leaves the host to be started, or running.
                try { await stop!; }
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { }
                if (restoreUpdateHost) { await StartAsync(recovery); }
                if (recovery is not null) { await RestoreLeftAsync(recovery); }
            }).Wait(wait);
            if (!back) { log($"the host stopped for an update was not back within {wait.TotalSeconds:0} s"); }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"the host stopped for an update did not start again: {e.GetBaseException().Message}"); }
    }

    // Asks the host to stop and waits for its pipe to go; a host that will not go is left running.
    // One that answers no is also left running: it refused this process (one inside an agent
    // session, design §6.3 invariant 13), so ending it anyway would be the very thing it refused.
    // The 2026-10-29 review found an agent could run this through the app's uninstall hook.
    // The app quitting gives up the wait for probes, as it does an update's (#238 review).
    public Task StopAsync(CancellationToken ct = default) => StopAsync(ProbeWait, ct, quit.Token);

    // One stop at a time, and no Start beside it (lifecycle, above): Settings' Stop, Restart and an
    // update's stop may all wait on the same usage probe. Two at once had the second, finding the
    // host gone under the first's stop, report it ended unexpectedly and clear the marker the first
    // had just written (#238 review), so a host crashing on its way out was started again (#346).
    // The second now begins after the first, and finds the host stopped.
    // Whether the stop under way wrote the marker: only that one is its to clear.
    bool marked;
    string? stoppedMarker;
    bool stopPossiblyAccepted;
    (int Pid, DateTimeOffset? Started)? stoppingHost;
    TimeSpan? stoppingTurnWait;
    bool stoppingOverTurns;
    Func<string, Task>? stoppingGate;
    // Every stop begun, refused or not: what a start owed from an earlier stop checks, so a later stop (a person's, in
    // Settings) is never undone by it (#7819).
    int stops;
    public int Stops => Volatile.Read(ref stops);

    // hold: gives up the wait for the probes only, before anything is stopped. host: the host this
    // profile ran when an update began (its pid, and when it started), which must not outlive a stop
    // that never reached it.
    async Task StopAsync(TimeSpan? probeWait, CancellationToken ct, CancellationToken hold = default, (int Pid, DateTimeOffset? Started)? host = null, UpdateRecovery? recovery = null)
    {
        CancellationTokenSource starts;
        CancellationTokenSource waiting;
        Task turn;
        CancellationToken generation;
        lock (lifecycle)
        {
            (starts, startsCancel) = (startsCancel, new CancellationTokenSource());
            Interlocked.Increment(ref stops);
            generation = startsCancel.Token;
            if (recovery is not null) { recovery.Stopped = new(recovery.Ownership is { Stopped: true } owner ? owner.Id : recovery.Stopped?.Marker, recovery.Stopped?.Host, generation); }
            waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, hold);
            turn = lifecycle.WaitAsync(waiting.Token);
        }
        using (waiting)
        {
            StopQueued?.Invoke();
            // Outside the lock: cancelling runs a Start's continuations here.
            starts.Cancel();
            await turn;
        }
        // A Stop made since the update saw its host (or a marker it cannot read) is that Stop's: the update neither restores nor undoes it.
        var foreign = recovery is not null && File.Exists(StopMarker) && !Looks(() => ReadRecoveryMarker(StopMarker) == recovery.Stopped?.Marker); if (foreign) { host = null; }
        try
        {
            stoppingInstall = recovery?.Ownership;
            stoppingTurnWait = recovery?.TurnWait;
            stoppingOverTurns = recovery?.OverTurns == true;
            stoppingGate = recovery?.BeforeStop;
            await StopNowAsync(probeWait, ct, hold, host, recovery is not null);
        }
        finally
        {
            if (foreign) { restoreUpdateHost = false; }
            if (recovery is not null && stoppingInstall is { } owned)
            {
                recovery.Ownership = owned;
                recovery.Stopped = new(stoppedMarker ?? (owned is { Stopped: true } ? owned.Id : marked ? null : recovery.Stopped?.Marker),
                    stopPossiblyAccepted ? stoppingHost : recovery.Stopped?.Host, generation);
            }
            (stoppingInstall, stoppingGate) = (null, null);
            lifecycle.Release();
        }
    }

    // For a test alone: a Start asked for just after a Stop has let go of the lock it replaced the
    // token that cancels Starts under, which is where one queued before the Stop once it queued
    // only then. Nothing in the app sets it.
    internal Action? StopQueued { get; set; }

    async Task StopNowAsync(TimeSpan? probeWait, CancellationToken ct, CancellationToken hold, (int Pid, DateTimeOffset? Started)? host, bool replacement)
    {
        try
        {
            marked = false;
            stoppedMarker = null;
            stopPossiblyAccepted = false;
            stoppingHost = null;
            if (installing && (host is not null || LauncherRunning())) { restoreUpdateHost = true; }
            // A host that answered when the update began but not now (its pipe hung, say) was never
            // held, nor asked to stop: still running, the update would end it, and a standalone Codex
            // probe with it, part-way through refreshing its sign-in (#197 E4). Refused, as a host
            // of the package that cannot be reached is, before the launcher is touched (#238 review).
            if (!await StopHostAsync(probeWait, ct, hold, replacement) && host is { } h && processes.IsRunning(h.Pid)
                && (h.Started is not { } began || processes.StartedAt(h.Pid) is not { } now || now == began))
            {
                throw new HostBusyException($"this profile's host (pid {h.Pid}) could not be reached to stop it and is still running, so its usage probes cannot be held and nothing was stopped; try again later");
            }
            await EndLauncherAsync(probeWait, ct, hold, replacement);
        }
        // A refusal before stop was accepted must not suppress a crash restart. Once accepted,
        // or if the response was lost, keep the marker: the host may still be on its way out.
        catch (Exception e) when (e is HostRefusedException or HostBusyException
            || (e is OperationCanceledException && hold.IsCancellationRequested && !ct.IsCancellationRequested))
        {
            if (marked && !stopPossiblyAccepted) { ClearStopped(); }
            throw;
        }
        // Failed otherwise (timed out, cancelled) with the host or its launcher still there: not
        // stopped either, so no marker left to keep the launcher from restarting it after a crash
        // or a host.restart (#420). A host that refuses this app's connection is there too. Once
        // both have gone the marker stays: the stop got that far. A stop the host may have accepted
        // keeps it regardless: the host may still be on its way out.
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            if (marked && !stopPossiblyAccepted && await StillThereAsync()) { ClearStopped(); }
            throw;
        }
    }

    // After a stop that failed: whether the host or its launcher is still there. Each is looked
    // for on its own, so one that cannot be (Task Scheduler unavailable, say) does not hide the
    // others; a host whose pipe takes a connection is there, whether or not it answers, and the
    // look is bounded on its own, so a cancelled stop is reported promptly (#420's review).
    // Unknown is gone, keeping the marker, which at worst spares a launcher's restart the person
    // can still make.
    async Task<bool> StillThereAsync()
    {
        if (Looks(() => tasks.Exists(TaskName) && tasks.IsRunning(TaskName)) || Looks(() => CurrentLauncher() is not null)) { return true; }
        using var bound = new CancellationTokenSource(StopTimeout, Time);
        try
        {
            await using var ch = await connect(bound.Token);
            return true;
        }
        catch (LocalRefusedException) { return true; }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return false; }
    }

    static bool Looks(Func<bool> look)
    {
        try { return look(); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { return false; }
    }

    // Through the host's pipe, as above, once its usage probes are done (#238). Whether it reached a
    // host and told it to stop: false when nothing answered, which is taken as no host running.
    async Task<bool> StopHostAsync(TimeSpan? probeWait, CancellationToken ct, CancellationToken hold = default, bool replacement = false)
    {
        int? pid = null;
        var reached = false;
        try
        {
            var status = await ReadUpdateStatusAsync(await connect(ct), connect, ct);
            await using var ch = status.Channel;
            pid = status.Status.ProcessId;
            if (stoppingInstall is { } owner) { stoppingInstall = ObserveInstallHost(owner, status.Hello, status.Status); }
            var stopping = (Pid: pid.Value, Started: processes.StartedAt(pid.Value));
            using (var holding = CancellationTokenSource.CreateLinkedTokenSource(ct, hold))
            {
                try { if (probeWait is { } wait) { await ProbesDoneAsync(ch, wait, "the host", holding.Token); } }
                // Its pipe went mid-wait because the host ended: "nothing was stopped" would read as
                // though it still ran (#238 review). Said only when its process has gone and nothing
                // answers on its pipe: a hung host does not answer either, but its process is there.
                catch (HostBusyException e) when (e.InnerException is IOException or TimeoutException && pid is { } p && !processes.IsRunning(p))
                {
                    if (await IsRunningAsync(ct)) { throw; }
                    throw new HostBusyException("the host ended unexpectedly while the stop waited for its usage probe to finish; it was not stopped from here, and its launcher, if it has one, starts it again as after any crash", e);
                }
            }
            // A stop on purpose: the launcher must not start the host again after it (#106). Only
            // once its probes are done, unless abandoned: their wait may last minutes with the host
            // running, and a marker left then (the app ending, or the host crashing meanwhile) kept
            // a crashed host down (#238 review). Still before the stop, so a host that crashes while
            // stopping is not started again.
            // Decided here, at the host that answered, not at an earlier probe: one started since is stopped only after it (#8730 Q34).
            if (stoppingGate is { } gate) { await gate(status.Hello.Machine.Instance ?? $"{status.Status.ProcessId}@{status.Status.StartedAt:O}"); }
            if (installing) { restoreUpdateHost = true; }
            MarkStopped();
            try
            {
                var turnWait = replacement ? HostStopRequest.TurnWaitFor(stoppingTurnWait) : null;
                await ch.CallAsync(HostOps.Stop, new HostStopRequest(probeWait is null, replacement, turnWait, replacement && stoppingOverTurns),
                    timeout: replacement ? HostStopRequest.ReplacementCall + (turnWait ?? TimeSpan.Zero) : TimeSpan.FromSeconds(25), ct: ct);
                (stopPossiblyAccepted, stoppingHost) = (true, stopping);
            }
            catch (HostErrorException e) { throw new HostRefusedException(e.Message, e.InTurn); }
            catch (Exception e) when (e is IOException or TimeoutException)
            {
                // The reply may have been lost after the host accepted and began stopping.
                (stopPossiblyAccepted, stoppingHost) = (true, stopping);
                throw;
            }
            reached = true;
        }
        // Refused at the connection (one of the host and this app elevated, the other not): the
        // host is there and said no, as a refused stop does (#106 review).
        catch (LocalRefusedException e) { throw new HostRefusedException(e.Message); }
        catch (HostErrorException e) when (TpmWaiting(e.Message)) { throw new HostRefusedException(e.Message); }
        // No host answering (none running, a launcher between crash restarts, or one not responding):
        // stopped on purpose all the same, so the launcher starts none (#106).
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException)
        {
            if (pid is { } p && processes.IsRunning(p))
            {
                throw new HostBusyException("the host did not finish its stop; it was not forcibly ended because a delivery may still be active", e);
            }
            MarkStopped();
        }
        var waitingSince = Time.GetUtcNow();
        try { await WaitAsync(running: false, StopTimeout, ct); }
        catch (TimeoutException) when (pid is { } p)
        {
            throw new HostBusyException(RestartFailure($"the host (pid {p}) did not exit after stopping; it was not forcibly ended because a delivery may still be active", waitingSince, p));
        }
        // Its pipe is gone; wait for the process too, so its files can be replaced (an update).
        var deadline = Time.GetUtcNow() + StopTimeout;
        while (pid is { } p && processes.IsRunning(p) && Time.GetUtcNow() < deadline) { await Task.Delay(Poll, ct); }
        if (pid is { } stillRunning && processes.IsRunning(stillRunning))
        {
            throw new HostBusyException(RestartFailure($"the host (pid {stillRunning}) did not exit after stopping; it was not forcibly ended because a delivery may still be active", waitingSince, stillRunning));
        }
        return reached;
    }

    // The launcher (agent-bridge-hostw) outlives a host it is about to start again: between crash
    // restarts (3, 6, 12 s), or with the host it restarted still starting, before its pipe opens.
    // Neither answers on the pipe, so a stop through it alone "succeeded" and the launcher then
    // brought the host back (#106's independent review). With the marker written it stops at its
    // next look; a host it was still starting is stopped through its pipe once that opens, or, if
    // this has stopped waiting by then, stops itself, since a host the launcher runs looks for the
    // marker once its pipe is open (HostHandover.StoppedFromTheApp). One still there after the
    // start timeout is ended, and the host with it, which is in the launcher's kill-on-close job
    // (#420). A launcher an earlier run of the app started is found by its record.
    async Task EndLauncherAsync(TimeSpan? probeWait, CancellationToken ct, CancellationToken hold = default, bool replacement = false)
    {
        var deadline = Time.GetUtcNow() + StartTimeout;
        while (LauncherRunning())
        {
            if (installing) { restoreUpdateHost = true; }
            if (Time.GetUtcNow() > deadline)
            {
                if (tasks.Exists(TaskName)) { tasks.Stop(TaskName); }
                if (launcher is { } pid) { processes.Kill(pid); }
                await EndedAsync(ct);
                break;
            }
            if (await AnswersAsync(ct))
            {
                // A host the launcher brought up for an update is a planned replacement too (#6882).
                await StopHostAsync(probeWait, ct, hold, replacement);
                continue;
            }
            await Task.Delay(Poll, ct);
        }
        launcher = null;
    }

    // After ending the launcher: waits, up to the stop timeout, for it and the host in its job to
    // be gone, so a Start or Restart after this never takes the answer of a host on its way out
    // for one that runs (#420's review).
    async Task EndedAsync(CancellationToken ct)
    {
        var deadline = Time.GetUtcNow() + StopTimeout;
        while (LauncherRunning() || await AnswersAsync(ct))
        {
            if (Time.GetUtcNow() > deadline) { throw new TimeoutException("the host's launcher did not stop"); }
            await Task.Delay(Poll, ct);
        }
    }

    // The logon task's run, and a launcher this app or an earlier run of it started, each looked
    // for every time: both can be there at once (#420's review), and both are ended at the
    // deadline.
    bool LauncherRunning()
    {
        var task = tasks.Exists(TaskName) && tasks.IsRunning(TaskName);
        return CurrentLauncher() is not null || task;
    }

    // For Velopack's update hook, which has 15 s (docs.velopack.io/integrating/hooks): a host the app already
    // stopped (every update the app starts) is left alone, so no stop is begun only to be abandoned.
    // One still running is stopped only once its usage probes are done within probeWait; otherwise
    // it is not asked to stop at all, and the reason is returned: Velopack ends it with the package.
    // A host its pipe cannot reach is taken as stopped here: Velopack ends what runs from the package
    // whatever this says, so the hooks are best effort (docs/app-windows.md).
    public async Task<string?> StopWithinAsync(TimeSpan probeWait, CancellationToken ct = default)
    {
        if (!await IsRunningAsync(ct)) { return null; }
        try { await StopAsync(probeWait, ct); }
        catch (HostBusyException e) { return e.Message; }
        return null;
    }

    // Restarting is stopping first, so a refused stop starts nothing either. One refusal is not left at that (#8338): an
    // older host that does not take this app for its own, after a slot switch, is moved through its sign-in task.
    public async Task RestartAsync(CancellationToken ct = default)
    {
        try { await StopAsync(ct); }
        catch (HostRefusedException e) when (RefusedTheCaller(e.Message))
        {
            var (outcome, detail) = await HandOverAsync(e.Message, ct: ct);
            if (outcome == SlotHandover.Done) { return; }
            if (outcome is SlotHandover.NeedsYou or SlotHandover.HostDown) { throw new HostRefusedException(detail); }
            throw;
        }
        await StartAsync(ct);
    }

    // How long a stop waits for a usage probe tied to the host to be done (#238): Codex's
    // standalone app-server, whose input goes with the host, given up on as hung only at 10
    // minutes, then its grace.
    public TimeSpan ProbeWait { get; init; } = TimeSpan.FromMinutes(11);
    public TimeSpan ProbePoll { get; init; } = TimeSpan.FromSeconds(1);
    // One host.probes.hold call: a host that does not answer within it cannot say, and is not stopped.
    public TimeSpan ProbeCallTimeout { get; init; } = TimeSpan.FromSeconds(10);

    // The other profiles' folders beside this one, whose hosts an update ends too; the pipe of one;
    // and the hosts running from this installation, by process id (by default, agent-bridge-host
    // processes whose executable is under the app's folder; one that cannot be looked at counts, as
    // for PackageProcesses: not knowing is not permission).
    public Func<IEnumerable<string>> OtherProfiles { get; init; }
    public Func<string, CancellationToken, Task<LocalChannel>> ConnectTo { get; init; } =
        (folder, ct) => LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(1), ct);
    public Func<IReadOnlyCollection<int>> PackageHosts { get; init; }
    // The headless keepers running from this installation (NativeHostProcesses.Keepers), and how long the install waits for them to exit.
    public Func<IReadOnlyCollection<int>> PackageKeepers { get; init; }
    public TimeSpan KeeperWait { get; init; } = TimeSpan.FromSeconds(30);

    IEnumerable<string> ProfilesBeside()
    {
        if (!Directory.Exists(layout.DataRoot)) { return []; }
        return Directory.EnumerateDirectories(layout.DataRoot)
            .Where(d => !string.Equals(Path.GetFileName(d), layout.Profile, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Path.GetFullPath(d), Path.GetFullPath(layout.AppDataFolder), StringComparison.OrdinalIgnoreCase));
    }

    HashSet<int> HostsFromApp() => HostsFromApp(layout.AppFolder, NativeHostProcesses.Running());

    internal static HashSet<int> HostsFromApp(string appFolder, IEnumerable<NativeHostProcesses.Observed> running) =>
        NativeHostProcesses.Serving(appFolder, running).Select(p => p.Pid).ToHashSet();

    // Read-only, before anything is held, stopped or sent (the update's vetting and its first read
    // of its own host): only its exhausted reconciliation is StatusUnreadable, which an accepted
    // press may wait out. The same exhaustion in a Stop or another profile's hold is not.
    internal async Task<HostStatus> ReadStatusForUpdateAsync()
    {
        var channel = await connect(CancellationToken.None);
        (LocalChannel Channel, HelloResult Hello, HostStatus Status) status;
        try { status = await ReadUpdateStatusAsync(channel, connect); }
        catch (HostBusyException e) { throw new HostBusyException(e.Message, e.InnerException) { StatusUnreadable = true }; }
        await using var ch = status.Channel;
        return status.Status;
    }

    // Only the read-only handshake/status may be repeated. The returned pipe also owns any
    // following probe hold or stop: never reconnect and replay an ambiguously accepted command.
    async Task<(LocalChannel Channel, HelloResult Hello, HostStatus Status)> ReadUpdateStatusAsync(
        LocalChannel channel, Func<CancellationToken, Task<LocalChannel>> reconnect, CancellationToken ct = default)
    {
        using var limit = new CancellationTokenSource(ProbeCallTimeout, Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        for (var attempt = 0; ; attempt++)
        {
            var keep = false;
            var connected = false;
            try
            {
                if (attempt > 0) { channel = await reconnect(linked.Token); }
                connected = true;
                var hello = await channel.HelloAsync(linked.Token);
                var status = await channel.CallAsync<HostStatus>(HostOps.Status, timeout: ProbeCallTimeout, ct: linked.Token);
                // An already-received reply can win CallAsync's cancellation race.
                linked.Token.ThrowIfCancellationRequested();
                keep = true;
                return (channel, hello, status);
            }
            catch (Exception e) when (connected && e is (IOException and not LocalRefusedException or TimeoutException))
            {
                if (attempt >= 2) { throw new HostBusyException("the host's status remained unreadable after reconnecting; nothing was stopped", e); }
                Log($"update status: {e.GetType().Name}; reconnecting for read {attempt + 2}/3");
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new HostBusyException("the host's status could not be reconciled before the read deadline; nothing was stopped", e);
            }
            finally
            {
                if (!keep) { await channel.DisposeAsync(); }
            }
        }
    }

    // Before an update (#238): Velopack ends every process in the package, the other profiles'
    // hosts too. A matching durable owner keeps refresh-capable probes outside the package with
    // their input and lease; older hosts still need live holds. A same-account one is stopped
    // through its own delivery-fenced planned stop just before the hand-over (StopParticipantsAsync).
    // Every one is held again each round, so no hold lapses while another is waited
    // for, and the package is looked at again once they are done: a host started during the wait
    // was never held. own: this profile's host and its start time, which its own stop holds. The
    // package as settled, each host with the start time it was held under (this profile's as read
    // before its stop, none if unread, so one under its pid refuses).
    async Task<Dictionary<int, DateTimeOffset?>> OthersDoneAsync((int Pid, DateTimeOffset? Started)? own, CancellationToken ct, bool abandonUsageProbes = false, UpdateRecovery? recovery = null)
    {
        var deadline = Time.GetUtcNow() + ProbeWait;
        while (true)
        {
            if (recovery is not null)
            {
                await ReconcileInstallHostAsync(recovery, deadline, ct, abandonUsageProbes);
                own = recovery.Ownership.Host?.Process;
            }
            var seen = await OthersHeldAsync(own?.Pid, deadline, ct, abandonUsageProbes, recovery);
            var package = PackageHosts();
            // A held host can end while another is held and its pid go to a host never held, which
            // the pid alone took for it (#3241): the start time it was held under tells them apart.
            // Another profile's is held again; an own replacement not reidentified above refuses.
            if (own is { Started: { } began } h && package.Contains(h.Pid) && processes.StartedAt(h.Pid) != began)
            {
                throw new HostBusyException($"a host running from this installation (pid {h.Pid}) was not this profile's host held for the update, so nothing was installed; try again");
            }
            if (package.All(p => p == own?.Pid || seen.TryGetValue(p, out var at) && processes.StartedAt(p) == at))
            {
                return package.Distinct().ToDictionary(p => p, p => p == own?.Pid ? own.Value.Started : seen[p]);
            }
            if (Time.GetUtcNow() >= deadline) { throw new HostBusyException($"nothing was stopped: hosts kept starting from this installation for {FormatWait(ProbeWait)}; try again later"); }
        }
    }

    // One look at the package: every other host of it held until none is busy. The hosts held, each
    // with its start time.
    async Task<Dictionary<int, DateTimeOffset?>> OthersHeldAsync(int? own, DateTimeOffset deadline, CancellationToken ct, bool abandonUsageProbes, UpdateRecovery? recovery = null)
    {
        var ownAccount = recovery?.Ownership.Host?.Account;
        var joined = new Dictionary<string, (string Folder, int Pid, DateTimeOffset? Started)>(StringComparer.OrdinalIgnoreCase);
        var package = PackageHosts();
        var seen = new Dictionary<int, DateTimeOffset?>();
        var durableProfiles = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var pid in package.Where(p => p != own))
        {
            var started = processes.StartedAt(pid);
            if (InstallationProbeOwnership.Profile(layout.DataRoot, layout.AppFolder, pid, started, Log) is not { } profile) { continue; }
            // This profile still needs its delivery-fenced stop, even if its status was unreadable.
            if (InstallationProbeOwnership.MatchesProfile(profile, layout.ProfileFolder)) { continue; }
            seen[pid] = started;
            durableProfiles.Add(profile);
        }
        var reached = new List<(string Who, LocalChannel Channel)>();
        try
        {
            foreach (var folder in OtherProfiles())
            {
                // Durable ownership spares a probe wait, never the account check: a dead pipe is let
                // through as before, but only a proved account is restored after the update.
                var durable = durableProfiles.Any(profile => InstallationProbeOwnership.MatchesProfile(profile, folder));
                var who = $"profile {Path.GetFileName(folder)}'s host";
                LocalChannel ch;
                // Nothing answering there; whether a host of the package went unreached is asked below.
                try { ch = await ConnectTo(folder, ct); }
                catch (Exception e) when (e is IOException or TimeoutException or HostErrorException or OperationCanceledException && !ct.IsCancellationRequested) { continue; }
                int pid;
                string? account;
                try
                {
                    var status = await ReadUpdateStatusAsync(ch, token => ConnectTo(folder, token), ct);
                    ch = status.Channel;
                    (pid, account) = (status.Status.ProcessId, status.Status.Account?.AccountId);
                }
                catch (Exception e) when (e is IOException or TimeoutException or HostErrorException || durable && e is HostBusyException)
                {
                    await ch.DisposeAsync();
                    if (durable) { continue; }
                    throw new HostBusyException($"{who} could not say whether a usage probe it started is still finishing, so nothing was stopped: {e.Message}");
                }
                if (!package.Contains(pid)) { await ch.DisposeAsync(); continue; }
                // One transaction for the installation never crosses the signed-in account (#6497).
                if (account != ownAccount)
                {
                    await ch.DisposeAsync();
                    throw new HostBusyException($"{who} is signed in to another account than this profile's host, so nothing was stopped");
                }
                joined[Path.GetFileName(folder)] = (folder, pid, processes.StartedAt(pid));
                if (durable) { await ch.DisposeAsync(); continue; }
                // Read between its status and its holds through this same pipe, which answer only
                // while it runs: the start time is that host's, not a later one's under its pid.
                seen[pid] = processes.StartedAt(pid);
                reached.Add((who, ch));
            }
            // A host of the package no pipe reached (one at another elevation refuses this app's
            // connection, say) cannot be held, and the update would end it all the same.
            if (package.Where(p => p != own && !seen.ContainsKey(p)).Select(p => (int?)p).FirstOrDefault() is { } missed)
            {
                throw new HostBusyException($"a host running from this installation (pid {missed}) could not be reached to hold its usage probes, so nothing was stopped");
            }
            if (recovery is not null) { foreach (var (name, held) in joined) { recovery.Joined[name] = held; } }
            if (abandonUsageProbes) { return seen; }
            while (true)
            {
                string? busy = null;
                foreach (var (who, ch) in reached)
                {
                    if (await HoldAsync(ch, who, ct) is { } why) { busy ??= $"{who}: {why}"; }
                }
                if (busy is null) { return seen; }
                if (Time.GetUtcNow() >= deadline) { throw new HostBusyException($"nothing was stopped: {busy}, after {FormatWait(ProbeWait)}; try again later"); }
                await Task.Delay(ProbePoll, ct);
            }
        }
        finally
        {
            foreach (var (_, ch) in reached) { await ch.DisposeAsync(); }
        }
    }

    // One host.probes.hold: null when nothing of the host's is finishing (or it is an older host,
    // whose "unknown op" means it runs no such probe), else what is. A host that cannot say throws.
    async Task<string?> HoldAsync(LocalChannel ch, string who, CancellationToken ct)
    {
        ProbeHoldResult held;
        try { held = await ch.CallAsync<ProbeHoldResult>(HostOps.ProbeHold, timeout: ProbeCallTimeout, ct: ct); }
        catch (HostErrorException e) when (e.Message.StartsWith($"unknown op {HostOps.ProbeHold}", StringComparison.Ordinal)) { return null; }
        catch (HostErrorException e) { throw new HostRefusedException(e.Message); }
        catch (Exception e) when (e is IOException or TimeoutException)
        {
            throw new HostBusyException($"{who} could not say whether a usage probe it started is still finishing, so nothing was stopped: {e.Message}", e);
        }
        return held.Busy ? held.Why ?? "a usage probe it started is still finishing" : null;
    }

    // Before the host is stopped, by a person, an update or anything else here: it starts no probe
    // whose process goes with it, and one running is let finish its answers and the grace after
    // them. Velopack ends whatever still runs from the package once the 10 s after Stop are up, so
    // waiting is done here, while the host runs, never after. Only an older host's "unknown op"
    // lets the stop go on unconfirmed (it runs no such probe); a host that cannot say, or that is
    // still busy at ProbeWait, is not stopped at all, and never reaches the kill below.
    async Task ProbesDoneAsync(LocalChannel ch, TimeSpan wait, string who, CancellationToken ct)
    {
        var deadline = Time.GetUtcNow() + wait;
        while (await HoldAsync(ch, who, ct) is { } why)
        {
            if (Time.GetUtcNow() >= deadline) { throw new HostBusyException($"nothing was stopped: {who}: {why}, after {FormatWait(wait)}; try again later"); }
            await Task.Delay(ProbePoll, ct);
        }
    }

    public async Task WaitForUsageProbesAsync()
    {
        await using var ch = await connect(quit.Token);
        await ProbesDoneAsync(ch, ProbeWait, "the host", quit.Token);
    }

    static string FormatWait(TimeSpan wait) => wait >= TimeSpan.FromMinutes(1) ? $"{wait.TotalMinutes:0} minutes" : $"{wait.TotalSeconds:0} s";

    async Task WaitAsync(bool running, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Time.GetUtcNow() + timeout;
        while (await IsRunningAsync(ct) != running)
        {
            if (Time.GetUtcNow() > deadline) { throw new TimeoutException(running ? "the host did not start; see its log" : "the host did not stop"); }
            await Task.Delay(Poll, ct);
        }
    }

    // The last lines of the host's log, for the Settings page: read from the file, so they are
    // there when the host is not.
    public string LogTail(int lines = 200)
    {
        try
        {
            if (!File.Exists(layout.LogFile)) { return "(no log yet)"; }
            using var stream = new FileStream(layout.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            stream.Seek(Math.Max(0, length - 64 * 1024), SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var all = reader.ReadToEnd().TrimEnd('\r', '\n').Split('\n');
            return string.Join('\n', all.TakeLast(lines)).TrimEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"(the log could not be read: {e.Message})"; }
    }

    static string CurrentUserId() =>
        OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent().Name : Environment.UserName;

    static string CurrentUserSid() =>
        OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName : Environment.UserName;
}

// Task Scheduler through its COM API (Schedule.Service), as agent-ha-bridge's probe reads it:
// a user may register a task for themselves without elevation.
[SupportedOSPlatform("windows")]
public sealed class WindowsLogonTasks : ILogonTasks
{
    const int CreateOrUpdate = 6;
    const int LogonInteractiveToken = 3;
    const int TaskStateUnknown = 0;
    const int TaskStateRunning = 4;
    const int FileNotFoundHResult = unchecked((int)0x80070002);
    readonly object? providedFolder;

    public WindowsLogonTasks() { }
    internal WindowsLogonTasks(object folder) => providedFolder = folder;

    public bool Exists(string name) => Use(folder =>
    {
        try { Release(Call(folder, "GetTask", name)); return true; }
        catch (Exception e) when (e is COMException or FileNotFoundException) { return false; }
    });

    public void Register(string name, string xml) => Use(folder =>
    {
        Release(Call(folder, "RegisterTask", name, xml, CreateOrUpdate, null, null, LogonInteractiveToken, null));
        return true;
    });

    public void Delete(string name) => Use(folder => { Call(folder, "DeleteTask", name, 0); return true; });

    public void Run(string name) => Use(folder =>
    {
        var task = Call(folder, "GetTask", name)!;
        try { Release(Call(task, "Run", (object?)null)); }
        finally { Release(task); }
        return true;
    });

    // IRegisteredTask.Stop: ends every running instance of it. A task that is gone has none.
    public void Stop(string name) => Use(folder =>
    {
        object? task;
        try { task = Call(folder, "GetTask", name); }
        catch (Exception e) when (e is COMException or FileNotFoundException) { return false; }
        try { Call(task!, "Stop", 0); }
        finally { Release(task); }
        return true;
    });

    // IRegisteredTask.Enabled: a person can disable the task in Task Scheduler. A task that is gone is not enabled.
    public bool IsEnabled(string name) => Use(folder =>
    {
        object? task;
        try { task = Call(folder, "GetTask", name); }
        catch (Exception e) when (e is COMException or FileNotFoundException) { return false; }
        try { return Convert.ToBoolean(Invoke(task!, "Enabled", System.Reflection.BindingFlags.GetProperty, []), System.Globalization.CultureInfo.InvariantCulture); }
        finally { Release(task); }
    });

    // IRegisteredTask.Xml: what the task runs, as Task Scheduler holds it now.
    public string? Xml(string name) => Use(folder =>
    {
        object? task;
        try { task = Call(folder, "GetTask", name); }
        catch (Exception e) when (e is COMException or FileNotFoundException) { return null; }
        try { return Invoke(task!, "Xml", System.Reflection.BindingFlags.GetProperty, []) as string; }
        finally { Release(task); }
    });

    // IRegisteredTask.State: TASK_STATE_RUNNING while any instance of it runs.
    public bool IsRunning(string name) => Use(folder => ReadRunning(folder, name, diagnostic: false));

    public bool ObserveRunning(string name) => Use(folder => ReadRunning(folder, name, diagnostic: true));

    static bool ReadRunning(object folder, string name, bool diagnostic)
    {
        object? task;
        try { task = Call(folder, "GetTask", name); }
        catch (Exception e) when (e is FileNotFoundException
            || e is COMException && (!diagnostic || e.HResult == FileNotFoundHResult)) { return false; }
        try
        {
            var state = Convert.ToInt32(Invoke(task!, "State", System.Reflection.BindingFlags.GetProperty, []), System.Globalization.CultureInfo.InvariantCulture);
            if (diagnostic && state == TaskStateUnknown) { throw new InvalidOperationException("Task Scheduler could not determine the task's state"); }
            return state == TaskStateRunning;
        }
        finally { Release(task); }
    }

    T Use<T>(Func<object, T> act)
    {
        if (providedFolder is { } supplied) { return act(supplied); }
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler is not available");
        var service = Activator.CreateInstance(type)!;
        object? folder = null;
        try
        {
            Call(service, "Connect");
            folder = Call(service, "GetFolder", @"\")!;
            return act(folder);
        }
        finally
        {
            Release(folder);
            Release(service);
        }
    }

    // Late binding wraps every COM failure in TargetInvocationException, which slipped past
    // callers' filters for COMException/UnauthorizedAccessException: a policy-denied
    // registration on first run ended the app. Callers see the real exception instead.
    internal static object? Call(object target, string name, params object?[] args) =>
        Invoke(target, name, System.Reflection.BindingFlags.InvokeMethod, args);

    static object? Invoke(object target, string name, System.Reflection.BindingFlags flags, object?[] args)
    {
        try { return target.GetType().InvokeMember(name, flags, null, target, args); }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
            throw;
        }
    }

    static void Release(object? o)
    {
        if (o is not null && Marshal.IsComObject(o)) { Marshal.ReleaseComObject(o); }
    }
}

// The host answered a stop or restart with no, and is still running. InTurn: the sessions it named as in a turn
// (#9044), or null when it named none (unknown, never "none busy").
public sealed class HostRefusedException(string reason, IReadOnlyList<string>? inTurn = null) : InvalidOperationException(reason)
{
    public IReadOnlyList<string>? InTurn { get; } = inTurn;
}

// The host was not stopped: a usage probe tied to it is still finishing, or it could not say (#238).
public sealed class HostBusyException(string reason, Exception? inner = null) : InvalidOperationException(reason, inner)
{
    // The update's read-only status reconciliation, before anything was held, stopped or sent,
    // ran out of reads or time (ReadStatusForUpdateAsync): transient status loss, unlike a probe,
    // ownership, Stop or foreign-host refusal.
    public bool StatusUnreadable { get; init; }
}

// Another update (Settings', or the automatic one) is stopping the host or being applied.
public sealed class UpdateUnderWayException() : InvalidOperationException("an update is already being installed");
