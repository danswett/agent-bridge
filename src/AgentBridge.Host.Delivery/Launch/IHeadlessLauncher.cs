using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Launch;

// L3 of headless launch (inbox-contract §6, r-t): the host's headless path. A request with headless set never reaches the console launcher:
// LaunchService hands it here once it has passed the protocol checks, or refuses it when no path is composed.
public interface IHeadlessLauncher
{
    Task<LaunchResult> LaunchAsync(LaunchRequest request, Guid key, string peer, CancellationToken ct);
}
