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
            config.StalePolicy ? health : null, config), () => Settings(folder), log, stopping: stopping);
        EventHandler<SessionChange> changed = (_, _) => service.Nudge();
        source.Changed += changed;
        service.Subscription = new Unsubscribe(() => source.Changed -= changed);
        return service;
    }

    // Stale notices only, and only with both stalePolicy and supervisorActions on; without a host notice lane, none.
    internal static SupervisorActionAdapter? Actions(string folder, AgentAuditLog audit, Action<string> log, SystemNotices? notices)
        => notices is null ? null : Actions(() => Settings(folder), entry => audit.Append(entry), log,
            new SupervisorNoticeBoundary((session, key, text, observed) => notices.Notify(session, key, text, observed)));

    // Both switches are rechecked at dispatch: either one turned off while evidence was read refuses the notice.
    internal static SupervisorActionAdapter Actions(Func<SessionReaperSettings> settings, Func<AgentAuditEntry, bool> append,
        Action<string> log, ISupervisorActionBoundary boundary)
        => new(() =>
        {
            var config = settings();
            return config.StalePolicy ? config : config with { SupervisorActions = false };
        }, append, log, boundary);

    static SessionReaperSettings Settings(string folder)
    {
        var (settings, problem) = HostSettings.Load(folder);
        if (problem is not null) { throw new InvalidDataException("host config unavailable"); }
        return settings.Reaper;
    }

    sealed class Unsubscribe(Action detach) : IDisposable
    {
        public void Dispose() => detach();
    }
}
