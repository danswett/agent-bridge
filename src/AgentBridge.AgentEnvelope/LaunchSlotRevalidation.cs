using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Roster;

namespace AgentBridge.AgentEnvelope;

// Remote launch slot revalidation (docs/design/native-launcher-remote-slot.md, S3 row 1): the target's signed challenge and the
// source's signed answer. Codec and peer-operation contract only: no dispatcher, relay or host handler uses it yet.
public sealed record LaunchSlotSubject(string Account, string SourceHost, string Session, string Credential, int Pid, DateTimeOffset StartedAt);
public sealed record LaunchSlotBinding(string Account, string SourceHost, string TargetHost, Guid RequestId, string BindingSha256,
    Guid GrantId, LaunchSlotSubject Subject);
public sealed record LaunchSlotChallenge(LaunchSlotBinding Binding, long Generation, Guid AttemptId, string Nonce,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);
public sealed record LaunchSlotAnswer(LaunchSlotChallenge Challenge, DateTimeOffset CheckedAt, string Result);
public sealed record LaunchSlotSigned(string Body, string Signature);

public static class LaunchSlotRevalidation
{
    // Host-peer-only; never a local agent or script operation.
    public const string PeerOperation = "fleet.launch.revalidate";
    public const string ChallengeKind = "launch.slot.challenge";
    public const string AnswerKind = "launch.slot.answer";
    public const string ChallengeDomain = "agent-bridge launch slot challenge v1";
    public const string AnswerDomain = "agent-bridge launch slot answer v1";
    public const int MaxBodyBytes = 2048;
    public static readonly TimeSpan MaxWindow = TimeSpan.FromSeconds(10);
    public static readonly IReadOnlyList<string> Results = ["live", "caller-ended", "policy", "kill-switch", "unavailable"];
    const string Where = "launch-slot";
    const string StartedFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
    const long MaxMilliseconds = 253_402_300_799_999;
    static readonly string[] ChallengeMembers = ["v", "kind", "account", "sourceHost", "targetHost", "requestId", "bindingSha256",
        "grantId", "generation", "subject", "attemptId", "nonce", "issuedAt", "expiresAt"];
    static readonly string[] AnswerMembers = [.. ChallengeMembers, "checkedAt", "result"];
    static readonly string[] SubjectMembers = ["account", "sourceHost", "session", "credential", "processInstance"];
    static readonly string[] ProcessMembers = ["pid", "startedAt"];

    public static string NewNonce() => Codec.Base64Url(RandomNumberGenerator.GetBytes(32));

    public static LaunchSlotSigned SealChallenge(LaunchSlotChallenge challenge, IEnvelopeSigner targetSigner) =>
        Valid(challenge) && Span(challenge) ? SealRaw(Encode(challenge), ChallengeDomain, targetSigner)
            : throw new ArgumentException(Where, nameof(challenge));

    public static LaunchSlotSigned SealAnswer(LaunchSlotAnswer answer, IEnvelopeSigner sourceSigner) =>
        Valid(answer) && Span(answer.Challenge) ? SealRaw(Encode(answer), AnswerDomain, sourceSigner)
            : throw new ArgumentException(Where, nameof(answer));

    // Source side: signed by the bound target's key, naming exactly the forwarded request's binding, inside its window.
    public static LaunchSlotChallenge VerifyChallenge(LaunchSlotSigned signed, ReadOnlySpan<byte> targetHostSign,
        LaunchSlotBinding expected, DateTimeOffset now)
    {
        var raw = Open(signed, targetHostSign, ChallengeDomain);
        var challenge = Read(raw, o => ReadChallenge(o, ChallengeMembers, ChallengeKind));
        Canonical(raw, Encode(challenge));
        if (challenge.Binding != expected) { throw new EnvelopeException(Refusal.Target, Where); }
        return InWindow(challenge, now) ? challenge : throw new EnvelopeException(Refusal.Lifetime, Where);
    }

    // Target side: signed by the bound source's key and repeating the pending challenge field for field (with canonical bytes,
    // byte for byte), checked within the window and not in the future.
    public static LaunchSlotAnswer VerifyAnswer(LaunchSlotSigned signed, ReadOnlySpan<byte> sourceHostSign,
        LaunchSlotChallenge pending, DateTimeOffset now)
    {
        var raw = Open(signed, sourceHostSign, AnswerDomain);
        var answer = Read(raw, o => new LaunchSlotAnswer(ReadChallenge(o, AnswerMembers, AnswerKind), Time(o, "checkedAt"), Str(o, "result")));
        if (!Valid(answer)) { throw new EnvelopeException(Refusal.Value, Where); }
        Canonical(raw, Encode(answer));
        if (answer.Challenge != pending) { throw new EnvelopeException(Refusal.Target, Where); }
        return InWindow(answer, now) ? answer : throw new EnvelopeException(Refusal.Lifetime, Where);
    }

    // issuedAt <= now < expiresAt within a positive window of at most 10 s. No skew grace: clock disagreement fails closed.
    public static bool InWindow(LaunchSlotChallenge challenge, DateTimeOffset now) =>
        Span(challenge) && challenge.IssuedAt <= now && now < challenge.ExpiresAt;

    public static bool InWindow(LaunchSlotAnswer answer, DateTimeOffset now) => InWindow(answer.Challenge, now)
        && answer.Challenge.IssuedAt <= answer.CheckedAt && answer.CheckedAt <= now;

    static bool Span(LaunchSlotChallenge c) => c.ExpiresAt > c.IssuedAt && c.ExpiresAt - c.IssuedAt <= MaxWindow;

    // Unchecked, so tests can sign refused bodies.
    internal static LaunchSlotSigned SealRaw(byte[] body, string domain, IEnvelopeSigner signer) =>
        new(Codec.Base64Url(body), Codec.Base64Url(P256.Normalize(signer.Sign(Framing.F(Framing.Label(domain), body)))));

    static byte[] Open(LaunchSlotSigned signed, ReadOnlySpan<byte> key, string domain)
    {
        if (signed?.Body is not { } body || signed.Signature is not { } signature) { throw new EnvelopeException(Refusal.Missing, Where); }
        if (body.Length > MaxBodyBytes * 4 / 3 + 4) { throw new EnvelopeException(Refusal.TooLarge, Where); }
        if (!Codec.TryBase64Url(body, out var raw) || signature.Length > 96 || !Codec.TryBase64Url(signature, out var der))
        { throw new EnvelopeException(Refusal.Base64, Where); }
        if (raw.Length is < 1 or > MaxBodyBytes) { throw new EnvelopeException(Refusal.TooLarge, Where); }
        if (!P256.IsPoint(key)) { throw new EnvelopeException(Refusal.Point, Where); }
        EnvelopeChecks.CheckSignatureShape(der, Where);
        return P256.Verify(key, Framing.F(Framing.Label(domain), raw), der) ? raw : throw new EnvelopeException(Refusal.Signature, Where);
    }

    static void Canonical(byte[] raw, byte[] encoded)
    {
        if (!raw.AsSpan().SequenceEqual(encoded)) { throw new EnvelopeException(Refusal.NonCanonical, Where); }
    }

    static T Read<T>(byte[] raw, Func<JsonElement, T> read)
    {
        using var doc = StrictJson.Parse(raw, Where);
        return read(StrictJson.Object(doc.RootElement, Where));
    }

    static LaunchSlotChallenge ReadChallenge(JsonElement o, string[] members, string kind)
    {
        StrictJson.Members(o, members, members, Where);
        if (StrictJson.Integer(o.GetProperty("v"), Where) != 1) { throw new EnvelopeException(Refusal.Version, Where); }
        if (Str(o, "kind") != kind) { throw new EnvelopeException(Refusal.Action, Where); }
        var s = StrictJson.Object(o.GetProperty("subject"), Where);
        StrictJson.Members(s, SubjectMembers, SubjectMembers, Where);
        var p = StrictJson.Object(s.GetProperty("processInstance"), Where);
        StrictJson.Members(p, ProcessMembers, ProcessMembers, Where);
        var pid = StrictJson.Integer(p.GetProperty("pid"), Where);
        if (pid > int.MaxValue || !DateTime.TryParseExact(Str(p, "startedAt"), StartedFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var started))
        { throw new EnvelopeException(Refusal.Value, Where); }
        var challenge = new LaunchSlotChallenge(new(Str(o, "account"), Str(o, "sourceHost"), Str(o, "targetHost"), Id(o, "requestId"),
            Str(o, "bindingSha256"), Id(o, "grantId"), new(Str(s, "account"), Str(s, "sourceHost"), Str(s, "session"),
                Str(s, "credential"), (int)pid, new DateTimeOffset(started, TimeSpan.Zero))),
            StrictJson.Integer(o.GetProperty("generation"), Where), Id(o, "attemptId"), Str(o, "nonce"), Time(o, "issuedAt"), Time(o, "expiresAt"));
        return Valid(challenge) ? challenge : throw new EnvelopeException(Refusal.Value, Where);
    }

    static string Str(JsonElement o, string name) => StrictJson.String(o.GetProperty(name), Where);
    static Guid Id(JsonElement o, string name) =>
        Guid.TryParseExact(Str(o, name), "D", out var id) ? id : throw new EnvelopeException(Refusal.Value, Where);
    static DateTimeOffset Time(JsonElement o, string name) => StrictJson.Integer(o.GetProperty(name), Where) is var ms and <= MaxMilliseconds
        ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : throw new EnvelopeException(Refusal.Value, Where);

    static bool Valid(LaunchSlotAnswer? a) => a is not null && Valid(a.Challenge) && Millis(a.CheckedAt) && Results.Contains(a.Result);
    static bool Valid(LaunchSlotChallenge? c) => c?.Binding is { Subject: { } s } b && EnvelopeChecks.IsAccountId(b.Account)
        && Codec.IsId(b.SourceHost) && Codec.IsId(b.TargetHost) && b.SourceHost != b.TargetHost && b.RequestId != Guid.Empty
        && Digest(b.BindingSha256) && s.Account == b.Account && s.SourceHost == b.SourceHost
        && Text(s.Session) && Text(s.Credential) && s.Pid > 0 && s.StartedAt.Offset == TimeSpan.Zero
        // A grantless (Phase 1) launch is the all-zero grant at generation 0; a granted one is generation 1 or more.
        && (b.GrantId == Guid.Empty ? c.Generation == 0 : c.Generation is > 0 and <= StrictJson.MaxInteger)
        && c.AttemptId != Guid.Empty && c.AttemptId != b.RequestId
        && Digest(c.Nonce) && Millis(c.IssuedAt) && Millis(c.ExpiresAt);

    // 32 bytes as canonical unpadded base64url: SHA-256 digests and the 256-bit nonce.
    static bool Digest(string? s) => s is { Length: 43 } && Codec.TryBase64Url(s, out var bytes) && bytes.Length == 32;
    // Session and credential ids: 1..128 characters that need no JSON escaping in any encoder.
    static bool Text(string? s) => s is { Length: > 0 and <= 128 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
    static bool Millis(DateTimeOffset t) => t.Offset == TimeSpan.Zero && t.UtcTicks % TimeSpan.TicksPerMillisecond == 0
        && t.ToUnixTimeMilliseconds() >= 0;

    internal static byte[] Encode(LaunchSlotChallenge challenge) => Write(challenge, null);
    internal static byte[] Encode(LaunchSlotAnswer answer) => Write(answer.Challenge, answer);

    static byte[] Write(LaunchSlotChallenge c, LaunchSlotAnswer? a)
    {
        var (b, s) = (c.Binding, c.Binding.Subject);
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("kind", a is null ? ChallengeKind : AnswerKind);
            w.WriteString("account", b.Account);
            w.WriteString("sourceHost", b.SourceHost);
            w.WriteString("targetHost", b.TargetHost);
            w.WriteString("requestId", b.RequestId.ToString("D"));
            w.WriteString("bindingSha256", b.BindingSha256);
            w.WriteString("grantId", b.GrantId.ToString("D"));
            w.WriteNumber("generation", c.Generation);
            w.WriteStartObject("subject");
            w.WriteString("account", s.Account);
            w.WriteString("sourceHost", s.SourceHost);
            w.WriteString("session", s.Session);
            w.WriteString("credential", s.Credential);
            w.WriteStartObject("processInstance");
            w.WriteNumber("pid", s.Pid);
            w.WriteString("startedAt", s.StartedAt.UtcDateTime.ToString(StartedFormat, CultureInfo.InvariantCulture));
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteString("attemptId", c.AttemptId.ToString("D"));
            w.WriteString("nonce", c.Nonce);
            w.WriteNumber("issuedAt", c.IssuedAt.ToUnixTimeMilliseconds());
            w.WriteNumber("expiresAt", c.ExpiresAt.ToUnixTimeMilliseconds());
            if (a is not null)
            {
                w.WriteNumber("checkedAt", a.CheckedAt.ToUnixTimeMilliseconds());
                w.WriteString("result", a.Result);
            }
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }
}
