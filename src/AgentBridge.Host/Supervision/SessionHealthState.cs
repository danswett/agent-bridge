using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Supervision;

internal enum SessionHealthKind { Working, Idle, WaitingOnQuestion, AgentError, Unresponsive, Ended }
internal enum SessionHealthEvidence { Unknown, Stale, Current }

internal sealed record SessionHealthIdentity(string Profile, Guid HostRun, string Session, Guid Launch,
    SessionProcess Process);

// Future producers must verify these facts; this reducer neither observes nor authorizes anything.
internal sealed record SessionHealthObservation(SessionHealthIdentity Identity, Guid SourceRun,
    long Revision, long CompletedRevision, DateTimeOffset At, DateTimeOffset ValidUntil)
{
    public bool Complete { get; init; }
    public bool Held { get; init; }
    public bool Gap { get; init; }
    public bool Working { get; init; }
    public bool BackgroundWork { get; init; }
    public bool Question { get; init; }
    public AgentFailure? Error { get; init; }
    public DateTimeOffset? Since { get; init; }
    public bool VerifiedIdle { get; init; }
    public bool BoundedProbeExhausted { get; init; }
    public bool ExitedAndQuiescent { get; init; }
}

internal sealed record SessionHealthState(SessionHealthIdentity Identity, Guid? SourceRun, long Revision,
    SessionHealthKind? Kind, DateTimeOffset? EnteredAt, DateTimeOffset? LastVerifiedAt,
    DateTimeOffset EvaluatedAt, SessionHealthEvidence Evidence)
{
    public DateTimeOffset? NativeSince { get; init; }
    public TimeSpan? Age => Evidence == SessionHealthEvidence.Current && EnteredAt is { } entered
        ? EvaluatedAt - entered : null;

    public static SessionHealthState Reduce(SessionHealthIdentity identity, SessionHealthState? previous,
        SessionHealthObservation? observation, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var prior = previous?.Identity == identity ? previous : null;
        SessionHealthState state = prior is null
            ? new(identity, null, -1, null, null, null, now, SessionHealthEvidence.Unknown)
            : prior with { EvaluatedAt = now > prior.EvaluatedAt ? now : prior.EvaluatedAt,
                Evidence = SessionHealthEvidence.Unknown };
        if (previous is not null && prior is null)
            return state;
        if (prior is not null && now < prior.EvaluatedAt)
            return state with { EnteredAt = null };
        if (observation is not { } fact || fact.Identity != identity
            || string.IsNullOrWhiteSpace(identity.Profile) || identity.HostRun == Guid.Empty
            || identity.Launch == Guid.Empty
            || !(Guid.TryParseExact(identity.Session, "D", out var session)
                || Guid.TryParseExact(identity.Session, "N", out session)) || session == Guid.Empty
            || identity.Process is not { Id: > 0, StartedAt: { } started }
            || started.Offset != TimeSpan.Zero || started == default || started > fact.At
            || fact.SourceRun == Guid.Empty || !fact.Complete || fact.Held || fact.Gap
            || fact.Revision < 0 || fact.CompletedRevision != fact.Revision
            || fact.At > now || fact.ValidUntil < fact.At || fact.Since > fact.At)
            return state;
        if (fact.At < state.LastVerifiedAt)
            return state;
        if (now > fact.ValidUntil)
            return state with { Evidence = SessionHealthEvidence.Stale };

        SessionHealthKind? kind = null;
        var positives = 0;
        Add(fact.Working || fact.BackgroundWork, SessionHealthKind.Working);
        Add(fact.VerifiedIdle, SessionHealthKind.Idle);
        Add(fact.Question, SessionHealthKind.WaitingOnQuestion);
        Add(fact.Error is not null, SessionHealthKind.AgentError);
        Add(fact.BoundedProbeExhausted, SessionHealthKind.Unresponsive);
        Add(fact.ExitedAndQuiescent, SessionHealthKind.Ended);
        if (positives != 1 || state.Kind == SessionHealthKind.Ended && kind != SessionHealthKind.Ended)
            return state;
        if (state.SourceRun is { } source && source != fact.SourceRun)
            return state with { SourceRun = fact.SourceRun, Revision = fact.Revision,
                EnteredAt = null, LastVerifiedAt = null };
        if (fact.Revision < state.Revision || fact.Revision == state.Revision && kind != state.Kind)
            return state;
        return new(identity, fact.SourceRun, fact.Revision, kind,
            state.Kind == kind && fact.Since == state.NativeSince ? state.EnteredAt : now,
            fact.At, now, SessionHealthEvidence.Current) { NativeSince = fact.Since };

        void Add(bool present, SessionHealthKind candidate)
        {
            if (!present) return;
            positives++;
            kind = candidate;
        }
    }
}
