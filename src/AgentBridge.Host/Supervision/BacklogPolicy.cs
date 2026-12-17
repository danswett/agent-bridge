using System.Collections.Immutable;
using AgentBridge.Transport;

namespace AgentBridge.Host.Supervision;

internal enum BacklogPolicySeverity { Unknown, Healthy, BackingUp, Overloaded }
internal sealed record BacklogPolicyTarget(string Profile, Guid Host, Guid HostRun, Guid Session, Guid Launch);
internal sealed record BacklogPolicySettings(int WarningDepth, int OverloadDepth, TimeSpan WarningAge,
    TimeSpan OverloadAge, TimeSpan MaxEvidenceAge)
{
    public static BacklogPolicySettings Default { get; } = new(5, 15, TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(90));
}
internal sealed record BacklogPolicyFacts(BacklogPolicyTarget Target, int? Depth, TimeSpan? Oldest,
    DateTimeOffset? At, bool Current, bool Complete);
internal sealed record BacklogPolicyIntent(BacklogPolicyTarget Target, long Episode);
internal sealed record BacklogPolicyState(BacklogPolicyTarget Target, long Sequence,
    DateTimeOffset? OverloadedSince, ImmutableArray<BacklogPolicyIntent> Pending)
{
    // The caller must retain this per exact target; restart/lost state is not durable deduplication.
    public static BacklogPolicyState Initial(BacklogPolicyTarget target) => new(target, 0, null, []);
}
internal sealed record BacklogPolicyResult(BacklogPolicySeverity Severity, BacklogPolicyState State,
    BacklogPolicyIntent? NewIntent, string? Unavailable = null);

// Pure staging only: no caller, scheduler, recipient selection, authorization or delivery adapter.
internal sealed class BacklogPolicy
{
    readonly BacklogPolicySettings settings;
    readonly TimeProvider clock;

    public BacklogPolicy(BacklogPolicySettings settings, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        if (settings.WarningDepth <= 0 || settings.OverloadDepth < settings.WarningDepth
            || settings.WarningAge < TimeSpan.Zero || settings.OverloadAge < settings.WarningAge
            || settings.MaxEvidenceAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(settings));
        this.settings = settings;
        this.clock = clock;
    }

    public BacklogPolicyResult Evaluate(BacklogPolicyState state, BacklogPolicyFacts? facts)
    {
        ArgumentNullException.ThrowIfNull(state);
        var now = clock.GetUtcNow();
        if (!Valid(state.Target) || state.Sequence < 0 || state.Pending.IsDefault
            || state.Pending.Any(p => p is null || p.Target != state.Target || p.Episode <= 0 || p.Episode > state.Sequence)
            || state.Pending.Distinct().Count() != state.Pending.Length
            || state.OverloadedSince is not null && (state.Sequence == 0
                || !state.Pending.Contains(new(state.Target, state.Sequence))))
            throw new ArgumentException("Invalid backlog episode state.", nameof(state));
        string? unavailable = state.OverloadedSince > now ? "clock regressed"
            : facts is null ? "missing evidence"
            : !Valid(facts.Target) || facts.Target != state.Target ? "changed or invalid incarnation"
            : !facts.Current || !facts.Complete ? "not current and complete"
            : facts.At is not { } at || at > now || now - at > settings.MaxEvidenceAge ? "stale or missing timestamp"
            : facts.Depth is not { } depth || facts.Oldest is not { } oldest ? "missing measurements"
            : depth < 0 || oldest < TimeSpan.Zero || depth == 0 && oldest != TimeSpan.Zero ? "invalid measurements"
            : null;
        if (unavailable is not null) { return new(BacklogPolicySeverity.Unknown, state, null, unavailable); }

        var severity = facts!.Depth >= settings.OverloadDepth || facts.Oldest > settings.OverloadAge
            ? BacklogPolicySeverity.Overloaded
            : facts.Depth >= settings.WarningDepth || facts.Oldest > settings.WarningAge
                ? BacklogPolicySeverity.BackingUp : BacklogPolicySeverity.Healthy;
        if (severity == BacklogPolicySeverity.Healthy)
        {
            // Closing severity never acknowledges or erases an undelivered intent.
            return new(severity, state with { OverloadedSince = null }, null);
        }
        if (severity != BacklogPolicySeverity.Overloaded || state.OverloadedSince is not null)
            return new(severity, state, null);
        var sequence = checked(state.Sequence + 1);
        var intent = new BacklogPolicyIntent(state.Target, sequence);
        return new(severity, state with
        {
            Sequence = sequence, OverloadedSince = now, Pending = state.Pending.Add(intent)
        }, intent);
    }

    static bool Valid(BacklogPolicyTarget? target) => target is not null
        && ProfileFolders.IsValidProfile(target.Profile) && target.Host != Guid.Empty && target.HostRun != Guid.Empty
        && target.Session != Guid.Empty && target.Launch != Guid.Empty;
}
