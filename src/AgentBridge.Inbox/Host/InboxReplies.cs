using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
// - every reply is a next-turn append, urgent when a person (the owner) sent it or the host granted an agent's urgent the way its typed
//   lane would (ReplyRequest.Urgent; steering contract §2, §4b), so an adapter that can steer
//   takes it into a running turn; a console box clear is unsupported here. Attachments come only as files the host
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
            request.Urgent || origin.Kind == OriginKind.Person ? MessageClass.Urgent : MessageClass.Normal, Schedule.NextTurn, null, null, null, attached == 0 ? "text/plain" : InboxPrompt.ContentType, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes, now, null, key.ToString("D"), null, null), origin);
        if (Envelope.Validate(envelope, account, now) is { } invalid) { return Refused(invalid); }
        // §4, as for answers: this host is the append's sender and its custody is this store, so a session's settled appends are acknowledged
        // before the next is admitted, and a long-lived session's replies never fill its live/unacknowledged record slots.
        inbox.AckSettled(request.Id, Verb.Append);
        var (receipt, refused) = inbox.Admit(envelope, owned: true);
        // The store's own refusals (backpressure, its owner gate) take no custody and are retried. Any other refusal, such as sequence-closed
        // for a replay of a reply delivered and collected, may have been taken: unconfirmed, never busy (#10727 review).
        if (receipt is null)
        {
            return refused is { } r && (r.StartsWith("backpressure:", StringComparison.Ordinal) || r == InboxStore.NotOwned)
                ? new(AnswerOutcome.Busy, r) : new(AnswerOutcome.Unconfirmed, refused ?? "inbox:refused");
        }
        // A retry of this key finds the first operation: its later envelope only conflicts. Anything else under a reused key is refused
        // without disclosing the first.
        if (receipt.State == IdentityConflict && !IsRetry(inbox, envelope)) { return Refused("identity-conflict"); }
        wake(request.Id);
        return Map(inbox.Outcome(key)?.Receipt ?? receipt);
    }

    // A retry of a reply already admitted: its retained outcome, read before the session's ownership, so one admitted before its session
    // ended is told target-ended, never not-owned (and resent elsewhere). The same sender, session and payload only; else refused undisclosed.
    // A reply with attachments is the same payload only re-encoded with the files it was first staged with (files, as for a live retry): its
    // digest then binds the words and the files; without them it is not known to be the same reply. Null for a request this store has not admitted.
    public ReplyResult? Replied(ReplyRequest request, string? peer, IReadOnlyList<InboxPromptFile>? files = null)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var key) || store() is not { } inbox || inbox.Sent(key) is not { } first) { return null; }
        var origin = request.Sender is { Owner: false } agent
            ? new Origin(OriginKind.Agent, peer ?? "local", agent.Id) : new Origin(OriginKind.Person, peer ?? "local", null);
        var attached = request.Attachments?.Count ?? 0;
        var bytes = attached == 0 ? Encoding.UTF8.GetBytes(request.Text ?? "")
            : files?.Count == attached ? InboxPrompt.Encode(request.Text ?? "", files) : null;
        if (bytes is null || first.Origin != origin || first.Fields.Verb != Verb.Append || first.Fields.Destination.LogicalSessionId != request.Id
            || first.Fields.ContentType != (attached == 0 ? "text/plain" : InboxPrompt.ContentType)
            || !first.Fields.PayloadDigest.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
        {
            return Refused("identity-conflict");
        }
        return inbox.Outcome(key) is { } outcome ? Map(outcome.Receipt) : null;
    }

    // Headless ask_user Q3: a person's answer to a form the session's keeper reported open (keeper.question), as an inbox Answer, never typed.
    // It is targeted (§2): addressed to that keeper's runtime epoch exactly, fenced on the turn and question it reported and owner revision 0,
    // and keyed, as a reply is, by its request on a stream of its own, so a retry reports the first operation. Its body is the form's content:
    // a JSON object of the fields given, an Other choice as its words (the adapter checks the names against the form's own fields).
    public AnswerResult Answer(AnswerRequest request, string? peer, Guid question, Guid epoch, string turn)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var key)) { return new(AnswerOutcome.Refused, "request must be a UUID"); }
        if (FormContent(request) is not { } bytes) { return new(AnswerOutcome.Refused, "answer:not-the-forms-fields"); }
        if (store() is not { } inbox) { return new(AnswerOutcome.Busy, "inbox:unavailable"); }
        var now = clock();
        var envelope = Envelope.Create(new(1, key, account, new(request.Id, AddressMode.Exact, epoch), key, 1, 1, Verb.Answer,
            MessageClass.Normal, Schedule.NextEligibleBoundary, turn, 0, question, "application/json", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes, now, null, key.ToString("D"), null, null), new Origin(OriginKind.Person, peer ?? "local", null));
        if (Envelope.Validate(envelope, account, now) is { } invalid) { return new(AnswerOutcome.Refused, invalid); }
        // §4: this host is the answer's sender and its custody is this store, so a session's settled answers are acknowledged before the next
        // is admitted; sequential questions reuse the session's two protected answer slots.
        inbox.AckSettled(request.Id, Verb.Answer);
        var (receipt, refused) = inbox.Admit(envelope, owned: true);
        if (receipt is null) { return new(AnswerOutcome.Busy, refused ?? "inbox:refused"); }
        if (receipt.State == IdentityConflict && !IsRetry(inbox, envelope)) { return new(AnswerOutcome.Refused, "identity-conflict"); }
        wake(request.Id);
        var mapped = Map(inbox.Outcome(key)?.Receipt ?? receipt);
        return new(mapped.Outcome, mapped.Reason);
    }

    // A retry of an answer already admitted: its retained outcome (§2), whether or not its form is still open or reported, so a lost response
    // is recovered rather than told stale. The same sender, session, form and fields only; anything else under that request is refused without
    // disclosing it. Null for a request this store has not admitted.
    public AnswerResult? Answered(AnswerRequest request, string? peer, Guid question)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var key) || store() is not { } inbox || inbox.Sent(key) is not { } first) { return null; }
        var bytes = FormContent(request);
        if (first.Origin != new Origin(OriginKind.Person, peer ?? "local", null) || first.Fields.Verb != Verb.Answer
            || first.Fields.Destination.LogicalSessionId != request.Id || first.Fields.QuestionId != question || bytes is null
            || !first.Fields.PayloadDigest.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
        {
            return new(AnswerOutcome.Refused, "identity-conflict");
        }
        if (inbox.Outcome(key) is not { } outcome) { return null; }
        var mapped = Map(outcome.Receipt);
        return new(mapped.Outcome, mapped.Reason);
    }

    // The answer's fields as the form's content; null for a text answer or none.
    static byte[]? FormContent(AnswerRequest request)
    {
        if (request.Text is not null || request.Fields is not { Count: > 0 } fields) { return null; }
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            foreach (var (name, value) in fields)
            {
                json.WritePropertyName(name);
                if (value.ValueKind == JsonValueKind.Array)
                {
                    json.WriteStartArray();
                    foreach (var item in value.EnumerateArray()) { Choice(json, item); }
                    json.WriteEndArray();
                }
                else { Choice(json, value); }
            }
            json.WriteEndObject();
        }
        return buffer.ToArray();
    }

    // A choice of Other ({"other": words}) is its words; anything else as given.
    static void Choice(Utf8JsonWriter json, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("other", out var other) && other.ValueKind == JsonValueKind.String) { json.WriteStringValue(other.GetString()); }
        else { value.WriteTo(json); }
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
        var (receipt, refused) = inbox.Admit(envelope, owned: true);
        if (receipt is null) { return new(AnswerOutcome.Busy, refused ?? "inbox:refused"); }
        // Two same-key calls that missed the retry lookup may fence different turns; the later one replays the first if caller and session match.
        if (receipt.State == IdentityConflict && !IsRetry(inbox, envelope)) { return Replay(inbox, key, session, origin) ?? Refused("identity-conflict"); }
        wake(session);
        return CancelOutcome(inbox.Outcome(key)?.Receipt ?? receipt);
    }

    // What a turn cancel's receipt tells its sender: also how a retry reports the first one's retained outcome (HostInboxDelivery.CancelRetry).
    public static ReplyResult CancelOutcome(Receipt receipt) => receipt switch
    {
        { Reconciling: true } or { State: CancelUnknown } => new(AnswerOutcome.Unconfirmed, "cancel-unknown"),
        { State: Cancelled } => new(AnswerOutcome.Delivered),
        { State: CancelRequested } => new(AnswerOutcome.Queued, ReplyResult.InboxQueued + "cancel-requested"),
        { State: AlreadyCompleted or TargetEnded or RejectedStale } r => new(AnswerOutcome.Stale, r.Reason ?? r.State.ToString()),
        var r => Refused(r.Reason ?? r.State.ToString()),
    };

    // The retained outcome of the turn cancel first admitted under this key by the same caller for the same session; null when it is not one.
    public static ReplyResult? Replay(InboxStore inbox, Guid key, string session, Origin origin) =>
        inbox.SentOutcome(key) is ({ Verb: Verb.CancelTurn, ExpectedTurnId: not null, Destination: { RuntimeEpoch: not null } to }, var first, var receipt)
            && string.Equals(to.LogicalSessionId, session, StringComparison.OrdinalIgnoreCase) && first == origin ? CancelOutcome(receipt) : null;

    // Everything its sender set matches but when it was made, which a later envelope always changes. Another sender, destination or text is not.
    // Nor is its class: the host decides urgency, and a retry after a lapsed grant, a restart or an upgrade may decide again. A retry admits
    // nothing, so it gets the first operation's receipt and the class the first was admitted with stands.
    static bool IsRetry(InboxStore inbox, Envelope env) => inbox.Sent(env.Fields.OperationId) is { } first && first.Origin == env.Origin &&
        first.Fields with { CreatedAt = default, Class = default } == env.Fields with { CreatedAt = default, Payload = default, Class = default };

    static ReplyResult Map(Receipt receipt) => receipt switch
    {
        { Reconciling: true } r => new(AnswerOutcome.Unconfirmed, r.Reason),
        // #10374 (Eng R8): a final receipt is never queued (its body is gone; the sender would wait for good). It is delivered only with
        // evidence the model got the text: a steer whose turn ran on to its own end, or a turn its own idle settled (it ran as its own
        // turn). Settled without that evidence (turn-settled, runtime-gone, steer-unconfirmed) is stale, with the reason, so the sender
        // sends it again: a duplicate beats a loss.
        { State: ProviderAdmitted, Reconciling: false, Reason: Receipt.SteerSettled } => new(AnswerOutcome.Delivered),
        { State: ProviderAdmitted, Reason: Receipt.SteerUnconfirmed } r => new(AnswerOutcome.Stale, r.Reason),
        { State: ProviderAdmitted or RuntimeIngested, Reason: Receipt.TurnSettled or Receipt.RuntimeGone } r => new(AnswerOutcome.Stale, r.Reason),
        { State: RuntimeIngested or Applied or Processed or AnswerResolved } => new(AnswerOutcome.Delivered),
        { State: ProviderAdmitted } => new(AnswerOutcome.Queued, ReplyResult.InboxQueued + "provider-admitted"),
        { State: Queued } r => new(AnswerOutcome.Queued, ReplyResult.InboxQueued + (r.Reason ?? "queued")),
        { State: TargetEnded or RejectedStale } r => new(AnswerOutcome.Stale, r.Reason ?? r.State.ToString()),
        var r => Refused(r.Reason ?? r.State.ToString()),
    };

    static ReplyResult Refused(string reason) => new(AnswerOutcome.Refused, reason);
}
