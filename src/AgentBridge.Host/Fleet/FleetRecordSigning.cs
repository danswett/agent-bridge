using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Host.Fleet;

public static class FleetRecordSigning
{
    public const string Context = "agent-bridge fleet registry v1";

    static readonly string[] Signature = ["sig"];
    static readonly string[] Signatures = ["sig", RosterMetadataSignature.Member];

    public static byte[] CanonicalBytes(JsonElement record) => CanonicalBytes(record, Signature);

    // `skip` names the top-level members a signature leaves out: the signatures themselves.
    static byte[] CanonicalBytes(JsonElement record, string[] skip)
    {
        if (record.ValueKind != JsonValueKind.Object) { throw new InvalidDataException("bad-record"); }
        return JsonSerializer.SerializeToUtf8Bytes(Sort(record, []), ProtocolJson.Options);

        JsonNode? Sort(JsonElement value, string?[] path)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var members = value.EnumerateObject().ToArray();
                if (members.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != members.Length)
                { throw new InvalidDataException("bad-record"); }
                return new JsonObject(members.Where(p => path.Length != 0 || !skip.Contains(p.Name)).OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => KeyValuePair.Create(p.Name, Sort(p.Value, [.. path, p.Name]))));
            }
            return value.ValueKind switch
            {
                JsonValueKind.Array => new JsonArray(value.EnumerateArray().Select(v => Sort(v, [.. path, null])).ToArray()),
                JsonValueKind.String => JsonValue.Create(value.GetString()),
                JsonValueKind.Number when value.TryGetInt64(out var n) => JsonValue.Create(n),
                JsonValueKind.Number when path is ["sessions", null, "contextUse", "percent"] && value.TryGetDouble(out var percent)
                    && double.IsFinite(percent) && percent is >= 0 and <= 100 => JsonValue.Create(value.Clone()),
                JsonValueKind.True or JsonValueKind.False => JsonValue.Create(value.GetBoolean()),
                JsonValueKind.Null => null,
                _ => throw new InvalidDataException("bad-record"),
            };
        }
    }

    public static byte[] SignedBytes(JsonElement record) => Framing.F(Framing.Label(Context), CanonicalBytes(record));

    // #8996: `sig` over a record carrying metadata covers its base; `msig` covers the whole record under its own context.
    public const string MetadataContext = "agent-bridge fleet registry metadata v1";
    public static byte[] BaseBytes(JsonElement record) => SignedBytes(RosterMetadataSignature.Base(record));
    public static byte[] MetadataBytes(JsonElement record) => Framing.F(Framing.Label(MetadataContext), CanonicalBytes(record, Signatures));

    // #9130: the launch group is the first producer (#8996), through SignExisting.
    public static JsonElement SignWithMetadata(JsonElement record, Func<byte[], byte[]> signer)
    {
        if (!RosterMetadataSignature.Carries(record)) { return Sign(record, signer); }
        var result = JsonNode.Parse(record.GetRawText())!.AsObject();
        result["sig"] = Codec.Base64Url(P256.Normalize(signer(BaseBytes(record))));
        result[RosterMetadataSignature.Member] = Codec.Base64Url(P256.Normalize(signer(MetadataBytes(record))));
        return JsonSerializer.SerializeToElement(result, ProtocolJson.Options);
    }

    public static bool VerifyMetadata(JsonElement record, byte[] hostSign) =>
        VerifyMember(record, RosterMetadataSignature.Member, hostSign, MetadataBytes);

    public static JsonElement Sign(JsonElement record, Func<byte[], byte[]> signer)
    {
        var result = JsonNode.Parse(record.GetRawText())!.AsObject();
        result["sig"] = Codec.Base64Url(P256.Normalize(signer(SignedBytes(record))));
        return JsonSerializer.SerializeToElement(result, ProtocolJson.Options);
    }

    public static JsonElement SignExisting(JsonElement record, string profile)
    {
        if (OperatingSystem.IsWindows())
        {
            try { using var key = HostSignKey.OpenExisting(profile); return SignWithMetadata(record, key.Sign); }
            catch (InvalidDataException e) when (e.Message == "missing-key") { }
        }
        return JsonSerializer.Deserialize<JsonElement>(CanonicalBytes(record));
    }

    // Schema, roster authority, freshness and replay ordering belong to the reader.
    public static bool Verify(JsonElement record, byte[] hostSign) => VerifyMember(record, "sig", hostSign, SignedBytes);

    static bool VerifyMember(JsonElement record, string member, byte[] hostSign, Func<JsonElement, byte[]> signed)
    {
        if (record.ValueKind != JsonValueKind.Object || !P256.IsPoint(hostSign)
            || !record.TryGetProperty(member, out var sig) || sig.ValueKind != JsonValueKind.String) { return false; }
        if (!Codec.TryBase64Url(sig.GetString()!, out var der) || P256.ReadDer(der) is not { } rs || !P256.IsLowS(rs.S)) { return false; }
        try { return P256.Verify(hostSign, signed(record), der); }
        catch (InvalidDataException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}
