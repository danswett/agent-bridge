using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using AgentBridge.Roster;
using Xunit;

public sealed partial class AccountKeyTests
{
    static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
    static JsonObject ManifestBody => JsonNode.Parse(Text(V["manifest"]!, "body"))!.AsObject();
    static byte[] ManifestHash(byte[] wrapper) => SHA256.HashData(AccountKeyManifest.Parse(wrapper).Bytes);
    static void ManifestRefuses(string code, Func<VerifiedAccountKeyManifest> action)
    {
        VerifiedAccountKeyManifest? returned = null;
        Assert.Equal(code, Assert.Throws<AccountKeyException>(() => { returned = action(); }).Code);
        Assert.Null(returned);
    }

    sealed class ManifestWorld : IDisposable
    {
        readonly ECDsa signer;
        readonly bool webauthn;
        public readonly List<Entry> Entries = [];
        public readonly RosterVerifier Roster;
        public TimeSpan Now;
        public ManifestWorld(bool webauthn = false)
        {
            this.webauthn = webauthn;
            var point = Hex(V["manifest"]!, "public");
            var d = new byte[32]; d[^1] = 3;
            signer = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d,
                Q = new ECPoint { X = point[1..33], Y = point[33..] } });
            Roster = new(Context().Account, Context().Generation, () => Now) { AcceptHostSign = true };
            var device = new JsonObject { ["id"] = Context().Recipient, ["dh"] = Codec.Base64Url(RecipientPoint),
                ["sign"] = Codec.Base64Url(point), ["signAlg"] = "p256-sha256-der",
                ["presence"] = webauthn ? "webauthn" : "key", ["kind"] = "app", ["platform"] = "windows", ["name"] = "test" };
            if (webauthn) device["webauthn"] = new JsonObject { ["rpId"] = "example.com", ["credentialId"] = "AQ",
                ["key"] = Codec.Base64Url(point), ["attested"] = false, ["backupEligible"] = false };
            Add(new JsonObject { ["v"] = 1, ["op"] = "genesis", ["account"] = Roster.Account,
                ["generation"] = Roster.Generation, ["seq"] = 0, ["by"] = Context().Recipient,
                ["at"] = "2026-12-02T00:00:00Z", ["device"] = device, ["approval"] = new JsonObject { ["method"] = "genesis" } });
        }
        public byte[] Sign(byte[] bytes) => P256.Normalize(signer.SignData(bytes, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));
        public Assertion Uv(byte[] bytes, string role)
        {
            var data = new byte[37]; SHA256.HashData(Utf8("example.com")).CopyTo(data, 0); data[32] = 5;
            var client = Utf8(new JsonObject { ["type"] = "webauthn.get",
                ["challenge"] = Codec.Base64Url(Presence.Challenge(role, bytes)), ["origin"] = "https://example.com" }.ToJsonString());
            return new(data, client, Sign([.. data, .. SHA256.HashData(client)]));
        }
        public void Add(JsonObject body)
        {
            var bytes = Utf8(body.ToJsonString());
            var e = Entry.Parse(Utf8(Entry.Canonical(bytes, Sign(Entry.SignedBy(bytes)),
                uvBy: webauthn ? Uv(bytes, "by") : null)));
            Assert.Equal(Verdict.Accepted, Assert.Single(Roster.Offer(e)).Verdict); Entries.Add(e);
        }
        public void Rename() => Add(new JsonObject { ["v"] = 1, ["op"] = "rename", ["account"] = Roster.Account,
            ["generation"] = Roster.Generation, ["seq"] = Entries.Count, ["by"] = Context().Recipient,
            ["at"] = "2026-12-02T00:00:01Z", ["prev"] = new JsonArray(Codec.Base64Url(Entries[^1].Hash)),
            ["target"] = new JsonObject { ["id"] = Context().Recipient, ["add"] = Codec.Base64Url(Entries[0].Hash) }, ["name"] = "renamed" });
        public string AddDevice(bool host)
        {
            var b = JsonNode.Parse(Entries[0].BodyBytes)!.AsObject();
            var d = b["device"]!; var point = Sealed[38..103]; var id = Codec.Hex(SHA256.HashData(point).AsSpan(0, 16));
            d["id"] = id; d["dh"] = Codec.Base64Url(point); d["kind"] = host ? "host" : "app";
            if (host) foreach (var name in new[] { "sign", "signAlg", "presence" }) d.AsObject().Remove(name);
            b["op"] = "add"; b["seq"] = Entries.Count; b["prev"] = new JsonArray(Codec.Base64Url(Entries[^1].Hash));
            b["approval"] = new JsonObject { ["method"] = "code", ["transcript"] = Codec.Base64Url(new byte[32]) };
            Add(b); return id;
        }
        public void RemoveSelf() => Add(new JsonObject { ["v"] = 1, ["op"] = "remove", ["account"] = Roster.Account,
            ["generation"] = Roster.Generation, ["seq"] = Entries.Count, ["by"] = Context().Recipient,
            ["at"] = "2026-12-02T00:00:02Z", ["prev"] = new JsonArray(Codec.Base64Url(Entries[^1].Hash)),
            ["target"] = new JsonObject { ["id"] = Context().Recipient, ["add"] = Codec.Base64Url(Entries[0].Hash) },
            ["keep"] = new JsonArray() });
        public RosterVerifier Snapshot()
        {
            var r = new RosterVerifier(Roster.Account, Roster.Generation, () => TimeSpan.Zero);
            Assert.All(r.Offer(Entries), o => Assert.Equal(Verdict.Accepted, o.Verdict)); return r;
        }
        public byte[] Manifest(byte[]? previous = null, Action<JsonObject>? edit = null, string? role = null)
        {
            var b = ManifestBody; b["heads"] = new JsonArray(Roster.Heads.Select(h => (JsonNode?)JsonValue.Create(Codec.Base64Url(h))).ToArray());
            b["previous"] = Codec.Base64Url(previous ?? new byte[32]); edit?.Invoke(b);
            var bytes = Utf8(OrderRecord.Canonical(b));
            return Utf8(PersonCommand.Canonical(bytes, Sign(AccountKeyManifest.Signed(bytes)),
                webauthn || role is not null ? Uv(bytes, role ?? "account-key") : null));
        }
        public void Dispose() => signer.Dispose();
    }

    [Fact]
    public void Manifest_vectors_replay_canonical_body_signature_hash_and_presence_bytes()
    {
        foreach (var m in new[] { V["manifest"]!, V["successor"]!["manifest"]! })
        {
            var parsed = AccountKeyManifest.Parse(Utf8(Text(m, "wrapper")));
            Assert.Equal(Utf8(Text(m, "body")), parsed.Bytes); Assert.Equal(Hex(m, "sig"), parsed.Sig);
            Assert.Equal(Hex(m, "signed"), AccountKeyManifest.Signed(parsed.Bytes));
            Assert.True(P256.Verify(Hex(m, "public"), AccountKeyManifest.Signed(parsed.Bytes), parsed.Sig));
            Assert.Equal(Hex(m, "presenceChallenge"), Presence.Challenge("account-key", parsed.Bytes));
            Assert.Equal(Commitment, parsed.Commitment);
        }
        Assert.Equal(Hex(V["context"]!, "manifestHash"), ManifestHash(Utf8(Text(V["manifest"]!, "wrapper"))));
        Assert.Equal(Hex(V["successor"]!, "manifestHash"), ManifestHash(Utf8(Text(V["successor"]!["manifest"]!, "wrapper"))));
    }

    [Fact]
    public void Manifest_parsing_refuses_ambiguous_json_schema_encodings_signatures_and_sizes_in_order()
    {
        using var w = new ManifestWorld();
        var good = w.Manifest(); var root = JsonNode.Parse(good)!.AsObject();
        byte[] Body(string text) { var r = root.DeepClone(); r["body"] = Codec.Base64Url(Utf8(text)); return Utf8(r.ToJsonString()); }
        void No(string code, byte[] input) => ManifestRefuses(code, () => AccountKeyManifest.Verify(input, w.Roster, ManifestHash(good)));
        var body = Encoding.UTF8.GetString(AccountKeyManifest.Parse(good).Bytes);
        No("json", [0xef, 0xbb, 0xbf, .. good]); No("json", [0xff]); No("json", Utf8("{"));
        No("duplicate-member", Utf8("{\"body\":\"x\",\"\\u0062ody\":\"y\"}"));
        No("json", Utf8("{\"bad\":\"\\ud800\"}"));
        No("json", Utf8("{\"bad\":" + new string('[', 17) + "0" + new string(']', 17) + "}"));
        No("duplicate-member", Body(body.Replace("\"v\":1", "\"v\":1,\"v\":1")));
        No("version", Body(body.Replace("\"v\":1", "\"v\":1.0")));
        No("version", Body(body.Replace("\"v\":1", "\"v\":1e0")));
        No("canonical", Body(" " + body)); No("canonical", Body(body.Replace("account", "\\u0061ccount")));
        No("unknown-member", Body(body.Replace("\"v\":1", "\"extra\":0,\"v\":1")));
        No("missing-member", Body(body.Replace("\"v\":1", "\"v\":1").Replace("\"account\":\"12345\",", "")));
        foreach (var (field, value, code) in new (string, JsonNode?, string)[] {
            ("account", "1\n", "account"), ("by", new string('A', 32), "id"), ("epoch", "00", "id"),
            ("generation", "00", "id"), ("commitment", "AA", "length"), ("previous", "==", "base64"),
            ("heads", new JsonArray(), "count"), ("heads", new JsonArray("AA"), "length"),
            ("heads", new JsonArray(Codec.Base64Url(new byte[32]), Codec.Base64Url(new byte[32])), "order") })
        { var b = JsonNode.Parse(body)!; b[field] = value; No(code, Body(OrderRecord.Canonical(b))); }
        void Wrapper(string code, Action<JsonObject> edit)
        { var r = root.DeepClone().AsObject(); edit(r); No(code, Utf8(r.ToJsonString())); }
        Wrapper("unknown-member", r => r["cosig"] = "AA"); Wrapper("missing-member", r => r.Remove("sig"));
        Wrapper("base64", r => r["body"] = Text(r, "body") + "=");
        Wrapper("der", r => r["sig"] = "AA"); Wrapper("value", r => r["uv"] = new JsonObject());
        var rs = P256.ReadDer(AccountKeyManifest.Parse(good).Sig)!.Value;
        var order = System.Numerics.BigInteger.Parse("0ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551",
            System.Globalization.NumberStyles.HexNumber);
        Wrapper("high-s", r => r["sig"] = Codec.Base64Url(P256.Der(rs.R, order - rs.S)));
        Wrapper("der", r => r["sig"] = Codec.Base64Url([.. AccountKeyManifest.Parse(good).Sig, 0]));
        Wrapper("size", r => r["body"] = Codec.Base64Url(new byte[8192]));
        No("size", new byte[65537]);
    }

    [Fact]
    public void Only_authenticated_current_person_manifests_extending_the_protected_pin_are_admitted()
    {
        using var w = new ManifestWorld();
        var genesis = w.Manifest(); var pin = ManifestHash(genesis); var past = w.Snapshot();
        Assert.Equal(pin, AccountKeyManifest.Verify(genesis, w.Roster, pin).Hash);
        ManifestRefuses("pin", () => AccountKeyManifest.Verify(genesis, w.Roster, null));
        ManifestRefuses("history", () => AccountKeyManifest.Verify(genesis, w.Roster, new byte[32]));
        foreach (var (field, value, code) in new[] { ("account", "12346", "account"),
            ("generation", new string('5', 32), "generation"), ("by", new string('0', 32), "signer") })
            ManifestRefuses(code, () => AccountKeyManifest.Verify(w.Manifest(edit: b => b[field] = value), w.Roster, pin));
        var corrupt = JsonNode.Parse(genesis)!;
        var sig = AccountKeyManifest.Parse(genesis).Sig; sig[10] ^= 1; corrupt["sig"] = Codec.Base64Url(sig);
        ManifestRefuses("signature", () => AccountKeyManifest.Verify(Utf8(corrupt.ToJsonString()), w.Roster, pin));
        ManifestRefuses("presence", () => AccountKeyManifest.Verify(w.Manifest(role: "command"), w.Roster, pin));
        w.Rename(); var middle = w.Manifest(pin); var midPast = w.Snapshot();
        w.Rename(); var latest = w.Manifest(ManifestHash(middle));
        ManifestRefuses("heads", () => AccountKeyManifest.Verify(genesis, w.Roster, pin));
        var reads = new List<string>();
        byte[]? History(string id) { reads.Add(id); return middle; }
        var admitted = AccountKeyManifest.Verify(latest, w.Roster, pin, History, [past, midPast]);
        Assert.Equal(ManifestHash(latest), admitted.Hash); Assert.Equal(Commitment, admitted.Commitment);
        Assert.Equal([Codec.Hex(ManifestHash(middle).AsSpan(0, 16))], reads);
        ManifestRefuses("history", () => AccountKeyManifest.Verify(latest, w.Roster, pin));
        foreach (var unavailable in new Exception[] { new IOException(), new UnauthorizedAccessException(),
            new TimeoutException(), new OperationCanceledException(), new ObjectDisposedException("history") })
            ManifestRefuses("history", () => AccountKeyManifest.Verify(latest, w.Roster, pin, _ => throw unavailable));
        ManifestRefuses("history", () => AccountKeyManifest.Verify(latest, w.Roster, pin, _ => genesis, [past]));
        var substitution = w.Manifest(pin, b => { b["epoch"] = new string('5', 32);
            b["heads"] = new JsonArray(Codec.Base64Url(midPast.Heads[0])); });
        ManifestRefuses("history", () => AccountKeyManifest.Verify(latest, w.Roster, pin, _ => substitution, [midPast]));
        ManifestRefuses("history", () => AccountKeyManifest.Verify(latest, w.Roster, pin, _ => middle));
        var invalid = JsonNode.Parse(middle)!; var badSig = AccountKeyManifest.Parse(middle).Sig;
        badSig[10] ^= 1; invalid["sig"] = Codec.Base64Url(badSig);
        ManifestRefuses("signature", () => AccountKeyManifest.Verify(latest, w.Roster, pin,
            _ => Utf8(invalid.ToJsonString()), [past, midPast]));
        var parsedMiddle = AccountKeyManifest.Parse(middle);
        var invalidPresence = Utf8(PersonCommand.Canonical(parsedMiddle.Bytes, parsedMiddle.Sig, w.Uv(parsedMiddle.Bytes, "command")));
        ManifestRefuses("presence", () => AccountKeyManifest.Verify(latest, w.Roster, pin,
            _ => invalidPresence, [past, midPast]));
        var fork = w.Manifest(new byte[32]);
        ManifestRefuses("history", () => AccountKeyManifest.Verify(fork, w.Roster, pin));
        ManifestRefuses("heads", () => AccountKeyManifest.Verify(latest, w.Roster, pin,
            _ => { w.Rename(); return middle; }, [past, midPast]));
    }

    [Fact]
    public void Hosts_probationary_and_removed_issuers_are_never_current_authority()
    {
        foreach (var host in new[] { false, true })
        {
            using var w = new ManifestWorld(); var pin = ManifestHash(w.Manifest());
            var id = w.AddDevice(host);
            ManifestRefuses(host ? "signer" : "probation", () =>
                AccountKeyManifest.Verify(w.Manifest(edit: b => b["by"] = id), w.Roster, pin));
        }
        using var removed = new ManifestWorld(); var old = ManifestHash(removed.Manifest()); removed.RemoveSelf();
        ManifestRefuses("signer", () => AccountKeyManifest.Verify(removed.Manifest(old), removed.Roster, old));
    }

    [Fact]
    public void A_signer_colliding_with_a_host_key_in_another_branch_has_no_authority()
    {
        using var w = new ManifestWorld(); var pin = ManifestHash(w.Manifest()); var by = w.AddDevice(false);
        var b = JsonNode.Parse(w.Entries[1].BodyBytes)!.AsObject(); var d = b["device"]!.AsObject();
        var hostDh = Hex(V["successor"]!, "sealed")[38..103]; var hostSign = Sealed[38..103];
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256,
            D = [.. new byte[31], 1], Q = new ECPoint { X = hostSign[1..33], Y = hostSign[33..] } });
        var proof = key.SignData(Framing.F(Framing.Label("agent-bridge host key binding v1"),
            Framing.Utf8(w.Roster.Account), Framing.Utf8(w.Roster.Generation), hostDh), HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
        foreach (var name in new[] { "sign", "signAlg", "presence" }) d.Remove(name);
        d["kind"] = "host"; d["dh"] = Codec.Base64Url(hostDh); d["id"] = Codec.Hex(SHA256.HashData(hostDh).AsSpan(0, 16));
        d["hostSign"] = Codec.Base64Url(hostSign); d["hostSignAlg"] = "p256-sha256-der"; d["hostSignProof"] = Codec.Base64Url(P256.Normalize(proof));
        b["v"] = 2; w.Add(b); w.Now = TimeSpan.FromHours(73);
        ManifestRefuses("host-key", () => AccountKeyManifest.Verify(w.Manifest(pin, body => body["by"] = by), w.Roster, pin));
    }

    [Fact]
    public void Webauthn_presence_is_bound_to_account_key_role_and_exact_body()
    {
        using var w = new ManifestWorld(webauthn: true);
        var good = w.Manifest(); var pin = ManifestHash(good);
        Assert.Equal(pin, AccountKeyManifest.Verify(good, w.Roster, pin).Hash);
        ManifestRefuses("presence", () => AccountKeyManifest.Verify(w.Manifest(role: "command"), w.Roster, pin));
        var r = JsonNode.Parse(good)!; r.AsObject().Remove("uv");
        ManifestRefuses("presence", () => AccountKeyManifest.Verify(Utf8(r.ToJsonString()), w.Roster, pin));
        r = JsonNode.Parse(w.Manifest(edit: b => b["epoch"] = new string('5', 32)))!;
        r["uv"] = JsonNode.Parse(good)!["uv"]!.DeepClone();
        ManifestRefuses("presence", () => AccountKeyManifest.Verify(Utf8(r.ToJsonString()), w.Roster, pin));
    }
}
