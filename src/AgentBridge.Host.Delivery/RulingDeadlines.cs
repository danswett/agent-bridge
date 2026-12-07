using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

internal sealed record RulingRoute(string Machine, string Session, SessionProcess Incarnation);
internal sealed record RulingEscalation(Guid Question, DateTimeOffset DueAt, RulingRoute Route);
internal sealed record RulingDeadline(ReplyMarker Request, DateTimeOffset DueAt, RulingRoute Owner,
    RulingEscalation? Escalation, DateTimeOffset? AnsweredAt, TimeSpan? AnswerLatency);

// Plans only: callers supply verified current-holder routes and attributable answer
// times. A plan never clears a marker, proves a send, or authorizes a routed effect.
internal sealed class RulingDeadlines(TimeProvider time)
{
    static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    internal RulingDeadline Evaluate(ReplyMarker request, RulingRoute currentOwner,
        RulingRoute chief, DateTimeOffset? answeredAt = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(time);
        RequireRoute(currentOwner);
        RequireRoute(chief);
        var now = time.GetUtcNow();
        if (request.Correlation == Guid.Empty || request.At <= DateTimeOffset.UnixEpoch ||
            request.At > now || request.At > DateTimeOffset.MaxValue - Window ||
            answeredAt is { } answer && (answer < request.At || answer > now))
        {
            throw new ArgumentException("A ruling deadline requires a valid question and chronological evidence.");
        }
        var due = request.At + Window;
        var expired = answeredAt is { } at ? at > due : now >= due;
        var escalation = expired ? new RulingEscalation(request.Correlation, due, chief) : null;
        return new(request, due, expired ? chief : currentOwner, escalation, answeredAt,
            answeredAt is { } answered ? answered - request.At : null);
    }

    static void RequireRoute(RulingRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (!TransferProtocol.IsDeviceId(route.Machine) || !FleetSessionId.IsCanonical(route.Session) ||
            route.Incarnation is not { Id: > 0, StartedAt: { } start } || start <= DateTimeOffset.UnixEpoch)
        {
            throw new ArgumentException("A ruling route requires a complete device, full session and process identity.");
        }
    }
}
