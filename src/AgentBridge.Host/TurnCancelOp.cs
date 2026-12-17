using System.Text.Json;
using AgentBridge.Inbox.Contract;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// FABLE-TURNS-REVIEW step 7, host half (owner decision 2, Dec 16: the owner and the leads may cancel another session's turn by command).
// turn.cancel {request, session} cancels the open turn the session's keeper last reported (KeeperChannels.TurnOf), as one host-admitted
// CancelTurn fenced on that turn and runtime epoch (InboxReplies.Cancel), which the keeper dispatches through the adapter's CancelAsync. The
// person's app sends it as the person; a lead agent (a person-launched lead session, LocalApi) as itself. Nothing else may, a session never
// cancels its own turn this way, and with no fresh report of an open turn there is nothing to cancel. Local only: a cancel of a session on
// another machine goes through that machine's host. A retry of a request key admitted before goes to that first cancel's own turn and
// epoch (first: HostInboxDelivery.FirstCancel), so it reports the first receipt rather than no-open-turn once the turn has ended.
public sealed class TurnCancelOp(KeeperChannels turns, Func<string, Guid, string, Guid, Origin, ReplyResult> cancel,
    Func<Guid, (string Session, string Turn, Guid Epoch, Origin Origin)?>? first = null)
{
    public const string Op = "turn.cancel";

    // callerSession: the lead's own session, or null for the person.
    public ReplyResult Handle(string? callerSession, JsonElement data, DateTimeOffset now)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => p.Name is not ("request" or "session"))
            || !data.TryGetProperty("request", out var r) || r.ValueKind != JsonValueKind.String || !Guid.TryParseExact(r.GetString(), "D", out var key)
            || key == Guid.Empty || !data.TryGetProperty("session", out var s) || s.ValueKind != JsonValueKind.String || s.GetString() is not { Length: > 0 and <= 128 } session)
        { return new(AnswerOutcome.Refused, "bad-argument: turn.cancel takes a request UUID and a session id"); }
        if (string.Equals(callerSession, session, StringComparison.OrdinalIgnoreCase))
        { return new(AnswerOutcome.Refused, "own-turn: a session ends its own turn by finishing it"); }
        var origin = callerSession is null ? new Origin(OriginKind.Person, "local", null) : new Origin(OriginKind.Agent, "local", callerSession);
        if (first?.Invoke(key) is { } prior && string.Equals(prior.Session, session, StringComparison.OrdinalIgnoreCase) && prior.Origin == origin)
        { return cancel(prior.Session, key, prior.Turn, prior.Epoch, origin); }
        if (turns.TurnOf(session, now) is not ({ Epoch: { } epoch } turn, _))
        { return new(AnswerOutcome.Stale, "no-open-turn"); }
        return cancel(session, key, turn.Turn, epoch, origin);
    }
}
