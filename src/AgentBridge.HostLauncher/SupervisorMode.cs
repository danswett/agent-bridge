using System.Diagnostics;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.HostLauncher;

// agent-bridge-hostw supervise (#8401 S2): the one process per user and root that will own updates and the hosts
// (docs/protocol/v1-supervisor.md). Here it answers status and watch, and checks who asks for control. It starts,
// stops and rewrites nothing, and until the root's update-owner.json names the supervisor it does not even listen:
// it says why and leaves, so a machine on today's path is exactly as it was.
internal static class SupervisorMode
{
    static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    internal static bool Requested(string[] args) => args is ["supervise", ..];

    internal static async Task<int> RunAsync(string[] args)
    {
        var folder = AppContext.BaseDirectory;
        var root = SlotEntry.RootForPayload(folder) ?? Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        return await RunAsync(root, ProfileFolders.DefaultRoot, LauncherLog.For(Path.Combine(ProfileFolders.DefaultRoot, "default")), stop.Token);
    }

    internal static async Task<int> RunAsync(string root, string profiles, Action<string> log, CancellationToken stop)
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
        var state = new Watchers(root, profiles);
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
                using var tick = new PeriodicTimer(Every);
                while (await tick.WaitForNextTickAsync(stop)) { await state.TickAsync(); }
            }
            catch (OperationCanceledException) { }
        }
        log("supervise: stopped");
        return 0;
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

    sealed class Watchers(string root, string profiles)
    {
        readonly Lock gate = new();
        readonly List<IProtocolChannel> watching = [];
        string? last;

        internal async Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data)
        {
            var peer = (channel as LocalChannel)?.Peer ?? throw new InvalidOperationException("the supervisor answers only its pipe");
            if (SupervisorCallers.Refusal(op, peer, root, InstallStateFile.NamedFolders(root), () => []) is { } refusal)
            {
                throw new InvalidOperationException(refusal);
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

        static string Key(SupervisorStatus status) => JsonSerializer.Serialize(status, ProtocolJson.Options);
    }
}
