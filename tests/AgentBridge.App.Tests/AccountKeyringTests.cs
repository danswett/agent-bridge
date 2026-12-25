using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using AgentBridge.Roster;
using Xunit;

public sealed class AccountKeyringTests
{
    const string Account = "12345";

    // tests/fixtures/account-keyring-p1.json: rows written by pwa/js/account-keyring.js.
    static readonly JsonNode V = JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "account-keyring-p1.json")))!;
    static string T(JsonNode? n) => n!.GetValue<string>();

    static byte[] PwaManifest() => Convert.FromHexString(T(V["served"]!.AsArray().Single(r => T(r!["kind"]) == "manifest")!["body"]));

    [Fact]
    public void A_manifest_that_is_not_canonical_or_names_another_account_is_refused()
    {
        var body = PwaManifest();
        Assert.NotNull(AccountKeyring.ReadManifest(body, Account));
        Assert.Null(AccountKeyring.ReadManifest(body, "999"));
        var loose = JsonNode.Parse(body)!.ToJsonString(new() { WriteIndented = true });
        Assert.Null(AccountKeyring.ReadManifest(Encoding.UTF8.GetBytes(loose), Account));
        Assert.Null(AccountKeyring.ReadManifest("{\"v\":\"p1\"}"u8.ToArray(), Account));
        Assert.Null(AccountKeyring.ReadManifest([0xff, 0xfe], Account));
    }

    [Fact]
    public void Pwa_written_manifest_reads_and_encodes_here_byte_for_byte()
    {
        var body = PwaManifest();
        var m = AccountKeyring.ReadManifest(body, Account)!;
        Assert.Equal(body, AccountKeyring.EncodeManifest(m));
        Assert.Equal(T(V["manifestHash"]), AccountKeyring.ManifestHash(m));
        Assert.Equal(T(V["addHash"]), AccountKeyring.AddHash(Convert.FromHexString(T(V["devices"]![1]!["point"]))));
        Assert.Equal(m.Commitment, Codec.Base64Url(AccountKey.KeyCommitment(Convert.FromHexString(T(V["epochKey"])),
            new(Account, AccountKeyring.Generation, T(V["epoch"])))));
    }

    // A pending entry with an escaped lone surrogate is dropped, as the web app drops it, rather than
    // making the whole manifest unreadable.
    [Fact]
    public void A_pending_entry_with_a_lone_surrogate_is_dropped_not_the_manifest()
    {
        var m = AccountKeyring.ReadManifest(PwaManifest(), Account)!;
        var bad = AccountKeyring.EncodeManifest(m with { Pending = [new(new string('a', 32), "\ud800")] });
        Assert.Contains("\\ud800", Encoding.UTF8.GetString(bad));

        var read = AccountKeyring.ReadManifest(bad, Account);
        Assert.NotNull(read);
        Assert.Empty(read!.Pending);
        Assert.Equal(1, read.Dropped);
    }
}
