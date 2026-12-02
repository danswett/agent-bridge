namespace AgentBridge.Host.Core.Watch;

// An authorized caller supplies an exact session and bounded notice. Implementations must use
// the existing audited delivery boundary; this contract grants no delivery authority.
public interface ISessionNotifier
{
    Task<string> NotifyAsync(string sessionId, string requestId, string text, CancellationToken ct = default);
}
