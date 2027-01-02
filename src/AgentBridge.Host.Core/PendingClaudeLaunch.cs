namespace AgentBridge.Host.Core;

// Host memory only, as PendingCopilotLaunch: startup accounting is not a registration or permission to reclaim (#9142).
public sealed record PendingClaudeLaunch(string SessionId, int ProcessId, DateTimeOffset StartedAt, DateTimeOffset Until);
