using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Launch;

// L3 of headless launch (inbox-contract §6, r-t): the host's headless path. A request with headless set never reaches the console launcher:
// LaunchService settles it as it would a console launch (workspace, model, permissions, the launch's Copilot account) and hands the result
// here, or refuses it when no path is composed.
public interface IHeadlessLauncher
{
    Task<LaunchResult> LaunchAsync(HeadlessStart start, CancellationToken ct);

    // Whether the inbox side that holds and delivers a launch's first prompt is bound. Until it is, a headless launch is refused, never
    // answered Started with its prompt dropped, and is not advertised.
    bool Composed { get; }
}

// What a keeper is started with: the settled launch. Environment is the session's (the account's token included, never logged); Copilot is
// the CLI the keeper runs over ACP.
public sealed record HeadlessStart(LaunchRequest Request, Guid Key, string Peer, string Directory, string Copilot, string? Model,
    bool AllowAll, IReadOnlyDictionary<string, string?> Environment);
