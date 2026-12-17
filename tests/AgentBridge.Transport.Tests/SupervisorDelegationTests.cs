using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentBridge.Transport.Tests;

public partial class SupervisorDelegationTests : IDisposable
{
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    readonly World world = new() { AccountId = "7" };
    readonly RosterVerifier roster = new("7", RosterFixture.Generation, () => TimeSpan.Zero) { AcceptHostSign = true };
    readonly MemoryRosterStore storage = new();
    readonly ECDsa supervisor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly byte[] challenge = RandomNumberGenerator.GetBytes(32);
    string Host => world.Id("H");

    public SupervisorDelegationTests()
    {
        world.Genesis(); world.AddHostV2("H", "G", "H", "G");
        var body = JsonNode.Parse(world["H"].Body)!;
        body["device"]!["hostSignProof"] = Codec.Base64Url(World.Keys("H").Sign.Sign(
            HostKey.Binding("7", RosterFixture.Generation, World.Keys("H").Dh.Public)));
        var host = world["H"] with { Body = RosterFixture.Bytes(body) };
        Assert.All(roster.Offer([world.Entry("G"), Entry.Parse(Encoding.UTF8.GetBytes(host.Wire))]),
            result => Assert.Equal(Verdict.Accepted, result.Verdict));
    }

    public void Dispose() => supervisor.Dispose();

    byte[] SupervisorPoint()
    {
        var q = supervisor.ExportParameters(false).Q;
        return [0x04, .. q.X!, .. q.Y!];
    }

    SupervisorDelegation Delegation(long lease = 3, string scope = SupervisorDelegation.InboxTransport, long? notAfter = null) =>
        Sign(new SupervisorDelegation("7", roster.Generation, Host, lease, SupervisorPoint(), scope,
            notAfter ?? Now.AddMinutes(30).ToUnixTimeSeconds(), []));
    static SupervisorDelegation Sign(SupervisorDelegation record, string signer = "H") =>
        record with { Signature = World.Keys(signer).Sign.Sign(record.SigningBytes()) };
    SupervisorEpochNotice Notice(long lease, string signer = "H")
    {
        var notice = new SupervisorEpochNotice("7", roster.Generation, Host, lease, []);
        return notice with { Signature = World.Keys(signer).Sign.Sign(notice.SigningBytes()) };
    }
    SupervisorEpochStore Epochs() => new(storage, NullLogger<SupervisorEpochStore>.Instance);
    byte[] Proof(SupervisorDelegation record, byte[] nonce) =>
        supervisor.SignData(record.PossessionBytes(nonce), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    static void Code(string code, Action verify) =>
        Assert.Equal(code, Assert.Throws<SupervisorDelegationException>(verify).Code);
    void Refused(string code, SupervisorDelegation record, long epoch = 3, RosterVerifier? trusted = null) =>
        Code(code, () => SupervisorDelegationVerifier.Verify(record, "7", trusted ?? roster, epoch, Now));

    [Fact]
    public void A_host_signed_delegation_with_proof_of_its_own_key_verifies()
    {
        var record = Delegation();
        SupervisorDelegationVerifier.Verify(record, "7", roster, 3, Now);
        SupervisorDelegationVerifier.VerifyPossession(record, challenge, Proof(record, challenge));
    }

    [Theory]
    [InlineData(2, "stale-lease")]
    [InlineData(4, "stale-lease")]
    [InlineData(0, "epoch-unknown")]
    public void Only_the_relays_current_epoch_is_delegated(long epoch, string code) => Refused(code, Delegation(), epoch);

    [Theory]
    [InlineData("inbox-send")]
    [InlineData("")]
    public void A_signed_delegation_outside_inbox_transport_is_refused(string scope) =>
        Refused("scope", Delegation(scope: scope));

    [Theory]
    [InlineData("lease")]
    [InlineData("supervisor")]
    [InlineData("scope")]
    [InlineData("expiry")]
    [InlineData("other-host-key")]
    [InlineData("label")]
    [InlineData("unsigned")]
    public void A_tampered_or_forged_delegation_is_refused(string kind)
    {
        var record = Delegation();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = other.ExportParameters(false).Q;
        record = kind switch
        {
            "lease" => record with { Lease = 4 },
            "supervisor" => record with { Supervisor = [0x04, .. q.X!, .. q.Y!] },
            "scope" => record with { Scope = "inbox-transport " },
            "expiry" => record with { NotAfter = record.NotAfter - 1 },
            "other-host-key" => Sign(record, "G"),
            "label" => record with { Signature = World.Keys("H").Sign.Sign(
                new SupervisorEpochNotice("7", roster.Generation, Host, 3, []).SigningBytes()) },
            _ => record with { Signature = [] },
        };
        Refused("signature", record, kind == "lease" ? 4 : 3);
    }

    [Fact]
    public void A_host_the_roster_does_not_serve_cannot_delegate()
    {
        Refused("device-unapproved", Sign(Delegation() with { Host = world.Id("G") }));
        var empty = new RosterVerifier("7", roster.Generation, () => TimeSpan.Zero) { AcceptHostSign = true };
        Refused("device-unapproved", Delegation(), trusted: empty);
    }

    [Fact]
    public void An_earlier_generation_or_another_account_is_refused_under_the_same_host_key()
    {
        Refused("generation-mismatch", Sign(Delegation() with { Generation = new string('a', 32) }));
        Refused("account-mismatch", Sign(Delegation() with { Account = "8" }));
        Code("account-mismatch", () => SupervisorDelegationVerifier.Verify(Delegation(), "8", roster, 3, Now));
    }

    [Fact]
    public void A_host_whose_signing_key_collides_with_another_device_cannot_delegate()
    {
        world.Add("P", "G", "P", "G", signWith: "H");
        Assert.Equal(Verdict.Accepted, Assert.Single(roster.Offer([world.Entry("P")])).Verdict);
        Assert.True(roster.SignerKeyCollides(roster.Serving[Host]));
        Refused("device-unapproved", Delegation());
        Code("device-unapproved", () => SupervisorDelegationVerifier.Verify(Notice(4), "7", roster));
    }

    [Fact]
    public void An_expired_or_overlong_delegation_is_refused()
    {
        Refused("expired", Delegation(notAfter: Now.ToUnixTimeSeconds()));
        Refused("lifetime", Delegation(notAfter: Now.AddHours(1).ToUnixTimeSeconds() + 1));
        SupervisorDelegationVerifier.Verify(Delegation(notAfter: Now.AddHours(1).ToUnixTimeSeconds()), "7", roster, 3, Now);
    }

    [Fact]
    public void A_copied_delegation_without_the_supervisors_key_is_useless()
    {
        var record = Delegation();
        using var thief = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var stolen = thief.SignData(record.PossessionBytes(challenge), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        Code("possession", () => SupervisorDelegationVerifier.VerifyPossession(record, challenge, stolen));
        var replayed = Proof(record, RandomNumberGenerator.GetBytes(32));
        Code("possession", () => SupervisorDelegationVerifier.VerifyPossession(record, challenge, replayed));
        Code("possession", () => SupervisorDelegationVerifier.VerifyPossession(record, challenge, null));
        Code("possession", () => SupervisorDelegationVerifier.VerifyPossession(record, challenge.AsSpan(0, 16), Proof(record, challenge)));
    }

    [Fact]
    public async Task The_epoch_only_rises_survives_reopen_and_a_raise_revokes_the_old_delegation_at_once()
    {
        Assert.Equal(0, await Epochs().CurrentAsync("7", Host));
        Assert.Equal(3, await Epochs().RaiseAsync("7", roster, Notice(3)));
        var record = Delegation();
        SupervisorDelegationVerifier.Verify(record, "7", roster, await Epochs().CurrentAsync("7", Host), Now);
        Assert.Equal(4, await Epochs().RaiseAsync("7", roster, Notice(4)));
        Assert.Equal(4, await Epochs().RaiseAsync("7", roster, Notice(3)));
        Assert.Equal(4, await Epochs().RaiseAsync("7", roster, Notice(4)));
        Assert.Equal(2, storage.Writes);
        Refused("stale-lease", record, await Epochs().CurrentAsync("7", Host));
    }

    [Fact]
    public async Task A_forged_notice_never_moves_the_epoch_and_corrupt_storage_fails_closed()
    {
        var store = Epochs();
        await Assert.ThrowsAsync<SupervisorDelegationException>(() => store.RaiseAsync("7", roster, Notice(9, "G")));
        await Assert.ThrowsAsync<SupervisorDelegationException>(() => store.RaiseAsync("8", roster, Notice(9)));
        Assert.Equal(0, storage.Writes);
        await store.RaiseAsync("7", roster, Notice(3));
        var name = Assert.Single(storage.Names);
        await storage.WriteAsync(name, "{\"Lease\":0}"u8.ToArray(), (await storage.ReadAsync(name, default))!.ETag, default);
        Assert.Equal("unavailable", (await Assert.ThrowsAsync<SupervisorDelegationException>(
            () => store.CurrentAsync("7", Host))).Code);
        Assert.Equal("unavailable", (await Assert.ThrowsAsync<SupervisorDelegationException>(
            () => store.RaiseAsync("7", roster, Notice(5)))).Code);
    }
}
