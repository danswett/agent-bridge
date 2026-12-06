using AgentBridge.Local;

namespace AgentBridge.App.Core;

public sealed record SetupSelection(IReadOnlyList<string> Agents, bool Relay = false, bool Phone = false);
public enum SetupCheckState { NotSelected, Missing, NeedsAction, Working, Running, Blocked, Cancelled, Failed, Stale, Offline }
public sealed record SetupReadinessCheck(string Id, bool Selected, SetupCheckState State, string Detail);
public sealed record SetupReadiness(IReadOnlyList<SetupReadinessCheck> Checks, bool LocalOnly)
{
    public bool AgentsVerified => Checks.Any(c => c.Selected && c.Id.StartsWith("agent:", StringComparison.Ordinal))
        && Checks.Where(c => c.Selected && c.Id.StartsWith("agent:", StringComparison.Ordinal)).All(c => c.State == SetupCheckState.Working);
    public bool CanFinish => AgentsVerified && Checks.All(c => !c.Selected || c.State == SetupCheckState.Working);
}

// Choices persist in the guided shell; successes never do. Reduce current-host evidence again
// before Finish, including when a previously passed test expires or observation is cancelled.
public static class SetupReadinessReducer
{
    internal static readonly TimeSpan VerificationLifetime = TimeSpan.FromMinutes(10);

    public static SetupReadiness Reduce(SetupSelection selection, bool hostRunning, IReadOnlyList<AgentReadinessRow> agents,
        IReadOnlyList<AgentVerificationReport> reports, DateTimeOffset now, string? unavailable = null)
    {
        List<SetupReadinessCheck> checks = [new("host", true,
            !hostRunning ? SetupCheckState.Offline : unavailable is not null ? SetupCheckState.Blocked : SetupCheckState.Working,
            !hostRunning ? "Reconnect to this machine's host." : unavailable ?? "Current host connected.")];
        foreach (var id in agents.Select(a => a.Id).Concat(selection.Agents).Distinct(StringComparer.Ordinal))
        {
            var selected = selection.Agents.Contains(id, StringComparer.Ordinal);
            var row = agents.FirstOrDefault(a => a.Id == id);
            var (state, detail) = !selected ? (SetupCheckState.NotSelected, "Not selected; not verified.")
                : !hostRunning ? (SetupCheckState.Offline, "Reconnect before checking this agent.")
                : unavailable is not null ? (SetupCheckState.Blocked, unavailable)
                : row is null || !row.IsInstalled ? (SetupCheckState.Missing, "Install this selected agent and check again.")
                : row.Setup != HookSetup.Completed
                    || row.HookState is ReadinessState.Blocked or ReadinessState.Failed or ReadinessState.Missing or ReadinessState.NeedsAction
                    ? (SetupCheckState.NeedsAction, "Resolve this agent's hook status before verifying it.")
                : Verify(id);
            checks.Add(new($"agent:{id}", selected, state, $"{row?.Label ?? id}: {detail}"));
        }
        // P4 supplies correlated remote-path evidence. Account sign-in or a paired-device row
        // cannot substitute for that proof; selected remote paths remain incomplete meanwhile.
        checks.Add(new("relay", selection.Relay, selection.Relay ? SetupCheckState.NeedsAction : SetupCheckState.NotSelected,
            selection.Relay ? "Relay round trip not verified." : "Relay not selected; not verified."));
        checks.Add(new("phone", selection.Phone, selection.Phone ? SetupCheckState.NeedsAction : SetupCheckState.NotSelected,
            selection.Phone ? "Phone round trip not verified." : "Phone not selected; not verified."));
        return new(checks, !selection.Relay && !selection.Phone);

        (SetupCheckState, string) Verify(string id)
        {
            var report = reports.Where(r => r.Agent == id).OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.CheckedAt).FirstOrDefault();
            if (report is null) { return (SetupCheckState.NeedsAction, "Run a consented new-session verification."); }
            if (report.State is VerificationState.Verified or VerificationState.NeedsAction
                && (report.CheckedAt > now || report.CheckedAt < report.StartedAt || now - report.CheckedAt >= VerificationLifetime))
            {
                return (SetupCheckState.Stale, "Test evidence expired or its time is invalid. Run a new verification.");
            }
            if (report.State != VerificationState.Verified)
            {
                return (report.State switch
                {
                    VerificationState.Running => SetupCheckState.Running,
                    VerificationState.Cancelled => SetupCheckState.Cancelled,
                    VerificationState.Blocked => SetupCheckState.Blocked,
                    VerificationState.Failed => SetupCheckState.Failed,
                    _ => SetupCheckState.NeedsAction,
                }, report.Detail);
            }
            if (string.IsNullOrWhiteSpace(report.Session)
                || new[] { report.Launch, report.Discovery, report.Provider, report.Hooks }.Any(c => c.State != ReadinessState.Working)
                || !During(report.DiscoveredAt) || !During(report.ProviderObservedAt) || !During(report.HookReceivedAt))
            {
                return (SetupCheckState.NeedsAction, "The test lacks complete correlated evidence. Recheck status.");
            }
            return (SetupCheckState.Working, report.Detail);
            bool During(DateTimeOffset? at) => at >= report.StartedAt && at <= report.CheckedAt;
        }
    }
}
