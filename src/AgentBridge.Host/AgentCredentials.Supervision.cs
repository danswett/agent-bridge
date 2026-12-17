using AgentBridge.Host.Core;

namespace AgentBridge.Host;

public sealed partial class AgentCredentials
{
    internal IReadOnlySet<AgentCredential> ObserveLiveLaunches()
    {
        AgentCredential[] candidates;
        lock (gate) { candidates = problem is null ? records.Select(record => record.Credential).ToArray() : []; }
        var now = time.GetUtcNow();
        // Process I/O stays outside the credential lock and the source's snapshot-consistency window.
        return candidates.Where(credential => credential.Kind == "session" && credential.RootPid > 0
            && credential.RootStartUtc.Offset == TimeSpan.Zero && credential.RootStartUtc > DateTimeOffset.MinValue
            && credential.RootStartUtc <= now && credential.ExpiresAt > now
            && rootAlive(credential.RootPid, credential.RootStartUtc)).ToHashSet();
    }

    // Metadata only: this observation neither authenticates a caller nor renews a credential.
    internal Guid? ObserveLaunch(string session, SessionProcess process, DateTimeOffset observedAt,
        IReadOnlySet<AgentCredential> live)
    {
        lock (gate)
        {
            if (problem is not null) return null;
            var matches = records.Select(record => record.Credential)
                .Where(credential => credential.Kind == "session" && credential.Session == session).ToArray();
            if (matches is not [var credential] || !live.Contains(credential)
                || process.Id <= 0 || process.StartedAt is not { } started
                || started.Offset != TimeSpan.Zero || started == default || started > observedAt
                || credential.RootPid != process.Id || credential.RootStartUtc.Offset != TimeSpan.Zero
                || credential.RootStartUtc != started || credential.IssuedAt > observedAt
                || credential.ExpiresAt <= time.GetUtcNow()
                || !(Guid.TryParseExact(credential.LaunchId, "D", out var launch)
                    || Guid.TryParseExact(credential.LaunchId, "N", out launch)) || launch == Guid.Empty)
                return null;
            return launch;
        }
    }
}
