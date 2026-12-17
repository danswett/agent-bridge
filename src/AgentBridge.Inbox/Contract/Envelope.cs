using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentBridge.Inbox.Contract;

public enum OriginKind { Person, Agent, Host, Script }
public enum AddressMode { Exact, SuccessorAllowed }
public enum Verb { Append, Steer, CancelTurn, Answer, LaunchInstruction }
public enum MessageClass { Urgent, Normal, Expiring }
public enum Schedule { NextEligibleBoundary, NextTurn }
public sealed record Origin(OriginKind Kind, string Host, string? Session);
public sealed record Destination(string LogicalSessionId, AddressMode Mode, Guid? RuntimeEpoch);

// Sender-set fields (§2). There is deliberately no origin field: a body can never assert who sent it.
public sealed record EnvelopeFields(int Version, Guid OperationId, string Account, Destination Destination,
    Guid StreamId, long StreamEpoch, long SenderSequence, Verb Verb, MessageClass Class, Schedule Schedule,
    string? ExpectedTurnId, long? ExpectedOwnerRevision, Guid? QuestionId, string ContentType,
    int OriginalUtf8Length, string PayloadDigest, ReadOnlyMemory<byte> Payload, DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt, string CorrelationId, string? ReplyTo, Guid? Supersedes, Guid? RequestId = null);

public sealed record Envelope
{
    Envelope(EnvelopeFields fields, Origin origin, string fingerprint) => (Fields, Origin, Fingerprint) = (fields, origin, fingerprint);
    public EnvelopeFields Fields { get; }
    public Origin Origin { get; }
    public string Fingerprint { get; }
    public DateTimeOffset? AcceptedAt { get; init; }
    public bool IsTargeted => Fields.Verb is Verb.Steer or Verb.CancelTurn or Verb.Answer;

    // Origin comes only from the authenticated transport; the payload is copied, never normalized; the fingerprint omits only AcceptedAt.
    public static Envelope Create(EnvelopeFields body, Origin authenticatedOrigin)
    {
        var (f, o) = (body with { Payload = body.Payload.ToArray() }, authenticatedOrigin);
        object?[] parts = [o.Kind, o.Host, o.Session, f.Version, f.OperationId, f.Account, f.Destination.LogicalSessionId, f.Destination.Mode,
            f.Destination.RuntimeEpoch, f.StreamId, f.StreamEpoch, f.SenderSequence, f.Verb, f.Class, f.Schedule, f.ExpectedTurnId,
            f.ExpectedOwnerRevision, f.QuestionId, f.ContentType, f.OriginalUtf8Length, f.PayloadDigest, Digest(f.Payload.Span),
            f.CreatedAt.UtcTicks, f.ExpiresAt?.UtcTicks, f.CorrelationId, f.ReplyTo, f.Supersedes, f.RequestId];
        var text = string.Concat(parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture) is { } s ? $"{s.Length}:{s};" : "-;"));
        return new(f, o, Digest(Encoding.UTF8.GetBytes(text)));
    }


    public static string? Validate(Envelope e, string receivingAccount, DateTimeOffset now)
    {
        var (f, expiring) = (e.Fields, e.Fields.Class == MessageClass.Expiring);
        return f.Version != 1 ? "unsupported-version"
            : !(Enum.IsDefined(e.Origin.Kind) && Enum.IsDefined(f.Destination.Mode) && Enum.IsDefined(f.Verb) && Enum.IsDefined(f.Class) && Enum.IsDefined(f.Schedule)) ? "undefined-enum"
            : f.OperationId == Guid.Empty || f.StreamId == Guid.Empty || f.StreamEpoch < 1 || f.SenderSequence < 1 || string.IsNullOrEmpty(f.Destination.LogicalSessionId) ? "invalid-identity"
            : f.Account != receivingAccount ? "account-mismatch"
            : f.Verb == Verb.Answer && e.Origin.Kind != OriginKind.Person ? "answer-requires-person"
            : (f.Verb == Verb.LaunchInstruction) != (f.RequestId is not null) || f.RequestId is not null && f.Destination.RuntimeEpoch is not null ? "launch-request-id"
            : f.Destination.RuntimeEpoch is null && (e.IsTargeted || f.Destination.Mode == AddressMode.Exact && f.Verb != Verb.LaunchInstruction)
                ? "runtime-epoch-required"
            : e.IsTargeted && (string.IsNullOrEmpty(f.ExpectedTurnId) || f.ExpectedOwnerRevision is null or < 0) ? "fence-required"
            : (f.Verb == Verb.Answer) != (f.QuestionId is not null) ? "question-id"
            : expiring != (f.ExpiresAt is not null) || expiring && f.Verb != Verb.Append ? "expiry-notice-only"
            : f.Payload.Length > 256 * 1024 || f.OriginalUtf8Length != f.Payload.Length
                || !f.PayloadDigest.Equals(Digest(f.Payload.Span), StringComparison.OrdinalIgnoreCase) ? "payload-mismatch"
            : !System.Text.Unicode.Utf8.IsValid(f.Payload.Span) ? "invalid-utf8"
            : now - f.CreatedAt > TimeSpan.FromHours(21) ? "submission-window-ended"
            : f.CreatedAt - now > TimeSpan.FromHours(1) ? "clock-skew" : null;
    }
    static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
