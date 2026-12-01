using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Launch;

public sealed partial class LaunchService
{
    public bool RegistryLaunchReady => Available && BusyReason(status: true) is null;

    // No transcript, resumable or Agency profile scans on the registry publication path.
    public FleetLaunchOffer RegistryLaunchOffers()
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
