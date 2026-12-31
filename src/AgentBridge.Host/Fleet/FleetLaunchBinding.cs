using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Launch;

namespace AgentBridge.Host.Fleet;

// #9062 B2c: a fleet launch's assignment binds, once, to the activation of the process that launch started. The process
// must have started inside the launch's own window (from queued, on the same host clock, to launched plus the activation
// skew), so a pre-queue process inherits nothing, and the launch is owned by the first such process by pid and exact
// start (own: the launch store's set-once, persisted owner), so a later process of the same session, a resume even inside
// the window, inherits nothing either. Null when nothing applies.
public static class FleetLaunchBinding
{
    static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);

    public static AssignmentWrite? Bind(FleetAssignments store, IEnumerable<LaunchRequestRecord> launches,
        Func<string, int, DateTimeOffset, bool> own, string session, SessionProcess process, string activation)
    {
        if (process is not { Id: > 0, StartedAt: { } started }) { return null; }
        var launch = launches.Where(r => r is { State: LaunchRequestState.Launched, Assignment: not null } && r.Session == session
                && started >= r.QueuedAt && started <= r.ChangedAt + Skew)
            .OrderByDescending(r => r.ChangedAt).FirstOrDefault();
        if (launch?.Assignment is not { Project: { } project, Repository: { } repository } a || !own(launch.Id, process.Id, started)) { return null; }
        try { return store.Bind(activation, new FleetAssignment(project, repository, [.. a.WorkItems ?? []], [.. a.Prs ?? []])); }
        catch (ArgumentException) { return null; }
    }

    // #9663 review: settled once bound, or once no launch with an assignment is still queued or launching from before this process
    // started (a launching record has no session yet, so it may still become this process's launch). Unsettled, the publisher
    // asks again for the same activation; the bind itself still needs a launched record and its own process.
    public static bool Settle(FleetAssignments store, IEnumerable<LaunchRequestRecord> launches,
        Func<string, int, DateTimeOffset, bool> own, string session, SessionProcess process, string activation)
    {
        var all = launches.ToList();
        return Bind(store, all, own, session, process, activation) is not null || process.StartedAt is not { } started
            || !all.Any(r => r is { State: LaunchRequestState.Queued or LaunchRequestState.Launching, Assignment: not null } && started >= r.QueuedAt);
    }
}
