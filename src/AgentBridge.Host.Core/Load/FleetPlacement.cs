namespace AgentBridge.Host.Core.Load;

public sealed record FleetPlacementEligibility(
    string DeviceId, DateTimeOffset ObservedAt, bool Complete, bool Online, bool Held,
    bool SettingsEligible, bool WorkspaceEligible);

// DeviceId binds the caller's load and eligibility evidence; Load.Machine is display-only.
public sealed record FleetPlacementCandidate(
    string DeviceId, FleetLoadRecord? Load, FleetPlacementEligibility? Eligibility);

public sealed record FleetPlacementRecommendation(string? DeviceId, string Reason);

public static class FleetPlacement
{
    public static FleetPlacementRecommendation Recommend(
        IReadOnlyList<FleetPlacementCandidate> candidates, bool rosterComplete,
        FleetLoadLimits limits, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(limits);
        if (!rosterComplete) { return new(null, "Roster completeness is unproved."); }
        if (limits.MaxAgeSeconds <= 0) { return new(null, "MaxAgeSeconds must be positive."); }
        var maxAge = TimeSpan.FromSeconds(limits.MaxAgeSeconds);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var ranked = new List<(string Id, double QueuePerCore, double Cpu, int Sessions)>();
        foreach (var candidate in candidates)
        {
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.DeviceId) ||
                !ids.Add(candidate.DeviceId) || candidate.Eligibility is not { Complete: true } eligibility ||
                !string.Equals(candidate.DeviceId, eligibility.DeviceId, StringComparison.Ordinal))
            {
                return new(null, "Missing, duplicate or ambiguous exact-ID eligibility binding.");
            }
            if (!Fresh(eligibility.ObservedAt) || !eligibility.Online || eligibility.Held ||
                !eligibility.SettingsEligible || !eligibility.WorkspaceEligible)
            {
                continue;
            }
            var load = candidate.Load;
            if (load is null || load.Version != FleetLoadRecord.CurrentVersion || !Fresh(load.ObservedAt) ||
                load.Cores is not int cores || cores <= 0 ||
                load.CpuPercent is not double cpu || !double.IsFinite(cpu) || cpu is < 0 or > 100 ||
                load.Sessions is not int sessions || sessions < 0 ||
                load.RunQueueAvg is not double queue || !double.IsFinite(queue) || queue < 0)
            {
                continue;
            }
            var queuePerCore = queue / cores;
            if (queuePerCore <= 1) { ranked.Add((candidate.DeviceId, queuePerCore, cpu, sessions)); }
        }
        if (ranked.Count == 0) { return new(null, "No eligible candidate has fresh, known, non-full load."); }
        var best = ranked.OrderBy(c => c.QueuePerCore).ThenBy(c => c.Cpu).ThenBy(c => c.Sessions)
            .ThenBy(c => c.Id, StringComparer.Ordinal).First();
        return new(best.Id, "Recommendation only; eligibility and load must be rechecked before an effect.");

        bool Fresh(DateTimeOffset stamp) => stamp <= now && now - stamp <= maxAge;
    }
}
