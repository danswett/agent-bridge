using AgentBridge.Host.Core;
using AgentBridge.Host.Supervision;

namespace AgentBridge.Host.Reaping;

public static class SessionReaperHost
{
    public static SessionReaperService Create(string folder, string machine, ISessionSource source, Action<string> log,
        CancellationToken stopping = default, AgentCredentials? credentials = null, string? profile = null)
    {
        var health = new SessionHealthNativeEvidence(profile ?? folder, credentials);
        // Native evidence provides guarded quiescence only; durable stop observations are deny-only and cannot prove coverage.
        // Roles, custody/completion, git/PR state and verdicts remain unproved.
        SessionReaperService service = new(folder, machine, (config, ct) => SessionReaperNativeEvidence.ReadAsync(machine, source, TimeProvider.System, ct,
            config.StalePolicy ? health : null), () =>
        {
            var (settings, problem) = HostSettings.Load(folder);
            if (problem is not null) { throw new InvalidDataException("host config unavailable"); }
            return settings.Reaper;
        }, log, stopping: stopping);
        EventHandler<SessionChange> changed = (_, _) => service.Nudge();
        source.Changed += changed;
        service.Subscription = new Unsubscribe(() => source.Changed -= changed);
        return service;
    }

    sealed class Unsubscribe(Action detach) : IDisposable
    {
        public void Dispose() => detach();
    }
}
