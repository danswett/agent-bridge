using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Protocol;
using static AgentBridge.Inbox.Contract.ReceiptState;

namespace AgentBridge.Inbox.Host;

// r-c/r-l staging (docs/protocol/console-input-retirement.md): a person's reply or an agent's mail to an inbox-owned session, as an inbox
// append over its InboxHost: never typed, never read off a screen. INERT: r-t plugs ReplyAsync into ReplyOptions.InboxReply with each
// session's host. Narrowest readings, open:
// - the request key is the operation id and its own sender stream (epoch 1, sequence 1), so a retry finds the same operation and reports
//   its receipt instead of admitting again; ordering across replies is the adapter's FIFO until e-s gives senders durable streams;
// - the destination is the logical session, successor allowed, so a relaunched or adopted incarnation still receives it;
// - ACP has no steer, so every reply is a next-turn append; a console box clear and attachments are unsupported here;
// - delivered means the runtime took it (provider-admitted or later); custody without dispatch is queued; reconciling is unconfirmed.
public sealed class InboxReplies(string account, Func<string, InboxHost?> hosts, Func<DateTimeOffset> clock)
{
    public async Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer, CancellationToken ct)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var key)) { return Refused("request must be a UUID"); }
        if (request.Clear is not null) { return Refused("unsupported:clear"); }
        if (request.Attachments is { Count: > 0 }) { return Refused("unsupported:attachments"); }
        if (string.IsNullOrEmpty(request.Text)) { return Refused("unsupported:empty"); }
        // inputOwner is inbox but its host is not running yet (launch, adoption or a host restart): no custody, retry; never typed.
        if (hosts(request.Id) is not { } host) { return new(AnswerOutcome.Busy, "inbox:no-runtime"); }
        var bytes = Encoding.UTF8.GetBytes(request.Text);
        var origin = request.Sender is { Owner: false } agent
            ? new Origin(OriginKind.Agent, peer ?? "local", agent.Id) : new Origin(OriginKind.Person, peer ?? "local", null);
        var envelope = Envelope.Create(new(1, key, account, new(request.Id, AddressMode.SuccessorAllowed, null), key, 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes, clock(), null, key.ToString("D"), null, null), origin);
        var admitted = host.Admit(envelope);
        if (admitted.Receipt is null) { return Map(admitted); }
        // A retry of this key finds the first operation: its later envelope only conflicts. Anything else under a reused key is refused
        // without driving or disclosing the first. Dispatch is idempotent, so a retry drives the operation in custody on, never twice.
        if (admitted.Receipt.State == IdentityConflict && !host.IsRetry(envelope)) { return Refused("identity-conflict"); }
        return Map(await host.DispatchAsync(key, ct));
    }

    static ReplyResult Map(HostReply reply) => reply.Receipt switch
    {
        // No custody was taken (the host is starting or updating): retryable, never reported as queued.
        null => reply.Pending is { } pending ? new(AnswerOutcome.Busy, pending) : Refused(reply.Refused ?? "inbox:refused"),
        { Reconciling: true } r => new(AnswerOutcome.Unconfirmed, r.Reason),
        { State: ProviderAdmitted or RuntimeIngested or Applied or Processed } => new(AnswerOutcome.Delivered),
        { State: Queued } r => new(AnswerOutcome.Queued, r.Reason ?? reply.Pending),
        { State: TargetEnded or RejectedStale } r => new(AnswerOutcome.Stale, r.Reason ?? r.State.ToString()),
        var r => Refused(r.Reason ?? r.State.ToString()),
    };

    static ReplyResult Refused(string reason) => new(AnswerOutcome.Refused, reason);
}
