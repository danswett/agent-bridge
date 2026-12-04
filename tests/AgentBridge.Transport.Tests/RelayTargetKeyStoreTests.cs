using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayTargetKeyStoreTests
{
    readonly World world = new() { AccountId = "7" };
    readonly RosterVerifier roster = new("7", RosterFixture.Generation, () => TimeSpan.Zero) { AcceptHostSign = true };
    readonly Store store = new();
    readonly Signed host;
    string Host => world.Id("H");
    static RelayTargetKeyStore Keys(IRosterStore storage) => new(storage, NullLogger<RelayTargetKeyStore>.Instance);

    public RelayTargetKeyStoreTests()
    {
        world.Genesis(); world.AddHostV2("H", "G", "H", "G");
        var body = JsonNode.Parse(world["H"].Body)!;
        body["device"]!["hostSignProof"] = Codec.Base64Url(World.Keys("H").Sign.Sign(
            HostKey.Binding("7", RosterFixture.Generation, World.Keys("H").Dh.Public)));
        host = world["H"] with { Body = RosterFixture.Bytes(body) };
        Assert.All(roster.Offer([world.Entry("G"), Entry.Parse(Encoding.UTF8.GetBytes(host.Wire))]),
            result => Assert.Equal(Verdict.Accepted, result.Verdict));
    }

    RelayTargetKey Record(long version = 1)
    {
        var record = new RelayTargetKey("7", roster.Generation, Host, version, World.Keys("H").Dh.Public.ToArray(), []);
        return Sign(record);
    }
    static RelayTargetKey Sign(RelayTargetKey record, string signer = "H") =>
        record with { Signature = World.Keys(signer).Sign.Sign(RelayTargetKeyStore.SigningBytes(record)) };
    static async Task Code(string code, Func<Task> operation) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<RelayKeyException>(operation)).Code);

    [Fact]
    public async Task Verified_publish_survives_reopen_and_returns_an_independent_capsule_key()
    {
        var record = Record();
        await Keys(store).PublishAsync("7", Host, roster, record);
        record.PublicKey[1] ^= 1; record.Signature[0] ^= 1;
        var resolved = await Keys(store).LookupAsync("7", Host, roster, 1);
        Assert.Equal(World.Keys("H").Dh.Public, resolved.PublicKey);
        var binding = new DurableMessageBinding("7", world.Id("G"), "agent:sender", Host, "s", "i", Guid.NewGuid());
        Assert.NotEmpty(DurableMessageCapsule.Seal("hello"u8, binding, resolved.PublicKey));
        resolved.PublicKey[1] ^= 1;
        Assert.Equal(World.Keys("H").Dh.Public, (await Keys(store).LookupAsync("7", Host, roster)).PublicKey);
    }

    [Fact]
    public Task Missing_key_is_visible() => Code("key-unavailable", () => Keys(store).LookupAsync("7", Host, roster));

    [Theory]
    [InlineData("unsigned")]
    [InlineData("forged")]
    [InlineData("version")]
    [InlineData("key")]
    public async Task Unsigned_forged_and_tampered_records_never_replace_a_verified_record(string kind)
    {
        await Keys(store).PublishAsync("7", Host, roster, Record());
        var changed = Record(2);
        changed = kind switch
        {
            "unsigned" => changed with { Signature = [] },
            "forged" => Sign(changed, "G"),
            "version" => changed with { KeyVersion = 3 },
            _ => Sign(changed with { PublicKey = World.Keys("G").Dh.Public }),
        };
        await Code(kind == "key" ? "host-mismatch" : "signature",
            () => Keys(store).PublishAsync("7", Host, roster, changed));
        Assert.Equal(1, (await Keys(store).LookupAsync("7", Host, roster)).KeyVersion);
        Assert.Equal(1, store.Inner.Writes);
    }

    [Theory]
    [InlineData("account", "account-mismatch")]
    [InlineData("host", "host-mismatch")]
    [InlineData("generation", "generation-mismatch")]
    public async Task Even_signed_records_cannot_cross_the_authenticated_binding(string field, string code)
    {
        var record = Record();
        record = Sign(field switch
        {
            "account" => record with { Account = "8" },
            "host" => record with { Host = world.Id("G") },
            _ => record with { Generation = new string('a', 32) },
        });
        await Code(code, () => Keys(store).PublishAsync("7", Host, roster, record));
        await Code("account-mismatch", () => Keys(store).LookupAsync("8", Host, roster));
        Assert.Equal(0, store.Inner.Writes);
    }

    [Fact]
    public async Task Signed_rollback_is_refused_and_version_advance_is_visible_without_resealing()
    {
        var first = Record(2);
        await Keys(store).PublishAsync("7", Host, roster, first);
        await Code("version-rollback", () => Keys(store).PublishAsync("7", Host, roster, Record()));
        await Keys(store).PublishAsync("7", Host, roster, Record(2));
        Assert.Equal(1, store.Inner.Writes);
        var binding = new DurableMessageBinding("7", world.Id("G"), "agent:sender", Host, "s", "i", Guid.NewGuid());
        var capsule = DurableMessageCapsule.Seal("hello"u8, binding, first.PublicKey); var original = capsule.ToArray();
        await Keys(store).PublishAsync("7", Host, roster, Record(3));
        await Code("key-changed", () => Keys(store).LookupAsync("7", Host, roster, 2));
        Assert.Equal(3, (await Keys(store).LookupAsync("7", Host, roster, 3)).KeyVersion);
        Assert.Equal(original, capsule);
    }

    [Fact]
    public async Task A_roster_without_the_approved_host_cannot_publish_or_resolve_it()
    {
        await Keys(store).PublishAsync("7", Host, roster, Record());
        var empty = new RosterVerifier("7", roster.Generation, () => TimeSpan.Zero) { AcceptHostSign = true };
        await Code("device-unapproved", () => Keys(store).PublishAsync("7", Host, empty, Record(2)));
        await Code("device-unapproved", () => Keys(store).LookupAsync("7", Host, empty));
        world.Add("legacy", "G", "H", "G", kind: "host");
        empty.Offer([world.Entry("G"), world.Entry("legacy")]);
        await Code("device-unapproved", () => Keys(store).LookupAsync("7", Host, empty));
        var removal = world.Remove("removed", "G", "H", "H");
        var body = JsonNode.Parse(removal.Body)!;
        body["prev"] = RosterFixture.Hashes([host.Hash]);
        body["target"]!["add"] = Codec.Base64Url(host.Hash);
        removal = removal with { Body = RosterFixture.Bytes(body) };
        Assert.Equal(Verdict.Accepted, Assert.Single(roster.Offer([Entry.Parse(Encoding.UTF8.GetBytes(removal.Wire))])).Verdict);
        await Code("device-unapproved", () => Keys(store).LookupAsync("7", Host, roster));
        await Code("device-unapproved", () => Keys(store).PublishAsync("7", Host, roster, Record(2)));
    }

    [Fact]
    public async Task A_host_added_by_a_probationary_device_is_not_approved_for_key_discovery()
    {
        world.Add("P", "G", "P", "G");
        var body = JsonNode.Parse(host.Body)!;
        body["seq"] = 2; body["by"] = world.Id("P");
        body["prev"] = RosterFixture.Hashes([world["P"].Hash]);
        var heldHost = host with { Body = RosterFixture.Bytes(body), Signer = World.Keys("P").Sign };
        var held = new RosterVerifier("7", roster.Generation, () => TimeSpan.Zero) { AcceptHostSign = true };
        held.Offer([world.Entry("G"), world.Entry("P"), Entry.Parse(Encoding.UTF8.GetBytes(heldHost.Wire))]);
        Assert.NotNull(held.State.Device(Host));
        Assert.False(held.Serving.ContainsKey(Host));
        await Code("device-unapproved", () => Keys(store).PublishAsync("7", Host, held, Record()));
    }

    void AddSiblingKeyCollision()
    {
        world.Add("P", "G", "P", "G", signWith: "H");
        Assert.Equal(Verdict.Accepted, Assert.Single(roster.Offer([world.Entry("P")])).Verdict);
        Assert.True(roster.Serving.TryGetValue(Host, out var add));
        Assert.True(roster.SignerKeyCollides(add));
    }

    [Fact]
    public async Task A_sibling_signer_key_collision_refuses_publication_without_writing()
    {
        AddSiblingKeyCollision();
        await Code("device-unapproved", () => Keys(store).PublishAsync("7", Host, roster, Record()));
        Assert.Equal(0, store.Inner.Writes);
    }

    [Fact]
    public async Task A_sibling_signer_key_collision_refuses_lookup_of_an_already_published_key()
    {
        await Keys(store).PublishAsync("7", Host, roster, Record());
        AddSiblingKeyCollision();
        await Code("device-unapproved", () => Keys(store).LookupAsync("7", Host, roster));
        Assert.Equal(1, store.Inner.Writes);
    }

    [Theory]
    [InlineData("version", "record")]
    [InlineData("point", "record")]
    [InlineData("account", "record")]
    [InlineData("signature", "signature")]
    public Task Invalid_record_shapes_are_refused_before_storage(string field, string code)
    {
        var record = Record();
        record = field switch
        {
            "version" => record with { KeyVersion = 0 },
            "point" => record with { PublicKey = new byte[65] },
            "account" => record with { Account = "07" },
            _ => record with { Signature = new byte[73] },
        };
        return Code(code, () => Keys(store).PublishAsync("7", Host, roster, record));
    }

    [Fact]
    public async Task Corrupt_or_forged_storage_fails_closed_instead_of_being_replaced()
    {
        await Keys(store).PublishAsync("7", Host, roster, Record());
        var name = Assert.Single(store.Inner.Names); var before = (await store.Inner.ReadAsync(name, default))!;
        await store.Inner.WriteAsync(name, JsonSerializer.SerializeToUtf8Bytes(Sign(Record(2), "G")), before.ETag, default);
        await Code("signature", () => Keys(store).LookupAsync("7", Host, roster));
        await Code("signature", () => Keys(store).PublishAsync("7", Host, roster, Record(3)));
        before = (await store.Inner.ReadAsync(name, default))!;
        await store.Inner.WriteAsync(name, [0, 255], before.ETag, default);
        await Code("unavailable", () => Keys(store).LookupAsync("7", Host, roster));
        await Code("unavailable", () => Keys(store).PublishAsync("7", Host, roster, Record(3)));
        Assert.Equal(3, store.Inner.Writes);
    }

    [Fact]
    public async Task Conditional_conflict_rechecks_the_newer_version_and_failed_storage_never_claims_publication()
    {
        store.Conflict = async (name, ct) =>
            await store.Inner.WriteAsync(name, JsonSerializer.SerializeToUtf8Bytes(Record(3)), null, ct);
        await Code("version-rollback", () => Keys(store).PublishAsync("7", Host, roster, Record(2)));
        Assert.Equal(3, (await Keys(store).LookupAsync("7", Host, roster)).KeyVersion);
        store.Fail = true;
        await Code("unavailable", () => Keys(store).PublishAsync("7", Host, roster, Record(4)));
        store.Fail = false; store.AlwaysConflict = true;
        await Code("unavailable", () => Keys(store).PublishAsync("7", Host, roster, Record(4)));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Keys(store).LookupAsync("7", Host, roster, ct: cts.Token));
        Assert.Equal(1, store.Inner.Writes);
    }

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public Func<string, CancellationToken, Task<string?>>? Conflict;
        public bool Fail, AlwaysConflict;
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => Inner.ReadAsync(name, ct);
        public async Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct)
        {
            if (Fail) { throw new IOException("private storage path"); }
            if (Conflict is { } conflict) { Conflict = null; await conflict(name, ct); }
            return AlwaysConflict ? null : await Inner.WriteAsync(name, body, etag, ct);
        }
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => throw new NotSupportedException();
    }
}
