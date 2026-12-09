using AgentBridge.Host.Core;

namespace AgentBridge.Host;

public sealed partial class AgentCredentials
{
    // Metadata only: this observation neither authenticates a caller nor renews a credential.
    internal Guid? ObserveLaunch(string session, SessionProcess process, DateTimeOffset observedAt)
    {
        lock (gate)
        {
            if (problem is not null) return null;
            var matches = records.Select(record => record.Credential)
                .Where(credential => credential.Kind == "session" && credential.Session == session).ToArray();
            if (matches is not [var credential] || process.Id <= 0 || process.StartedAt is not { } started
                || started.Offset != TimeSpan.Zero || started == default || started > observedAt
                || credential.RootPid != process.Id || credential.RootStartUtc.Offset != TimeSpan.Zero
                || credential.RootStartUtc != started || credential.IssuedAt > observedAt
                || credential.ExpiresAt <= time.GetUtcNow()
                || !(Guid.TryParseExact(credential.LaunchId, "D", out var launch)
                    || Guid.TryParseExact(credential.LaunchId, "N", out launch)) || launch == Guid.Empty
                || !rootAlive(process.Id, started))
                return null;
            return launch;
        }
    }
}
