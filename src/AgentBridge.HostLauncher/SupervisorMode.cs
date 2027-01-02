using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.HostLauncher;

// agent-bridge-hostw supervise (#8401, epic #8397): the one process per user and root that will own updates and the
// hosts (docs/protocol/v1-supervisor.md). Here it answers status and watch, and checks who asks for control. It starts,
// stops and rewrites nothing, and until the root's update-owner.json names the supervisor it does not even listen: it
// says why and leaves, so a machine on today's path is exactly as it was.
internal static class SupervisorMode
{
    static readonly TimeSpan Every = TimeSpan.FromSeconds(2);
    // #8805: an event a watcher has not taken in this long drops that watcher, so one stalled app holds up neither the
    // others nor the supervisor's own stop.
    internal static readonly TimeSpan SendWithin = TimeSpan.FromSeconds(2);

    internal static bool Requested(string[] args) => args is ["supervise", ..];

    // A hostw serve of a supervisor-owned root brings its supervisor up too when it is down (SupervisorStart.Ensure puts its
    // task right and runs it), so no host of that root runs without one. Never a reason not to start the host: a failure is
    // logged. ensure: SupervisorStart's, unless a test names its own.
    internal static void EnsureSupervisor(string payload, string[] args, Action<string> log, Func<string, string>? ensure = null)
    {
        if (args is not ["serve", ..] || UpdateOwner.RootOf(payload) is not { } root || !UpdateOwner.Supervisor(root)) { return; }
        try { log((ensure ?? (r => OperatingSystem.IsWindows() ? SupervisorStart.Ensure(r) : "supervisor: not on Windows"))(root)); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) { log($"supervisor: not started: {e.Message}"); }
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        var folder = AppContext.BaseDirectory;
        var root = UpdateOwner.RootOf(folder) ?? Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        return await RunAsync(root, ProfileFolders.DefaultRoot, LauncherLog.For(Path.Combine(ProfileFolders.DefaultRoot, "default")), stop.Token);
    }

    // running: this installation's serving hosts (SupervisorHosts.Running, unless a test names its own); refusal: who may
    // ask (Callers, likewise).
    internal static async Task<int> RunAsync(string root, string profiles, Action<string> log, CancellationToken stop,
        Func<IReadOnlyList<HostSeen>?>? running = null, Func<string, PipePeer, string?>? refusal = null)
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
        var hosts = running ?? SupervisorHosts.ForThisMachine(root, log).Running;
        var state = new Watchers(() => Snapshot(root, profiles, hosts), refusal ?? Callers(root));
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

    // Who may ask (#8765, #8775 reviews): the supervisor has no sessions of its own, so it knows agents as the app's
    // LifecycleGuard does, from every agent CLI running now, besides AgentAncestry's names. A scan that could not list
    // them in full (null) refuses every control op, failing closed; reads still answer.
    internal static Func<string, PipePeer, string?> Callers(string root, Func<IReadOnlyList<KnownProcess>?>? agents = null) =>
        (op, peer) =>
        {
            if (!SupervisorContract.ControlOps.Contains(op)) { return SupervisorCallers.Refusal(op, peer, root, [], () => []); }
            var known = (agents ?? (() => LifecycleGuard.Scan(new SystemProcessInspector())))();
            return known is null
                ? $"{op} is refused: the running agents could not be listed in full"
                : SupervisorCallers.Refusal(op, peer, root, InstallStateFile.NamedFolders(root), () => known);
        };

    // The record's versions, and each profile's host: stopped by the person (the Stop marker), else this installation's
    // serving host of that profile, by pid and exact start. Hosts that could not be read whole (null) are Unknown, never
    // NotRunning: not knowing is not "no host".
    internal static SupervisorStatus Snapshot(string root, string profiles, Func<IReadOnlyList<HostSeen>?> running)
    {
        var record = InstallStateFile.Read(root).State;
        string[] names;
        try
        {
            names = Directory.Exists(profiles)
                ? [.. Directory.GetDirectories(profiles).Select(Path.GetFileName).OfType<string>().Where(ProfileFolders.IsValidProfile).Order(StringComparer.OrdinalIgnoreCase)]
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new() { Phase = SupervisorPhase.Unknown, Reason = $"the profiles in {profiles} could not be listed" }; }
        var seen = running();
        var hosts = new List<SupervisorHost>();
        foreach (var name in names)
        {
            if (File.Exists(Path.Combine(profiles, name, HostLauncherContract.StopMarker))) { hosts.Add(new(name, SupervisorHostState.Stopped)); continue; }
            hosts.Add(seen is null ? new(name, SupervisorHostState.Unknown)
                : seen.FirstOrDefault(h => Reconcile.SameProfile(h.Profile, name)) is { } host
                    ? new(name, SupervisorHostState.Running) { Pid = host.Pid, StartedAt = new DateTimeOffset(host.Started, TimeSpan.Zero), Version = host.Version }
                    : new(name, SupervisorHostState.NotRunning));
        }
        return new()
        {
            Current = record?.Current.Version, Previous = record?.Previous?.Version, Pending = record?.Pending?.Version,
            Phase = SupervisorPhase.Unknown, Hosts = hosts,
        };
    }

    internal sealed class Watchers(Func<SupervisorStatus> snapshot, Func<string, PipePeer, string?> refusal)
    {
        readonly Lock gate = new();
        readonly List<IProtocolChannel> watching = [];
        string? last;

        internal async Task<object?> HandleAsync(IProtocolChannel channel, string op, JsonElement data)
        {
            var peer = (channel as LocalChannel)?.Peer ?? throw new InvalidOperationException("the supervisor answers only its pipe");
            if (refusal(op, peer) is { } refused) { throw new InvalidOperationException(refused); }
            if (SupervisorContract.ControlOps.Contains(op)) { throw new InvalidOperationException($"{op} is not handled by this supervisor yet"); }
            var now = await Task.Run(snapshot);
            if (op == SupervisorContract.Watch) { Watch(channel, now); }
            return now;
        }

        internal void Watch(IProtocolChannel channel, SupervisorStatus sent)
        {
            lock (gate)
            {
                watching.Add(channel);
                last ??= Key(sent);
            }
            _ = channel.Closed.ContinueWith(_ => { lock (gate) { watching.Remove(channel); } }, TaskScheduler.Default);
        }

        // A whole snapshot to each watcher whenever it differs from the one last sent, to all at once, each within
        // SendWithin; one that fails or does not take it in time is no longer a watcher.
        internal async Task TickAsync()
        {
            IProtocolChannel[] to;
            var now = snapshot();
            lock (gate)
            {
                if (watching.Count == 0 || Key(now) == last) { return; }
                last = Key(now);
                to = [.. watching];
            }
            await Task.WhenAll(to.Select(async channel =>
            {
                using var within = new CancellationTokenSource(SendWithin);
                try { await channel.SendEventAsync(SupervisorContract.Changed, now, within.Token).WaitAsync(SendWithin); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException or TimeoutException)
                {
                    lock (gate) { watching.Remove(channel); }
                    // Closed, not only forgotten, so its app sees the end and watches again; never awaited, so it cannot stall.
                    if (channel is IAsyncDisposable closing) { _ = Task.Run(async () => await closing.DisposeAsync()); }
                }
            }));
        }

        static string Key(SupervisorStatus status) => JsonSerializer.Serialize(status, ProtocolJson.Options);
    }
}
