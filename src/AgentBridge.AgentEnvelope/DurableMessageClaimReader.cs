using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.AgentEnvelope;

// Unwired logical import only: JSON is never signing input or proof of current authority.
public static class DurableMessageClaimReader
{
    public const int MaxJsonBytes = 16_384;
    static readonly string[] WrapperMembers = ["claimSigningVersion", "claim"];
    static readonly string[] ClaimMembers = ["binding", "principal", "dataSha256", "action"];
    static readonly string[] BindingMembers =
        ["account", "senderHost", "senderPrincipal", "targetHost", "targetSession", "targetInstance", "request", "version"];
    static readonly string[] PrincipalMembers =
        ["machine", "add", "session", "instance", "credential", "agent", "launcher", "kind", "identity"];

    public static DurableMessageClaim Parse(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaxJsonBytes) { throw new EnvelopeException(Refusal.TooLarge, "claim-wrapper"); }
        using var doc = StrictJson.Parse(utf8, "claim-wrapper");
        var root = StrictJson.Object(doc.RootElement, "claim-wrapper");
        if (!root.TryGetProperty("claimSigningVersion", out var version) || !Number(version, "2"))
        { throw new CapsuleException("signing-version"); }
        StrictJson.Members(root, WrapperMembers, WrapperMembers, "claim-wrapper");
        var c = Object(root.GetProperty("claim"), ClaimMembers, "claim");
        var b = Object(c.GetProperty("binding"), BindingMembers, "binding");
        var p = Object(c.GetProperty("principal"), PrincipalMembers, "principal");
        var requestText = S(b, "request");
        if (!Number(b.GetProperty("version"), "1") ||
            !Guid.TryParseExact(requestText, "D", out var request) || request.ToString("D") != requestText)
        { throw new CapsuleException("binding"); }
        if (p.GetProperty("identity").ValueKind != JsonValueKind.Null) { throw new CapsuleException("principal"); }
        var claim = new DurableMessageClaim(
            new(S(b, "account"), S(b, "senderHost"), S(b, "senderPrincipal"), S(b, "targetHost"),
                S(b, "targetSession"), S(b, "targetInstance"), request, 1),
            new(S(p, "machine"), S(p, "add"), S(p, "session"), S(p, "instance"), Optional(p, "credential")!,
                S(p, "agent"), Optional(p, "launcher")!, S(p, "kind"), Identity: null),
            S(c, "dataSha256"), S(c, "action"));
        // Share every semantic bound with the byte codec, rather than a second drifting validator.
        _ = DurableMessageClaimBytes.Encode(claim);
        return claim;
    }

    static JsonElement Object(JsonElement value, string[] members, string where)
    {
        var obj = StrictJson.Object(value, where);
        StrictJson.Members(obj, members, members, where);
        return obj;
    }

    static string S(JsonElement obj, string name) => StrictJson.String(obj.GetProperty(name), name);
    static string? Optional(JsonElement obj, string name) =>
        obj.GetProperty(name).ValueKind == JsonValueKind.Null ? null : S(obj, name);
    static bool Number(JsonElement value, string spelling) =>
        value.ValueKind == JsonValueKind.Number && value.GetRawText() == spelling;
}
