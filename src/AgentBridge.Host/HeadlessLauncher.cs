using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// L3 of headless launch (inbox-contract §6, docs/design/session-adoption.md section 4): the host's headless path. Admitted only while the
// person's agents.headless.copilot is on, and the refusal names it. The keeper launch (HeadlessLaunch, the keeper spawn, keeper.session and
// the first prompt through the inbox) is composed here next; until then an admitted request is refused "not available yet". DARK.
public sealed class HeadlessLauncher(Func<bool> enabled) : IHeadlessLauncher
{
    public Task<LaunchResult> LaunchAsync(LaunchRequest request, Guid key, string peer, CancellationToken ct) =>
        Task.FromResult(new LaunchResult(LaunchOutcome.Refused,
            enabled() ? "headless launch is not available on this host yet" : "agents.headless.copilot is off on this host"));
}
