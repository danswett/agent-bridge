using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Roster;

namespace AgentBridge.App.Core;

public sealed record VerifiedAccountKeyManifest(byte[] BodyBytes, byte[] Hash, byte[] Commitment,
    string Epoch, string By);

// No storage or sync caller. Roster snapshots must be independently pinned/verified and stable
// for this call; pinnedHash is protected accepted state or an authenticated peer anchor.
public static class AccountKeyManifest
{
    internal sealed record Parsed(byte[] Bytes, byte[] Sig, Assertion? Uv, string Account,
        string Generation, string By, string Epoch, byte[] Commitment, IReadOnlyList<byte[]> Heads, byte[] Previous);
    static void Refuse(string code) => throw new AccountKeyException(code);
    internal static byte[] Signed(byte[] body) =>
        Framing.F(Framing.Label("agent-bridge account key manifest v1"), body);
    static bool Equal(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);
    static bool SameHeads(IReadOnlyList<byte[]> a, IReadOnlyList<byte[]> b) =>
        a.Count == b.Count && a.Where((h, i) => !Equal(h, b[i])).Any() == false;

    internal static Parsed Parse(byte[] wrapper)
    {
        if (wrapper.Length > 65536) Refuse("size");
        using var outer = StrictJson.Parse(wrapper, "manifest");
        var (bytes, sig, uv) = SignedObject.Parse(outer.RootElement, "manifest");
        using var doc = StrictJson.Parse(bytes, "body");
        var b = StrictJson.Object(doc.RootElement, "body");
        SignedObject.Version(b);
        string[] fields = ["account", "by", "commitment", "epoch", "generation", "heads", "previous", "v"];
        StrictJson.Members(b, fields, fields, "body");
        string Text(string name) => StrictJson.String(b.GetProperty(name), $"body.{name}");
        string Id(string name) => Codec.IsId(Text(name)) ? Text(name) : throw new AccountKeyException("id");
        byte[] Hash(string name) => Codec.FromBase64Url(Text(name), 32, $"body.{name}");
        var account = Text("account");
        if (account.Length is 0 or > 20 || account.Any(c => c is < '0' or > '9')) Refuse("account");
        var by = Id("by"); var commitment = Hash("commitment"); var epoch = Id("epoch");
        var generation = Id("generation"); var heads = EntryBody.Hashes(b.GetProperty("heads"), "body.heads", 1, 4);
        var previous = Hash("previous");
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new { account, by, commitment = Text("commitment"),
            epoch, generation, heads = heads.Select(h => Codec.Base64Url(h)), previous = Text("previous"), v = 1 });
        if (!Equal(bytes, canonical)) Refuse("canonical");
        return new(bytes, sig, uv, account, generation, by, epoch, commitment, heads, previous);
    }

    static int ActivePerson(RosterVerifier roster, string by)
    {
        if (roster.State.ActiveAdd(by) is not { } add || !roster.Graph[add].Body.Device!.IsPerson)
            throw new AccountKeyException("signer");
        if (roster.OnProbation(add) || roster.Held.Contains(by)) Refuse("probation");
        return add;
    }

    static byte[] Authenticate(Parsed m, RosterVerifier roster)
    {
        if (m.Account != roster.Account) Refuse("account");
        if (m.Generation != roster.Generation) Refuse("generation");
        if (!SameHeads(m.Heads, roster.Heads)) Refuse("heads");
        var add = ActivePerson(roster, m.By);
        var device = roster.Graph[add].Body.Device!;
        if (!P256.Verify(device.Sign!, Signed(m.Bytes), m.Sig)) Refuse("signature");
        if (PresenceProof.Check(m.Bytes, device, "account-key", m.Uv) is { } refusal) Refuse(refusal);
        if (roster.SignerKeyCollides(add)) Refuse("host-key");
        return roster.Graph[add].Hash.ToArray();
    }

    // History lookup uses the shortened locator, but authenticates the FULL linked body hash.
    // null or an I/O failure means unavailable, never permission to replace a pin.
    public static VerifiedAccountKeyManifest Verify(byte[] wrapper, RosterVerifier roster, byte[]? pinnedHash,
        Func<string, byte[]?>? readHistory = null, IReadOnlyList<RosterVerifier>? historicalRosters = null)
    {
        try
        {
            var current = Parse(wrapper);
            var issuer = Authenticate(current, roster);
            if (pinnedHash is not { Length: 32 }) throw new AccountKeyException("pin");
            var pin = pinnedHash.ToArray();
            var hash = SHA256.HashData(current.Bytes);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var m = current; var link = hash;
            while (!Equal(link, pin))
            {
                if (!seen.Add(Codec.Hex(link)) || m.Previous.All(b => b == 0)) Refuse("history");
                link = m.Previous;
                if (Equal(link, pin)) break;
                byte[]? predecessor;
                try { predecessor = readHistory?.Invoke(Codec.Hex(link.AsSpan(0, 16))); }
                catch (IOException) { throw new AccountKeyException("history"); }
                catch (UnauthorizedAccessException) { throw new AccountKeyException("history"); }
                catch (TimeoutException) { throw new AccountKeyException("history"); }
                catch (OperationCanceledException) { throw new AccountKeyException("history"); }
                catch (ObjectDisposedException) { throw new AccountKeyException("history"); }
                if (predecessor is null) throw new AccountKeyException("history");
                m = Parse(predecessor);
                if (!Equal(SHA256.HashData(m.Bytes), link)) Refuse("history");
                var past = new[] { roster }.Concat(historicalRosters ?? []).FirstOrDefault(r =>
                    r.Account == roster.Account && r.Generation == roster.Generation && SameHeads(m.Heads, r.Heads));
                if (past is null || m.Heads.Any(h => !roster.Holds(h))) throw new AccountKeyException("history");
                Authenticate(m, past);
            }
            if (!SameHeads(current.Heads, roster.Heads)) Refuse("heads");
            var now = ActivePerson(roster, current.By);
            if (!Equal(issuer, roster.Graph[now].Hash)) Refuse("signer");
            if (roster.SignerKeyCollides(now)) Refuse("host-key");
            return new(current.Bytes, hash, current.Commitment, current.Epoch, current.By);
        }
        catch (RosterFormatException e) { throw new AccountKeyException(e.Code); }
    }
}
