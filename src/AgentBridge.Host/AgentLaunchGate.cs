using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed record AgentLaunchPolicyVerdict(bool Allowed, string? Reason, AgentLaunchLimits? Limits,
    int RetryAfterSeconds = 0, bool Duplicate = false);

// Composed with the caller/content checks and the launch service by AgentPipeLaunch (#3237 S3).
public sealed class AgentLaunchGate(string folder, Func<DateTimeOffset>? clock = null, TimeProvider? auditTime = null)
{
    readonly AgentLimits limits = new(clock);
    readonly AgentAuditLog audit = new(folder);
    readonly LocalApi.RefusalAudits refusals = new(auditTime ?? TimeProvider.System);

    public AgentLaunchPolicyVerdict CheckLaunch(string origin, string request, string requestSha256)
    {
        var policy = CheckPolicy();
        if (!policy.Allowed || policy.Limits is null) { return policy; }
        var result = limits.ReserveLaunch(origin, request, requestSha256, policy.Limits);
        var reason = result.Reason == AgentLimitVerdict.LiveLimited
            ? $"live-limit: this machine has reached its limit of {policy.Limits.LiveAgentLaunched} live agent-started sessions; wait for one to end"
            : result.Reason;
        if (result.Reason is AgentLimitVerdict.RateLimited or AgentLimitVerdict.LiveLimited)
        {
            try
            {
                LocalApi.AuditRefusal(origin, [], LaunchProtocol.Launch, JsonSerializer.SerializeToElement(new { request }), audit,
                    result.Reason == AgentLimitVerdict.LiveLimited ? reason!
                    : $"rate-limited; retry after {result.RetryAfterSeconds}s; hourly caps: launches {policy.Limits.LaunchesPerOriginPerHour} per agent and {policy.Limits.LaunchesPerMachinePerHour} per machine; attempts {policy.Limits.LaunchAttemptsPerOriginPerHour} per agent", refusals);
            }
            catch (InvalidOperationException)
            { return policy with { Allowed = false, Reason = "auditUnwritable: the launch refusal could not be recorded" }; }
        }
        return policy with { Allowed = result.Allowed, Reason = reason,
            RetryAfterSeconds = result.RetryAfterSeconds, Duplicate = result.Duplicate };
    }

    public AgentLaunchPolicyVerdict CheckDispatch(string origin, string request, string requestSha256)
    {
        var (settings, problem) = HostSettings.Load(folder);
        if (problem is not null || settings.AgentsProblems.Count != 0) { return new(false, "policy", null); }
        if (settings.ReadOnly || !settings.Launch.Enabled || !settings.Agents.Enabled || !settings.Agents.LaunchEnabled)
        { return new(false, "kill-switch", null); }
        var current = settings.Agents.Limits.Launch;
        var result = limits.CheckDispatch(origin, request, requestSha256, current);
        return new(result.Allowed, result.Reason, current);
    }

    // Host lifecycle API for the ingress/idle-loop composition; never exposed as agent operations.
    public void LaunchStarted(string origin, string request, string session, bool fleet = false) => limits.LaunchStarted(origin, request, session, fleet);
    public bool LaunchFinished(string origin, string request) => limits.LaunchFinished(origin, request);
    public bool SessionEnded(string session) => limits.SessionEnded(session);
    public bool ObserveSession(string session, DateTimeOffset? idleSince, bool personTyped) =>
        limits.ObserveSession(session, idleSince, personTyped);

    public IReadOnlyList<string> IdleSessions()
    {
        var policy = CheckPolicy();
        if (!policy.Allowed || policy.Limits is null)
        { throw new InvalidOperationException($"Idle-end policy is unavailable: {policy.Reason}"); }
        return limits.IdleSessions(policy.Limits);
    }

    internal object ProjectOptions(LaunchOptions offered)
    {
        var (policy, problem) = HostSettings.CurrentAgents(folder);
        if (problem is not null) { throw new InvalidOperationException("refused: agent launch options policy is unreadable"); }
        var grant = policy.Enabled ? policy.InboundLocal.Launch : null;
        // #6382: with agents.restrictions off an ungranted launch may name any offered agent and any isolated workspace the person
        // has not excluded (FleetGrantLaunch.Admission), so the projection offers the same; labels only, as before.
        var open = policy.Enabled && !policy.Restrictions;
        var agents = offered.Agents.Where(a => open || grant?.Agents.Contains(a.Id, StringComparer.Ordinal) == true)
                .Select(a => a with { Profiles = null, Attachments = null, OneShot = null,
                    Defaults = a.Defaults is { } defaults ? defaults with { Profile = null } : null }).ToArray();
        var workspaces = offered.Workspaces.Where(w => w.Isolate == true && (open ? !policy.ExcludedWorkspaces.Contains(w.Label) : grant is not null
                && (grant.Workspaces.Contains("approved", StringComparer.Ordinal) || grant.Workspaces.Contains(w.Label, StringComparer.Ordinal))))
                .Select(w => new { w.Label }).ToArray();
        return new
        {
            agents, workspaces,
            defaults = new LaunchDefaults
            {
                Agent = agents.FirstOrDefault(a => a.Id == offered.Defaults.Agent)?.Id ?? agents.FirstOrDefault()?.Id,
                Workspace = workspaces.FirstOrDefault(w => w.Label == offered.Defaults.Workspace)?.Label ?? workspaces.FirstOrDefault()?.Label,
                Permissions = LaunchProtocol.Ask,
            },
            busy = offered.Busy is null ? null : "a launch on this machine is waiting for a person at the machine; try again in a few minutes",
        };
    }

    public AgentLaunchPolicyVerdict CheckPolicy()
    {
        var (policy, problem) = HostSettings.CurrentAgents(folder);
        if (problem is not null) { return new(false, problem, null); }
        if (!policy.LaunchEnabled) { return new(false, "agents.launch.enabled is off or missing on this machine", null); }
        if (!policy.Enabled) { return new(false, "agents.enabled is off on this machine", null); }
        return new(true, null, policy.Limits.Launch);
    }
}
