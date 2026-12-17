using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Host;

// r-c/r-l staging (docs/protocol/console-input-retirement.md): a person's reply or an agent's mail to an inbox-owned session, as an inbox
// append: never typed, never read off a screen. Admission is host-side and append-only (Eng L5 ruling, Dec 13: InboxHost runs in the keeper):
// the reply is admitted to the account store and the session's keeper is woken (a hint; its drain also runs on a timer), and the keeper
// delivers it. The host (HostInboxDelivery) binds it to ReplyOptions.InboxReply and LiteDeliver.InboxReply. Narrowest readings, open:
// - the request key is the operation id and its own sender stream (epoch 1, sequence 1), so a retry finds the same operation and reports
//   its receipt instead of admitting again; ordering across replies is the store's admission order, which the keeper drains in;
// - the destination is the logical session, successor allowed, so a relaunched or adopted incarnation still receives it;
// - ACP has no steer, so every reply is a next-turn append; a console box clear is unsupported here. Attachments come only as files the host
//   already staged (HostInboxDelivery): the payload is then an InboxPrompt body naming them, and a request with attachments but none is refused;
// - delivered means the runtime ingested it (runtime-ingested or later, inbox-contract §1); provider admission (the runtime API took the
//   write) is still queued, "provider-admitted"; custody not yet admitted is queued; reconciling is unconfirmed. A queued reason starts
//   with ReplyResult.InboxQueued, so the app and PWA say it is in the session's inbox rather than waiting to be typed.
public sealed class InboxReplies(string account, Func<InboxStore?> store, Action<string> wake, Func<DateTimeOffset> clock)
{
    // files: the request's attachments as staged, in its order; null for a text-only reply.
    public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer, CancellationToken ct, IReadOnlyList<InboxPromptFile>? files = null) =>
        Task.FromResult(Reply(request, peer, files));

    ReplyResult Reply(ReplyRequest request, string? peer, IReadOnlyList<InboxPromptFile>? files)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var key)) { return Refused("request must be a UUID"); }
        if (request.Clear is not null) { return Refused("unsupported:clear"); }
        var attached = request.Attachments?.Count ?? 0;
        if (attached != (files?.Count ?? 0)) { return Refused("unsupported:attachments"); }
        if (string.IsNullOrEmpty(request.Text) && attached == 0) { return Refused("unsupported:empty"); }
        // inputOwner is inbox but this host cannot open its store right now: no custody, retry; never typed.
        if (store() is not { } inbox) { return new(AnswerOutcome.Busy, "inbox:unavailable"); }
        var bytes = attached == 0 ? Encoding.UTF8.GetBytes(request.Text!) : InboxPrompt.Encode(request.Text ?? "", files!);
        var origin = request.Sender is { Owner: false } agent
            ? new Origin(OriginKind.Agent, peer ?? "local", agent.Id) : new Origin(OriginKind.Person, peer ?? "local", null);
        var now = clock();
        var envelope = Envelope.Create(new(1, key, account, new(request.Id, AddressMode.SuccessorAllowed, null), key, 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, attached == 0 ? "text/plain" : InboxPrompt.ContentType, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes, now, null, key.ToString("D"), null, null), origin);
        if (Envelope.Validate(envelope, account, now) is { } invalid) { return Refused(invalid); }
        var (receipt, refused) = inbox.Admit(envelope);
        // The store's own refusals (backpressure, its gate) take no custody and are retried.
        if (receipt is null) { return new(AnswerOutcome.Busy, refused ?? "inbox:refused"); }
        // A retry of this key finds the first operation: its later envelope only conflicts. Anything else under a reused key is refused
        // without disclosing the first.
        if (receipt.State == IdentityConflict && !IsRetry(inbox, envelope)) { return Refused("identity-conflict"); }
        wake(request.Id);
        return Map(inbox.Outcome(key)?.Receipt ?? receipt);
    }

    // FABLE-TURNS-REVIEW step 7 (STEERING-CONTRACT §7): a cancel of the session's open turn, by the owner or a lead. It is a metadata-only
    // CancelTurn fenced on the exact runtime epoch and turn the keeper last reported, so a turn that ended, or a relaunched runtime, rejects it
    // stale rather than cancelling something newer; the keeper dispatches it through CancelAsync. A retry of the request key reports the first.
    public ReplyResult Cancel(string session, Guid key, string turn, Guid epoch, Origin origin)
    {
        if (store() is not { } inbox) { return new(AnswerOutcome.Busy, "inbox:unavailable"); }
        var now = clock();
        var envelope = Envelope.Create(new(1, key, account, new(session, AddressMode.Exact, epoch), key, 1, 1, Verb.CancelTurn, MessageClass.Normal,
            Schedule.NextTurn, turn, 0, null, "text/plain", 0, Convert.ToHexStringLower(SHA256.HashData([])), ReadOnlyMemory<byte>.Empty, now, null,
            key.ToString("D"), null, null), origin);
        if (Envelope.Validate(envelope, account, now) is { } invalid) { return Refused(invalid); }
        var (receipt, refused) = inbox.Admit(envelope);
        if (receipt is null) { return new(AnswerOutcome.Busy, refused ?? "inbox:refused"); }
        if (receipt.State == IdentityConflict && !IsRetry(inbox, envelope)) { return Refused("identity-conflict"); }
        wake(session);
        return (inbox.Outcome(key)?.Receipt ?? receipt) switch
        {
            { Reconciling: true } or { State: CancelUnknown } => new(AnswerOutcome.Unconfirmed, "cancel-unknown"),
            { State: Cancelled } => new(AnswerOutcome.Delivered),
            { State: CancelRequested } => new(AnswerOutcome.Queued, ReplyResult.InboxQueued + "cancel-requested"),
            { State: AlreadyCompleted or TargetEnded or RejectedStale } r => new(AnswerOutcome.Stale, r.Reason ?? r.State.ToString()),
            var r => Refused(r.Reason ?? r.State.ToString()),
        };
    }

    // Everything its sender set matches but when it was made, which a later envelope always changes. Another sender, destination or text is not.
    static bool IsRetry(InboxStore inbox, Envelope env) => inbox.Sent(env.Fields.OperationId) is { } first && first.Origin == env.Origin &&
        first.Fields with { CreatedAt = default } == env.Fields with { CreatedAt = default, Payload = default };

    static ReplyResult Map(Receipt receipt) => receipt switch
    {
        { Reconciling: true } r => new(AnswerOutcome.Unconfirmed, r.Reason),
        { State: RuntimeIngested or Applied or Processed } => new(AnswerOutcome.Delivered),
        { State: ProviderAdmitted } => new(AnswerOutcome.Queued, ReplyResult.InboxQueued + "provider-admitted"),
        { State: Queued } r => new(AnswerOutcome.Queued, ReplyResult.InboxQueued + (r.Reason ?? "queued")),
        { State: TargetEnded or RejectedStale } r => new(AnswerOutcome.Stale, r.Reason ?? r.State.ToString()),
        var r => Refused(r.Reason ?? r.State.ToString()),
    };

    static ReplyResult Refused(string reason) => new(AnswerOutcome.Refused, reason);
}
