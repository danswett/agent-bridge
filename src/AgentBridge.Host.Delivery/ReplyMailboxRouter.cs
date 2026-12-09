using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// Host composition supplies the existing mailbox, never a second store or composer.
public interface IReplyMailboxSubmit
{
    // Sender/target/body-bound durable lookup, including collisions, before checking the mode.
    // Null means unknown; a failed lookup must throw, never permit a typed fallback.
    ReplyResult? Find(ReplyRequest request, string peer);

    // Deduplicate by UUID, flush payload and journal, then schedule the existing guarded doorbell.
    // No inline keys, body typing or Delivered result before a committed inbox read.
    // Recheck account, incarnation and live authority at acceptance and at the doorbell.
    // An uncertain acceptance must remain findable, never return null on the next lookup.
    ReplyResult Submit(ReplyRequest request, string peer, SessionProcess incarnation);
}

public sealed class ReplyMailboxRouter(Func<Session, bool> enabled, IReplyMailboxSubmit mailbox)
{
    internal static bool CanRoute(ReplyRequest request) =>
        request.Intent == ReplyIntent.Steer && request.HandoffText is null && request.ClaimGeneration is null;

    internal ReplyResult? Route(ReplyRequest request, Session session, string peer, ISessionSource source, ITargetGuard guard)
    {
        if (!CanRoute(request)) { return null; }
        // Previously filed mail cannot become typed after a restart or turning the setting off.
        if (mailbox.Find(request, peer) is { } known) { return known; }
        // Composition evaluates messageDelivery.mailbox and the existing proven-reader/coverage rules.
        if (!enabled(session)) { return null; }
        if (request.Attachments is { Count: > 0 } || request.Clear is not null || request.ClearConfirmation is not null)
        { return new(AnswerOutcome.Refused, "mailbox replies cannot carry attachments or clear the composer; reply at the machine"); }
        if (request.StillCurrent?.Invoke() == false) { return new(AnswerOutcome.Stale, "the reply authorization changed before mailbox acceptance"); }
        if (session.ProcessId is not { } pid || source.ProcessOf(session.Id) is not { Id: > 0, StartedAt: not null } process || process.Id != pid)
        { return new(AnswerOutcome.Refused, "the session's mailbox incarnation is not known"); }
        if (guard.Refuse(pid) is { } refused) { return new(AnswerOutcome.Refused, refused); }
        try { return mailbox.Submit(request, peer, process); }
        catch (Exception e)
        {
            // Acceptance may have committed; even the in-memory repeat must not promise a refusal.
            return new(AnswerOutcome.Unconfirmed, $"mailbox acceptance could not be confirmed ({e.GetType().Name}); retry the same request UUID, not a new reply");
        }
    }
}

public sealed partial class ReplyService
{
    // Unwired is the default-OFF typed path. Slice 2 composes the host-owned mailbox API.
    public ReplyMailboxRouter? Mailbox { private get; init; }
}
