namespace AgentBridge.Host.Supervision;

internal sealed record StaleSessionDecision(SessionHealthState Health, bool Marked,
    string NextAction, string? BlockedReason = null);

// Planning only. The shared reducer owns state names, evidence validation and state age.
internal sealed class StaleSessionPolicy
{
    readonly TimeSpan after;
    readonly TimeProvider clock;

    public StaleSessionPolicy(TimeSpan after, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (after < TimeSpan.FromSeconds(1) || after > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(after));
        this.after = after;
        this.clock = clock;
    }

    public StaleSessionDecision Evaluate(SessionHealthIdentity identity, SessionHealthState? previous,
        SessionHealthObservation? observation)
        => Decide(SessionHealthState.Reduce(identity, previous, observation, clock));

    public StaleSessionDecision Decide(SessionHealthState health)
    {
        if (health.Evidence != SessionHealthEvidence.Current || health.Age is not { } age)
            return new(health, false, "blocked", "state or age is not current and verified");
        if (age < after) return new(health, false, "none");
        return health.Kind switch
        {
            SessionHealthKind.AgentError => new(health, false, "probe"),
            SessionHealthKind.Unresponsive => new(health, true, "lead-notice"),
            _ => new(health, false, "none"),
        };
    }
}
