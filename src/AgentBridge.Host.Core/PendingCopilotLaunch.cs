namespace AgentBridge.Host.Core;

// Host memory only: startup accounting is not a registration or permission to reclaim.
public sealed record PendingCopilotLaunch(string SessionId, int ProcessId, DateTimeOffset StartedAt, DateTimeOffset Until);
