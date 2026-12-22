using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Reaping;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Roster cut 16b (#5743; Eng ruling Dec 14): a session's lifecycle from its latest launched request record and the reaper's protected
// session ids. Null without a launch record: no lifecycle is published for a session the host did not launch with one. The record's
// display role only labels the class; nothing here or downstream may stop or keep a session by it.
internal static class FleetLifecycles
{
    // One publication's lifecycles: the reaper's settings are read once for it, as the reaper reads its own each cycle.
    internal static Func<string, RosterLifecycle.Lifecycle?> For(LaunchRequestStore? requests, SessionReaperSettings? reaper) =>
        session => Of(requests, reaper, session);

    // The reaper's settings from the host config as it is now, or null when the config has a problem (protected is then unknown,
    // never false), as SessionReaperHost refuses to plan from it.
    internal static SessionReaperSettings? Reaper(string folder) => HostSettings.Load(folder) is ({ } settings, null) ? settings.Reaper : null;

    // reaper: the reaper's settings as read from the host config, or null when they could not be read (protected is then unknown).
    internal static RosterLifecycle.Lifecycle? Of(LaunchRequestStore? requests, SessionReaperSettings? reaper, string session)
    {
        if (FleetStopCommands.Latest(requests, session) is not { } record || !RosterLifecycle.PolicyRef(record.Id)) { return null; }
        // As the stop path reads it (FleetStopCommands.ReviewerRequest): a reviewer that left endWhenIdle unsaid ends when idle.
        var endWhenIdle = record.EndWhenIdle ?? record.DisplayRole == "reviewer";
        var isProtected = reaper is null ? null : SessionReaperPolicy.Protected(reaper.ProtectedIds, reaper.ProtectedNames, session);
        return new(RosterLifecycle.ClassOf(record.DisplayRole, endWhenIdle), record.Id, endWhenIdle, endWhenIdle ? false : null, isProtected);
    }
}
