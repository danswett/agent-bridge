using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Roster;

namespace AgentBridge.App.Core;

public sealed record P1Pending(string Id, string Dh);
public sealed record P1Manifest(string Account, string Epoch, string Commitment,
    IReadOnlyList<string> Holders, IReadOnlyList<P1Pending> Pending, int Dropped = 0);

// The account key's Phase 1 grantless keying (account-key.md §6), ported from
// pwa/js/account-keyring.js. Trust is the relay's same-account person admission.
public static class AccountKeyring
{
    public const string ManifestKind = "manifest", KeywrapKind = "keywrap", ManifestId = "p1";
    public const int MaxHolders = 64, MaxPending = 16;
    public static readonly string Generation = new('0', 32);
    static byte[] Label(string name) => Framing.Label($"agent-bridge account p1 {name} v1");

    // The kept value is the 16-byte epoch followed by the 32-byte epoch key; a create's candidate,
    // stored before its manifest is published, has a trailing 0x01 until the manifest is seen.
    public static string StoreKey(string account) => $"account-key-p1:{account}";

    public static string AddHash(byte[] dh) => Codec.Hex(SHA256.HashData(Framing.F(Label("add"), dh)));

    // Only the fields that never change, so moving an id from pending to holders needs no rewrap.
    public static string ManifestHash(P1Manifest m) => Codec.Hex(SHA256.HashData(Framing.F(Label("manifest"),
        Framing.Utf8(m.Account), Convert.FromHexString(m.Epoch), Codec.FromBase64Url(m.Commitment, 32, "commitment"))));

    public static byte[] EncodeManifest(P1Manifest m) => Encoding.UTF8.GetBytes(OrderRecord.Canonical(new JsonObject
    {
        ["v"] = "p1", ["account"] = m.Account, ["epoch"] = m.Epoch, ["commitment"] = m.Commitment,
        ["holders"] = new JsonArray([.. m.Holders.Select(h => (JsonNode?)JsonValue.Create(h))]),
        ["pending"] = new JsonArray([.. m.Pending.Select(p => (JsonNode?)new JsonObject { ["id"] = p.Id, ["dh"] = p.Dh })]),
    }));

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static string Keys(JsonObject o) => string.Join(",", o.Select(p => p.Key).Order(StringComparer.Ordinal));

    // The manifest as stored, or null if it is not one this account can use. A pending entry whose
    // point is not its id's is dropped, not fatal: holders drop it on their next pass (§6 Flow 3).
    public static P1Manifest? ReadManifest(byte[]? bytes, string account)
    {
        if (bytes is null) return null;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            if (OrderRecord.ParseKeeping(bytes) is not JsonObject v || Keys(v) != "account,commitment,epoch,holders,pending,v") return null;
            if (Text(v["v"]) != "p1" || Text(v["account"]) != account || Text(v["epoch"]) is not { } epoch || !Codec.IsId(epoch)) return null;
            if (Text(v["commitment"]) is not { } commitment || !Codec.TryBase64Url(commitment, out var c) || c.Length != 32) return null;
            if (v["holders"] is not JsonArray h || h.Count is < 1 or > MaxHolders) return null;
            var holders = h.Select(Text).ToList();
            if (holders.Any(id => id is null || !Codec.IsId(id)) || holders.Distinct().Count() != holders.Count) return null;
            if (v["pending"] is not JsonArray pending || pending.Count > MaxPending) return null;
            if (!pending.All(p => p is JsonObject o && Keys(o) == "dh,id")) return null;
            if (OrderRecord.Canonical(v) != text) return null;
            var valid = new List<P1Pending>();
            foreach (var p in pending)
            {
                if (Text(p!["id"]) is not { } id || !Codec.IsId(id) || holders.Contains(id) || valid.Any(q => q.Id == id)) continue;
                if (Text(p["dh"]) is not { } dh || !Codec.TryBase64Url(dh, out var point) || point.Length != 65
                    || !P256.IsPoint(point) || Codec.Hex(SHA256.HashData(point).AsSpan(0, 16)) != id) continue;
                valid.Add(new(id, dh));
            }
            return new(account, epoch, commitment, holders!, valid, pending.Count - valid.Count);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException
            or System.Text.Json.JsonException or DecoderFallbackException or OrderRecordException) { return null; }
    }
}
