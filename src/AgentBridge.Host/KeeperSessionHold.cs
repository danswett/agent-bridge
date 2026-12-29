using AgentBridge.Host.Delivery.Launch;

namespace AgentBridge.Host;

// #8616: a keeper's hold on the session it runs (ResumableHold), taken before the runtime loads a resumed session or as a new one is named,
// and kept until the keeper ends, so no host's resumable retention archives the folder from under the runtime.
internal sealed class KeeperSessionHold(string copilotHome, TimeSpan? within = null) : IDisposable
{
    IDisposable? held;

    // Null once the session is held (or already was); otherwise why not (#8678 review: fail closed, the caller does not go on unheld).
    public async Task<string?> TakeAsync(string session, CancellationToken ct)
    {
        if (held is not null) { return null; }
        held = await ResumableHold.ShareAsync(copilotHome, session, ct, within);
        return held is null ? LaunchService.HoldRefused(session) : null;
    }

    public void Dispose() { held?.Dispose(); held = null; }
}
