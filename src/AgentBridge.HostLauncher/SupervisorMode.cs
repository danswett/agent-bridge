using System.Diagnostics;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.HostLauncher;

// agent-bridge-hostw supervise (#8401 S2): the one process per user and root that will own updates and the hosts
// (docs/protocol/v1-supervisor.md). It answers status and watch, checks who asks for control, and starts, stops and
// restarts a profile's host as the app does (S3). It rewrites nothing, and until the root's update-owner.json names
// the supervisor it does not even listen:
// it says why and leaves, so a machine on today's path is exactly as it was.
internal static class SupervisorMode
{
    static readonly TimeSpan Every = TimeSpan.FromSeconds(2);
    // Not a pipe op: the supervisor's own start of a host found down when it starts (at sign-in, by its logon task).
    internal const string AtStart = "start-at-sign-in";
    // Nor this (S3c): a profile's own logon task losing its sign-in trigger, since the supervisor starts its host now.
    internal const string CutOver = "cut-over";

    internal static bool Requested(string[] args) => args is ["supervise", ..];

    internal static async Task<int> RunAsync(string[] args)
    {
        var folder = AppContext.BaseDirectory;
        var root = SlotEntry.RootForPayload(folder) ?? Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        return await RunAsync(root, ProfileFolders.DefaultRoot, LauncherLog.For(Path.Combine(ProfileFolders.DefaultRoot, "default")), stop.Token);
    }

    // hosts: what a host op does (Hosts, unless a test names its own); refusal: who may ask (SupervisorCallers, likewise);
    // superviseTask: whether this supervisor's own sign-in task is registered and verified (SupervisorStart.Verified).
    internal static async Task<int> RunAsync(string root, string profiles, Action<string> log, CancellationToken stop,
        Func<string, string, CancellationToken, Task>? hosts = null, Func<string, PipePeer, string?>? refusal = null,
        Func<bool>? superviseTask = null)
    {
        if (!UpdateOwner.Supervisor(root))
        {
            log($"supervise: not started, since {Path.Combine(root, UpdateOwner.FileName)} does not name the supervisor; updates and hosts stay as they are");
            return 0;
        }
        if (PeerPolicy.SelfElevated())
        {
            log("supervise: not started as administrator; the supervisor runs as the person, as the app and the hosts do");
            return 3;
        }
        using var single = new Mutex(true, SupervisorContract.MutexName(root), out var first);
        if (!first)
        {
            log($"supervise: a supervisor is already running for {root}");
            return 0;
        }
        var state = new Watchers(profiles, hosts ?? ((op, profile, ct) => Hosts(root, profiles, log, op, profile, ct)),
            refusal ?? Callers(root), superviseTask ?? (() => OperatingSystem.IsWindows() && SupervisorStart.Verified(root)));
        LocalServer server;
        try { server = LocalServer.Start(SupervisorContract.Endpoint(root), state.HandleAsync, log); }
        catch (EndpointInUseException e)
        {
            log($"supervise: {e.Message}");
            return 0;
        }
        await using (server)
        {
            log($"supervise: serving {root}");
            try
            {
                await state.BringUpAsync(log, stop);
                using var tick = new PeriodicTimer(Every);
                while (await tick.WaitForNextTickAsync(stop)) { await state.TickAsync(); }
            }
            catch (OperationCanceledException) { }
        }
        log("supervise: stopped");
        return 0;
    }

    // Who may ask (#8775 review): the supervisor has no sessions of its own, so it knows agents the way the app's
    // LifecycleGuard does, from every agent CLI running now, besides AgentAncestry's names. A scan that could not list
    // them in full (null) refuses every control op, failing closed; reads still answer (#8783 review).
    internal static Func<string, PipePeer, string?> Callers(string root, Func<IReadOnlyList<KnownProcess>?>? agents = null) =>
        (op, peer) =>
        {
            if (!SupervisorContract.ControlOps.Contains(op)) { return SupervisorCallers.Refusal(op, peer, root, [], () => []); }
            var known = (agents ?? (() => LifecycleGuard.Scan(new SystemProcessInspector())))();
            return known is null
                ? $"{op} is refused: the running agents could not be listed in full"
                : SupervisorCallers.Refusal(op, peer, root, InstallStateFile.NamedFolders(root), () => known);
        };

    // #8401 S3c: whether the launcher ties its host to its kill-on-close job (HostJob). Not once the supervisor owns the
    // root, so neither a launcher ended nor a supervisor replacing itself ever ends a host; the host then looks for the
    // app's Stop itself and starts its own replacement on host.restart, as an untied host always has.
    internal static bool TiesHost(string payload) => !(SlotEntry.RootForPayload(payload) is { } root && UpdateOwner.Supervisor(root));

    // #8401 S3c: a host started any other way (the app, a person's own hostw serve, a slot switch) also brings up the
    // root's supervisor if it is down, so no host runs on a supervisor-owned root without one. ensure: SupervisorStart's,
    // which does nothing until the owner is the supervisor; never a reason not to start the host.
    internal static void EnsureSupervisor(string payload, string[] args, Action<string> log, Func<string, string>? ensure = null)
    {
        if (args is not ["serve", ..] || SlotEntry.RootForPayload(payload) is not { } root || !UpdateOwner.Supervisor(root)) { return; }
        try { log((ensure ?? (r => OperatingSystem.IsWindows() ? SupervisorStart.Ensure(r) : "supervisor: not on Windows"))(root)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            log($"supervisor: not started: {e.Message}");
        }
    }

    // Reads each profile's host as the app does: its Stop marker, then its launcher's record of itself
    // (HostLauncherContract), told apart from a reused pid by its start time.
    internal static SupervisorStatus Snapshot(string profiles)
    {
        var hosts = new List<SupervisorHost>();
        IEnumerable<string> names = Directory.Exists(profiles)
            ? Directory.GetDirectories(profiles).Select(Path.GetFileName).OfType<string>().Where(ProfileFolders.IsValidProfile).Order(StringComparer.OrdinalIgnoreCase)
            : [];
        foreach (var name in names)
        {
            var folder = Path.Combine(profiles, name);
            if (File.Exists(Path.Combine(folder, HostLauncherContract.StopMarker))) { hosts.Add(new(name, SupervisorHostState.Stopped)); continue; }
            hosts.Add(Launcher(folder) is var (pid, started)
                ? new(name, SupervisorHostState.Running) { Pid = pid, StartedAt = started }
                : new(name, SupervisorHostState.NotRunning));
        }
        return new() { Phase = SupervisorPhase.Unknown, Hosts = hosts };
    }

    static (int Pid, DateTimeOffset Started)? Launcher(string folder)
    {
        string text;
        try
        {
            using var file = new FileStream(Path.Combine(folder, HostLauncherContract.LauncherRecord), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            text = reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        if (!HostLauncherContract.TryParseLauncher(text, out var pid, out var ticks) || ticks <= 0 || ticks > DateTime.MaxValue.Ticks) { return null; }
        var recorded = new DateTime(ticks, DateTimeKind.Utc);
        try
        {
            using var process = Process.GetProcessById(pid);
            var started = process.StartTime.ToUniversalTime();
            return (started - recorded).Duration() < TimeSpan.FromSeconds(1) ? (pid, new DateTimeOffset(started)) : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    // A profile's host, managed by the same HostManager the app uses, from the installation's own payload. The serve
    // launcher it starts keeps its crash loop and its launcher.pid; only who presses Stop, Start and Restart moves.
    static async Task Hosts(string root, string profiles, Action<string> log, string op, string profile, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { throw new InvalidOperationException("only an installed Windows app has hosts to supervise"); }
        var folder = AppContext.BaseDirectory;
        if (SlotEntry.RootForPayload(folder) is null) { folder = Path.Combine(root, "current"); }
        var manager = new HostManager(new InstallLayout(folder, profiles, profile), new WindowsLogonTasks(), new SystemProcesses()) { Log = log };
        if (op == CutOver)
        {
            manager.CutOver();
            return;
        }
        log($"supervise: {op} {profile}");
        if (op == AtStart)
        {
            // Only a host the person set to start at sign-in, and never over their Stop (as the app's own start, #7795).
            if (manager.StartsAtSignIn) { await manager.StartUnlessStoppedAsync(ct); }
            return;
        }
        await (op switch
        {
            SupervisorContract.HostStart => manager.StartAsync(ct),
            SupervisorContract.HostStop => manager.StopAsync(ct),
            _ => manager.RestartAsync(ct),
        });
    }

    sealed class Watchers(string profiles, Func<string, string, CancellationToken, Task> hosts, Func<string, PipePeer, string?> refusal,
        Func<bool> superviseTask)
    {
        static readonly IReadOnlySet<string> HostOps = new HashSet<string>(StringComparer.Ordinal)
            { SupervisorContract.HostStart, SupervisorContract.HostStop, SupervisorContract.HostRestart };
        // One host op at a time: a Stop and a Start pressed together run in the order they came.
        readonly SemaphoreSlim pressing = new(1, 1);
        readonly Lock gate = new();
        readonly List<IProtocolChannel> watching = [];
        string? last;

        // Once, as it starts: each profile's host that is neither running nor stopped by the person, in turn with the
        // pipe's presses. A host that fails to start is said in the log and left to the next press.
        internal async Task BringUpAsync(Action<string> log, CancellationToken stop)
        {
            var all = Snapshot(profiles).Hosts;
            // First every profile's own task, running or stopped, so that no later sign-in starts a host twice; but only
            // once the supervisor's own sign-in task is there to start them instead, or no sign-in would start any.
            if (!superviseTask())
            {
                log("supervise: the profiles' sign-in tasks keep their triggers, since the supervisor's own sign-in task is not registered as expected");
            }
            else
            {
                foreach (var host in all)
                {
                    try { await hosts(CutOver, host.Profile, stop); }
                    catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException or StackOverflowException)) { log($"supervise: {host.Profile}'s sign-in task was not cut over: {e.Message}"); }
                }
            }
            foreach (var host in all.Where(h => h.State == SupervisorHostState.NotRunning))
            {
                await pressing.WaitAsync(stop);
                try { await hosts(AtStart, host.Profile, stop); }
                // Only the supervisor's own stop ends bring-up; a cancel from inside one host's start is that host's failure.
                catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)
                    && !(e is OperationCanceledException && stop.IsCancellationRequested)) { log($"supervise: {host.Profile}'s host was not started: {e.Message}"); }
                finally { pressing.Release(); }
            }
        }

        internal async Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data)
        {
            var peer = (channel as LocalChannel)?.Peer ?? throw new InvalidOperationException("the supervisor answers only its pipe");
            if (refusal(op, peer) is { } refused)
            {
                throw new InvalidOperationException(refused);
            }
            if (HostOps.Contains(op))
            {
                var profile = Profile(data) ?? throw new InvalidOperationException($"{op} needs the name of a profile on this machine");
                await pressing.WaitAsync();
                try { await hosts(op, profile, CancellationToken.None); }
                finally { pressing.Release(); }
                return Snapshot(profiles);
            }
            if (SupervisorContract.ControlOps.Contains(op)) { throw new InvalidOperationException($"{op} is not handled by this supervisor yet"); }
            var now = Snapshot(profiles);
            if (op == SupervisorContract.Watch)
            {
                lock (gate)
                {
                    watching.Add(channel);
                    last ??= Key(now);
                }
                _ = channel.Closed.ContinueWith(_ => { lock (gate) { watching.Remove(channel); } }, TaskScheduler.Default);
            }
            return await Task.FromResult<object?>(now);
        }

        // A whole snapshot to each watcher whenever it differs from the one last sent.
        internal async Task TickAsync()
        {
            IProtocolChannel[] to;
            var now = Snapshot(profiles);
            lock (gate)
            {
                if (watching.Count == 0 || Key(now) == last) { return; }
                last = Key(now);
                to = [.. watching];
            }
            foreach (var channel in to)
            {
                try { await channel.SendEventAsync(SupervisorContract.Changed, now); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            }
        }

        string? Profile(JsonElement data) =>
            data.ValueKind == JsonValueKind.Object && data.TryGetProperty("profile", out var p) && p.ValueKind == JsonValueKind.String
            && p.GetString() is { } name && ProfileFolders.IsValidProfile(name) && Directory.Exists(Path.Combine(profiles, name)) ? name : null;

        static string Key(SupervisorStatus status) => JsonSerializer.Serialize(status, ProtocolJson.Options);
    }
}
