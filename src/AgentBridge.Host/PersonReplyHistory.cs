using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Person UUIDs use the existing host claim authority, separate from Lite/HA request IDs.
internal sealed class PersonReplyHistory(ReplyClaimLedger ledger) : IReplyHistory
{
    static readonly string NoAttachments = Convert.ToHexString(SHA256.HashData([]));
    public string Binding(ReplyRequest request, string peer) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { peer, request.Id, request.Text, request.Attachments, request.Mode, request.Clear }, ProtocolJson.Options)));
    static string RequestId(ReplyRequest request) => "person:" + Guid.Parse(request.Request).ToString("D");
    internal void Observe(LaneComposition lane) =>
        ledger.QueueCompleted = (session, id, peer) => lane.Terminal(id, session, new(peer, Owner: true))?.At;

    public ReplyResult? Find(ReplyRequest request, string peer, bool person)
    {
        var found = ledger.Find(request.Id, RequestId(request), Binding(request, peer), NoAttachments);
        if (found.State == ReplyClaimState.Missing || !person && found.State == ReplyClaimState.Unavailable) { return null; }
        return person ? Result(found) : new(AnswerOutcome.Refused, "this UUID belongs to a person's reply; it cannot be replayed by another ingress")
        { KeyDisposition = ReplyKeyDisposition.NoKeysSent };
    }

    public async Task<ReplyResult> DeliverAsync(ReplyRequest request, string peer, Func<Task<ReplyResult>> deliver, bool queued = false)
    {
        var id = RequestId(request);
        var claim = queued ? ledger.Queue(request.Id, id, Binding(request, peer), NoAttachments, Guid.Parse(request.Request), peer)
            : ledger.Acquire(request.Id, id, Binding(request, peer), NoAttachments);
        if (claim.State != ReplyClaimState.Acquired) { return Result(claim); }
        ReplyResult result;
        try { result = await deliver(); }
        catch { ledger.Complete(request.Id, id, claim.Generation, delivered: false); throw; }
        if (queued && result.Outcome == AnswerOutcome.Queued) { return result; }
        var completed = result.KeyDisposition == ReplyKeyDisposition.NoKeysSent && result.Outcome != AnswerOutcome.Delivered
            ? ledger.Release(request.Id, id, claim.Generation, noKeysSent: true)
            : ledger.Complete(request.Id, id, claim.Generation, result.Outcome == AnswerOutcome.Delivered);
        return completed.State is ReplyClaimState.Delivered or ReplyClaimState.Released
            || completed.State == ReplyClaimState.Unconfirmed && result.Outcome != AnswerOutcome.Delivered
            ? result : result with { Outcome = AnswerOutcome.Unconfirmed, Reason = Result(completed).Reason };
    }

    static ReplyResult Result(ReplyClaimResult claim) => claim.State switch
    {
        ReplyClaimState.Delivered => new(AnswerOutcome.Delivered),
        ReplyClaimState.RequestReused => new(AnswerOutcome.Refused, "this reply UUID belongs to another sender or payload; check the original reply")
        { KeyDisposition = ReplyKeyDisposition.NoKeysSent },
        _ => new(AnswerOutcome.Unconfirmed, $"durable reply claim is {claim.State.ToString().ToLowerInvariant()}; retry the same UUID, never a new reply"),
    };
}
