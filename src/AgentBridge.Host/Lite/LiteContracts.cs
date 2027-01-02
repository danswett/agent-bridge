using AgentBridge.AgentEnvelope;

namespace AgentBridge.Host.Lite;

// AP5-lite (#728) shared contracts: the one file every lite slice (L2b, L3, L4, L5, L6, L7, L8) codes against.
public enum LiteKind { Delivered, Refused, Undeliverable, Unconfirmed, Off, Pending, Queued }
// Code = receiver's refusal code when Refused; Attention = the receiver's lane-stopped note. NothingSent: the sending host refused
// before anything left it, so a reply marker may be withdrawn; false (the default) means a receiver may have answered after keys were typed (#5910).
public sealed record LiteOutcome(LiteKind Kind, string? Code, string Request, string? Attention = null)
{
    public bool NothingSent { get; init; }
    public DateTimeOffset? At { get; init; }
    public Guid? ReplyTo { get; init; }
    // e-s: whole seconds until the target's update deadline, only on a send held pending host-updating (inbox-contract §7.2).
    public int? RetryAfter { get; init; }
    // #8536: LiteDoorbell's code when the receiver says the target gets no doorbell; null otherwise or from an older receiver.
    public string? Doorbell { get; init; }
    // The files the sending host read and hashed for this send, for its audit row only; never on the wire.
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<LiteFile>? Files { get; init; }
}
public sealed record LiteSendInput(string Machine, string Session, string Text, long? SentAt = null, string Priority = "normal", string? Reason = null, string? Request = null, string? Topic = null, Guid? ReplyTo = null) // Text max 4096 chars
{
    // send --role (#6866, R2b): the seat this send was resolved through, so the relay route can have the put admitted by that seat.
    public RoleSeatPut? Seat { get; init; }
    // Agent attachments (S1, LiteAttachments): full paths of files to send with the text, to a headless session here or on another machine present now.
    public IReadOnlyList<string> Files { get; init; } = [];
    // agent.send --expects-reply: a receiver refusal then reads unconfirmed to the caller, so its record is kept for a receipt lookup.
    public bool ExpectsReply { get; init; }
}
// Holder: the seat holder's full session id, which the relay admits against; the put still routes to its node.
public sealed record RoleSeatPut(string RoleId, int Epoch, string Holder);
public interface ILiteMode { bool On { get; } long KillEpoch { get; } void TurnOff(string why); void RaiseEpoch(long epoch); } // wraps L1 settings; never turns itself ON from a peer
public sealed record LitePeer(string DeviceId, byte[] SignPoint, string Name);           // SignPoint = peer's 65-byte P-256 agent signing point, pinned
public interface ILitePeers { bool TryFind(string deviceId, out LitePeer peer); IReadOnlyList<LitePeer> All(); }  // L2b implements
public sealed record LiteDelivery(bool Typed, string? Code)
{
    public LiteKind? Outcome { get; init; }
    public bool MayHaveTyped { get; init; } // a replier refusal not proven NoKeysSent: still acks refused, but its receipt and rate never treat it as untyped (#3891)
    public DateTimeOffset? At { get; init; }
    // Set only by the lane's queued, which follows its protected payload and journal flush; Claude's own queue is memory only.
    public bool Durable { get; init; }
    // #7468: set only by a receipt probe for a relay-held body, from the digest its relay envelope verified with.
    public string? DataSha256 { get; init; }
    // The lane's Offer took this attempt's body against its journal record (HMAC), so the durable record answers for this body (#7458).
    // Never an inbox, legacy typed or refused path: their pending or queued says nothing about the body the lane holds.
    public bool LaneBody { get; init; }
    // #8536: LiteDoorbell's code for the canonical session the typed or lane path used (a node id resolved, a replay's bound target), read
    // when the deliverer routed it (#8562 review): before the keys for a typed send, as the lane took the offer. Inbox mail has none.
    // Why it went where it went, not what it came to, so it stays out of equality.
    public string? Doorbell { get; init; }
    public bool Equals(LiteDelivery? other) => other is not null && Typed == other.Typed && Code == other.Code && Outcome == other.Outcome
        && MayHaveTyped == other.MayHaveTyped && At == other.At && Durable == other.Durable && LaneBody == other.LaneBody;
    public override int GetHashCode() => HashCode.Combine(Typed, Code, Outcome, MayHaveTyped, At, Durable, LaneBody);
}
internal interface ILiteReplayQuery
{
    Task<LiteDelivery> QueryAsync(VerifiedEnvelope envelope, string text, CancellationToken ct);
    // With the files the message named (LiteAttachments); a query that takes none refuses them.
    // #10727 review: held (another attempt has the id's lease), it never admits to an inbox. A lane query never admits or re-delivers it at all.
    Task<LiteDelivery> QueryAsync(VerifiedEnvelope envelope, string text, IReadOnlyList<LiteFile> files, CancellationToken ct, bool held = false) =>
        files.Count == 0 ? QueryAsync(envelope, text, ct) : Task.FromResult(new LiteDelivery(false, LiteAttachments.Unsupported));
}
// What a receiver adds to a delivery acknowledgement when its host stopped lane delivery: "lane delivery stopped: <reason> since <t>".
internal interface ILiteAttention { string? Attention { get; } }
// The doorbell-off codes a receipt may carry; a sender passes on only these, never free text from a peer.
public static class LiteDoorbell
{
    public const string Unproven = AgentBridge.Protocol.RosterDoorbell.ReaderUnproven;
    public static bool IsCode(string? code) => code == Unproven;
}
public interface ILiteDeliver // L5 implements; L4 default stub returns (false, "notReplyTarget")
{
    Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct);
    // With the files the message named (LiteAttachments): already in this host's store under the sender. A deliverer that takes none refuses them.
    Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, IReadOnlyList<LiteFile> files, CancellationToken ct) =>
        files.Count == 0 ? DeliverAsync(envelope, text, ct) : Task.FromResult(new LiteDelivery(false, LiteAttachments.Unsupported));
}
public interface ILiteSender { Task<LiteOutcome> SendAsync(AgentCredential caller, LiteSendInput input, CancellationToken ct); }
// A receipt lookup's answer (docs/protocol/agent-lite.md "Receipt lookup", #3875): the receiver's recorded outcome of the first attempt, or `unknown`
// (no record, or the lookup itself failed: Code then starts "lookup:"). Only an answered receipt can say `refused`.
public sealed record LiteReceiptReply(string Outcome, string? Code, string Request);
// The receiver's durable record of a request it holds (the lane's journal or the mailbox row: Eng, Dec 14): what it became, for the
// principal that sent it to that target, for as long as that record is kept. Null: not held there (unknown).
public interface ILiteReceiptRecord { LiteDelivery? Recorded(VerifiedEnvelope envelope); }
public interface ILiteReceipts { Task<LiteReceiptReply?> ReceiptAsync(AgentCredential caller, string request, CancellationToken ct); }  // L3 implements; L7 calls
