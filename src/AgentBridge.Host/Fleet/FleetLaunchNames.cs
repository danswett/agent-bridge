using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed class FleetLaunchNames
{
    readonly object gate = new();
    readonly Dictionary<Guid, Claim> pending = [];
    readonly ISessionSource source;
    readonly FleetNames names;
    readonly IFleetRoster roster;
    readonly string config;
    readonly Action<string> log;
    readonly ISessionLauncher launcher;
    int warned;
    sealed record Claim(string Name, string Peer, HashSet<string> Before)
    {
        public bool Saved;
        public bool Failed;
    }

    public FleetLaunchNames(ISessionLauncher launcher, ISessionSource source, FleetNames names, IFleetRoster roster, string folder, Action<string> log)
    {
        this.source = source;
        this.names = names;
        this.roster = roster;
        this.log = log;
        this.launcher = launcher;
        config = Path.Combine(folder, HostSettings.FileName);
        launcher.RequestObserved += Bind;
        launcher.RequestRegistered += Bind;
        launcher.RequestFailed += key => { lock (gate) { pending.Remove(key); } };
    }

    public async Task<LaunchResult> RunAsync(LaunchRequest request, string peer, Func<Task<LaunchResult>> start)
    {
        if (request.FleetName is not { } name) { return await start(); }
        if (request.Resume is not null || request.Transfer is not null) { return new(LaunchOutcome.Refused, "fleetName is only for a new session"); }
        if (!FleetNames.IsValidName(name) || name != name.Trim()) { return new(LaunchOutcome.Refused, "fleetName must be 1 to 64 of A-Za-z0-9 space _.+()- without surrounding whitespace"); }
        if (!Enabled()) { return new(LaunchOutcome.Refused, "fleetNames.launchRule is off or unreadable; named launches are disabled"); }
        var key = Guid.Parse(request.Request);
        var claim = new Claim(name, peer, source.Snapshot().Select(s => s.Id).ToHashSet(StringComparer.Ordinal));
        lock (gate)
        {
            // A live session published under a title a person gave it holds that name too.
            if (pending.Values.Any(c => c.Name == name) || names.Find(source, name).Count > 0
                || source.Snapshot().Any(s => FleetNames.Published(names.Get(s.Id), s.NamedTitle) == name))
            {
                return new(LaunchOutcome.Refused, "fleetName is already held by a live or starting session");
            }
            pending.Add(key, claim);
        }
        var retain = false;
        try
        {
            IReadOnlyList<FleetMachine> machines = [];
            try
            {
                // Require a fully published local view; this does not reserve the name across the account.
                using (RegistryReads.Scope(true)) { machines = await roster.ReadAsync(CancellationToken.None); }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException or OperationCanceledException or JsonException or System.Net.WebSockets.WebSocketException)
            {
                log("fleet name launch: account registry unreadable; checking local live names only");
            }
            if (machines.Any(m => m.Online && FleetSessionIndex.FindName(m.Sessions, name).Any(s => s.Name == name)))
            {
                return new(LaunchOutcome.Refused, "fleetName is already held by a live account session");
            }
            var result = await start();
            if (result is { Outcome: LaunchOutcome.Started, Session: { } id }) { Bind(key, id); }
            lock (gate)
            {
                retain = !claim.Saved && (result.Outcome == LaunchOutcome.Unconfirmed || claim.Failed);
                return claim.Failed ? result with { Outcome = LaunchOutcome.Unconfirmed, Reason = "session started, but its fleet name was not saved" } : result;
            }
        }
        finally { if (!retain) { lock (gate) { pending.Remove(key); } } }
    }

    void Bind(Guid key, string id)
    {
        lock (gate)
        {
            if (!pending.TryGetValue(key, out var claim) || claim.Saved || claim.Failed) { return; }
            try
            {
                if (claim.Before.Contains(id) || !launcher.RegisteredLaunch(key, id, source.ProcessOf(id)))
                { throw new ArgumentException("not this launch's registered process"); }
                var captured = names.TryNameNew(source, id, claim.Name);
                claim.Saved = true;
                pending.Remove(key);
                log(captured ? $"fleet name launch: name={claim.Name}; session={id}; caller={claim.Peer}"
                    : $"fleet name launch: person name retained; session={id}; caller={claim.Peer}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                claim.Failed = true;
                log($"fleet name launch: name={claim.Name}; session={id}; caller={claim.Peer}; not saved");
            }
        }
    }

    public bool Enabled()
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(config), HostSettings.Options);
            return HostSettings.ReadFleetLaunchRule(json.RootElement) == "on";
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // Invalid or unreadable policy must never silently re-enable named launches.
        }
        if (Interlocked.Exchange(ref warned, 1) == 0) { log("fleet name launch: invalid or unreadable fleetNames.launchRule; named launches disabled"); }
        return false;
    }

}
