using System.Security.Cryptography;
using AgentBridge.Roster;
namespace AgentBridge.AgentEnvelope;

// The sender of a lite envelope: an agent session's AP1 credential, on a host whose account id
// and relay device key (`Add`, 32 bytes as base64url) the relay has bound to it.
public sealed record LiteSender(string Account, string Machine, string Add, string Session, string Instance, string Credential, string Agent, string Launcher,
    string Kind = "agent", string? Identity = null);

public sealed record LiteTarget(string Machine, string Session, string Instance);

// Why Check refused a lite envelope; each has its own code. The envelope library's own codes
// (lifetime, signature, data) still apply to what it checks.
public static class LiteRefusal
{
    public const string Markers = "lite-markers";
    public const string Account = "lite-account";
    public const string Action = "lite-action";
    public const string OEligible = "lite-oeligible";
}

// AP5-lite (#728, slice L2): the temporary, own-agents-only profile of the AP4 envelope. There is
// no roster, so nothing binds a generation or a head to the sender: a lite envelope carries fixed
// all-zero markers instead, which can never be a real roster generation, and so can never verify
// in the roster path (RequireRoster). Only session.reply, same account, provenance unknown. Library only.
public static class LiteProfile
{
    public const string Generation = "00000000000000000000000000000000";
    public static readonly string Head = Codec.Base64Url(new byte[32]);
    public const string Action = "session.reply";
    // The lookup of a request's outcome (docs/protocol/agent-lite.md "Receipt lookup", #3875): the same markers and signature as
    // a reply, with the existing `session.read` action (nothing else uses it in the lite profile), empty data. A receiver answers it from its replay memory and never delivers anything.
    public const string ReceiptAction = "session.read";
    public const int MaxClockSkewSeconds = 5;

    public static byte[] Seal(LiteSender sender, LiteTarget target, string request, ReadOnlySpan<byte> data, long nowSeconds, IEnvelopeSigner signer, int lifetimeSeconds = EnvelopeBody.MaxLifetimeSeconds) =>
        SealAs(Action, sender, target, request, data, nowSeconds, signer, lifetimeSeconds);

    public static byte[] SealReceipt(LiteSender sender, LiteTarget target, string request, long nowSeconds, IEnvelopeSigner signer, int lifetimeSeconds = EnvelopeBody.MaxLifetimeSeconds) =>
        SealAs(ReceiptAction, sender, target, request, [], nowSeconds, signer, lifetimeSeconds);

    // A long send (u69 PR2b): the data travels apart (a relay blob) and only its SHA-256, base64url, is signed.
    public static byte[] SealHashed(LiteSender sender, LiteTarget target, string request, string dataSha256, long nowSeconds, IEnvelopeSigner signer, int lifetimeSeconds = EnvelopeBody.MaxLifetimeSeconds)
    {
        if (!Codec.TryBase64Url(dataSha256, out var hash) || hash.Length != 32) { throw new EnvelopeException(Refusal.Data, "dataSha256"); }
        return SealAs(Action, sender, target, request, dataSha256, nowSeconds, signer, lifetimeSeconds);
    }

    static byte[] SealAs(string action, LiteSender sender, LiteTarget target, string request, ReadOnlySpan<byte> data, long nowSeconds, IEnvelopeSigner signer, int lifetimeSeconds) =>
        SealAs(action, sender, target, request, EnvelopeBody.HashOf(data), nowSeconds, signer, lifetimeSeconds);

    static byte[] SealAs(string action, LiteSender sender, LiteTarget target, string request, string dataSha256, long nowSeconds, IEnvelopeSigner signer, int lifetimeSeconds)
    {
        if (lifetimeSeconds is < 1 or > EnvelopeBody.MaxLifetimeSeconds) { throw new EnvelopeException(Refusal.Lifetime, "expiresAt"); }
        var body = new EnvelopeBody(
            request, sender.Account, Generation, [Head],
            new AgentPrincipal(sender.Machine, sender.Add, sender.Session, sender.Instance, sender.Credential, sender.Agent, sender.Launcher, sender.Kind, sender.Identity),
            new AgentChain(request, nowSeconds, null, 1, 1, [new ChainSender(sender.Account, sender.Machine, sender.Kind == "script" ? sender.Identity ?? "" : sender.Session)]),
            new AgentProvenance(null, OEligible.No, null),
            action,
            new AgentTarget(sender.Account, target.Machine, target.Session, target.Instance),
            dataSha256, nowSeconds, nowSeconds + lifetimeSeconds);
        return Envelope.Seal(body, signer);
    }

    // What a receiver does with a lite envelope before acting on it. `senderPoint` is the
    // pinned key of the device the sender's `principal.add` names (the caller resolves it); `data`
    // is the text the signature must bind. Throws EnvelopeException on any refusal.
    public static VerifiedEnvelope Check(UnverifiedEnvelope envelope, ReadOnlySpan<byte> senderPoint, string receiverAccount, ReadOnlySpan<byte> data, long nowSeconds) =>
        CheckAs(Action, envelope, senderPoint, receiverAccount, data, nowSeconds);

    // The same checks for a receipt lookup: its own action, and data that must bind the empty string.
    public static VerifiedEnvelope CheckReceipt(UnverifiedEnvelope envelope, ReadOnlySpan<byte> senderPoint, string receiverAccount, long nowSeconds) =>
        CheckAs(ReceiptAction, envelope, senderPoint, receiverAccount, [], nowSeconds);

    // A long send's checks: every Check but the data, which the receiver has not fetched yet, so the body must sign this hash
    // (base64url SHA-256) instead; the receiver fetches the data later and delivers it only if it hashes to the same.
    public static VerifiedEnvelope CheckHashed(UnverifiedEnvelope envelope, ReadOnlySpan<byte> senderPoint, string receiverAccount, string dataSha256, long nowSeconds)
    {
        var verified = CheckAs(Action, envelope, senderPoint, receiverAccount, nowSeconds);
        if (!Codec.TryBase64Url(dataSha256, out var given) || given.Length != 32 || !Codec.TryBase64Url(verified.Body.DataSha256, out var signed)
            || !CryptographicOperations.FixedTimeEquals(given, signed)) { throw new EnvelopeException(Refusal.Data, "dataSha256"); }
        return verified;
    }

    static VerifiedEnvelope CheckAs(string action, UnverifiedEnvelope envelope, ReadOnlySpan<byte> senderPoint, string receiverAccount, ReadOnlySpan<byte> data, long nowSeconds)
    {
        var verified = CheckAs(action, envelope, senderPoint, receiverAccount, nowSeconds);
        if (!verified.Body.BindsData(data)) { throw new EnvelopeException(Refusal.Data, "dataSha256"); }
        return verified;
    }

    static VerifiedEnvelope CheckAs(string action, UnverifiedEnvelope envelope, ReadOnlySpan<byte> senderPoint, string receiverAccount, long nowSeconds)
    {
        var b = envelope.Body;
        if (!IsLite(b)) { throw new EnvelopeException(LiteRefusal.Markers, "generation"); }
        if (b.Account != receiverAccount || b.Target.Account != receiverAccount) { throw new EnvelopeException(LiteRefusal.Account, "account"); }
        if (b.Action != action) { throw new EnvelopeException(LiteRefusal.Action, "action"); }
        if (b.Provenance.OEligible != OEligible.No || b.Provenance.Origins is not null) { throw new EnvelopeException(LiteRefusal.OEligible, "provenance"); }
        var verified = envelope.Verify(senderPoint, nowSeconds);
        if (b.IssuedAt > nowSeconds + MaxClockSkewSeconds) { throw new EnvelopeException(Refusal.Lifetime, "issuedAt"); }
        return verified;
    }

    public static bool IsLite(EnvelopeBody b) => b.Generation == Generation && b.Heads.Count == 1 && b.Heads[0] == Head;

    // The roster path's check of a body's generation and heads: a lite envelope's markers are not
    // a real generation, so it never passes.
    public static void RequireRoster(EnvelopeBody b, string currentGeneration, IReadOnlyCollection<string> knownHeads)
    {
        if (IsLite(b) || b.Generation != currentGeneration || !b.Heads.All(knownHeads.Contains)) { throw new EnvelopeException(Refusal.Value, "generation"); }
    }
}
