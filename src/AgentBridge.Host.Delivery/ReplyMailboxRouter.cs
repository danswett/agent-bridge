using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery;

// Host composition supplies the existing mailbox, never a second store or composer.
public interface IReplyMailboxSubmit
{
    // Sender/target/body-bound durable lookup, including collisions, before checking the mode.
    // Null means unknown; a failed lookup must throw, never return null: the router reports it Unconfirmed, never typed or refused.
    // Runs for every reply inside the session claim, OFF mode included: keep it cheap and non-blocking.
    ReplyResult? Find(ReplyRequest request, string peer);

    // Deduplicate by UUID, flush payload and journal, then schedule the existing guarded doorbell.
    // No inline keys, body typing or Delivered result before a committed inbox read.
    // Recheck account, incarnation and live authority at acceptance and at the doorbell.
    // An uncertain acceptance must remain findable, never return null on the next lookup.
    ReplyResult Submit(ReplyRequest request, string peer, SessionProcess incarnation);
}

public sealed class ReplyMailboxRouter(Func<Session, bool> enabled, IReplyMailboxSubmit mailbox)
{
    internal static bool Internal(ReplyRequest request) => request.HandoffText is not null || request.ClaimGeneration is not null;

    // person: the caller class captured once at admission, never re-read from the live intent.
    internal ReplyResult? Route(ReplyRequest request, bool person, Session session, string peer, ISessionSource source, ITargetGuard guard)
    {
        // Previously filed mail cannot become typed after a restart, turning the setting off, losing person intent
        // or an internal retry. Unreadable history may hide a live acceptance, so it stays Unconfirmed: a refusal would free
        // a resend under a new UUID. Only a person's retry without added attachments or clear sees the filed receipt.
        var internalRequest = Internal(request);
        try { if (mailbox.Find(request, peer) is { } known)
        { return person && !internalRequest && request.Attachments is not { Count: > 0 } && request.Clear is null && request.ClearConfirmation is null ? known : new(AnswerOutcome.Refused, "this request UUID was already filed as a person's mailbox reply; it is not typed again"); } }
        catch (Exception e) { return new(AnswerOutcome.Unconfirmed, $"mailbox history could not be checked ({e.GetType().Name}); retry the same request UUID, not a new reply"); }
        if (!person || internalRequest) { return null; }
        // Composition evaluates messageDelivery.mailbox and the existing proven-reader/coverage rules.
        if (!enabled(session)) { return null; }
        if (request.Intent != ReplyIntent.Steer) { return new(AnswerOutcome.Stale, "the reply's person authority changed before mailbox acceptance"); }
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
