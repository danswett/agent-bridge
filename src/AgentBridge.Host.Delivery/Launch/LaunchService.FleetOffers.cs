using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Launch;

public sealed partial class LaunchService
{
    public bool RegistryLaunchReady => Available && BusyReason(status: true) is null;

    static readonly TimeSpan RegistryOffersKeep = TimeSpan.FromSeconds(20);
    static readonly FleetLaunchOffer UnknownRegistryOffers = new(1, false, [], []);
    readonly Lock registryOffersGate = new();
    Task<(FleetLaunchOffer Offer, long At)>? registryOffers;

    // Filesystem discovery and the availability probe must never hold session publication.
    public FleetLaunchOffer RegistryLaunchOffers()
    {
        lock (registryOffersGate)
        {
            if (registryOffers is { IsCompletedSuccessfully: true } ready
                && options.Time.GetElapsedTime(ready.Result.At) < RegistryOffersKeep) { return ready.Result.Offer; }
            if (registryOffers is null || registryOffers.IsCompleted)
            {
                var at = options.Time.GetTimestamp();
                registryOffers = Task.Run(DiscoverRegistryLaunchOffers).ContinueWith(scan =>
                {
                    if (scan.IsCompletedSuccessfully) { return (scan.Result, at); }
                    var failedAt = options.Time.GetTimestamp();
                    log($"fleet launch offers: discovery failed: {scan.Exception?.GetBaseException().GetType().Name ?? "canceled"}");
                    return (UnknownRegistryOffers, failedAt);
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                _ = registryOffers.ContinueWith(_ => RegistryMetadataCommitted?.Invoke(), TaskScheduler.Default);
            }
            return UnknownRegistryOffers;
        }
    }

    FleetLaunchOffer DiscoverRegistryLaunchOffers()
    {
        var live = source.Snapshot();
        var agents = Launchers.All.Where(l => !l.TakesProfile && locator.Find(l, Config.Agent(l.Id)) is not null).Select(l =>
        {
            var (models, efforts, contexts, _) = Tuning(l, live);
            return new FleetLaunchAgent(l.Id, models, efforts, contexts);
        }).ToArray();
        var workspaces = Config.Workspaces.Where(w => w.Isolate && FleetLaunchOffers.IsLabel(w.Label)
            && Folders.Physical(w.Path) is { } path && !options.IsSystemDirectory(path))
            .Select(w => new FleetLaunchWorkspace(w.Label)).ToArray();
        return new(1, Available, agents, workspaces);
    }
}
