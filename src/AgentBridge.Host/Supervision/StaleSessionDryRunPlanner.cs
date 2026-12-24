namespace AgentBridge.Host.Supervision;

internal sealed record StaleSessionDryRunIntent(SessionHealthIdentity Identity, Guid SourceRun,
    long Revision, SessionHealthKind State, DateTimeOffset EnteredAt, string Operation, string Reason,
    string? TargetSession = null, string? NoticeText = null);

internal sealed record StaleSessionDryRunPlan(StaleSessionDecision? Decision,
    IReadOnlyList<StaleSessionDryRunIntent> Intents);

internal sealed class StaleSessionDryRunPlanner(TimeSpan after, TimeProvider clock)
{
    readonly StaleSessionPolicy policy = new(after, clock);

    public StaleSessionDryRunPlan Plan(SessionHealthIdentity identity, SessionHealthState? previous,
        SessionHealthObservation? observation, bool enabled = false)
        => enabled ? Project(policy.Evaluate(identity, previous, observation)) : new(null, []);

    // The shared evidence gatherer has already reduced this state.
    public StaleSessionDryRunPlan Plan(SessionHealthState health) => Project(policy.Decide(health));

    static StaleSessionDryRunPlan Project(StaleSessionDecision decision)
    {
        var health = decision.Health;
        var identity = health.Identity;
        if (health.Evidence != SessionHealthEvidence.Current || health.Age is null || health.Kind is not { } kind
            || health.SourceRun is not { } source || health.EnteredAt is not { } entered)
            return new(decision, []);

        StaleSessionDryRunIntent Intent(string operation, string reason, string? text = null) =>
            new(identity, source, health.Revision, kind, entered, operation, reason,
                NoticeText: text);

        // Project proposals only: an error is not proof that a bounded native probe failed.
        return decision.NextAction switch
        {
            "probe" => new(decision,
                [Intent("stale-probe", "dry-run: native probe unavailable; not attempted")]),
            "lead-notice" => new(decision,
            [
                Intent("stale-mark", "dry-run: requires same-process currentness revalidation; not marked"),
                Intent("notify-session", "dry-run: authenticated lead and delivery authority unavailable; not sent",
                    $"[dry-run; not sent] Session {identity.Session} remains unresponsive after bounded native probe exhaustion; "
                    + "a successor is needed. It has not been ended."),
            ]),
            _ => new(decision, []),
        };
    }
}
